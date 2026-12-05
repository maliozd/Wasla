using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.PlatformManagement;
using Wasla.Infrastructure.Services;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Orders;
using Wasla.UnitTests.Platform;
using static Wasla.UnitTests.PlatformManagement.PlatformCommandTestKit;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-269: the connection lock of platform branch and menu commands on a real SQL Server (a throwaway LocalDB database
/// from <see cref="SqlServerTenantDatabase"/>; SQLite makes the lock a no-op). Every caller uses its own service,
/// DbContext and connection pool, as separate Web and Worker processes would. A provider write held open by the test
/// makes the contested window deterministic.
/// </summary>
public sealed class PlatformCommandSqlServerTests : IClassFixture<SqlServerTenantDatabase>
{
    private static readonly Guid Tenant = Guid.Parse("5a0f3e2d-1c4b-4a69-8f70-3b2c1d0e9f11");
    private static readonly Guid User = Guid.Parse("c0ffee00-0000-4000-8000-000000000269");
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    private readonly SqlServerTenantDatabase _database;
    private readonly ManualClock _clock = new();
    private readonly ScriptedStoreClient _trendyolStore = new(ProviderPlatform.TrendyolYemek);
    private readonly ScriptedStoreClient _yemeksepetiStore = new(ProviderPlatform.Yemeksepeti);
    private readonly ScriptedMenuClient _menu = new(ProviderPlatform.TrendyolYemek);
    private readonly Guid _connectionId;
    private readonly Guid _otherConnectionId;

    public PlatformCommandSqlServerTests(SqlServerTenantDatabase database)
    {
        _database = database;

        // The class shares one database, and a tenant has one connection per platform: start every test from the same
        // two connections and no command, target row or error.
        using var db = _database.Open("Setup");
        db.PlatformCommands.ExecuteDelete();
        db.PlatformTargetStates.ExecuteDelete();
        db.IntegrationErrors.ExecuteDelete();
        db.PlatformConnections.ExecuteDelete();
        var trendyol = Connection(FoodPlatform.TrendyolYemek, "STORE-1", "SUPPLIER-1");
        var yemeksepeti = Connection(FoodPlatform.Yemeksepeti, "VENDOR-1", supplierId: null);
        db.PlatformConnections.AddRange(trendyol, yemeksepeti);
        db.SaveChanges();
        _connectionId = trendyol.Id;
        _otherConnectionId = yemeksepeti.Id;
        _menu.AddProduct("STORE-1", "P-1", PlatformSaleStatus.Active);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- Acceptance 5 and 10: one request is sent; a concurrent one is refused and leaves nothing --------------------

    [Fact]
    public async Task TwoConcurrentRequestsOnOneConnection_OneIsSent_TheOtherIsRefusedAsBusy_AndLeavesNothing()
    {
        var held = HoldWrites(_trendyolStore);

        var winner = Service("web-1").SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Closed, "press-1"), Ct);
        await held.Entered.Task.WaitAsync(Deadline, Ct);

        // The winner is at the provider and holds the lock. Every other request must finish now, without waiting.
        var losers = Task.WhenAll(
            Service("web-2").SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Open, "press-2"), Ct),
            Service("web-3").SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Closed, "press-3"), Ct),
            Service("web-4").SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Closed, "press-4"), Ct));
        var finished = await Task.WhenAny(losers, Task.Delay(Deadline, Ct));
        var whileHeld = Snapshot();
        held.Release();

        Assert.True(finished == losers, "A concurrent request waited for the connection lock instead of being refused.");
        Assert.All(await losers, result => Assert.Equal(new PlatformCommandResult(PlatformCommandAnswer.Busy), result));

        // While the winner was at the provider: its command only, and its own DesiredVersion.
        var sending = Assert.Single(whileHeld.Commands);
        Assert.Equal(PlatformCommandStatus.Sending, sending.Status);
        Assert.Equal((1, PlatformTargetStatus.Closed), (whileHeld.Store!.DesiredVersion, whileHeld.Store.DesiredStatus));

        var result = await winner;
        Assert.Equal(PlatformCommandStatus.Verified, result.Command!.Status);
        Assert.Equal(1, _trendyolStore.Writes);
        var after = Snapshot();
        Assert.Equal(sending.Id, Assert.Single(after.Commands).Id);
        Assert.Equal(1, after.Store!.DesiredVersion);
        Assert.Equal(PlatformTargetStatus.Closed, after.Store.DesiredStatus);
    }

    [Fact]
    public async Task ADoubleSubmitWhileTheFirstIsAtTheProvider_ReturnsTheFirstsCommand()
    {
        var held = HoldWrites(_trendyolStore);

        var first = Service("web-1").SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Closed, "press-1"), Ct);
        await held.Entered.Task.WaitAsync(Deadline, Ct);
        var second = await Service("web-2")
            .SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Closed, "press-1"), Ct)
            .WaitAsync(Deadline, Ct);
        held.Release();
        var firstResult = await first;

        Assert.True(second.IsRepeat);
        Assert.Equal(PlatformCommandStatus.Sending, second.Command!.Status);
        Assert.Equal(firstResult.Command!.Id, second.Command.Id);
        Assert.Single(Snapshot().Commands);
        Assert.Equal(1, _trendyolStore.Writes);
    }

    [Fact]
    public async Task FreeRacingPresses_NeverHaveTwoWritesAtTheProviderAtOnce_AndRecordOnlyWhatTheySent()
    {
        var inFlight = 0;
        var mostInFlight = 0;
        _trendyolStore.OnWrite = async (connection, status) =>
        {
            var now = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref mostInFlight, now);
            await Task.Delay(TimeSpan.FromMilliseconds(300), CancellationToken.None);
            _trendyolStore.Apply(connection, status);
            Interlocked.Decrement(ref inFlight);
            return Ok;
        };
        using var start = new Barrier(6);

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() =>
        {
            start.SignalAndWait(Ct);
            return Service($"race-{i}").SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Closed, $"press-{i}"), Ct);
        }, Ct)));

        // Each press is refused as busy with nothing recorded, recorded and sent once, or (when it came after a verified
        // one) answered by one check read as already closed.
        var recorded = results.Where(r => r.Answer == PlatformCommandAnswer.CommandRecorded).ToList();
        Assert.NotEmpty(recorded);
        Assert.All(results.Except(recorded), r => Assert.Contains(r.Answer, new[] { PlatformCommandAnswer.Busy, PlatformCommandAnswer.AlreadyInTarget }));
        Assert.All(results.Where(r => r.Answer == PlatformCommandAnswer.Busy), r => Assert.Null(r.Command));
        Assert.Equal(1, mostInFlight);
        var after = Snapshot();
        Assert.Equal(recorded.Count, after.Commands.Count);
        Assert.Equal(recorded.Count, after.Store!.DesiredVersion);
        Assert.Equal(recorded.Count, _trendyolStore.Writes);
        Assert.All(recorded, r => Assert.Equal(PlatformCommandStatus.Verified, r.Command!.Status));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value
               && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    // ---- Acceptance 9: branch and product commands of one connection share the lock -----------------------------------

    [Fact]
    public async Task BranchAndProductCommandsOfOneConnection_ShareOneLock_WhileAnotherConnectionIsFree()
    {
        var heldBranch = HoldWrites(_trendyolStore);
        var branch = Service("web-1").SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Closed, "press-1"), Ct);
        await heldBranch.Entered.Task.WaitAsync(Deadline, Ct);

        var product = await Service("web-2")
            .SetProductSaleStatusAsync(new(Tenant, _connectionId, User, "P-1", PlatformTargetStatus.Passive, "press-2"), Ct)
            .WaitAsync(Deadline, Ct);
        var otherConnection = await Service("web-3")
            .SetBranchStatusAsync(new(Tenant, _otherConnectionId, User, PlatformTargetStatus.Closed, "press-3"), Ct)
            .WaitAsync(Deadline, Ct);
        heldBranch.Release();
        await branch;

        Assert.Equal(new PlatformCommandResult(PlatformCommandAnswer.Busy), product);
        Assert.Equal(0, _menu.Writes + _menu.Reads);
        Assert.Null(Snapshot().Product);
        Assert.Equal(PlatformCommandStatus.Verified, otherConnection.Command!.Status);

        // And the other way round: a product write held at the provider refuses a branch command of its connection.
        var heldProduct = new HeldWrite();
        _menu.OnWrite = async (connection, productId, status) =>
        {
            heldProduct.Entered.TrySetResult();
            await heldProduct.Released.Task;
            _menu.Apply(connection, productId, status);
            return Ok;
        };
        var productWrite = Service("web-4").SetProductSaleStatusAsync(new(Tenant, _connectionId, User, "P-1", PlatformTargetStatus.Passive, "press-4"), Ct);
        await heldProduct.Entered.Task.WaitAsync(Deadline, Ct);
        var branchWhileProduct = await Service("web-5")
            .SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Open, "press-5"), Ct)
            .WaitAsync(Deadline, Ct);
        heldProduct.Release();

        Assert.Equal(PlatformCommandAnswer.Busy, branchWhileProduct.Answer);
        Assert.Equal(PlatformCommandStatus.Verified, (await productWrite).Command!.Status);
        Assert.Equal(1, _trendyolStore.Writes);
        Assert.Equal(1, Snapshot().Store!.DesiredVersion);
    }

    [Fact]
    public void TheLock_IsPerConnection_AndApartFromTheOrderActionLock()
    {
        Assert.Equal($"Wasla.PlatformCommand.{_connectionId:D}", PlatformCommandLock.ResourceFor(_connectionId));
        Assert.NotEqual(PlatformCommandLock.ResourceFor(_connectionId), OrderActionLock.ResourceFor(_connectionId));
    }

    // ---- Acceptance 1 on SQL Server: a timeout is recorded Unknown after one write and one read -----------------------

    [Fact]
    public async Task ATimeout_IsRecordedUnknown_AfterOneWriteAndOneRead()
    {
        _trendyolStore.OnWrite = (_, _) => Task.FromResult(TimedOut);

        var result = await Service("web-1").SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Closed, "press-1"), Ct);

        Assert.True(result.IsResultUncertain);
        Assert.Equal(["branch-write", "branch-read"], _trendyolStore.Calls.Select(c => c.Kind));
        var command = Assert.Single(Snapshot().Commands);
        Assert.Equal((PlatformCommandStatus.Unknown, 1), (command.Status, command.VerificationAttempts));
        Assert.Equal(_clock.UtcNow.AddSeconds(15), command.NextReadAt);
        using var db = _database.Open();
        Assert.Equal(PlatformCommandOutcomes.Unconfirmed, Assert.Single(db.IntegrationErrors.AsNoTracking()).ErrorType);
        var connection = db.PlatformConnections.AsNoTracking().Single(c => c.Id == _connectionId);
        Assert.Equal((3, Start.AddMinutes(-30)), (connection.ConsecutiveFailures, connection.CircuitOpenUntil));
    }

    // ---- Acceptance 11: the takeover tries the same lock and checks again under it -------------------------------------

    [Fact]
    public async Task Takeover_LeavesAnOldCommandAlone_WhileItsConnectionLockIsHeld_AndTakesItOverOnceFree()
    {
        var command = SeedCommand(PlatformCommandStatus.Sending, Start.AddMinutes(-3));
        var holder = await HoldLockAsync(_connectionId);

        var whileHeld = await Takeover("worker").TryTakeOverAsync(Tenant, command.Id, Ct).WaitAsync(Deadline, Ct);
        var untouched = Read(command.Id);
        await ReleaseAsync(holder);
        var whenFree = await Takeover("worker").TryTakeOverAsync(Tenant, command.Id, Ct);

        Assert.Equal(PlatformCommandTakeoverResult.LockBusy, whileHeld);
        Assert.Equal((PlatformCommandStatus.Sending, command.UpdatedAt), (untouched.Status, untouched.UpdatedAt));
        Assert.Equal(PlatformCommandTakeoverResult.MarkedUnknown, whenFree);
        var taken = Read(command.Id);
        Assert.Equal(PlatformCommandStatus.Unknown, taken.Status);
        Assert.Equal(_clock.UtcNow, taken.UnknownAt);
        Assert.Equal(_clock.UtcNow, taken.NextReadAt);
    }

    [Fact]
    public async Task Takeover_OfAnOldPendingCommand_WithTheLockFree_CancelsIt()
    {
        var command = SeedCommand(PlatformCommandStatus.Pending, Start.AddMinutes(-3));

        var result = await Takeover("worker").TryTakeOverAsync(Tenant, command.Id, Ct);

        Assert.Equal(PlatformCommandTakeoverResult.Cancelled, result);
        Assert.Equal(
            (PlatformCommandStatus.Cancelled, PlatformCommandOutcomes.RequestStopped),
            (Read(command.Id).Status, Read(command.Id).Outcome));
    }

    [Fact]
    public async Task Takeover_OfACommandWhoseStatusChangedMeanwhile_ChangesNothing()
    {
        var command = SeedCommand(PlatformCommandStatus.Sending, Start.AddMinutes(-3));
        var holder = await HoldLockAsync(_connectionId);

        // The Worker picked the command as a candidate, but the request holding the lock records its result first.
        var first = await Takeover("worker").TryTakeOverAsync(Tenant, command.Id, Ct);
        using (var db = _database.Open("request"))
        {
            await db.PlatformCommands
                .Where(c => c.Id == command.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Status, PlatformCommandStatus.Verified)
                    .SetProperty(c => c.Outcome, PlatformCommandOutcomes.Verified)
                    .SetProperty(c => c.ReadBackStatus, PlatformTargetStatus.Closed)
                    .SetProperty(c => c.ReadBackAt, Start), Ct);
        }

        await ReleaseAsync(holder);
        var second = await Takeover("worker").TryTakeOverAsync(Tenant, command.Id, Ct);

        Assert.Equal(PlatformCommandTakeoverResult.LockBusy, first);
        Assert.Equal(PlatformCommandTakeoverResult.NotEligible, second);
        Assert.Equal(PlatformCommandStatus.Verified, Read(command.Id).Status);
    }

    [Fact]
    public async Task Takeover_WhileARealRequestIsAtTheProvider_IsRefused_AndAfterItsResult_IsNotNeeded()
    {
        var held = HoldWrites(_trendyolStore);
        var request = Service("web-1").SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Closed, "press-1"), Ct);
        await held.Entered.Task.WaitAsync(Deadline, Ct);
        var commandId = Assert.Single(Snapshot().Commands).Id;

        // The request has been at the provider for longer than the takeover age.
        _clock.Advance(TimeSpan.FromMinutes(3));
        var whileRunning = await Takeover("worker").TryTakeOverAsync(Tenant, commandId, Ct).WaitAsync(Deadline, Ct);
        var stillSending = Read(commandId).Status;
        held.Release();
        var result = await request;
        var afterResult = await Takeover("worker").TryTakeOverAsync(Tenant, commandId, Ct);

        Assert.Equal(PlatformCommandTakeoverResult.LockBusy, whileRunning);
        Assert.Equal(PlatformCommandStatus.Sending, stillSending);
        Assert.Equal(PlatformCommandStatus.Verified, result.Command!.Status);
        Assert.Equal(PlatformCommandTakeoverResult.NotEligible, afterResult);
        Assert.Equal(PlatformCommandStatus.Verified, Read(commandId).Status);
        Assert.Equal((1, 1), (_trendyolStore.Writes, _trendyolStore.Reads));
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------

    // ---- The menu screen's read (WAS-274) --------------------------------------------------------------------------

    /// <summary>
    /// The joined query of the stored requests and the recording through the real recorder, as SQL Server runs them: the
    /// row's latest command of two, and a change made outside Wasla shown on the read that found it.
    /// </summary>
    [Fact]
    public async Task TheMenuRead_ShowsTheLatestCommand_AndRecordsAChangeMadeOutsideWasla()
    {
        foreach (var target in new[] { PlatformTargetStatus.Passive, PlatformTargetStatus.Active })
        {
            var sent = await Service("web-1").SetProductSaleStatusAsync(new(Tenant, _connectionId, User, "P-1", target, $"press-{target}"), Ct);
            Assert.Equal(PlatformCommandStatus.Verified, sent.Command!.Status);
            _clock.Advance(TimeSpan.FromSeconds(1));
        }
        _menu.AddProduct("STORE-1", "P-1", PlatformSaleStatus.Passive);
        var web = _database.Instance("web-2");
        var query = new PlatformMenuQuery(
            Gate(enabled: true, [Tenant], [Tenant]),
            web,
            [_menu],
            new PlatformTargetObservationRecorder(web, _clock, NullLogger<PlatformTargetObservationRecorder>.Instance),
            new PassthroughSecrets(),
            new PlatformMenuReadCache(_clock),
            _clock,
            NullLogger<PlatformMenuQuery>.Instance);

        var menu = (await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!;

        var product = Assert.Single(menu.UnsectionedProducts);
        Assert.Equal(PlatformTargetStatus.Passive, product.Status);
        Assert.Equal(PlatformTargetReconciliation.Drifted, product.Request!.Reconciliation);
        Assert.Equal(PlatformTargetStatus.Active, product.Request.LatestCommand!.TargetStatus);
        using var db = _database.Open("Check");
        Assert.Equal(_clock.UtcNow, Assert.Single(db.PlatformTargetStates).ObservedAt);
    }

    private PlatformCommandService Service(string instance) => NewService(
        _database.Instance(instance),
        Gate(enabled: true, [Tenant], [Tenant]),
        _clock,
        [_trendyolStore, _yemeksepetiStore],
        [_menu]);

    private PlatformCommandTakeover Takeover(string instance) => NewTakeover(_database.Instance(instance), _clock);

    private static HeldWrite HoldWrites(ScriptedStoreClient store)
    {
        var held = new HeldWrite();
        store.OnWrite = async (connection, status) =>
        {
            held.Entered.TrySetResult();
            await held.Released.Task;
            store.Apply(connection, status);
            return Ok;
        };
        return held;
    }

    private (List<PlatformCommand> Commands, PlatformTargetState? Store, PlatformTargetState? Product) Snapshot()
    {
        using var db = _database.Open();
        var commands = db.PlatformCommands.AsNoTracking().Where(c => c.ConnectionId == _connectionId).ToList();
        var states = db.PlatformTargetStates.AsNoTracking().Where(s => s.ConnectionId == _connectionId).ToList();
        return (
            commands,
            states.SingleOrDefault(s => s.TargetKind == PlatformTargetKind.Store),
            states.SingleOrDefault(s => s.TargetKind == PlatformTargetKind.Product));
    }

    private PlatformCommand Read(Guid commandId)
    {
        using var db = _database.Open();
        return db.PlatformCommands.AsNoTracking().Single(c => c.Id == commandId);
    }

    private PlatformCommand SeedCommand(PlatformCommandStatus status, DateTime createdAt)
    {
        var command = new PlatformCommand
        {
            ConnectionId = _connectionId,
            TargetKind = PlatformTargetKind.Store,
            ProviderTargetId = "STORE-1",
            TargetStatus = PlatformTargetStatus.Closed,
            DesiredVersion = 1,
            IdempotencyKey = Guid.NewGuid().ToString("N"),
            StoreIdSnapshot = "STORE-1",
            SupplierIdSnapshot = "SUPPLIER-1",
            Status = status,
            RequestedByUserId = User,
            CreatedAt = createdAt,
            UpdatedAt = createdAt
        };
        using var db = _database.Open("Setup");
        db.PlatformCommands.Add(command);
        db.PlatformTargetStates.Add(new PlatformTargetState
        {
            ConnectionId = _connectionId,
            TargetKind = PlatformTargetKind.Store,
            ProviderTargetId = "STORE-1",
            StoreIdSnapshot = "STORE-1",
            DesiredStatus = PlatformTargetStatus.Closed,
            DesiredVersion = 1,
            DesiredByUserId = User,
            DesiredAt = createdAt,
            Reconciliation = PlatformTargetReconciliation.Pending,
            CreatedAt = createdAt,
            UpdatedAt = createdAt
        });
        db.SaveChanges();
        return command;
    }

    /// <summary>Takes the connection's lock in a session of its own, as a request in another process would hold it.</summary>
    private async Task<SqlConnection> HoldLockAsync(Guid connectionId)
    {
        var holder = new SqlConnection(_database.ConnectionString("lock-holder"));
        await holder.OpenAsync(Ct);
        await using var command = holder.CreateCommand();
        command.CommandText =
            "DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = @resource, @LockMode = N'Exclusive', " +
            "@LockOwner = N'Session', @LockTimeout = 0; SELECT @r;";
        command.Parameters.AddWithValue("@resource", PlatformCommandLock.ResourceFor(connectionId));
        Assert.True(Convert.ToInt32(await command.ExecuteScalarAsync(Ct)) >= 0);
        return holder;
    }

    /// <summary>Ends the holder's session, which releases its lock.</summary>
    private static async Task ReleaseAsync(SqlConnection holder)
    {
        SqlConnection.ClearPool(holder);
        await holder.DisposeAsync();
    }

    private sealed class HeldWrite
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => Released.TrySetResult();
    }
}
