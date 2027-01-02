using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Security;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Infrastructure.PlatformManagement;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Platform;
using static Wasla.UnitTests.PlatformManagement.PlatformCommandTestKit;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-272: <see cref="PlatformCommandWorker"/> and its round (takeover, verification attempts 2 to 5, branch
/// observation) on in-memory SQLite tenant databases, built with the Worker's own registration, with scripted store and
/// menu clients that count every request and fail the test on any write. SQLite makes the connection lock a no-op and
/// does not prove SQL Server locking; <see cref="PlatformCommandWorkerSqlServerTests"/> covers claims between two Worker
/// processes on SQL Server LocalDB. No real provider and no Stage API is called.
/// </summary>
public sealed class PlatformCommandWorkerTests : IAsyncDisposable
{
    private static readonly Guid Tenant = Guid.Parse("6d1e2f3a-4b5c-4d6e-8f70-272000000001");
    private static readonly Guid OtherTenant = Guid.Parse("6d1e2f3a-4b5c-4d6e-8f70-272000000002");
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    private readonly InMemoryTenantDatabases _databases = new();
    private readonly ManualClock _clock = new();
    private readonly ScriptedStoreClient _store = new();
    private readonly ScriptedMenuClient _menu = new();
    private readonly Guid _connectionId;
    private WorkerProcess? _process;

    public PlatformCommandWorkerTests()
    {
        _databases.CreateTenantDatabase(Tenant);
        var connection = Connection();
        _connectionId = connection.Id;
        _databases.Seed(Tenant, db => db.PlatformConnections.Add(connection));
        _menu.AddProduct("STORE-1", "P-1", PlatformSaleStatus.Active);
        _menu.AddProduct("STORE-1", "P-2", PlatformSaleStatus.Active);
        WorkerSeed.TrapWrites(_store);
        WorkerSeed.TrapWrites(_menu);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WorkerProcess Process => _process ??= NewProcess();

    public async ValueTask DisposeAsync()
    {
        if (_process is not null)
            await _process.DisposeAsync();
        _databases.Dispose();
    }

    // ---- Acceptance 1: no Worker path sends a write --------------------------------------------------------------------

    [Fact]
    public async Task NoWorkerPath_SendsAWrite_OrTouchesOrderSync_AcrossAWholeWindowOfEveryKindOfCommand()
    {
        // A second platform with a branch client: its branch drifts while Trendyol GO's commands run their course.
        var yemeksepetiStore = new ScriptedStoreClient(ProviderPlatform.Yemeksepeti);
        WorkerSeed.TrapWrites(yemeksepetiStore);
        var yemeksepeti = Connection(FoodPlatform.Yemeksepeti, "VENDOR-1", supplierId: null);
        yemeksepetiStore.Branches["VENDOR-1"] = PlatformBranchStatus.Closed;

        PlatformCommand stoppedPending = null!, stoppedSending = null!, product = null!;
        _databases.Seed(Tenant, db =>
        {
            db.PlatformConnections.Add(yemeksepeti);
            stoppedPending = WorkerSeed.Command(_connectionId, PlatformTargetKind.Product, "P-2", PlatformTargetStatus.Passive, PlatformCommandStatus.Pending, Start.AddMinutes(-3));
            stoppedSending = WorkerSeed.Command(_connectionId, PlatformTargetKind.Store, "STORE-1", PlatformTargetStatus.Closed, PlatformCommandStatus.Sending, Start.AddMinutes(-3));
            db.PlatformCommands.AddRange(stoppedPending, stoppedSending);
            db.PlatformTargetStates.AddRange(
                WorkerSeed.State(_connectionId, PlatformTargetKind.Product, "P-2", PlatformTargetStatus.Passive, PlatformTargetReconciliation.Pending, Start.AddMinutes(-3)),
                WorkerSeed.State(_connectionId, PlatformTargetKind.Store, "STORE-1", PlatformTargetStatus.Closed, PlatformTargetReconciliation.Pending, Start.AddMinutes(-3)),
                WorkerSeed.State(yemeksepeti.Id, PlatformTargetKind.Store, "VENDOR-1", PlatformTargetStatus.Open, PlatformTargetReconciliation.InSync, Start.AddHours(-1), "VENDOR-1", PlatformTargetStatus.Open));
            product = WorkerSeed.Unknown(db, _connectionId, Start);
        });

        // Every kind of read answer, in turn.
        var branchReads = 0;
        _store.OnRead = connection => Task.FromResult(++branchReads switch
        {
            1 => PlatformCallResult<PlatformBranch>.Failed(Throttled),
            2 => PlatformCallResult<PlatformBranch>.Failed(StoreNotFound),
            3 => PlatformCallResult<PlatformBranch>.Failed(ServerError),
            4 => throw new HttpRequestException("dropped"),
            _ => PlatformCallResult<PlatformBranch>.Success(_store.Current(connection))
        });
        var menuReads = 0;
        _menu.OnRead = connection => Task.FromResult(++menuReads switch
        {
            1 => PlatformCallResult<PlatformMenu>.Failed(TimedOut),
            2 => PlatformCallResult<PlatformMenu>.Failed(Unauthorized),
            _ => PlatformCallResult<PlatformMenu>.Success(_menu.Current(connection))
        });

        await using var process = WorkerProcess.Create(_databases, Gate([Tenant]), _clock, [_store, yemeksepetiStore], [_menu]);
        for (var second = 0; second <= 7 * 60; second += 5)
        {
            _clock.UtcNow = Start.AddSeconds(second);
            await process.RunRoundAsync(Ct);
        }

        Assert.Equal(0, _store.Writes + yemeksepetiStore.Writes + _menu.Writes);
        Assert.True(_store.Reads > 0 && yemeksepetiStore.Reads > 0 && _menu.Reads > 0);
        Assert.Empty(process.Logs.AtLeast(LogLevel.Error));

        Assert.Equal((PlatformCommandStatus.Cancelled, PlatformCommandOutcomes.RequestStopped), (Read(stoppedPending.Id).Status, Read(stoppedPending.Id).Outcome));
        var branch = Read(stoppedSending.Id);
        Assert.Equal((PlatformCommandStatus.Unknown, PlatformCommandWindow.MaxVerificationAttempts, (DateTime?)null), (branch.Status, branch.VerificationAttempts, branch.NextReadAt));
        var menuCommand = Read(product.Id);
        Assert.Equal((PlatformCommandStatus.Unknown, 3, (DateTime?)null), (menuCommand.Status, menuCommand.VerificationAttempts, menuCommand.NextReadAt));
        Assert.Equal(PlatformTargetReconciliation.Drifted, State(PlatformTargetKind.Store, "VENDOR-1", yemeksepeti.Id)!.Reconciliation);

        // Order intake is untouched: no sync counters, circuit or sync log.
        using var db = _databases.Open(Tenant);
        Assert.Empty(db.SyncLogs.AsNoTracking());
        Assert.All(db.PlatformConnections.AsNoTracking().Where(c => c.Platform == FoodPlatform.TrendyolYemek), connection =>
            Assert.Equal((3, Start.AddMinutes(-30), Start.AddMinutes(-1)), (connection.ConsecutiveFailures, connection.CircuitOpenUntil, connection.LastSyncAttempt)));
    }

    // ---- Acceptance 2: Unknown becomes Verified; a window that ends leaves it Unknown and unread ----------------------

    [Fact]
    public async Task AnUnknownCommand_IsReadNoEarlierThanItsTime_AndBecomesVerifiedWhenTheReadShowsTheTarget()
    {
        var command = SeedUnknown(Start);

        await RoundAtAsync(TimeSpan.FromSeconds(14));
        Assert.Equal(0, _menu.Reads);

        // The provider applied the write meanwhile.
        _menu.AddProduct("STORE-1", "P-1", PlatformSaleStatus.Passive);
        await RoundAtAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(1, _menu.Reads);
        var verified = Read(command.Id);
        Assert.Equal(PlatformCommandStatus.Verified, verified.Status);
        Assert.Equal(PlatformCommandOutcomes.Verified, verified.Outcome);
        Assert.Equal((PlatformTargetStatus.Passive, _clock.UtcNow), (verified.ReadBackStatus, verified.ReadBackAt));
        Assert.Equal(2, verified.VerificationAttempts);
        Assert.Null(verified.NextReadAt);
        Assert.Null(verified.LockedUntil);
        var state = State(PlatformTargetKind.Product, "P-1")!;
        Assert.Equal(PlatformTargetReconciliation.InSync, state.Reconciliation);
        Assert.Equal((PlatformTargetStatus.Passive, _clock.UtcNow), (state.ObservedStatus, state.ObservedAt));
        Assert.Single(Process.Logs.Containing("Platform command verified by verification read 2 of 5"));

        await RoundAtAsync(TimeSpan.FromMinutes(10));
        Assert.Equal(1, _menu.Reads);
    }

    /// <summary>WAS-430: a command sent before the business went to Starter is followed to its end.</summary>
    [Fact]
    public async Task AnUnknownCommand_IsStillFollowedToItsEnd_WhenThePackageNoLongerIncludesManagement()
    {
        var command = SeedUnknown(Start);
        _menu.AddProduct("STORE-1", "P-1", PlatformSaleStatus.Passive);
        _clock.UtcNow = Start.AddSeconds(15);
        await using var process = NewProcess(package: TenantPackage.Starter);

        await process.RunRoundAsync(Ct);

        Assert.Equal((1, 0), (_menu.Reads, _menu.Writes));
        Assert.Equal(PlatformCommandStatus.Verified, Read(command.Id).Status);
    }

    [Fact]
    public async Task AnUnknownCommandWhoseWindowEnds_StaysUnknown_AndIsNoLongerRead()
    {
        var command = SeedUnknown(Start);

        foreach (var (at, reads) in new[] { (14, 0), (15, 1), (44, 1), (45, 2), (119, 2), (120, 3), (299, 3), (300, 4), (301, 4), (600, 4), (3600, 4) })
        {
            await RoundAtAsync(TimeSpan.FromSeconds(at));
            Assert.Equal(reads, _menu.Reads);
        }

        var ended = Read(command.Id);
        Assert.Equal(PlatformCommandStatus.Unknown, ended.Status);
        Assert.Equal(PlatformCommandOutcomes.Unconfirmed, ended.Outcome);
        Assert.Equal(PlatformCommandWindow.MaxVerificationAttempts, ended.VerificationAttempts);
        Assert.Null(ended.NextReadAt);
        Assert.Null(ended.LockedUntil);
        Assert.Equal((PlatformTargetStatus.Active, Start.AddMinutes(5)), (ended.ReadBackStatus, ended.ReadBackAt));
        var state = State(PlatformTargetKind.Product, "P-1")!;
        Assert.Equal(PlatformTargetReconciliation.Unknown, state.Reconciliation);
        Assert.Equal(PlatformTargetStatus.Active, state.ObservedStatus);
        var windowEnded = Assert.Single(Process.Logs.Containing("its verification window ended"));
        Assert.Equal(LogLevel.Warning, windowEnded.Level);
    }

    [Fact]
    public async Task ACommandTakenOverFromAStoppedRequest_IsReadAtOnce_AndGetsFiveReadsInAll()
    {
        PlatformCommand sending = null!;
        _databases.Seed(Tenant, db =>
        {
            sending = WorkerSeed.Command(_connectionId, PlatformTargetKind.Product, "P-1", PlatformTargetStatus.Passive, PlatformCommandStatus.Sending, Start.AddMinutes(-3));
            db.PlatformCommands.Add(sending);
            db.PlatformTargetStates.Add(WorkerSeed.State(_connectionId, PlatformTargetKind.Product, "P-1", PlatformTargetStatus.Passive, PlatformTargetReconciliation.Pending, Start.AddMinutes(-3)));
        });

        await RoundAtAsync(TimeSpan.Zero);
        var taken = Read(sending.Id);
        Assert.Equal((PlatformCommandStatus.Unknown, Start, 1), (taken.Status, taken.UnknownAt, taken.VerificationAttempts));
        Assert.Equal(1, _menu.Reads);

        foreach (var at in new[] { 15, 45, 120, 300, 900 })
            await RoundAtAsync(TimeSpan.FromSeconds(at));

        Assert.Equal(PlatformCommandWindow.MaxVerificationAttempts, _menu.Reads);
        Assert.Equal((PlatformCommandStatus.Unknown, 5, (DateTime?)null), (Read(sending.Id).Status, Read(sending.Id).VerificationAttempts, Read(sending.Id).NextReadAt));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    public async Task AReadAnswered401Or403OrPlainText404_EndsTheWindowAtOnce(int status)
    {
        var answer = status switch { 401 => Unauthorized, 403 => Forbidden, _ => PlainTextNotFound };
        _menu.OnRead = _ => Task.FromResult(PlatformCallResult<PlatformMenu>.Failed(answer));
        var command = SeedUnknown(Start);

        foreach (var at in new[] { 15, 45, 120, 300 })
            await RoundAtAsync(TimeSpan.FromSeconds(at));

        Assert.Equal(1, _menu.Reads);
        var ended = Read(command.Id);
        Assert.Equal((PlatformCommandStatus.Unknown, 2, (DateTime?)null), (ended.Status, ended.VerificationAttempts, ended.NextReadAt));
        Assert.Single(Process.Logs.Containing("its verification window ended"));
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("5xx")]
    [InlineData("dropped")]
    [InlineData("429")]
    [InlineData("unreadable")]
    [InlineData("exception")]
    [InlineData("product missing")]
    public async Task AFailedRead_CountsAsOneAttempt_AndIsNotRepeated(string failure)
    {
        _menu.OnRead = connection => failure switch
        {
            "timeout" => Task.FromResult(PlatformCallResult<PlatformMenu>.Failed(TimedOut)),
            "5xx" => Task.FromResult(PlatformCallResult<PlatformMenu>.Failed(ServerError)),
            "dropped" => Task.FromResult(PlatformCallResult<PlatformMenu>.Failed(Dropped)),
            "429" => Task.FromResult(PlatformCallResult<PlatformMenu>.Failed(Throttled)),
            "unreadable" => Task.FromResult(PlatformCallResult<PlatformMenu>.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.UnreadableResponse, 200)),
            "exception" => throw new InvalidOperationException("The client could not call this connection."),
            _ => Task.FromResult(PlatformCallResult<PlatformMenu>.Success(new PlatformMenu([], [], [], [])))
        };
        var command = SeedUnknown(Start);

        await RoundAtAsync(TimeSpan.FromSeconds(15));
        await RoundAtAsync(TimeSpan.FromSeconds(20));
        await RoundAtAsync(TimeSpan.FromSeconds(44));

        Assert.Equal(1, _menu.Reads);
        var counted = Read(command.Id);
        Assert.Equal((PlatformCommandStatus.Unknown, 2, Start.AddSeconds(45)), (counted.Status, counted.VerificationAttempts, counted.NextReadAt));
        Assert.Null(counted.ReadBackStatus);
        Assert.Null(counted.LockedUntil);
        Assert.Empty(Process.Logs.AtLeast(LogLevel.Error));

        await RoundAtAsync(TimeSpan.FromSeconds(45));
        Assert.Equal(2, _menu.Reads);
    }

    [Fact]
    public async Task ABranchCommand_IsVerifiedByOneLookup_AndALookupThatDoesNotFindTheStoreCountsAsAFailedAttempt()
    {
        // The tenant's first round observes the branch; the attempts come after.
        await RoundAtAsync(TimeSpan.Zero);
        Assert.Equal(1, _store.Reads);
        PlatformCommand command = null!;
        _databases.Seed(Tenant, db =>
        {
            db.PlatformTargetStates.RemoveRange(db.PlatformTargetStates);
            db.SaveChanges();
            command = WorkerSeed.Unknown(db, _connectionId, Start, PlatformTargetKind.Store, "STORE-1", PlatformTargetStatus.Closed);
        });

        _store.OnRead = _ => Task.FromResult(PlatformCallResult<PlatformBranch>.Failed(StoreNotFound));
        await RoundAtAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(2, _store.Reads);
        Assert.Equal((PlatformCommandStatus.Unknown, 2), (Read(command.Id).Status, Read(command.Id).VerificationAttempts));

        _store.OnRead = null;
        _store.Branches["STORE-1"] = PlatformBranchStatus.Closed;
        await RoundAtAsync(TimeSpan.FromSeconds(45));

        Assert.Equal(3, _store.Reads);
        Assert.Equal((PlatformCommandStatus.Verified, 3), (Read(command.Id).Status, Read(command.Id).VerificationAttempts));
        var state = State(PlatformTargetKind.Store, "STORE-1")!;
        Assert.Equal((PlatformTargetReconciliation.InSync, PlatformTargetStatus.Closed), (state.Reconciliation, state.ObservedStatus));
        Assert.Equal(0, _store.Writes);
    }

    [Fact]
    public async Task CommandsThatAreFinal_OrWhoseWindowEnded_AreNeverRead()
    {
        _databases.Seed(Tenant, db =>
        {
            foreach (var status in new[] { PlatformCommandStatus.Verified, PlatformCommandStatus.Failed, PlatformCommandStatus.Superseded, PlatformCommandStatus.Cancelled })
                db.PlatformCommands.Add(WorkerSeed.Command(_connectionId, PlatformTargetKind.Product, "P-1", PlatformTargetStatus.Passive, status, Start.AddMinutes(-10)));
            var ended = WorkerSeed.Command(_connectionId, PlatformTargetKind.Product, "P-2", PlatformTargetStatus.Passive, PlatformCommandStatus.Unknown, Start.AddMinutes(-10));
            ended.UnknownAt = Start.AddMinutes(-10);
            ended.VerificationAttempts = 5;
            db.PlatformCommands.Add(ended);
        });

        foreach (var at in new[] { 0, 15, 45, 120, 300, 3600 })
            await RoundAtAsync(TimeSpan.FromSeconds(at));

        Assert.Equal(0, _menu.Reads);
    }

    [Fact]
    public async Task ACommandSupersededDuringItsRead_StaysSuperseded_AndTheAttemptIsNotRecorded()
    {
        var command = SeedUnknown(Start);
        _menu.OnRead = connection =>
        {
            // The operator presses again while the Worker reads: the request supersedes this command (WAS-269).
            using var db = _databases.Open(Tenant);
            db.PlatformCommands.Where(c => c.Id == command.Id).ExecuteUpdate(s => s
                .SetProperty(c => c.Status, PlatformCommandStatus.Superseded)
                .SetProperty(c => c.Outcome, PlatformCommandOutcomes.Superseded)
                .SetProperty(c => c.NextReadAt, (DateTime?)null)
                .SetProperty(c => c.LockedUntil, (DateTime?)null));
            _menu.AddProduct("STORE-1", "P-1", PlatformSaleStatus.Passive);
            return Task.FromResult(PlatformCallResult<PlatformMenu>.Success(_menu.Current(connection)));
        };

        await RoundAtAsync(TimeSpan.FromSeconds(15));
        await RoundAtAsync(TimeSpan.FromSeconds(45));

        Assert.Equal(1, _menu.Reads);
        var superseded = Read(command.Id);
        Assert.Equal((PlatformCommandStatus.Superseded, 1), (superseded.Status, superseded.VerificationAttempts));
        Assert.Null(superseded.ReadBackStatus);
        Assert.Equal(PlatformTargetReconciliation.Unknown, State(PlatformTargetKind.Product, "P-1")!.Reconciliation);
    }

    [Theory]
    [InlineData("store changed")]
    [InlineData("supplier changed")]
    [InlineData("connection removed")]
    public async Task AStoreChangeOrARemovedConnection_CancelsTheCommand_WithoutARead(string change)
    {
        var command = SeedUnknown(Start);
        _databases.Seed(Tenant, db =>
        {
            var connection = db.PlatformConnections.Single(c => c.Id == _connectionId);
            if (change == "store changed")
                connection.StoreId = "STORE-2";
            else if (change == "supplier changed")
                connection.SupplierId = "SUPPLIER-2";
            else
                db.PlatformConnections.Remove(connection);
        });

        await RoundAtAsync(TimeSpan.FromSeconds(15));

        // No menu request: nothing is read from the old store. (The round's branch observation reads the current one.)
        Assert.Equal(0, _menu.Reads);
        Assert.DoesNotContain(_store.Calls, call => call.Kind == "branch-read" && change == "store changed" && call.StoreId == "STORE-1");
        var cancelled = Read(command.Id);
        Assert.Equal(PlatformCommandStatus.Cancelled, cancelled.Status);
        Assert.Equal(
            change == "connection removed" ? PlatformCommandOutcomes.ConnectionRemoved : PlatformCommandOutcomes.StoreChanged,
            cancelled.Outcome);
        Assert.Null(cancelled.NextReadAt);
        Assert.Equal(1, cancelled.VerificationAttempts);
        Assert.Equal(PlatformTargetReconciliation.Failed, State(PlatformTargetKind.Product, "P-1")!.Reconciliation);
    }

    [Fact]
    public async Task AnInactiveConnection_IsNotRead_AndItsAttemptCountsAsFailed()
    {
        var command = SeedUnknown(Start);
        _databases.Seed(Tenant, db => db.PlatformConnections.Single(c => c.Id == _connectionId).IsActive = false);

        await RoundAtAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(0, _menu.Reads + _store.Reads);
        var counted = Read(command.Id);
        Assert.Equal((PlatformCommandStatus.Unknown, 2, Start.AddSeconds(45)), (counted.Status, counted.VerificationAttempts, counted.NextReadAt));
    }

    // ---- Acceptance 4: one tenant's failure does not stop the others ------------------------------------------------

    [Fact]
    public async Task OneTenantsFailure_DoesNotStopTheOtherTenants()
    {
        // The other tenant is on Orders, but its database cannot be read.
        var command = SeedUnknown(Start.AddSeconds(-15));
        _menu.AddProduct("STORE-1", "P-1", PlatformSaleStatus.Passive);
        await using var process = NewProcess(orders: [OtherTenant, Tenant]);

        await process.RunRoundAsync(Ct);

        Assert.Equal(PlatformCommandStatus.Verified, Read(command.Id).Status);
        var failure = Assert.Single(process.Logs.AtLeast(LogLevel.Error));
        Assert.Equal(OtherTenant, failure.Properties["TenantId"]);
        Assert.NotNull(failure.Exception);
    }

    [Fact]
    public async Task OneCommandsFailedRead_DoesNotStopTheTenantsOtherWork()
    {
        await RoundAtAsync(TimeSpan.Zero);
        PlatformCommand branch = null!, product = null!;
        _databases.Seed(Tenant, db =>
        {
            db.PlatformTargetStates.RemoveRange(db.PlatformTargetStates);
            db.SaveChanges();
            branch = WorkerSeed.Unknown(db, _connectionId, Start, PlatformTargetKind.Store, "STORE-1", PlatformTargetStatus.Closed);
            product = WorkerSeed.Unknown(db, _connectionId, Start);
        });
        _store.OnRead = _ => throw new HttpRequestException("dropped");
        _menu.AddProduct("STORE-1", "P-1", PlatformSaleStatus.Passive);

        await RoundAtAsync(TimeSpan.FromSeconds(15));

        Assert.Equal((PlatformCommandStatus.Unknown, 2), (Read(branch.Id).Status, Read(branch.Id).VerificationAttempts));
        Assert.Equal(PlatformCommandStatus.Verified, Read(product.Id).Status);
    }

    // ---- Acceptance 5: host shutdown is not an error; acceptance 6: an expired claim is picked up again -----------------

    [Fact]
    public async Task HostShutdownDuringARead_IsNotLoggedAsAnError_RecordsNothing_AndAnotherWorkerTakesTheAttemptUpOnceTheClaimExpired()
    {
        var command = SeedUnknown(Start.AddSeconds(-15));
        var held = new HeldMenuClient();
        var process = WorkerProcess.Create(_databases, Gate([Tenant]), _clock, [_store], [held]);

        await process.Worker.StartAsync(Ct);
        await held.Entered.Task.WaitAsync(Deadline, Ct);
        await process.Worker.StopAsync(Ct);

        Assert.True(process.Worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Empty(process.Logs.AtLeast(LogLevel.Error));
        Assert.Equal(LogLevel.Information, Assert.Single(process.Logs.Containing("Platform command worker stopped.")).Level);
        var claimed = Read(command.Id);
        Assert.Equal((PlatformCommandStatus.Unknown, 1), (claimed.Status, claimed.VerificationAttempts));
        Assert.Equal(Start + PlatformCommandWorkerSchedule.ClaimDuration, claimed.LockedUntil);
        Assert.Null(claimed.ReadBackStatus);
        using (var db = _databases.Open(Tenant))
            Assert.Empty(db.IntegrationErrors.AsNoTracking());
        await process.DisposeAsync();

        // Before the claim expires no other Worker reads the command; once it has, one does.
        _menu.AddProduct("STORE-1", "P-1", PlatformSaleStatus.Passive);
        await RoundAtAsync(PlatformCommandWorkerSchedule.ClaimDuration - TimeSpan.FromSeconds(1));
        Assert.Equal(0, _menu.Reads);
        await RoundAtAsync(PlatformCommandWorkerSchedule.ClaimDuration);

        Assert.Equal(1, _menu.Reads);
        var verified = Read(command.Id);
        Assert.Equal((PlatformCommandStatus.Verified, 2, (DateTime?)null), (verified.Status, verified.VerificationAttempts, verified.LockedUntil));
    }

    [Fact]
    public async Task AClaimAnotherWorkerHolds_IsLeftAlone_AndAnExpiredClaimIsPickedUpAgain()
    {
        var command = SeedUnknown(Start.AddSeconds(-15), lockedUntil: Start.AddMinutes(1));

        await RoundAtAsync(TimeSpan.FromSeconds(59));
        Assert.Equal(0, _menu.Reads);
        Assert.Equal(Start.AddMinutes(1), Read(command.Id).LockedUntil);

        await RoundAtAsync(TimeSpan.FromMinutes(1));

        Assert.Equal(1, _menu.Reads);
        var read = Read(command.Id);
        Assert.Equal((2, (DateTime?)null), (read.VerificationAttempts, read.LockedUntil));
    }

    /// <summary>
    /// No setting or list turns the worker off: with no Orders tenant it keeps running empty rounds, so a tenant that
    /// joins Orders later is visited without a restart.
    /// </summary>
    [Fact]
    public async Task TheWorker_KeepsRunning_WhileNoTenantIsOnOrders()
    {
        SeedUnknown(Start.AddSeconds(-15));
        await using var process = NewProcess(orders: []);

        await process.Worker.StartAsync(Ct);
        await WaitForAsync(() => process.Logs.Containing("Platform command worker started").Count == 1);
        Assert.False(process.Worker.ExecuteTask!.IsCompleted);
        await process.Worker.StopAsync(Ct);

        Assert.Single(process.Logs.Containing("Platform command worker stopped"));
        Assert.Empty(_databases.Opened);
        Assert.Equal(0, _menu.Reads + _store.Reads);
    }

    // ---- Acceptance 7: a tenant not assigned to Orders is skipped ----------------------------------------------------

    [Theory]
    [InlineData("not on Orders")]
    [InlineData("left Orders after the list was read")]
    public async Task ATenantNotAssignedToOrders_IsSkipped(string reason)
    {
        var command = SeedUnknown(Start.AddSeconds(-15));
        _databases.Seed(Tenant, db => db.PlatformCommands.Add(
            WorkerSeed.Command(_connectionId, PlatformTargetKind.Product, "P-2", PlatformTargetStatus.Passive, PlatformCommandStatus.Sending, Start.AddMinutes(-3))));
        await using var process = reason == "not on Orders"
            ? NewProcess(orders: [])
            : NewProcess(orders: [], listed: [Tenant]);

        await process.RunRoundAsync(Ct);

        Assert.DoesNotContain(Tenant, _databases.Opened);
        Assert.Equal(0, _menu.Reads + _store.Reads);
        var untouched = Read(command.Id);
        Assert.Equal((PlatformCommandStatus.Unknown, 1, (DateTime?)null), (untouched.Status, untouched.VerificationAttempts, untouched.LockedUntil));
        using var db = _databases.Open(Tenant);
        Assert.Single(db.PlatformCommands.AsNoTracking(), c => c.Status == PlatformCommandStatus.Sending);
        Assert.Empty(db.PlatformTargetStates.AsNoTracking().Where(s => s.TargetKind == PlatformTargetKind.Store));
    }

    // ---- Takeover ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AStoppedRequestsPendingCommand_IsCancelled_AndAYoungCommandIsLeftAloneUntilItIsOld()
    {
        PlatformCommand pending = null!, sending = null!;
        _databases.Seed(Tenant, db =>
        {
            pending = WorkerSeed.Command(_connectionId, PlatformTargetKind.Product, "P-1", PlatformTargetStatus.Passive, PlatformCommandStatus.Pending, Start.AddMinutes(-3));
            sending = WorkerSeed.Command(_connectionId, PlatformTargetKind.Product, "P-2", PlatformTargetStatus.Passive, PlatformCommandStatus.Sending, Start.AddMinutes(-1));
            db.PlatformCommands.AddRange(pending, sending);
            db.PlatformTargetStates.AddRange(
                WorkerSeed.State(_connectionId, PlatformTargetKind.Product, "P-1", PlatformTargetStatus.Passive, PlatformTargetReconciliation.Pending, Start.AddMinutes(-3)),
                WorkerSeed.State(_connectionId, PlatformTargetKind.Product, "P-2", PlatformTargetStatus.Passive, PlatformTargetReconciliation.Pending, Start.AddMinutes(-1)));
        });

        await RoundAtAsync(TimeSpan.Zero);

        Assert.Equal((PlatformCommandStatus.Cancelled, PlatformCommandOutcomes.RequestStopped), (Read(pending.Id).Status, Read(pending.Id).Outcome));
        Assert.Equal(PlatformTargetReconciliation.Failed, State(PlatformTargetKind.Product, "P-1")!.Reconciliation);
        Assert.Equal(PlatformCommandStatus.Sending, Read(sending.Id).Status);
        Assert.Equal(0, _menu.Reads);

        await RoundAtAsync(TimeSpan.FromSeconds(61));

        var taken = Read(sending.Id);
        Assert.Equal((PlatformCommandStatus.Unknown, 1), (taken.Status, taken.VerificationAttempts));
        Assert.Equal(1, _menu.Reads);
    }

    // ---- Branch observation -----------------------------------------------------------------------------------------

    [Fact]
    public async Task BranchObservation_ReadsEachActiveConnectionWithABranchClient_OnceEveryFiveMinutes()
    {
        var yemeksepetiStore = new ScriptedStoreClient(ProviderPlatform.Yemeksepeti);
        WorkerSeed.TrapWrites(yemeksepetiStore);
        _databases.Seed(Tenant, db => db.PlatformConnections.AddRange(
            Connection(FoodPlatform.Yemeksepeti, "VENDOR-1", supplierId: null, isActive: false)));
        await using var process = WorkerProcess.Create(_databases, Gate([Tenant]), _clock, [_store, yemeksepetiStore], [_menu]);

        await process.RunRoundAsync(Ct);

        Assert.Equal((1, 0, 0), (_store.Reads, yemeksepetiStore.Reads, _menu.Reads));
        var state = State(PlatformTargetKind.Store, "STORE-1")!;
        Assert.Null(state.DesiredStatus);
        Assert.Equal(0, state.DesiredVersion);
        Assert.Equal((PlatformTargetStatus.Open, Start), (state.ObservedStatus, state.ObservedAt));
        Assert.Equal(PlatformTargetReconciliation.InSync, state.Reconciliation);
        Assert.Equal("STORE-1", state.StoreIdSnapshot);

        _clock.UtcNow = Start.AddMinutes(5).AddSeconds(-1);
        await process.RunRoundAsync(Ct);
        Assert.Equal(1, _store.Reads);

        _store.Branches["STORE-1"] = PlatformBranchStatus.Closed;
        _clock.UtcNow = Start.AddMinutes(5);
        await process.RunRoundAsync(Ct);

        Assert.Equal(2, _store.Reads);
        state = State(PlatformTargetKind.Store, "STORE-1")!;
        Assert.Equal((PlatformTargetStatus.Closed, Start.AddMinutes(5), PlatformTargetReconciliation.InSync), (state.ObservedStatus, state.ObservedAt, state.Reconciliation));
        Assert.Equal(0, _store.Writes + yemeksepetiStore.Writes);
    }

    [Fact]
    public async Task BranchObservation_RecordsDriftAndLogsIt_AndNeverReimposesTheDesiredState()
    {
        // Wasla closed the branch and verified it; the seller panel or the platform opened it again.
        _databases.Seed(Tenant, db => db.PlatformTargetStates.Add(WorkerSeed.State(
            _connectionId, PlatformTargetKind.Store, "STORE-1", PlatformTargetStatus.Closed, PlatformTargetReconciliation.InSync, Start.AddHours(-1), observed: PlatformTargetStatus.Closed)));

        await RoundAtAsync(TimeSpan.Zero);

        var state = State(PlatformTargetKind.Store, "STORE-1")!;
        Assert.Equal(PlatformTargetReconciliation.Drifted, state.Reconciliation);
        Assert.Equal((PlatformTargetStatus.Open, Start), (state.ObservedStatus, state.ObservedAt));
        Assert.Equal((PlatformTargetStatus.Closed, 1), (state.DesiredStatus, state.DesiredVersion));
        Assert.Equal(0, _store.Writes);
        var drift = Assert.Single(Process.Logs.Containing("Platform target drifted"));
        Assert.Equal(LogLevel.Information, drift.Level);
        Assert.Equal(_connectionId, drift.Properties["ConnectionId"]);
        Assert.Equal(PlatformTargetKind.Store, drift.Properties["TargetKind"]);
        Assert.Equal("STORE-1", drift.Properties["TargetId"]);
        Assert.Equal(PlatformTargetStatus.Closed, drift.Properties["DesiredStatus"]);
        Assert.Equal(PlatformTargetStatus.Open, drift.Properties["ObservedStatus"]);

        // The same drift seen again is recorded, not logged again; nothing is ever sent.
        await RoundAtAsync(TimeSpan.FromMinutes(5));
        Assert.Equal((PlatformTargetReconciliation.Drifted, Start.AddMinutes(5)), (State(PlatformTargetKind.Store, "STORE-1")!.Reconciliation, State(PlatformTargetKind.Store, "STORE-1")!.ObservedAt));
        Assert.Single(Process.Logs.Containing("Platform target drifted"));
        Assert.Equal((2, 0), (_store.Reads, _store.Writes));
    }

    [Fact]
    public async Task ACommandVerifiedDuringASlowBranchObservation_IsNotUndoneByIt_AndDoesNotLookLikeDrift()
    {
        // One platform for the Worker and the operator's request. Each read answers what the branch showed when it was
        // asked; the Worker's first one is held open until the test releases it.
        _store.OnWrite = null;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        _store.OnRead = async connection =>
        {
            var answer = _store.Current(connection);
            if (Interlocked.Increment(ref reads) == 1)
            {
                entered.TrySetResult();
                await release.Task;
            }

            return PlatformCallResult<PlatformBranch>.Success(answer);
        };

        // The Worker asks while the branch is open.
        var round = Process.RunRoundAsync(Ct);
        await entered.Task.WaitAsync(Deadline, Ct);

        // Meanwhile an operator closes the branch, and the platform confirms it.
        _clock.Advance(TimeSpan.FromSeconds(2));
        var verifiedAt = _clock.UtcNow;
        var closed = await NewService(_databases, Gate([Tenant]), _clock, [_store], [_menu])
            .SetBranchStatusAsync(new(Tenant, _connectionId, WorkerSeed.User, PlatformTargetStatus.Closed, "press-1"), Ct);
        Assert.Equal(PlatformCommandStatus.Verified, closed.Command!.Status);

        // The old answer, "open", arrives last.
        _clock.Advance(TimeSpan.FromSeconds(3));
        release.SetResult();
        await round.WaitAsync(Deadline, Ct);

        var state = State(PlatformTargetKind.Store, "STORE-1")!;
        Assert.Equal(
            (PlatformTargetStatus.Closed, verifiedAt, PlatformTargetReconciliation.InSync),
            (state.ObservedStatus, state.ObservedAt, state.Reconciliation));
        Assert.Empty(Process.Logs.Containing("Platform target drifted"));

        // A change made outside Wasla after the command is still drift.
        _store.Branches["STORE-1"] = PlatformBranchStatus.Open;
        await RoundAtAsync(TimeSpan.FromMinutes(5));

        state = State(PlatformTargetKind.Store, "STORE-1")!;
        Assert.Equal((PlatformTargetStatus.Open, Start.AddMinutes(5)), (state.ObservedStatus, state.ObservedAt));
        Assert.Equal(PlatformTargetReconciliation.Drifted, state.Reconciliation);
        Assert.Single(Process.Logs.Containing("Platform target drifted"));
        Assert.Equal(1, _store.Writes);
    }

    [Fact]
    public async Task AnOldReadThatStartedDuringTheVerifyingRead_DoesNotLookLikeDrift()
    {
        // The Unknown case: the write takes effect late. The Worker's verifying read is under way when it does.
        await RoundAtAsync(TimeSpan.Zero);
        PlatformCommand command = null!;
        _databases.Seed(Tenant, db =>
        {
            db.PlatformTargetStates.RemoveRange(db.PlatformTargetStates);
            db.SaveChanges();
            command = WorkerSeed.Unknown(db, _connectionId, Start, PlatformTargetKind.Store, "STORE-1", PlatformTargetStatus.Closed);
        });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _store.OnRead = async connection =>
        {
            entered.TrySetResult();
            await release.Task;
            return PlatformCallResult<PlatformBranch>.Success(_store.Current(connection));
        };
        _clock.UtcNow = Start.AddSeconds(15);
        var round = Process.RunRoundAsync(Ct);
        await entered.Task.WaitAsync(Deadline, Ct);

        // A screen asks meanwhile and is still told "open"; then the write takes effect and the verifying read ends.
        var screenReadAt = Start.AddSeconds(17);
        _store.Branches["STORE-1"] = PlatformBranchStatus.Closed;
        _clock.UtcNow = Start.AddSeconds(20);
        release.SetResult();
        await round.WaitAsync(Deadline, Ct);
        Assert.Equal(PlatformCommandStatus.Verified, Read(command.Id).Status);

        // The screen's old answer is recorded last.
        await using var scope = Process.Services.CreateAsyncScope();
        var recorded = await scope.ServiceProvider.GetRequiredService<IPlatformTargetObservationRecorder>().RecordAsync(
            Tenant,
            new(_connectionId, PlatformTargetKind.Store, "STORE-1", "STORE-1", "SUPPLIER-1", PlatformTargetStatus.Open, screenReadAt),
            Ct);

        Assert.Equal(PlatformTargetObservationResult.NotRecorded, recorded);
        var state = State(PlatformTargetKind.Store, "STORE-1")!;
        Assert.Equal((PlatformTargetStatus.Closed, PlatformTargetReconciliation.InSync), (state.ObservedStatus, state.Reconciliation));
        Assert.Empty(Process.Logs.Containing("Platform target drifted"));
    }

    [Fact]
    public async Task AFailedBranchObservation_IsLoggedAsAWarning_RecordsNothing_AndWaitsForTheNextInterval()
    {
        _store.OnRead = _ => Task.FromResult(PlatformCallResult<PlatformBranch>.Failed(Throttled));

        await RoundAtAsync(TimeSpan.Zero);
        await RoundAtAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, _store.Reads);
        Assert.Null(State(PlatformTargetKind.Store, "STORE-1"));
        var warning = Assert.Single(Process.Logs.Containing("Branch observation read failed"));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Equal(PlatformCallOutcome.Throttled, warning.Properties["Outcome"]);
        Assert.Empty(Process.Logs.AtLeast(LogLevel.Error));
        using var db = _databases.Open(Tenant);
        var connection = db.PlatformConnections.AsNoTracking().Single(c => c.Id == _connectionId);
        Assert.Equal((3, Start.AddMinutes(-30)), (connection.ConsecutiveFailures, connection.CircuitOpenUntil));
        Assert.Empty(db.SyncLogs.AsNoTracking());
    }

    // ---- Composition --------------------------------------------------------------------------------------------------

    [Fact]
    public void TheWorkerHost_RunsThePlatformCommandWorker_AsAHostedServiceOfItsOwn()
    {
        var program = Source("src", "Wasla.Worker", "Program.cs");
        Assert.Contains("builder.Services.AddPlatformCommandWorker();", program, StringComparison.Ordinal);
        Assert.Contains("builder.Services.AddHostedService<OrderSyncWorker>();", program, StringComparison.Ordinal);

        // The order sync cycle knows nothing of it.
        foreach (var file in new[] { new[] { "src", "Wasla.Worker", "Jobs", "OrderSyncWorker.cs" }, new[] { "src", "Wasla.Infrastructure", "Sync", "OrderSyncCycleRunner.cs" } })
            Assert.DoesNotContain("PlatformCommand", Source(file), StringComparison.Ordinal);

        // Only the Worker hosts it.
        foreach (var host in new[] { new[] { "src", "Wasla.Web", "Program.cs" }, new[] { "src", "Wasla.Api", "Program.cs" }, new[] { "src", "Wasla.Infrastructure", "DependencyInjection", "ServiceCollectionExtensions.cs" } })
            Assert.DoesNotContain("AddPlatformCommandWorker", Source(host), StringComparison.Ordinal);
    }

    [Fact]
    public void TheWorkersRegistration_ResolvesInTheRealInfrastructureComposition()
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = Environments.Production,
            DisableDefaults = true
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Platforms:ProviderMode"] = "Mock",
            ["ConnectionStrings:CentralDb"] = "Server=unused;Database=unused"
        });
        builder.Services.AddLogging();
        builder.Services.AddWaslaInfrastructure(builder.Configuration);
        // AesSecretManager needs ENCRYPTION_MASTER_KEY, which CI does not have; nothing is decrypted here.
        builder.Services.AddSingleton<ISecretManager, PassthroughSecrets>();
        builder.Services.AddPlatformCommandWorker();
        using var host = builder.Build();

        Assert.Single(host.Services.GetServices<IHostedService>().OfType<PlatformCommandWorker>());
        using var scope = host.Services.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<PlatformCommandRound>());
        Assert.IsType<PlatformTargetObservationRecorder>(scope.ServiceProvider.GetRequiredService<IPlatformTargetObservationRecorder>());
        // Its tenant list and check: every active Orders tenant, from CentralDb, with no setting in front of it.
        Assert.IsType<PlatformManagementGate>(scope.ServiceProvider.GetRequiredService<IPlatformManagementGate>());
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------

    private WorkerProcess NewProcess(Guid[]? orders = null, Guid[]? listed = null, TenantPackage package = TenantPackage.Pro) =>
        WorkerProcess.Create(_databases, Gate(orders ?? [Tenant], listed, new Plans.FixedPackageGate(package)), _clock, [_store], [_menu]);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(Deadline);
        while (!condition())
            await Task.Delay(TimeSpan.FromMilliseconds(10), deadline.Token);
    }

    private async Task RoundAtAsync(TimeSpan sinceStart)
    {
        _clock.UtcNow = Start + sinceStart;
        await Process.RunRoundAsync(Ct);
    }

    private PlatformCommand SeedUnknown(DateTime unknownAt, DateTime? lockedUntil = null)
    {
        PlatformCommand command = null!;
        _databases.Seed(Tenant, db => command = WorkerSeed.Unknown(db, _connectionId, unknownAt, lockedUntil: lockedUntil));
        return command;
    }

    private PlatformCommand Read(Guid commandId)
    {
        using var db = _databases.Open(Tenant);
        return db.PlatformCommands.AsNoTracking().Single(c => c.Id == commandId);
    }

    private PlatformTargetState? State(PlatformTargetKind kind, string targetId, Guid? connectionId = null)
    {
        using var db = _databases.Open(Tenant);
        var connection = connectionId ?? _connectionId;
        return db.PlatformTargetStates.AsNoTracking().SingleOrDefault(s => s.ConnectionId == connection && s.TargetKind == kind && s.ProviderTargetId == targetId);
    }

    private static string Source(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Wasla.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine([directory.FullName, .. parts]));
    }

    /// <summary>A menu client whose read waits until it is cancelled, as a slow provider read during host shutdown.</summary>
    private sealed class HeldMenuClient : IPlatformMenuClient
    {
        public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<PlatformCallResult<PlatformMenu>> ReadMenuAsync(ProviderConnectionContext connection, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The held read ended without being cancelled.");
        }

        public Task<PlatformCallResult> SetProductSaleStatusAsync(ProviderConnectionContext connection, string productId, PlatformSaleStatus status, CancellationToken ct) =>
            throw new InvalidOperationException("A Worker path sent a product write.");
    }
}
