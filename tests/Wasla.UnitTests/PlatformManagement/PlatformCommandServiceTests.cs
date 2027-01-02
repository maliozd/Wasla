using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.PlatformManagement;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Mock;
using Wasla.Integrations.Platform.StoreMenu;
using static Wasla.UnitTests.PlatformManagement.PlatformCommandTestKit;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-269: <see cref="PlatformCommandService"/> and <see cref="PlatformCommandTakeover"/> on in-memory SQLite tenant
/// databases, one per tenant, with scripted provider clients that count every request that would reach the provider.
/// SQLite makes the connection lock a no-op, so these tests prove the sequence, the result mapping and what is
/// recorded, not locking; <see cref="PlatformCommandSqlServerTests"/> covers the lock on SQL Server LocalDB.
/// </summary>
public sealed partial class PlatformCommandServiceTests : IDisposable
{
    private static readonly Guid Tenant = Guid.Parse("4b3d2f0a-9a51-4c11-8c39-2d6f3d0e1a01");
    private static readonly Guid OtherTenant = Guid.Parse("8e7c1b2d-5f64-4a3e-9b20-7c1d0e2f3a02");
    private static readonly Guid User = Guid.Parse("c0ffee00-0000-4000-8000-000000000269");

    private readonly InMemoryTenantDatabases _databases = new();
    private readonly ManualClock _clock = new();
    private readonly ScriptedStoreClient _store = new();
    private readonly ScriptedMenuClient _menu = new();
    private readonly Guid _connectionId;

