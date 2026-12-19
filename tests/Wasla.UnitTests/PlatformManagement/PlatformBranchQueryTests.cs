using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.PlatformManagement;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Platform;
using static Wasla.UnitTests.PlatformManagement.PlatformCommandTestKit;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-273: <see cref="PlatformBranchQuery"/>, the branch card's reads, on in-memory SQLite tenant databases with
/// scripted provider clients that count every request that would reach the provider. It checks the gate, the tenant's
/// own connection and the capability before any provider call, maps the provider's answer without inventing a state,
/// shows only the current store's stored state, and records a successful read through the one observation recorder
/// (WAS-272), which the card does not depend on.
/// </summary>
public sealed class PlatformBranchQueryTests : IDisposable
{
    private static readonly Guid Tenant = Guid.Parse("5a1c0f3e-2b7d-4e61-9a05-1f2e3d4c5b73");
    private static readonly Guid OtherTenant = Guid.Parse("6b2d1e4f-3c8e-4f72-8b16-2e3f4d5c6a74");
    private static readonly Guid User = Guid.Parse("c0ffee00-0000-4000-8000-000000000273");

    private readonly InMemoryTenantDatabases _databases = new();
    private readonly ManualClock _clock = new();
    private readonly ScriptedStoreClient _store = new();
    private readonly ScriptedMenuClient _menu = new();
    private readonly Guid _connectionId;