    public PlatformCommandServiceTests()
    {
        _databases.CreateTenantDatabase(Tenant);
        _databases.CreateTenantDatabase(OtherTenant);
        var connection = Connection();
        _connectionId = connection.Id;
        _databases.Seed(Tenant, db => db.PlatformConnections.Add(connection));
        _menu.AddProduct("STORE-1", "P-1", PlatformSaleStatus.Active);
        _menu.AddProduct("STORE-1", "P-2", PlatformSaleStatus.Passive);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _databases.Dispose();

    // ---- Acceptance 1 and 2: a timeout is read back once and stays Unknown --------------------------------------------

    [Fact]
    public async Task ATimeout_WithTheStoredStateElsewhere_SendsExactlyOneWriteAndOneRead()
    {
        SeedStoreState(observed: PlatformTargetStatus.Open, PlatformTargetReconciliation.InSync);
        _store.OnWrite = (_, _) => Task.FromResult(TimedOut);

        await Branch(PlatformTargetStatus.Closed);

        Assert.Equal(["branch-write", "branch-read"], _store.Calls.Select(c => c.Kind));
        Assert.All(_store.Calls, call => Assert.Equal((_connectionId, "STORE-1"), (call.ConnectionId, call.StoreId)));
        Assert.All(_store.Calls, call => Assert.False(call.TokenCanBeCancelled));
        var command = Assert.Single(Commands());
        Assert.Equal(PlatformCommandStatus.Unknown, command.Status);
        Assert.Equal(PlatformCommandOutcomes.Unconfirmed, command.Outcome);
        Assert.Null(command.ProviderStatusCode);
        Assert.Equal(1, command.VerificationAttempts);
        Assert.Equal(_clock.UtcNow, command.UnknownAt);
        Assert.Equal(_clock.UtcNow.AddSeconds(15), command.NextReadAt);
        Assert.Equal(PlatformTargetStatus.Open, command.ReadBackStatus);
        Assert.Equal("PlatformCommand.Write.Unknown.Timeout", command.LastError);
    }

    [Fact]
    public async Task AnUnconfirmedResult_IsUnknown_AndCarriesResultUncertainWithTheObservedState()
    {
        SeedStoreState(observed: PlatformTargetStatus.Open, PlatformTargetReconciliation.InSync);
        _store.OnWrite = (_, _) => Task.FromResult(TimedOut);
        _clock.Advance(TimeSpan.FromSeconds(30));

        var result = await Branch(PlatformTargetStatus.Closed);

        Assert.Equal(PlatformCommandAnswer.CommandRecorded, result.Answer);
        Assert.True(result.IsResultUncertain);
        Assert.Equal(PlatformCommandStatus.Unknown, result.Command!.Status);
        Assert.Equal(new PlatformTargetObservation(PlatformTargetStatus.Open, _clock.UtcNow), result.Observed);
        var state = StoreState();
        Assert.Equal(PlatformTargetReconciliation.Unknown, state.Reconciliation);
        Assert.Equal(PlatformTargetStatus.Closed, state.DesiredStatus);
        Assert.Equal(PlatformTargetStatus.Open, state.ObservedStatus);
    }

    [Fact]
    public async Task AnUnreadableReadBack_IsUnknown_AndKeepsTheLastObservedState()
    {
        SeedStoreState(observed: PlatformTargetStatus.Open, PlatformTargetReconciliation.InSync);
        var observedAt = Start;
        _store.OnWrite = (_, _) => Task.FromResult(TimedOut);
        _store.OnRead = _ => Task.FromResult(PlatformCallResult<PlatformBranch>.Failed(StoreNotFound));
        _clock.Advance(TimeSpan.FromMinutes(1));

        var result = await Branch(PlatformTargetStatus.Closed);

        Assert.True(result.IsResultUncertain);
        Assert.Null(result.Command!.ReadBackStatus);
        Assert.Equal(new PlatformTargetObservation(PlatformTargetStatus.Open, observedAt), result.Observed);
        var command = Assert.Single(Commands());
        Assert.Equal(1, command.VerificationAttempts);
        Assert.Null(command.ReadBackAt);
        Assert.Equal(_clock.UtcNow.AddSeconds(15), command.NextReadAt);
    }

    [Fact]
    public async Task ATimeoutWhoseWriteWasApplied_IsVerifiedByTheReadBack()
    {
        _store.OnWrite = (connection, status) =>
        {
            _store.Apply(connection, status);
            return Task.FromResult(TimedOut);
        };

        var result = await Branch(PlatformTargetStatus.Closed);

        Assert.Equal(PlatformCommandStatus.Verified, result.Command!.Status);
        Assert.False(result.IsResultUncertain);
        Assert.Equal((1, 1), (_store.Writes, _store.Reads));
        var command = Assert.Single(Commands());
        Assert.Equal(PlatformCommandOutcomes.Verified, command.Outcome);
        Assert.Equal(_clock.UtcNow, command.ReadBackAt);
        Assert.Null(command.UnknownAt);
        Assert.Null(command.NextReadAt);
        var state = StoreState();
        Assert.Equal(PlatformTargetReconciliation.InSync, state.Reconciliation);
        Assert.Equal(PlatformTargetStatus.Closed, state.ObservedStatus);
        Assert.Empty(IntegrationErrors());
    }

    [Theory]
    [InlineData("ok", true, PlatformCommandStatus.Verified)]
    [InlineData("ok", false, PlatformCommandStatus.Unknown)]
    [InlineData("server-error", true, PlatformCommandStatus.Verified)]
    [InlineData("server-error", false, PlatformCommandStatus.Unknown)]
    [InlineData("dropped", true, PlatformCommandStatus.Verified)]
    [InlineData("dropped", false, PlatformCommandStatus.Unknown)]
    public async Task WriteResultsThatMayHaveApplied_AreDecidedByTheReadBack(string answer, bool applied, PlatformCommandStatus expected)
    {
        _store.OnWrite = (connection, status) =>
        {
            if (applied)
                _store.Apply(connection, status);
            return Task.FromResult(Answer(answer));
        };

        var result = await Branch(PlatformTargetStatus.Closed);

        Assert.Equal(expected, result.Command!.Status);
        Assert.Equal((1, 1), (_store.Writes, _store.Reads));
        Assert.Equal(Answer(answer).StatusCode, Assert.Single(Commands()).ProviderStatusCode);
    }

    // ---- Acceptance 3: 409 and 429 never lead to a second write -------------------------------------------------------

    [Theory]
    [InlineData("conflict", "target", PlatformCommandStatus.Verified, PlatformCommandOutcomes.Verified, 1)]
    [InlineData("conflict", "other", PlatformCommandStatus.Failed, PlatformCommandOutcomes.Conflict, 1)]
    [InlineData("conflict", "unreadable", PlatformCommandStatus.Unknown, PlatformCommandOutcomes.Unconfirmed, 1)]
    [InlineData("conflict", "unrecognized", PlatformCommandStatus.Unknown, PlatformCommandOutcomes.Unconfirmed, 1)]
    [InlineData("throttled", "none", PlatformCommandStatus.Failed, PlatformCommandOutcomes.Throttled, 0)]
    public async Task After409Or429_NoSecondWriteIsSent(string answer, string readBack, PlatformCommandStatus expected, string outcome, int reads)
    {
        _store.OnWrite = (_, _) => Task.FromResult(Answer(answer));
        _store.OnRead = connection => Task.FromResult(readBack switch
        {
            "target" => PlatformCallResult<PlatformBranch>.Success(_store.Current(connection) with { Status = PlatformBranchStatus.Closed }),
            "other" => PlatformCallResult<PlatformBranch>.Success(_store.Current(connection) with { Status = PlatformBranchStatus.Open }),
            "unrecognized" => PlatformCallResult<PlatformBranch>.Success(_store.Current(connection) with { Status = PlatformBranchStatus.Unknown }),
            _ => PlatformCallResult<PlatformBranch>.Failed(TimedOut)
        });

        var result = await Branch(PlatformTargetStatus.Closed);

        Assert.Equal(1, _store.Writes);
        Assert.Equal(reads, _store.Reads);
        var command = Assert.Single(Commands());
        Assert.Equal(expected, command.Status);
        Assert.Equal(outcome, command.Outcome);
        Assert.Equal(Answer(answer).StatusCode, command.ProviderStatusCode);
        Assert.Equal(expected, result.Command!.Status);
    }

    [Theory]
    [InlineData("unauthorized", PlatformCommandOutcomes.AuthFailed)]
    [InlineData("forbidden", PlatformCommandOutcomes.AuthFailed)]
    [InlineData("plain-text-not-found", PlatformCommandOutcomes.NotSupported)]
    [InlineData("bad-request", PlatformCommandOutcomes.Rejected)]
    public async Task RefusedWrites_FailWithoutARead(string answer, string outcome)
    {
        _store.OnWrite = (_, _) => Task.FromResult(Answer(answer));

        var result = await Branch(PlatformTargetStatus.Closed);

        Assert.Equal((1, 0), (_store.Writes, _store.Reads));
        var command = Assert.Single(Commands());
        Assert.Equal(PlatformCommandStatus.Failed, command.Status);
        Assert.Equal(outcome, command.Outcome);
        Assert.Equal(0, command.VerificationAttempts);
        Assert.Null(command.NextReadAt);
        Assert.Equal(PlatformTargetReconciliation.Failed, StoreState().Reconciliation);
        Assert.Equal(outcome, Assert.Single(IntegrationErrors()).ErrorType);
        Assert.False(result.IsResultUncertain);
    }

    // ---- Acceptance 4: a double submit creates one command ------------------------------------------------------------

    [Fact]
    public async Task ADoubleSubmit_CreatesOneCommand()
    {
        var first = await Branch(PlatformTargetStatus.Closed, key: "press-1");
        var second = await Branch(PlatformTargetStatus.Closed, key: "press-1");
        var firstProduct = await Product("P-1", PlatformTargetStatus.Passive, key: "press-2");
        var secondProduct = await Product("P-1", PlatformTargetStatus.Passive, key: "press-2");

        Assert.Equal(2, Commands().Count);
        Assert.False(first.IsRepeat);
        Assert.True(second.IsRepeat);
        Assert.Equal(first.Command!.Id, second.Command!.Id);
        Assert.Equal(firstProduct.Command!.Id, secondProduct.Command!.Id);
        Assert.True(secondProduct.IsRepeat);
        Assert.Equal((1, 1), (_store.Writes, _store.Reads));
        Assert.Equal((1, 1), (_menu.Writes, _menu.Reads));
        Assert.Equal(1, StoreState().DesiredVersion);
        Assert.Equal(1, ProductState("P-1").DesiredVersion);
    }

    [Fact]
    public async Task AKey_BelongsToOnePress_ItsUserAndItsTarget()
    {
        await Branch(PlatformTargetStatus.Closed, key: "press-1");
        await Branch(PlatformTargetStatus.Open, key: "press-1");
        await Product("P-1", PlatformTargetStatus.Passive, key: "press-1");

        Assert.Equal(3, Commands().Count);
        Assert.Equal(2, StoreState().DesiredVersion);
        Assert.All(Commands(), command => Assert.Equal(44, command.IdempotencyKey.Length));
        Assert.DoesNotContain(Commands(), command => command.IdempotencyKey.Contains("press-1", StringComparison.Ordinal));
    }

    // ---- Acceptance 6: a store change ends the command; nothing goes to the old store ---------------------------------

    [Theory]
    [InlineData("store", PlatformCommandOutcomes.StoreChanged)]
    [InlineData("supplier", PlatformCommandOutcomes.StoreChanged)]
    [InlineData("removed", PlatformCommandOutcomes.ConnectionRemoved)]
    [InlineData("deactivated", PlatformCommandOutcomes.ConnectionInactive)]
    public async Task AConnectionChange_AfterTheRecord_CancelsTheCommand_AndSendsNothing(string change, string outcome)
    {
        var committed = 0;
        Intercept(new AfterCommit(() =>
        {
            // The first commit is the record: change the connection right after it, from another session.
            if (Interlocked.Increment(ref committed) == 1)
                ChangeConnection(change);
        }));

        var result = await Branch(PlatformTargetStatus.Closed);

        Assert.Empty(_store.Calls);
        var command = Assert.Single(Commands());
        Assert.Equal(PlatformCommandStatus.Cancelled, command.Status);
        Assert.Equal(outcome, command.Outcome);
        Assert.Equal("STORE-1", command.StoreIdSnapshot);
        Assert.Equal(PlatformCommandStatus.Cancelled, result.Command!.Status);
        Assert.Equal(PlatformTargetReconciliation.Failed, StoreState("STORE-1").Reconciliation);
    }

    [Theory]
    [InlineData("store", PlatformCommandOutcomes.StoreChanged)]
    [InlineData("supplier", PlatformCommandOutcomes.StoreChanged)]
    [InlineData("removed", PlatformCommandOutcomes.ConnectionRemoved)]
    public async Task AStoreChange_DuringTheWrite_CancelsTheUnknownResolution_AndReadsNothingFromTheOldStore(string change, string outcome)
    {
        _store.OnWrite = (_, _) =>
        {
            ChangeConnection(change);
            return Task.FromResult(TimedOut);
        };

        await Branch(PlatformTargetStatus.Closed);

        Assert.Equal(["branch-write"], _store.Calls.Select(c => c.Kind));
        Assert.Equal("STORE-1", _store.Calls[0].StoreId);
        var command = Assert.Single(Commands());
        Assert.Equal(PlatformCommandStatus.Cancelled, command.Status);
        Assert.Equal(outcome, command.Outcome);
        Assert.Equal(0, command.VerificationAttempts);
        Assert.Null(command.ReadBackStatus);
        Assert.Null(command.UnknownAt);
        Assert.Null(command.NextReadAt);
    }

    [Fact]
    public async Task AProductRowOfAnEarlierStore_IsNotTheCurrentStoresState()
    {
        SeedProductState("P-1", snapshot: "OLD-STORE", observed: PlatformTargetStatus.Passive, PlatformTargetReconciliation.InSync, desired: PlatformTargetStatus.Passive);
        _menu.AddProduct("STORE-1", "P-1", PlatformSaleStatus.Active);

        var result = await Product("P-1", PlatformTargetStatus.Passive);

        // No check read: the stored Passive was the old store's. The write follows, then the read-back.
        Assert.Equal(["product-write", "menu-read"], _menu.Calls.Select(c => c.Kind));
        Assert.Equal(PlatformCommandStatus.Verified, result.Command!.Status);
        var state = ProductState("P-1");
        Assert.Equal("STORE-1", state.StoreIdSnapshot);
        Assert.Equal(PlatformTargetStatus.Passive, state.ObservedStatus);
        Assert.Equal(2, state.DesiredVersion);
    }

    // ---- Acceptance 7: no provider call for a tenant not on Orders, for another tenant or an inactive connection -------

    [Fact]
    public async Task ATenantNotOnOrders_NothingIsOpenedReadOrSent()
    {
        var service = NewService(_databases, Gate([OtherTenant]), _clock, [_store], [_menu]);

        var branch = await service.SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Closed, "press-1"), Ct);
        var product = await service.SetProductSaleStatusAsync(new(Tenant, _connectionId, User, "P-1", PlatformTargetStatus.Passive, "press-2"), Ct);

        Assert.Equal(new PlatformCommandResult(PlatformCommandAnswer.NotAvailable), branch);
        Assert.Equal(new PlatformCommandResult(PlatformCommandAnswer.NotAvailable), product);
        Assert.Empty(_databases.Opened);
        AssertNothingSentOrRecorded();
    }

    /// <summary>WAS-430: a press of a business whose package does not include it records and sends nothing.</summary>
    [Fact]
    public async Task APackageWithoutManagement_NothingIsOpenedReadOrSent()
    {
        var gate = Gate([Tenant], packages: new Plans.FixedPackageGate(TenantPackage.Starter));
        var service = NewService(_databases, gate, _clock, [_store], [_menu]);

        var branch = await service.SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Closed, "press-1"), Ct);
        var product = await service.SetProductSaleStatusAsync(new(Tenant, _connectionId, User, "P-1", PlatformTargetStatus.Passive, "press-2"), Ct);

        Assert.Equal(new PlatformCommandResult(PlatformCommandAnswer.NotAvailable), branch);
        Assert.Equal(new PlatformCommandResult(PlatformCommandAnswer.NotAvailable), product);
        Assert.Empty(_databases.Opened);
        AssertNothingSentOrRecorded();
    }

    [Fact]
    public async Task AnInactiveConnection_IsRefusedBeforeAnyProviderCall()
    {
        ChangeConnection("deactivated");

        var branch = await Branch(PlatformTargetStatus.Closed);
        var product = await Product("P-1", PlatformTargetStatus.Passive);

        Assert.Equal(PlatformCommandAnswer.ConnectionInactive, branch.Answer);
        Assert.Equal(PlatformCommandAnswer.ConnectionInactive, product.Answer);
        AssertNothingSentOrRecorded();
    }

    /// <summary>WAS-268 acceptance 3, command path: another tenant's connection id is answered like an unknown one.</summary>
    [Fact]
    public async Task AnotherTenantsConnectionId_GetsTheAnswerOfAnUnknownId()
    {
        var foreign = Connection(storeId: "STORE-B", supplierId: "SUPPLIER-B");
        _databases.Seed(OtherTenant, db => db.PlatformConnections.Add(foreign));

        var foreignBranch = await Branch(PlatformTargetStatus.Closed, connectionId: foreign.Id);
        var unknownBranch = await Branch(PlatformTargetStatus.Closed, connectionId: Guid.NewGuid());
        var foreignProduct = await Product("P-1", PlatformTargetStatus.Passive, connectionId: foreign.Id);
        var unknownProduct = await Product("P-1", PlatformTargetStatus.Passive, connectionId: Guid.NewGuid());

        Assert.Equal(new PlatformCommandResult(PlatformCommandAnswer.ConnectionNotFound), foreignBranch);
        Assert.Equal(unknownBranch, foreignBranch);
        Assert.Equal(new PlatformCommandResult(PlatformCommandAnswer.ConnectionNotFound), foreignProduct);
        Assert.Equal(unknownProduct, foreignProduct);
        AssertNothingSentOrRecorded();
        using var other = Open(OtherTenant);
        Assert.Empty(other.PlatformCommands);
        Assert.Empty(other.PlatformTargetStates);
    }

    /// <summary>
    /// A product id is sent only under the tenant's own connection (decision record, "Tenant boundary"): another
    /// tenant's product id reaches only this tenant's store, which does not know it, so it is answered exactly like an
    /// unknown id. No stored catalog exists to refuse it before the write.
    /// </summary>
    [Fact]
    public async Task AnotherTenantsProductId_GoesOnlyToTheTenantsOwnStore_AndIsAnsweredLikeAnUnknownId()
    {
        var foreign = Connection(storeId: "STORE-B", supplierId: "SUPPLIER-B");
        _databases.Seed(OtherTenant, db => db.PlatformConnections.Add(foreign));
        _menu.AddProduct("STORE-B", "B-ONLY", PlatformSaleStatus.Active);

        var foreignProduct = await Product("B-ONLY", PlatformTargetStatus.Passive, key: "press-1");
        var unknownProduct = await Product("NEVER-SEEN", PlatformTargetStatus.Passive, key: "press-2");

        Assert.Equal(
            (unknownProduct.Answer, unknownProduct.Command!.Status, unknownProduct.Command.Outcome),
            (foreignProduct.Answer, foreignProduct.Command!.Status, foreignProduct.Command.Outcome));
        Assert.Equal(PlatformCommandOutcomes.Rejected, foreignProduct.Command.Outcome);
        Assert.All(_menu.Calls, call => Assert.Equal((_connectionId, "STORE-1"), (call.ConnectionId, call.StoreId)));
        Assert.Equal(0, _menu.Reads);
        using var other = Open(OtherTenant);
        Assert.Empty(other.PlatformCommands);
        Assert.Empty(other.PlatformTargetStates);
    }

    [Fact]
    public async Task APlatformWithoutTheCapability_IsRefusedBeforeAnyProviderCall()
    {
        var yemeksepeti = Connection(FoodPlatform.Yemeksepeti, storeId: "VENDOR-1", supplierId: null);
        _databases.Seed(Tenant, db => db.PlatformConnections.Add(yemeksepeti));

        var branch = await Branch(PlatformTargetStatus.Closed, connectionId: yemeksepeti.Id);
        var product = await Product("P-1", PlatformTargetStatus.Passive, connectionId: yemeksepeti.Id);

        Assert.Equal(PlatformCommandAnswer.CapabilityNotSupported, branch.Answer);
        Assert.Equal(PlatformCommandAnswer.CapabilityNotSupported, product.Answer);
        AssertNothingSentOrRecorded();
    }

    [Theory]
    [InlineData("store", "Active", null, "press-1")]
    [InlineData("store", "Unrecognized", null, "press-1")]
    [InlineData("product", "Open", "P-1", "press-1")]
    [InlineData("product", "Passive", "a/b", "press-1")]
    [InlineData("product", "Passive", "..", "press-1")]
    [InlineData("product", "Passive", "a%2fb", "press-1")]
    [InlineData("product", "Passive", "a b", "press-1")]
    [InlineData("product", "Passive", "", "press-1")]
    [InlineData("store", "Closed", null, "")]
    [InlineData("store", "Closed", null, "   ")]
    public async Task AnInvalidRequest_RecordsAndSendsNothing(string kind, string status, string? productId, string key)
    {
        var target = Enum.Parse<PlatformTargetStatus>(status);
        var result = kind == "store"
            ? await Branch(target, key: key)
            : await Product(productId!, target, key: key);

        Assert.Equal(new PlatformCommandResult(PlatformCommandAnswer.InvalidRequest), result);
        AssertNothingSentOrRecorded();
    }

    [Fact]
    public async Task AnOversizedKeyOrProductId_IsInvalid()
    {
        var longKey = await Branch(PlatformTargetStatus.Closed, key: new string('k', PlatformCommandRequestLimits.IdempotencyKeyMaxLength + 1));
        var longProduct = await Product(new string('p', PlatformCommandRequestLimits.ProductIdMaxLength + 1), PlatformTargetStatus.Passive);

        Assert.Equal(PlatformCommandAnswer.InvalidRequest, longKey.Answer);
        Assert.Equal(PlatformCommandAnswer.InvalidRequest, longProduct.Answer);
        AssertNothingSentOrRecorded();
    }

    // ---- Acceptance 8: order sync state is never touched --------------------------------------------------------------

    [Fact]
    public async Task FailuresAreIntegrationErrorsWithDottedKeys_AndOrderSyncCountersDoNotChange()
    {
        var before = ReadConnection();
        var answers = new Queue<Func<Task<PlatformCallResult>>>(
        [
            () => Task.FromResult(Throttled),
            () => Task.FromResult(TimedOut),
            () => Task.FromResult(Unauthorized),
            () => Task.FromResult(ServerError),
            () => throw new InvalidOperationException("Refused before sending.")
        ]);
        _store.OnWrite = (_, _) => answers.Dequeue()();

        for (var press = 0; press < 5; press++)
            await Branch(PlatformTargetStatus.Closed, key: $"press-{press}");

        var after = ReadConnection();
        Assert.Equal(
            (before.ConsecutiveFailures, before.CircuitOpenUntil, before.LastSyncAttempt, before.LastSuccessfulSync, before.SyncIntervalSeconds, before.IsActive, before.UpdatedAt),
            (after.ConsecutiveFailures, after.CircuitOpenUntil, after.LastSyncAttempt, after.LastSuccessfulSync, after.SyncIntervalSeconds, after.IsActive, after.UpdatedAt));
        using var db = Open(Tenant);
        Assert.Empty(db.SyncLogs);
        var errors = IntegrationErrors();
        Assert.Equal(5, errors.Count);
        Assert.All(errors, error =>
        {
            Assert.Matches(DottedKey(), error.ErrorType);
            Assert.Matches(DottedKey(), error.ErrorMessage);
            Assert.Equal(_connectionId, error.PlatformConnectionId);
            Assert.Equal(FoodPlatform.TrendyolYemek, error.Platform);
        });
        Assert.All(Commands(), command => Assert.Matches(DottedKey(), command.Outcome!));
        Assert.DoesNotContain(errors, error => error.ErrorMessage.Contains("Refused before sending", StringComparison.Ordinal));
    }

    // ---- Acceptance 12: an InSync target is read once before any write ------------------------------------------------

    [Fact]
    public async Task InSync_AReadShowingTheTarget_SendsNoWrite_RecordsNoCommand_AndKeepsTheVersion()
    {
        SeedStoreState(observed: PlatformTargetStatus.Closed, PlatformTargetReconciliation.InSync);
        _store.Branches["STORE-1"] = PlatformBranchStatus.Closed;
        _clock.Advance(TimeSpan.FromMinutes(4));

        var result = await Branch(PlatformTargetStatus.Closed);

        Assert.Equal(PlatformCommandAnswer.AlreadyInTarget, result.Answer);
        Assert.Null(result.Command);
        Assert.Equal(new PlatformTargetObservation(PlatformTargetStatus.Closed, _clock.UtcNow), result.Observed);
        Assert.Equal(["branch-read"], _store.Calls.Select(c => c.Kind));
        Assert.Empty(Commands());
        var state = StoreState();
        Assert.Equal(0, state.DesiredVersion);
        Assert.Null(state.DesiredStatus);
        Assert.Equal(_clock.UtcNow, state.ObservedAt);
        Assert.Equal(PlatformTargetReconciliation.InSync, state.Reconciliation);
    }

    [Theory]
    [InlineData("other")]
    [InlineData("fails")]
    [InlineData("throws")]
    public async Task InSync_AReadShowingAnotherStateOrFailing_IsFollowedByExactlyOneWrite(string checkRead)
    {
        SeedStoreState(observed: PlatformTargetStatus.Closed, PlatformTargetReconciliation.InSync);
        var reads = 0;
        _store.OnRead = connection =>
        {
            if (Interlocked.Increment(ref reads) > 1)
                return Task.FromResult(PlatformCallResult<PlatformBranch>.Success(_store.Current(connection)));
            return checkRead switch
            {
                "other" => Task.FromResult(PlatformCallResult<PlatformBranch>.Success(_store.Current(connection) with { Status = PlatformBranchStatus.Open })),
                "fails" => Task.FromResult(PlatformCallResult<PlatformBranch>.Failed(TimedOut)),
                _ => throw new InvalidOperationException("The credentials cannot be read.")
            };
        };

        var result = await Branch(PlatformTargetStatus.Closed);

        Assert.Equal(["branch-read", "branch-write", "branch-read"], _store.Calls.Select(c => c.Kind));
        Assert.Equal(PlatformCommandStatus.Verified, result.Command!.Status);
        Assert.Equal(1, Assert.Single(Commands()).DesiredVersion);
        Assert.Equal(1, StoreState().DesiredVersion);
    }

    [Fact]
    public async Task InSync_AProductAlreadyInTheTarget_IsAnsweredWithoutAWrite()
    {
        SeedProductState("P-2", snapshot: "STORE-1", observed: PlatformTargetStatus.Passive, PlatformTargetReconciliation.InSync, desired: PlatformTargetStatus.Passive);

        var result = await Product("P-2", PlatformTargetStatus.Passive);

        Assert.Equal(PlatformCommandAnswer.AlreadyInTarget, result.Answer);
        Assert.Equal(["menu-read"], _menu.Calls.Select(c => c.Kind));
        Assert.Empty(Commands());
        Assert.Equal(1, ProductState("P-2").DesiredVersion);
    }

    [Theory]
    [InlineData(PlatformTargetReconciliation.Unknown)]
    [InlineData(PlatformTargetReconciliation.Drifted)]
    [InlineData(PlatformTargetReconciliation.Failed)]
    public async Task AnObservedTargetThatIsNotInSync_IsWrittenWithoutACheckRead(PlatformTargetReconciliation reconciliation)
    {
        SeedStoreState(observed: PlatformTargetStatus.Closed, reconciliation, desired: PlatformTargetStatus.Open);

        await Branch(PlatformTargetStatus.Closed);

        Assert.Equal(["branch-write", "branch-read"], _store.Calls.Select(c => c.Kind));
    }

    // ---- No resend; supersede; the request token ----------------------------------------------------------------------

    [Fact]
    public async Task ANewPress_SupersedesAnOlderUnknownCommandOfTheTarget_ButNotAFinalOne()
    {
        _store.OnWrite = (_, _) => Task.FromResult(TimedOut);
        var open = await Branch(PlatformTargetStatus.Closed, key: "press-1");
        var final = await Branch(PlatformTargetStatus.Closed, key: "press-2");
        Assert.Equal(PlatformCommandStatus.Superseded, Command(open.Command!.Id).Status);

        // The second one's window ends; it is final and stays Unknown.
        using (var db = Open(Tenant))
            db.PlatformCommands.Where(c => c.Id == final.Command!.Id).ExecuteUpdate(s => s.SetProperty(c => c.NextReadAt, (DateTime?)null));
        _store.OnWrite = null;
        var latest = await Branch(PlatformTargetStatus.Closed, key: "press-3");

        var superseded = Command(open.Command.Id);
        Assert.Equal(PlatformCommandOutcomes.Superseded, superseded.Outcome);
        Assert.Null(superseded.NextReadAt);
        Assert.Equal(PlatformCommandStatus.Unknown, Command(final.Command!.Id).Status);
        Assert.Equal(PlatformCommandStatus.Verified, latest.Command!.Status);
        Assert.Equal(3, StoreState().DesiredVersion);
        Assert.Equal(3, _store.Writes);
    }

    [Fact]
    public async Task ANewPress_SupersedesAPendingCommandOfAStoppedRequest()
    {
        var stopped = SeedCommand(PlatformCommandStatus.Pending, Start.AddMinutes(-1), version: 1);

        await Branch(PlatformTargetStatus.Closed);

        Assert.Equal(PlatformCommandStatus.Superseded, Command(stopped.Id).Status);
        Assert.Equal(2, StoreState().DesiredVersion);
        Assert.Equal(1, _store.Writes);
    }

    [Fact]
    public async Task AnAbortedRequest_StopsNeitherTheWriteNorTheRecordedResult()
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _store.OnWrite = (connection, status) =>
        {
            request.Cancel();
            _store.Apply(connection, status);
            return Task.FromResult(Ok);
        };

        var result = await Branch(PlatformTargetStatus.Closed, ct: request.Token);

        Assert.Equal(PlatformCommandStatus.Verified, result.Command!.Status);
        Assert.Equal(PlatformCommandStatus.Verified, Assert.Single(Commands()).Status);
        Assert.All(_store.Calls, call => Assert.False(call.TokenCanBeCancelled));
    }

    [Fact]
    public async Task AWriteTheClientRefusesBeforeSending_IsCancelledAsNotSent_WithoutARead()
    {
        _store.OnWrite = (_, _) => throw new InvalidOperationException("No executor.");

        var result = await Branch(PlatformTargetStatus.Closed);

        Assert.Equal(PlatformCommandStatus.Cancelled, result.Command!.Status);
        Assert.Equal(PlatformCommandOutcomes.NotSent, result.Command.Outcome);
        Assert.Equal((1, 0), (_store.Writes, _store.Reads));
        Assert.Equal(PlatformCommandOutcomes.NotSent, Assert.Single(IntegrationErrors()).ErrorType);
    }

    [Fact]
    public async Task AWriteEndingWithAnyOtherException_IsReadBack_AndNotResent()
    {
        _store.OnWrite = (_, _) => throw new IOException("The stream ended.");

        var result = await Branch(PlatformTargetStatus.Closed);

        Assert.Equal(PlatformCommandStatus.Unknown, result.Command!.Status);
        Assert.Equal((1, 1), (_store.Writes, _store.Reads));
        Assert.Equal("PlatformCommand.Write.Exception", Assert.Single(Commands()).LastError);
    }

    [Theory]
    [InlineData("unauthorized")]
    [InlineData("plain-text-not-found")]
    public async Task AReadBackThatCanNeverSucceed_EndsTheWindowAtOnce(string answer)
    {
        _store.OnWrite = (_, _) => Task.FromResult(TimedOut);
        _store.OnRead = _ => Task.FromResult(PlatformCallResult<PlatformBranch>.Failed(Answer(answer)));

        var result = await Branch(PlatformTargetStatus.Closed);

        var command = Assert.Single(Commands());
        Assert.Equal(PlatformCommandStatus.Unknown, command.Status);
        Assert.Equal(1, command.VerificationAttempts);
        Assert.Null(command.NextReadAt);
        Assert.True(result.IsResultUncertain);
    }

    [Fact]
    public async Task AProductMissingFromTheReadBack_IsUnknown()
    {
        _menu.OnWrite = (_, _, _) => Task.FromResult(Ok);
        _menu.OnRead = connection => Task.FromResult(PlatformCallResult<PlatformMenu>.Success(_menu.Current(connection) with { Products = [] }));

        var result = await Product("P-1", PlatformTargetStatus.Passive);

        Assert.Equal(PlatformCommandStatus.Unknown, result.Command!.Status);
        Assert.Null(result.Command.ReadBackStatus);
        Assert.Equal("PlatformCommand.ReadBack.TargetMissing", Assert.Single(Commands()).LastError);
    }

    [Fact]
    public async Task OverTheTrendyolGoMockClients_ABranchAndAProductCommandAreVerified()
    {
        var service = NewService(
            _databases,
            Gate([Tenant]),
            _clock,
            [new MockTrendyolYemekStoreClient()],
            [new MockTrendyolYemekMenuClient()]);

        var branch = await service.SetBranchStatusAsync(new(Tenant, _connectionId, User, PlatformTargetStatus.Closed, "press-1"), Ct);
        var product = await service.SetProductSaleStatusAsync(new(Tenant, _connectionId, User, "mock-product-1", PlatformTargetStatus.Passive, "press-2"), Ct);
        var unknown = await service.SetProductSaleStatusAsync(new(Tenant, _connectionId, User, "not-on-the-menu", PlatformTargetStatus.Passive, "press-3"), Ct);

        Assert.Equal(PlatformCommandStatus.Verified, branch.Command!.Status);
        Assert.Equal(PlatformCommandStatus.Verified, product.Command!.Status);
        Assert.Equal((PlatformCommandStatus.Failed, PlatformCommandOutcomes.Rejected), (unknown.Command!.Status, unknown.Command.Outcome));
        Assert.Equal(new PlatformTargetObservation(PlatformTargetStatus.Closed, _clock.UtcNow), branch.Observed);
        Assert.Equal(PlatformTargetStatus.Passive, ProductState("mock-product-1").ObservedStatus);
    }

    [Fact]
    public void TheVerificationWindow_IsFiveReadsAtFixedOffsetsFromUnknown()
    {
        Assert.Equal(
            new DateTime?[] { Start, Start.AddSeconds(15), Start.AddSeconds(45), Start.AddMinutes(2), Start.AddMinutes(5), null },
            Enumerable.Range(0, 6).Select(attempts => PlatformCommandWindow.NextReadAt(Start, attempts)));
        Assert.Equal(TimeSpan.FromMinutes(2), PlatformCommandWindow.StoppedRequestAge);
    }

    // ---- Takeover of a stopped request (the transitions; the lock is covered on SQL Server) ----------------------------

    [Fact]
    public async Task Takeover_APendingCommandOlderThanTwoMinutes_IsCancelled()
    {
        var command = SeedCommand(PlatformCommandStatus.Pending, Start.AddMinutes(-2).AddSeconds(-1), version: 1);

        var result = await NewTakeover(_databases, _clock).TryTakeOverAsync(Tenant, command.Id, Ct);

        Assert.Equal(PlatformCommandTakeoverResult.Cancelled, result);
        var stored = Command(command.Id);
        Assert.Equal((PlatformCommandStatus.Cancelled, PlatformCommandOutcomes.RequestStopped), (stored.Status, stored.Outcome));
        Assert.Null(stored.UnknownAt);
        Assert.Equal(PlatformTargetReconciliation.Failed, StoreState().Reconciliation);
        Assert.Empty(_store.Calls);
    }

    [Fact]
    public async Task Takeover_ASendingCommandOlderThanTwoMinutes_BecomesUnknown_AndItsWindowStartsNow()
    {
        var command = SeedCommand(PlatformCommandStatus.Sending, Start.AddMinutes(-3), version: 1);

        var result = await NewTakeover(_databases, _clock).TryTakeOverAsync(Tenant, command.Id, Ct);

        Assert.Equal(PlatformCommandTakeoverResult.MarkedUnknown, result);
        var stored = Command(command.Id);
        Assert.Equal((PlatformCommandStatus.Unknown, PlatformCommandOutcomes.Unconfirmed), (stored.Status, stored.Outcome));
        Assert.Equal(_clock.UtcNow, stored.UnknownAt);
        Assert.Equal(_clock.UtcNow, stored.NextReadAt);
        Assert.Equal(0, stored.VerificationAttempts);
        Assert.Equal(PlatformTargetReconciliation.Unknown, StoreState().Reconciliation);
        Assert.Empty(_store.Calls);
    }

    [Theory]
    [InlineData(PlatformCommandStatus.Pending, 2 * 60)]
    [InlineData(PlatformCommandStatus.Sending, 90)]
    [InlineData(PlatformCommandStatus.Verified, 10 * 60)]
    [InlineData(PlatformCommandStatus.Unknown, 10 * 60)]
    [InlineData(PlatformCommandStatus.Failed, 10 * 60)]
    [InlineData(PlatformCommandStatus.Superseded, 10 * 60)]
    [InlineData(PlatformCommandStatus.Cancelled, 10 * 60)]
    public async Task Takeover_ChangesNothing_ForACommandThatIsNotOpenOrNotOldEnough(PlatformCommandStatus status, int ageSeconds)
    {
        var command = SeedCommand(status, Start.AddSeconds(-ageSeconds), version: 1);

        var result = await NewTakeover(_databases, _clock).TryTakeOverAsync(Tenant, command.Id, Ct);

        Assert.Equal(PlatformCommandTakeoverResult.NotEligible, result);
        var stored = Command(command.Id);
        Assert.Equal((status, command.UpdatedAt, (string?)null), (stored.Status, stored.UpdatedAt, stored.Outcome));
        Assert.Equal(PlatformTargetReconciliation.Pending, StoreState().Reconciliation);
    }

    [Fact]
    public async Task Takeover_OfACommandThatIsNoLongerTheLatest_LeavesTheTargetAlone()
    {
        var older = SeedCommand(PlatformCommandStatus.Sending, Start.AddMinutes(-5), version: 1);
        using (var db = Open(Tenant))
            db.PlatformTargetStates.ExecuteUpdate(s => s.SetProperty(x => x.DesiredVersion, 2));

        var result = await NewTakeover(_databases, _clock).TryTakeOverAsync(Tenant, older.Id, Ct);

        Assert.Equal(PlatformCommandTakeoverResult.MarkedUnknown, result);
        Assert.Equal(PlatformTargetReconciliation.Pending, StoreState().Reconciliation);
    }

    [Fact]
    public async Task Takeover_OfAnUnknownCommandId_IsNotFound()
    {
        Assert.Equal(
            PlatformCommandTakeoverResult.NotFound,
            await NewTakeover(_databases, _clock).TryTakeOverAsync(Tenant, Guid.NewGuid(), Ct));
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------

    private PlatformCommandService Service() => NewService(
        _databases,
        Gate([Tenant, OtherTenant]),
        _clock,
        [_store],
        [_menu]);

    private Task<PlatformCommandResult> Branch(
        PlatformTargetStatus status,
        string key = "press-1",
        Guid? connectionId = null,
        CancellationToken? ct = null) =>
        Service().SetBranchStatusAsync(new(Tenant, connectionId ?? _connectionId, User, status, key), ct ?? Ct);

    private Task<PlatformCommandResult> Product(
        string productId,
        PlatformTargetStatus status,
        string key = "press-1",
        Guid? connectionId = null) =>
        Service().SetProductSaleStatusAsync(new(Tenant, connectionId ?? _connectionId, User, productId, status, key), Ct);

    private static PlatformCallResult Answer(string name) => name switch
    {
        "ok" => Ok,
        "server-error" => ServerError,
        "dropped" => Dropped,
        "conflict" => Conflict,
        "throttled" => Throttled,
        "unauthorized" => Unauthorized,
        "forbidden" => Forbidden,
        "plain-text-not-found" => PlainTextNotFound,
        "bad-request" => BadRequest,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
    };

    private TenantDbContext Open(Guid tenant) => _databases.Open(tenant);

    private List<PlatformCommand> Commands()
    {
        using var db = Open(Tenant);
        return db.PlatformCommands.AsNoTracking().OrderBy(c => c.CreatedAt).ThenBy(c => c.DesiredVersion).ToList();
    }

    private PlatformCommand Command(Guid id)
    {
        using var db = Open(Tenant);
        return db.PlatformCommands.AsNoTracking().Single(c => c.Id == id);
    }

    private PlatformTargetState StoreState(string storeId = "STORE-1")
    {
        using var db = Open(Tenant);
        return db.PlatformTargetStates.AsNoTracking().Single(s => s.TargetKind == PlatformTargetKind.Store && s.ProviderTargetId == storeId);
    }

    private PlatformTargetState ProductState(string productId)
    {
        using var db = Open(Tenant);
        return db.PlatformTargetStates.AsNoTracking().Single(s => s.TargetKind == PlatformTargetKind.Product && s.ProviderTargetId == productId);
    }

    private List<IntegrationError> IntegrationErrors()
    {
        using var db = Open(Tenant);
        return db.IntegrationErrors.AsNoTracking().ToList();
    }

    private PlatformConnection ReadConnection()
    {
        using var db = Open(Tenant);
        return db.PlatformConnections.AsNoTracking().Single(c => c.Id == _connectionId);
    }

    private void AssertNothingSentOrRecorded()
    {
        Assert.Empty(_store.Calls);
        Assert.Empty(_menu.Calls);
        using var db = Open(Tenant);
        Assert.Empty(db.PlatformCommands);
        Assert.Empty(db.PlatformTargetStates);
        Assert.Empty(db.IntegrationErrors);
    }

    private void SeedStoreState(PlatformTargetStatus observed, PlatformTargetReconciliation reconciliation, PlatformTargetStatus? desired = null) =>
        _databases.Seed(Tenant, db => db.PlatformTargetStates.Add(new PlatformTargetState
        {
            ConnectionId = _connectionId,
            TargetKind = PlatformTargetKind.Store,
            ProviderTargetId = "STORE-1",
            StoreIdSnapshot = "STORE-1",
            DesiredStatus = desired,
            DesiredVersion = desired is null ? 0 : 1,
            DesiredByUserId = desired is null ? null : User,
            DesiredAt = desired is null ? null : Start.AddMinutes(-10),
            ObservedStatus = observed,
            ObservedAt = Start,
            Reconciliation = reconciliation,
            CreatedAt = Start.AddMinutes(-10),
            UpdatedAt = Start
        }));

    private void SeedProductState(
        string productId,
        string snapshot,
        PlatformTargetStatus observed,
        PlatformTargetReconciliation reconciliation,
        PlatformTargetStatus desired) =>
        _databases.Seed(Tenant, db => db.PlatformTargetStates.Add(new PlatformTargetState
        {
            ConnectionId = _connectionId,
            TargetKind = PlatformTargetKind.Product,
            ProviderTargetId = productId,
            StoreIdSnapshot = snapshot,
            DesiredStatus = desired,
            DesiredVersion = 1,
            DesiredByUserId = User,
            DesiredAt = Start.AddMinutes(-10),
            ObservedStatus = observed,
            ObservedAt = Start,
            Reconciliation = reconciliation,
            CreatedAt = Start.AddMinutes(-10),
            UpdatedAt = Start
        }));

    /// <summary>A branch command and its target row as a request left them; the row's version is the command's.</summary>
    private PlatformCommand SeedCommand(PlatformCommandStatus status, DateTime createdAt, int version, PlatformTargetStatus target = PlatformTargetStatus.Closed)
    {
        var command = new PlatformCommand
        {
            ConnectionId = _connectionId,
            TargetKind = PlatformTargetKind.Store,
            ProviderTargetId = "STORE-1",
            TargetStatus = target,
            DesiredVersion = version,
            IdempotencyKey = Guid.NewGuid().ToString("N"),
            StoreIdSnapshot = "STORE-1",
            SupplierIdSnapshot = "SUPPLIER-1",
            Status = status,
            RequestedByUserId = User,
            CreatedAt = createdAt,
            UpdatedAt = createdAt
        };
        _databases.Seed(Tenant, db =>
        {
            db.PlatformCommands.Add(command);
            if (!db.PlatformTargetStates.Any(s => s.ConnectionId == _connectionId && s.TargetKind == PlatformTargetKind.Store))
            {
                db.PlatformTargetStates.Add(new PlatformTargetState
                {
                    ConnectionId = _connectionId,
                    TargetKind = PlatformTargetKind.Store,
                    ProviderTargetId = "STORE-1",
                    StoreIdSnapshot = "STORE-1",
                    DesiredStatus = target,
                    DesiredVersion = version,
                    DesiredByUserId = User,
                    DesiredAt = createdAt,
                    Reconciliation = PlatformTargetReconciliation.Pending,
                    CreatedAt = createdAt,
                    UpdatedAt = createdAt
                });
            }
        });
        return command;
    }

    private void ChangeConnection(string change)
    {
        using var db = Open(Tenant);
        var connection = db.PlatformConnections.Where(c => c.Id == _connectionId);
        _ = change switch
        {
            "store" => connection.ExecuteUpdate(s => s.SetProperty(c => c.StoreId, "STORE-2")),
            "supplier" => connection.ExecuteUpdate(s => s.SetProperty(c => c.SupplierId, "SUPPLIER-2")),
            "deactivated" => connection.ExecuteUpdate(s => s.SetProperty(c => c.IsActive, false)),
            "removed" => connection.ExecuteDelete(),
            _ => throw new ArgumentOutOfRangeException(nameof(change), change, null)
        };
    }

    private void Intercept(IInterceptor interceptor) => _databases.Intercept(Tenant, interceptor);

    [GeneratedRegex(@"^PlatformCommand(\.[A-Za-z]+)+$")]
    private static partial Regex DottedKey();

    private sealed class AfterCommit(Action action) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            action();
            return Task.CompletedTask;
        }
    }
}