    public PlatformBranchQueryTests()
    {
        _databases.CreateTenantDatabase(Tenant);
        _databases.CreateTenantDatabase(OtherTenant);
        var connection = Connection();
        _connectionId = connection.Id;
        _databases.Seed(Tenant, db => db.PlatformConnections.Add(connection));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _databases.Dispose();

    // ---- Checks before any provider call -------------------------------------------------------------------------------

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task OutsideTheGateOrOrders_NothingIsOpenedOrRead(bool enabled, bool listed, bool onOrders)
    {
        var query = Query(Gate(enabled, listed ? [Tenant] : [], onOrders ? [Tenant] : []));

        Assert.Equal(PlatformBranchReadAnswer.NotAvailable, (await query.ReadAsync(Tenant, _connectionId, Ct)).Answer);
        Assert.Equal(PlatformBranchReadAnswer.NotAvailable, (await query.ReadStoredAsync(Tenant, _connectionId, Ct)).Answer);
        Assert.False((await query.ListConnectionsAsync(Tenant, Ct)).Available);

        Assert.Empty(_databases.Opened);
        Assert.Empty(_store.Calls);
    }

    [Fact]
    public async Task AnotherTenantsConnection_IsNotFound_AsAnUnknownOne_AndNothingIsRead()
    {
        var foreign = Connection(storeId: "FOREIGN-STORE");
        _databases.Seed(OtherTenant, db => db.PlatformConnections.Add(foreign));
        var query = Query(Gate(true, [Tenant, OtherTenant], [Tenant, OtherTenant]));

        var foreignAnswer = await query.ReadAsync(Tenant, foreign.Id, Ct);
        var unknownAnswer = await query.ReadAsync(Tenant, Guid.NewGuid(), Ct);

        Assert.Equal(PlatformBranchReadAnswer.ConnectionNotFound, foreignAnswer.Answer);
        Assert.Equal(unknownAnswer, foreignAnswer);
        Assert.Null(foreignAnswer.Branch);
        Assert.Empty(_store.Calls);
        Assert.DoesNotContain(OtherTenant, _databases.Opened);
    }

    [Fact]
    public async Task AnInactiveConnection_IsNotRead()
    {
        _databases.Seed(Tenant, db => db.PlatformConnections.Single(c => c.Id == _connectionId).IsActive = false);

        var result = await Query().ReadAsync(Tenant, _connectionId, Ct);

        Assert.Equal(PlatformBranchReadAnswer.ConnectionInactive, result.Answer);
        Assert.Empty(_store.Calls);
    }

    [Fact]
    public async Task APlatformWithoutABranchClient_IsNotSupported_AndNotRead()
    {
        var yemeksepeti = Connection(platform: FoodPlatform.Yemeksepeti, storeId: "YS-1");
        _databases.Seed(Tenant, db => db.PlatformConnections.Add(yemeksepeti));

        var result = await Query().ReadAsync(Tenant, yemeksepeti.Id, Ct);

        Assert.Equal(PlatformBranchReadAnswer.CapabilityNotSupported, result.Answer);
        Assert.Empty(_store.Calls);
    }

    // ---- The provider read ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ARead_ShowsTheProvidersStateAndTime_HoursAndName_AndRecordsOnlyTheObservation()
    {
        _store.Branches["STORE-1"] = PlatformBranchStatus.Closed;
        PlatformWorkingPeriod[] periods =
        [
            new(DayOfWeek.Monday, new TimeOnly(18, 0), new TimeOnly(0, 0)),
            new(DayOfWeek.Tuesday, new TimeOnly(0, 0), new TimeOnly(2, 0)),
            new(DayOfWeek.Sunday, new TimeOnly(11, 0), new TimeOnly(21, 30))
        ];
        _store.OnRead = connection => Task.FromResult(PlatformCallResult<PlatformBranch>.Success(
            new PlatformBranch(connection.StoreId, "  Kadıköy Şubesi ", PlatformBranchStatus.Closed, new PlatformWeeklyHours(periods))));
        _clock.Advance(TimeSpan.FromMinutes(7));

        var result = await Query().ReadAsync(Tenant, _connectionId, Ct);

        Assert.Equal(PlatformBranchReadAnswer.Read, result.Answer);
        var branch = result.Branch!;
        Assert.Equal((_connectionId, FoodPlatform.TrendyolYemek), (branch.ConnectionId, branch.Platform));
        Assert.Equal(PlatformBranchReadOutcome.Succeeded, branch.ProviderRead!.Outcome);
        Assert.Equal(new PlatformTargetObservation(PlatformTargetStatus.Closed, _clock.UtcNow), branch.ProviderRead.Observed);
        Assert.Equal("Kadıköy Şubesi", branch.ProviderRead.BranchName);
        Assert.Equal(
            periods.Select(p => new PlatformWorkingPeriodView(p.Day, p.Opens, p.Closes)),
            branch.ProviderRead.WorkingHours!);
        Assert.Equal(branch.ProviderRead.Observed, branch.LastObservation);
        Assert.Equal(new PlatformTargetRequestView(PlatformTargetReconciliation.InSync, null, null, null), branch.Request);

        // One read of the tenant's own store, which a closed page may stop.
        var call = Assert.Single(_store.Calls);
        Assert.Equal(("branch-read", _connectionId, "STORE-1", true), (call.Kind, call.ConnectionId, call.StoreId, call.TokenCanBeCancelled));

        // The observation, with no desired state; nothing else.
        var state = Assert.Single(AssertOnlyObservationsWritten());
        Assert.Equal((PlatformTargetStatus.Closed, _clock.UtcNow, "STORE-1"), (state.ObservedStatus, state.ObservedAt, state.StoreIdSnapshot));
        Assert.Equal((null, 0), (state.DesiredStatus, state.DesiredVersion));
    }

    // ---- Recording what the screen read --------------------------------------------------------------------------------

    [Fact]
    public async Task AChangeMadeOutsideWasla_IsDrift_InTheSameAnswer_AndIsNeverReApplied()
    {
        var closed = await Commands().SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Closed, "press-1"), Ct);
        Assert.Equal(PlatformCommandStatus.Verified, closed.Command!.Status);
        _clock.Advance(TimeSpan.FromMinutes(20));
        // Reopened in the seller panel.
        _store.Branches["STORE-1"] = PlatformBranchStatus.Open;

        var branch = (await Query().ReadAsync(Tenant, _connectionId, Ct)).Branch!;

        Assert.Equal(new PlatformTargetObservation(PlatformTargetStatus.Open, _clock.UtcNow), branch.ProviderRead!.Observed);
        Assert.Equal(PlatformTargetReconciliation.Drifted, branch.Request.Reconciliation);
        Assert.Equal(PlatformTargetStatus.Closed, branch.Request.DesiredStatus);
        Assert.Equal(PlatformCommandStatus.Verified, branch.Request.LatestCommand!.Status);
        Assert.Equal(1, _store.Writes);

        // The stored state, as a later command answer reads it, says the same.
        Assert.Equal(branch.Request, (await Query().ReadStoredAsync(Tenant, _connectionId, Ct)).Branch!.Request);
    }

    [Fact]
    public async Task ACommandVerifiedDuringASlowRead_IsNotUndoneByIt_AndDoesNotLookLikeDrift()
    {
        // The platform answered the card's read with "open" before the command closed the branch; the answer arrives after.
        var slow = true;
        _store.OnRead = async connection =>
        {
            if (!slow)
                return PlatformCallResult<PlatformBranch>.Success(_store.Current(connection));
            slow = false;
            var before = _store.Current(connection);
            _clock.Advance(TimeSpan.FromSeconds(2));
            var closed = await Commands().SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Closed, "press-1"), Ct);
            Assert.Equal(PlatformCommandStatus.Verified, closed.Command!.Status);
            _clock.Advance(TimeSpan.FromSeconds(3));
            return PlatformCallResult<PlatformBranch>.Success(before);
        };

        var branch = (await Query().ReadAsync(Tenant, _connectionId, Ct)).Branch!;

        Assert.Equal(new PlatformTargetObservation(PlatformTargetStatus.Open, Start), branch.ProviderRead!.Observed);
        Assert.Equal(new PlatformTargetObservation(PlatformTargetStatus.Closed, Start.AddSeconds(2)), branch.LastObservation);
        Assert.Equal(PlatformTargetReconciliation.InSync, branch.Request.Reconciliation);
    }

    [Fact]
    public async Task ARecordingThatFails_DoesNotBreakTheRead()
    {
        var failing = new StubRecorder(() => throw new InvalidOperationException("the tenant database is busy"));

        var branch = (await Query(recorder: failing).ReadAsync(Tenant, _connectionId, Ct)).Branch!;

        Assert.Equal(new PlatformTargetObservation(PlatformTargetStatus.Open, _clock.UtcNow), branch.ProviderRead!.Observed);
        Assert.Null(branch.LastObservation);
        Assert.Equal(PlatformTargetRequestView.None, branch.Request);
        Assert.Equal(
            new PlatformTargetObservationReport(_connectionId, PlatformTargetKind.Store, "STORE-1", "STORE-1", "SUPPLIER-1", PlatformTargetStatus.Open, _clock.UtcNow),
            Assert.Single(failing.Reports));
        AssertNothingWritten();
    }

    [Fact]
    public async Task AnObservationThatIsNotRecorded_DoesNotBreakTheRead()
    {
        var refusing = new StubRecorder(() => PlatformTargetObservationResult.NotRecorded);

        var branch = (await Query(recorder: refusing).ReadAsync(Tenant, _connectionId, Ct)).Branch!;

        Assert.Equal(PlatformTargetStatus.Open, branch.ProviderRead!.Observed!.Status);
        Assert.Single(refusing.Reports);
    }

    [Fact]
    public async Task OnlyASuccessfulProviderRead_IsRecorded()
    {
        var recorder = new StubRecorder(() => PlatformTargetObservationResult.Recorded);

        _store.OnRead = _ => Task.FromResult(PlatformCallResult<PlatformBranch>.Failed(TimedOut));
        await Query(recorder: recorder).ReadAsync(Tenant, _connectionId, Ct);
        await Query(recorder: recorder).ReadStoredAsync(Tenant, _connectionId, Ct);
        await Query(recorder: recorder).ListConnectionsAsync(Tenant, Ct);

        Assert.Empty(recorder.Reports);
    }

    [Fact]
    public async Task AnUnrecognizedStatus_IsUnrecognized_NeverOpenOrClosed()
    {
        _store.OnRead = connection => Task.FromResult(PlatformCallResult<PlatformBranch>.Success(
            new PlatformBranch(connection.StoreId, null, PlatformBranchStatus.Unknown, null)));

        var read = (await Query().ReadAsync(Tenant, _connectionId, Ct)).Branch!.ProviderRead!;

        Assert.Equal(PlatformBranchReadOutcome.Succeeded, read.Outcome);
        Assert.Equal(PlatformTargetStatus.Unrecognized, read.Observed!.Status);
        Assert.Null(read.BranchName);
        Assert.Null(read.WorkingHours);
    }

    public static TheoryData<string, PlatformBranchReadOutcome> FailedReads => new()
    {
        { nameof(StoreNotFound), PlatformBranchReadOutcome.StoreNotFound },
        { nameof(Unauthorized), PlatformBranchReadOutcome.AuthFailed },
        { nameof(Forbidden), PlatformBranchReadOutcome.AuthFailed },
        { nameof(PlainTextNotFound), PlatformBranchReadOutcome.NotSupported },
        { nameof(Throttled), PlatformBranchReadOutcome.Throttled },
        { nameof(BadRequest), PlatformBranchReadOutcome.Rejected },
        { nameof(TimedOut), PlatformBranchReadOutcome.Unavailable },
        { nameof(ServerError), PlatformBranchReadOutcome.Unavailable },
        { nameof(Dropped), PlatformBranchReadOutcome.Unavailable },
        { nameof(Conflict), PlatformBranchReadOutcome.Unavailable }
    };

    [Theory]
    [MemberData(nameof(FailedReads))]
    public async Task AFailedRead_HasNoState(string answer, PlatformBranchReadOutcome expected)
    {
        var call = answer switch
        {
            nameof(StoreNotFound) => StoreNotFound,
            nameof(Unauthorized) => Unauthorized,
            nameof(Forbidden) => Forbidden,
            nameof(PlainTextNotFound) => PlainTextNotFound,
            nameof(Throttled) => Throttled,
            nameof(BadRequest) => BadRequest,
            nameof(TimedOut) => TimedOut,
            nameof(ServerError) => ServerError,
            nameof(Dropped) => Dropped,
            _ => Conflict
        };
        _store.OnRead = _ => Task.FromResult(PlatformCallResult<PlatformBranch>.Failed(call));

        var result = await Query().ReadAsync(Tenant, _connectionId, Ct);

        Assert.Equal(PlatformBranchReadAnswer.Read, result.Answer);
        Assert.Equal(new PlatformBranchProviderRead(expected, null, null, null), result.Branch!.ProviderRead);
        Assert.Single(_store.Calls);
        AssertNothingWritten();
    }

    [Fact]
    public async Task AClientThatCannotCallTheConnection_IsNotConfigured_AndAnyOtherExceptionUnavailable()
    {
        _store.OnRead = _ => throw new InvalidOperationException("The connection has no supplier id.");
        Assert.Equal(PlatformBranchReadOutcome.NotConfigured, (await Query().ReadAsync(Tenant, _connectionId, Ct)).Branch!.ProviderRead!.Outcome);

        _store.OnRead = _ => throw new HttpRequestException("socket closed");
        Assert.Equal(PlatformBranchReadOutcome.Unavailable, (await Query().ReadAsync(Tenant, _connectionId, Ct)).Branch!.ProviderRead!.Outcome);
        AssertNothingWritten();
    }

    [Fact]
    public async Task AStoppedRequest_StopsTheRead()
    {
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Query().ReadAsync(Tenant, _connectionId, stopped.Token));
    }

    // ---- The stored state ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task AfterAnUnconfirmedClose_TheStoredStateShowsTheRequest_TheCommand_AndWhatWasReadBack()
    {
        // The write is accepted but the read-back still shows the branch open: result uncertain.
        _store.OnWrite = (_, _) => Task.FromResult(Ok);
        _clock.Advance(TimeSpan.FromMinutes(3));
        var sent = await Commands().SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Closed, "press-1"), Ct);
        Assert.True(sent.IsResultUncertain);
        var callsBefore = _store.Calls.Count;

        var result = await Query().ReadStoredAsync(Tenant, _connectionId, Ct);

        Assert.Equal(callsBefore, _store.Calls.Count);
        var branch = result.Branch!;
        Assert.Null(branch.ProviderRead);
        Assert.Equal(new PlatformTargetObservation(PlatformTargetStatus.Open, _clock.UtcNow), branch.LastObservation);
        Assert.Equal(PlatformTargetReconciliation.Unknown, branch.Request.Reconciliation);
        Assert.Equal(PlatformTargetStatus.Closed, branch.Request.DesiredStatus);
        Assert.Equal(_clock.UtcNow, branch.Request.DesiredAt);
        var latest = branch.Request.LatestCommand!;
        Assert.Equal(sent.Command!.Id, latest.Id);
        Assert.Equal(
            (PlatformTargetStatus.Closed, PlatformCommandStatus.Unknown, PlatformCommandOutcomes.Unconfirmed, _clock.UtcNow),
            (latest.TargetStatus, latest.Status, latest.Outcome, latest.CreatedAt));

        // A fresh read shows the provider's current state next to the same stored request.
        var fresh = (await Query().ReadAsync(Tenant, _connectionId, Ct)).Branch!;
        Assert.Equal(PlatformTargetStatus.Open, fresh.ProviderRead!.Observed!.Status);
        Assert.Equal(branch.Request, fresh.Request);
    }

    [Fact]
    public async Task TheLatestCommand_IsTheNewest()
    {
        await Commands().SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Closed, "press-1"), Ct);
        _clock.Advance(TimeSpan.FromMinutes(1));
        var second = await Commands().SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Open, "press-2"), Ct);

        var latest = (await Query().ReadStoredAsync(Tenant, _connectionId, Ct)).Branch!.Request.LatestCommand!;

        Assert.Equal(second.Command!.Id, latest.Id);
        Assert.Equal((PlatformTargetStatus.Open, PlatformCommandStatus.Verified), (latest.TargetStatus, latest.Status));
    }

    [Fact]
    public async Task AnEarlierStoresStateAndCommands_AreNeverShownAsTheCurrentStores()
    {
        await Commands().SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Closed, "press-1"), Ct);

        // The supplier changes: the command was sent to another store.
        _databases.Seed(Tenant, db => db.PlatformConnections.Single(c => c.Id == _connectionId).SupplierId = "SUPPLIER-2");
        Assert.Null((await Query().ReadStoredAsync(Tenant, _connectionId, Ct)).Branch!.Request.LatestCommand);

        // The store changes: neither its row nor its commands belong to the new store.
        _databases.Seed(Tenant, db =>
        {
            var connection = db.PlatformConnections.Single(c => c.Id == _connectionId);
            connection.StoreId = "STORE-2";
            connection.SupplierId = "SUPPLIER-1";
        });
        var branch = (await Query().ReadStoredAsync(Tenant, _connectionId, Ct)).Branch!;
        Assert.Null(branch.LastObservation);
        Assert.Equal(PlatformTargetRequestView.None, branch.Request);
    }

    [Fact]
    public async Task ARowWhoseSnapshotIsAnotherStore_IsNotShown()
    {
        _databases.Seed(Tenant, db => db.PlatformTargetStates.Add(new PlatformTargetState
        {
            ConnectionId = _connectionId,
            TargetKind = PlatformTargetKind.Store,
            ProviderTargetId = "STORE-1",
            StoreIdSnapshot = "STORE-OLD",
            ObservedStatus = PlatformTargetStatus.Closed,
            ObservedAt = Start,
            Reconciliation = PlatformTargetReconciliation.Drifted,
            CreatedAt = Start,
            UpdatedAt = Start
        }));

        var branch = (await Query().ReadStoredAsync(Tenant, _connectionId, Ct)).Branch!;

        Assert.Null(branch.LastObservation);
        Assert.Null(branch.Request.Reconciliation);
    }

    [Fact]
    public async Task ADriftRecordedByTheWorker_IsPartOfTheStoredState()
    {
        _databases.Seed(Tenant, db => db.PlatformTargetStates.Add(new PlatformTargetState
        {
            ConnectionId = _connectionId,
            TargetKind = PlatformTargetKind.Store,
            ProviderTargetId = "STORE-1",
            StoreIdSnapshot = "STORE-1",
            DesiredStatus = PlatformTargetStatus.Closed,
            DesiredVersion = 1,
            DesiredByUserId = User,
            DesiredAt = Start.AddHours(-1),
            ObservedStatus = PlatformTargetStatus.Open,
            ObservedAt = Start,
            Reconciliation = PlatformTargetReconciliation.Drifted,
            CreatedAt = Start,
            UpdatedAt = Start
        }));

        var branch = (await Query().ReadStoredAsync(Tenant, _connectionId, Ct)).Branch!;

        Assert.Equal(new PlatformTargetObservation(PlatformTargetStatus.Open, Start), branch.LastObservation);
        Assert.Equal(
            new PlatformTargetRequestView(PlatformTargetReconciliation.Drifted, PlatformTargetStatus.Closed, Start.AddHours(-1), null),
            branch.Request);
    }

    // ---- The connection list -------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheList_NamesEachConnection_AndWhatItsPlatformOffers_WithoutAProviderCall()
    {
        var yemeksepeti = Connection(platform: FoodPlatform.Yemeksepeti, storeId: "YS-1", isActive: false);
        _databases.Seed(Tenant, db => db.PlatformConnections.Add(yemeksepeti));

        var list = await Query().ListConnectionsAsync(Tenant, Ct);

        Assert.True(list.Available);
        Assert.Equal(
            [
                new PlatformManagedConnection(yemeksepeti.Id, FoodPlatform.Yemeksepeti, false, false, false),
                new PlatformManagedConnection(_connectionId, FoodPlatform.TrendyolYemek, true, true, true)
            ],
            list.Connections);
        Assert.Empty(_store.Calls);
        Assert.Empty(_menu.Calls);
    }

    private PlatformBranchQuery Query(IPlatformManagementGate? gate = null, IPlatformTargetObservationRecorder? recorder = null) =>
        new(
            gate ?? Gate(true, [Tenant, OtherTenant], [Tenant, OtherTenant]),
            _databases,
            [_store],
            [_menu],
            recorder ?? new PlatformTargetObservationRecorder(_databases, _clock, NullLogger<PlatformTargetObservationRecorder>.Instance),
            new PassthroughSecrets(),
            _clock,
            NullLogger<PlatformBranchQuery>.Instance);

    private PlatformCommandService Commands() =>
        NewService(_databases, Gate(true, [Tenant], [Tenant]), _clock, [_store], [_menu]);

    private void AssertNothingWritten() => Assert.Empty(AssertOnlyObservationsWritten());

    /// <summary>The target rows; no command, no integration error, and the connection's order sync state untouched.</summary>
    private List<PlatformTargetState> AssertOnlyObservationsWritten()
    {
        using var db = _databases.Open(Tenant);
        Assert.Empty(db.PlatformCommands);
        Assert.Empty(db.IntegrationErrors);
        var connection = db.PlatformConnections.Single(c => c.Id == _connectionId);
        Assert.Equal((3, Start.AddMinutes(-30)), (connection.ConsecutiveFailures, connection.CircuitOpenUntil));
        return [.. db.PlatformTargetStates];
    }

    /// <summary>Keeps every report and answers as the test says.</summary>
    private sealed class StubRecorder(Func<PlatformTargetObservationResult> answer) : IPlatformTargetObservationRecorder
    {
        public List<PlatformTargetObservationReport> Reports { get; } = [];

        public Task<PlatformTargetObservationResult> RecordAsync(Guid tenantId, PlatformTargetObservationReport report, CancellationToken ct)
        {
            Assert.Equal(Tenant, tenantId);
            Reports.Add(report);
            return Task.FromResult(answer());
        }

        public Task RecordProductsAsync(Guid tenantId, PlatformProductObservationsReport report, CancellationToken ct) =>
            throw new InvalidOperationException("The branch card records one target.");
    }
}
