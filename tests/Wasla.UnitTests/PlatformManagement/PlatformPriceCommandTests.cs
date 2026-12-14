using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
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
/// WAS-295: one product's price on the connection's own branch, through <see cref="PlatformCommandService"/> and the
/// Worker's <see cref="PlatformCommandVerifier"/>, on in-memory SQLite tenant databases with a scripted provider that
/// queues price writes as Trendyol GO does. SQLite makes the connection lock a no-op, so these tests prove the sequence,
/// the outcomes and what is recorded, not locking (<see cref="PlatformPriceCommandSqlServerTests"/>). No real provider
/// and no Stage API is called.
/// </summary>
public sealed class PlatformPriceCommandTests : IDisposable
{
    private static readonly Guid Tenant = Guid.Parse("4b3d2f0a-9a51-4c11-8c39-2d6f3d0e1295");
    private static readonly Guid User = Guid.Parse("c0ffee00-0000-4000-8000-000000000295");
    private const string Product = "16990";

    private readonly InMemoryTenantDatabases _databases = new();
    private readonly ManualClock _clock = new();
    private readonly ScriptedStoreClient _store = new();
    private readonly QueuedPriceShop _shop = new();
    private readonly Guid _connectionId;

    public PlatformPriceCommandTests()
    {
        _databases.CreateTenantDatabase(Tenant);
        var connection = Connection();
        _connectionId = connection.Id;
        _databases.Seed(Tenant, db => db.PlatformConnections.Add(connection));
        _shop.Add("STORE-1", Product, 260m);
        _shop.Add("STORE-1", "16991", 99.90m);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _databases.Dispose();

    // ---- The write: accepted, queued, one write to the connection's own store ------------------------------------------

    [Fact]
    public async Task AnAcceptedWrite_IsUnknownWithItsRequestId_AndItsFirstReadIsDue15SecondsLater()
    {
        var result = await Price(261m);

        Assert.Equal(PlatformCommandAnswer.CommandRecorded, result.Answer);
        Assert.False(result.IsRepeat);
        Assert.Equal(["branch-read", "menu-read", "price-write"], AllCalls());
        var write = Assert.Single(_shop.Calls, c => c.Kind == "price-write");
        Assert.Equal((_connectionId, "STORE-1", Product, "261.00", false), (write.ConnectionId, write.StoreId, write.Target, write.Status, write.TokenCanBeCancelled));

        var command = Assert.Single(Commands());
        Assert.Equal(PlatformTargetKind.ProductPrice, command.TargetKind);
        Assert.Null(command.TargetStatus);
        Assert.Equal(261m, command.TargetPrice);
        Assert.Equal(PlatformCommandStatus.Unknown, command.Status);
        Assert.Equal(PlatformCommandOutcomes.Unconfirmed, command.Outcome);
        Assert.Equal("PlatformCommand.Write.Accepted", command.LastError);
        Assert.Equal(_shop.LastRequestId, command.ProviderRequestId);
        Assert.Equal(0, command.VerificationAttempts);
        Assert.Equal(_clock.UtcNow, command.UnknownAt);
        Assert.Equal(_clock.UtcNow.AddSeconds(15), command.NextReadAt);
        Assert.Null(command.ReadBackAt);
        Assert.Equal(("STORE-1", "SUPPLIER-1"), (command.StoreIdSnapshot, command.SupplierIdSnapshot));

        // The expected path is not an integration error; the menu still shows the old price until the queue runs.
        Assert.Empty(IntegrationErrors());
        var state = Assert.Single(States());
        Assert.Equal((261m, 260m, PlatformTargetReconciliation.Unknown), (state.DesiredPrice, state.ObservedPrice, state.Reconciliation));
        Assert.Null(state.DesiredStatus);

        Assert.Equal(PlatformCommandStatus.Unknown, result.Command!.Status);
        Assert.True(result.Command.HasProviderRequest);
        Assert.Equal(260m, result.Observed!.Price);
        Assert.True(PlatformCommandWindow.AwaitsVerification(command.Status, command.NextReadAt, _clock.UtcNow));
    }

    // ---- The branch: no confirmed store, nothing sent ------------------------------------------------------------------

    [Theory]
    [InlineData("", "SUPPLIER-1")]
    [InlineData("   ", "SUPPLIER-1")]
    [InlineData("STORE-1", null)]
    [InlineData("STORE-1", "  ")]
    public async Task AConnectionWithoutStoreOrSupplier_SendsNothingAndRecordsNothing(string storeId, string? supplierId)
    {
        UpdateConnection(c =>
        {
            c.StoreId = storeId;
            c.SupplierId = supplierId;
        });

        var result = await Price(261m);

        Assert.Equal(PlatformCommandAnswer.BranchNotVerified, result.Answer);
        Assert.Empty(AllCalls());
        Assert.Empty(Commands());
        Assert.Empty(States());
    }

    [Fact]
    public async Task ABranchLookupThatDoesNotFindTheStore_SendsNoWrite()
    {
        _store.OnRead = _ => Task.FromResult(PlatformCallResult<PlatformBranch>.Failed(StoreNotFound));

        var result = await Price(261m);

        Assert.Equal(PlatformCommandAnswer.BranchNotVerified, result.Answer);
        Assert.Equal(["branch-read"], AllCalls());
        Assert.Empty(Commands());
    }

    [Fact]
    public async Task ABranchLookupThatAnswersAnotherStore_SendsNoWrite()
    {
        _store.OnRead = c => Task.FromResult(PlatformCallResult<PlatformBranch>.Success(new PlatformBranch("OTHER-STORE", "Branch", PlatformBranchStatus.Open, null)));

        var result = await Price(261m);

        Assert.Equal(PlatformCommandAnswer.BranchNotVerified, result.Answer);
        Assert.Equal(0, _shop.Writes);
    }

    [Fact]
    public async Task AFailedBranchLookup_SendsNoWrite()
    {
        _store.OnRead = _ => Task.FromResult(PlatformCallResult<PlatformBranch>.Failed(TimedOut));

        var result = await Price(261m);

        Assert.Equal(PlatformCommandAnswer.BranchNotVerified, result.Answer);
        Assert.Equal(0, _shop.Writes);
        Assert.Empty(Commands());
    }

    // ---- The product and its price: checked on a fresh read before anything is recorded ---------------------------------

    [Fact]
    public async Task APriceTheFreshReadAlreadyShows_SendsNoWrite()
    {
        var result = await Price(260m);

        Assert.Equal(PlatformCommandAnswer.AlreadyInTarget, result.Answer);
        Assert.Equal(new PlatformPriceObservation(260m, _clock.UtcNow), result.Observed);
        Assert.Equal(["branch-read", "menu-read"], AllCalls());
        Assert.Empty(Commands());
    }

    [Fact]
    public async Task AProductTheMenuDoesNotList_SendsNoWrite()
    {
        var result = await Price(261m, productId: "99999");

        Assert.Equal(PlatformCommandAnswer.ProductNotFound, result.Answer);
        Assert.Equal(0, _shop.Writes);
        Assert.Empty(Commands());
    }

    [Fact]
    public async Task AFailedFreshRead_SendsNoWrite()
    {
        _shop.OnRead = () => PlatformCallResult<PlatformMenu>.Failed(ServerError);

        var result = await Price(261m);

        Assert.Equal(PlatformCommandAnswer.TargetReadFailed, result.Answer);
        Assert.Equal(0, _shop.Writes);
        Assert.Empty(Commands());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("260.001")]
    [InlineData("1000000")]
    public async Task AnInvalidPrice_IsRefusedBeforeAnyRead(string price)
    {
        var result = await Price(decimal.Parse(price, System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(PlatformCommandAnswer.InvalidRequest, result.Answer);
        Assert.Empty(AllCalls());
    }

    [Fact]
    public async Task OutsideTheGate_NothingIsOpenedOrSent()
    {
        var result = await Service(Gate(enabled: false, [Tenant], [Tenant])).SetProductPriceAsync(Request(261m, "key-1"), Ct);

        Assert.Equal(PlatformCommandAnswer.NotAvailable, result.Answer);
        Assert.Empty(_databases.Opened);
        Assert.Empty(AllCalls());
    }

    // ---- Repeated and concurrent requests ------------------------------------------------------------------------------

    [Fact]
    public async Task ADoubleClick_WithTheSameKey_SendsOneWrite()
    {
        var first = await Price(261m, key: "press-1");
        var second = await Price(261m, key: "press-1");

        Assert.Equal(1, _shop.Writes);
        Assert.True(second.IsRepeat);
        Assert.Equal(first.Command!.Id, second.Command!.Id);
        Assert.Single(Commands());
    }

    [Fact]
    public async Task TheSamePriceAgain_WhileTheFirstIsUnderWay_GetsTheFirstCommand_AndSendsNothing()
    {
        var first = await Price(261m, key: "tab-1");
        var callsBefore = AllCalls().Count;
        _clock.Advance(TimeSpan.FromSeconds(5));

        var second = await Price(261m, key: "tab-2");

        Assert.Equal(PlatformCommandAnswer.CommandRecorded, second.Answer);
        Assert.True(second.IsRepeat);
        Assert.Equal(first.Command!.Id, second.Command!.Id);
        Assert.Equal(callsBefore, AllCalls().Count);
        Assert.Single(Commands());
    }

    [Fact]
    public async Task AnotherPrice_WhileTheFirstIsUnderWay_IsRefused_AndTheFirstKeepsItsReads()
    {
        var first = await Price(261m, key: "tab-1");

        var second = await Price(262m, key: "tab-2");

        Assert.Equal(PlatformCommandAnswer.TargetCommandUnderWay, second.Answer);
        Assert.Equal(first.Command!.Id, second.Command!.Id);
        Assert.Equal(1, _shop.Writes);
        var command = Assert.Single(Commands());
        Assert.Equal(PlatformCommandStatus.Unknown, command.Status);
        Assert.NotNull(command.NextReadAt);
    }

    [Fact]
    public async Task ConcurrentRequestsWithTheSameKey_SendOneWrite()
    {
        _shop.HoldWrites = true;
        var service = Service();
        var a = service.SetProductPriceAsync(Request(261m, "same"), Ct);
        var b = service.SetProductPriceAsync(Request(261m, "same"), Ct);
        await _shop.WaitForWriteAsync(Ct);
        _shop.HoldWrites = false;
        _shop.Release();

        var results = await Task.WhenAll(a, b);

        Assert.Equal(1, _shop.Writes);
        Assert.Single(Commands());
        Assert.Single(results.Select(r => r.Command!.Id).Distinct());
    }

    // ---- After the verification window: the provider's request may still be queued ---------------------------------------

    [Fact]
    public async Task ARequestStillInProgressAfterTheWindow_BlocksANewPrice_AndOnlyOneWriteIsEverSent()
    {
        var ended = await EndWindowInProgressAsync();

        // Well past the 5-minute window, the provider still reports the first request in progress.
        foreach (var (minutes, price) in new[] { (6, 262m), (30, 263m), (180, 261m) })
        {
            _clock.UtcNow = PlatformCommandTestKit.Start.AddMinutes(minutes);
            var again = await Price(price, key: $"later-{minutes}");

            Assert.Equal(PlatformCommandAnswer.PreviousRequestUnresolved, again.Answer);
            Assert.Equal(ended.Id, again.Command!.Id);
        }

        Assert.Equal(1, _shop.Writes);
        var only = Assert.Single(Commands());
        Assert.Equal((PlatformCommandStatus.Unknown, (DateTime?)null), (only.Status, only.NextReadAt));
        // Each refused request read the earlier request's report once, and nothing else after it.
        Assert.Equal(4 + 3, _shop.Calls.Count(c => c.Kind == "price-report"));
        Assert.All(_shop.Calls.Where(c => c.Kind == "price-report"), c => Assert.Equal(ended.ProviderRequestId, c.Status));
    }

    [Fact]
    public async Task AnItemSucceededInsideARequestStillInProgress_IsNotAResult_AndOnlyOneWriteIsEverSent()
    {
        // The menu even shows the new price, and the item reads SUCCESS, but the request is still IN_PROGRESS.
        _shop.ApplyOnSubmit = true;
        _shop.OnReport = () => PlatformCallResult<PlatformPriceRequestState>.Success(
            new PlatformPriceRequestState(PlatformPriceRequestProgress.InProgress, PlatformPriceItemOutcome.Succeeded, 0));
        var first = await Price(261m, key: "first");
        await using var worker = Worker();

        // Inside the window: the Worker does not verify it, and another price is refused as under way.
        _clock.UtcNow = PlatformCommandTestKit.Start.AddSeconds(15);
        await worker.RunRoundAsync(Ct);
        Assert.Equal(PlatformCommandStatus.Unknown, Assert.Single(Commands()).Status);
        Assert.Equal(PlatformCommandAnswer.TargetCommandUnderWay, (await Price(262m, key: "during")).Answer);

        foreach (var offset in new[] { 45, 120, 300 })
        {
            _clock.UtcNow = PlatformCommandTestKit.Start.AddSeconds(offset);
            await worker.RunRoundAsync(Ct);
        }

        var ended = Assert.Single(Commands());
        Assert.Equal((PlatformCommandStatus.Unknown, 4, (DateTime?)null), (ended.Status, ended.VerificationAttempts, ended.NextReadAt));
        Assert.DoesNotContain(_shop.Calls.SkipWhile(c => c.Kind != "price-write"), c => c.Kind == "menu-read");

        // After the window: still IN_PROGRESS + SUCCESS, so no new price is written, minutes or hours later.
        foreach (var minutes in new[] { 6, 60, 180 })
        {
            _clock.UtcNow = PlatformCommandTestKit.Start.AddMinutes(minutes);
            var again = await Price(262m, key: $"after-{minutes}");

            Assert.Equal(PlatformCommandAnswer.PreviousRequestUnresolved, again.Answer);
            Assert.Equal(first.Command!.Id, again.Command!.Id);
        }

        Assert.Equal(1, _shop.Writes);
        Assert.Equal(PlatformCommandStatus.Unknown, Assert.Single(Commands()).Status);
    }

    [Fact]
    public async Task AnItemFailedInsideARequestStillInProgress_IsNotAResult_AndNoNewPriceIsWritten()
    {
        await EndWindowInProgressAsync();
        _shop.OnReport = () => PlatformCallResult<PlatformPriceRequestState>.Success(
            new PlatformPriceRequestState(PlatformPriceRequestProgress.InProgress, PlatformPriceItemOutcome.Failed, 1));
        _clock.UtcNow = PlatformCommandTestKit.Start.AddMinutes(8);

        var again = await Price(262m, key: "after");

        Assert.Equal(PlatformCommandAnswer.PreviousRequestUnresolved, again.Answer);
        Assert.Equal(1, _shop.Writes);
        Assert.Equal(PlatformCommandStatus.Unknown, Assert.Single(Commands()).Status);
    }

    [Fact]
    public async Task ARequestTheProviderFinishedAfterTheWindow_LetsANewPriceBeWritten_AndIsVerified()
    {
        var ended = await EndWindowInProgressAsync();
        _shop.ReportsInProgress = 0;
        _clock.UtcNow = PlatformCommandTestKit.Start.AddMinutes(8);

        var again = await Price(262m, key: "after");

        Assert.Equal(PlatformCommandAnswer.CommandRecorded, again.Answer);
        Assert.Equal(PlatformCommandStatus.Unknown, again.Command!.Status);
        Assert.Equal(2, _shop.Writes);
        Assert.Equal("262.00", _shop.Calls.Last(c => c.Kind == "price-write").Status);
        // The report showed the first item applied and the fresh read after it showed 261.00: the first is verified.
        var first = Commands().Single(c => c.Id == ended.Id);
        Assert.Equal((PlatformCommandStatus.Verified, (decimal?)261m), (first.Status, first.ReadBackPrice));
    }

    [Fact]
    public async Task ARequestTheProviderRefusedAfterTheWindow_IsRecordedFailed_AndTheNewPriceIsWritten()
    {
        var ended = await EndWindowInProgressAsync();
        _shop.ReportsInProgress = 0;
        _shop.ItemFails = true;
        _clock.UtcNow = PlatformCommandTestKit.Start.AddMinutes(8);

        var again = await Price(262m, key: "after");

        Assert.Equal(PlatformCommandAnswer.CommandRecorded, again.Answer);
        Assert.Equal(2, _shop.Writes);
        var first = Commands().Single(c => c.Id == ended.Id);
        Assert.Equal((PlatformCommandStatus.Failed, PlatformCommandOutcomes.ItemRejected), (first.Status, first.Outcome));
    }

    [Theory]
    [InlineData("gone", PlatformCommandAnswer.PreviousRequestNeedsReview)]
    [InlineData("server-error", PlatformCommandAnswer.PreviousRequestUnresolved)]
    [InlineData("throttled", PlatformCommandAnswer.PreviousRequestUnresolved)]
    [InlineData("unrecognized", PlatformCommandAnswer.PreviousRequestUnresolved)]
    public async Task AReportThatCannotTellTheResult_BlocksANewPrice(string report, PlatformCommandAnswer expected)
    {
        await EndWindowInProgressAsync();
        _shop.OnReport = report switch
        {
            "gone" => () => PlatformCallResult<PlatformPriceRequestState>.Failed(PlatformCallOutcome.Rejected, PlatformCallFailure.Status, 404),
            "server-error" => () => PlatformCallResult<PlatformPriceRequestState>.Failed(ServerError),
            "throttled" => () => PlatformCallResult<PlatformPriceRequestState>.Failed(Throttled),
            _ => () => PlatformCallResult<PlatformPriceRequestState>.Success(
                new PlatformPriceRequestState(PlatformPriceRequestProgress.Unknown, PlatformPriceItemOutcome.Unknown, 0))
        };
        _clock.UtcNow = PlatformCommandTestKit.Start.AddHours(5);

        var again = await Price(262m, key: "after");

        Assert.Equal(expected, again.Answer);
        Assert.Equal(1, _shop.Writes);
        Assert.Single(Commands());
    }

    [Fact]
    public async Task AnEarlierWriteWithoutARequestId_NeedsReview_AndNoReportIsReadAndNothingIsSent()
    {
        _shop.OnSubmit = () => new PlatformPriceSubmission(TimedOut, null);
        var first = await Price(261m, key: "first");
        _shop.OnSubmit = null;
        _clock.Advance(TimeSpan.FromMinutes(10));

        var again = await Price(262m, key: "second");

        Assert.Equal(PlatformCommandAnswer.PreviousRequestNeedsReview, again.Answer);
        Assert.Equal(first.Command!.Id, again.Command!.Id);
        Assert.False(again.Command.HasProviderRequest);
        Assert.Equal(1, _shop.Writes);
        Assert.DoesNotContain(_shop.Calls, c => c.Kind == "price-report");
    }

    [Fact]
    public async Task AStoppedRequestThatMayHaveSent_NeedsReview()
    {
        // A request that stopped while Sending, before its result was recorded, and that no Worker has taken over.
        await Price(261m, key: "first");
        UpdateCommand(c =>
        {
            c.Status = PlatformCommandStatus.Sending;
            c.ProviderRequestId = null;
            c.UnknownAt = null;
            c.NextReadAt = null;
            c.Outcome = null;
        });
        _clock.Advance(TimeSpan.FromMinutes(10));

        var again = await Price(262m, key: "second");

        Assert.Equal(PlatformCommandAnswer.PreviousRequestNeedsReview, again.Answer);
        Assert.Equal(1, _shop.Writes);
    }

    /// <summary>One accepted write whose request the provider keeps reporting in progress until the window ends.</summary>
    private async Task<PlatformCommand> EndWindowInProgressAsync()
    {
        await Price(261m, key: "first");
        _shop.ReportsInProgress = int.MaxValue;
        await using var worker = Worker();
        foreach (var offset in new[] { 15, 45, 120, 300 })
        {
            _clock.UtcNow = PlatformCommandTestKit.Start.AddSeconds(offset);
            await worker.RunRoundAsync(Ct);
        }

        var ended = Assert.Single(Commands());
        Assert.Equal((PlatformCommandStatus.Unknown, 4, (DateTime?)null), (ended.Status, ended.VerificationAttempts, ended.NextReadAt));
        Assert.Equal(1, _shop.Writes);
        return ended;
    }

    // ---- Verification by the Worker ------------------------------------------------------------------------------------

    [Fact]
    public async Task TheFirstWorkerRead_VerifiesAQueuedWriteThatTheMenuAlreadyShows()
    {
        await Price(261m);
        await using var worker = Worker();
        _clock.Advance(TimeSpan.FromSeconds(15));

        await worker.RunRoundAsync(Ct);

        var command = Assert.Single(Commands());
        Assert.Equal(PlatformCommandStatus.Verified, command.Status);
        Assert.Equal(PlatformCommandOutcomes.Verified, command.Outcome);
        Assert.Equal((261m, _clock.UtcNow, 1, (DateTime?)null), (command.ReadBackPrice, command.ReadBackAt, command.VerificationAttempts, command.NextReadAt));
        // The Worker's branch observation adds the store's row; the price row is the product's own.
        var state = Assert.Single(States(), s => s.TargetKind == PlatformTargetKind.ProductPrice);
        Assert.Equal((261m, PlatformTargetReconciliation.InSync), (state.ObservedPrice, state.Reconciliation));
        // The report is read first, then the menu; nothing is written.
        Assert.Equal(["price-report", "menu-read"], _shop.Calls.Skip(2).Select(c => c.Kind));
        Assert.Equal(1, _shop.Writes);
    }

    [Fact]
    public async Task AMenuThatShowsThePriceLate_IsVerifiedByALaterRead_NotBeforeIt()
    {
        await Price(261m);
        _shop.MenuLagReads = 1;
        await using var worker = Worker();

        _clock.Advance(TimeSpan.FromSeconds(15));
        await worker.RunRoundAsync(Ct);
        var afterFirst = Assert.Single(Commands());
        Assert.Equal(PlatformCommandStatus.Unknown, afterFirst.Status);
        Assert.Equal((260m, 1), (afterFirst.ReadBackPrice, afterFirst.VerificationAttempts));
        Assert.Equal(afterFirst.UnknownAt!.Value.AddSeconds(45), afterFirst.NextReadAt);

        _clock.Advance(TimeSpan.FromSeconds(30));
        await worker.RunRoundAsync(Ct);

        var verified = Assert.Single(Commands());
        Assert.Equal((PlatformCommandStatus.Verified, 261m, 2), (verified.Status, verified.ReadBackPrice, verified.VerificationAttempts));
        Assert.Equal(1, _shop.Writes);
    }

    [Fact]
    public async Task AReportStillInProgress_ReadsNoMenu_AndCountsAnAttempt()
    {
        await Price(261m);
        _shop.ReportsInProgress = 1;
        await using var worker = Worker();

        _clock.Advance(TimeSpan.FromSeconds(15));
        await worker.RunRoundAsync(Ct);

        var command = Assert.Single(Commands());
        Assert.Equal((PlatformCommandStatus.Unknown, 1), (command.Status, command.VerificationAttempts));
        Assert.Equal(["price-report"], _shop.Calls.Skip(2).Select(c => c.Kind));

        _clock.Advance(TimeSpan.FromSeconds(30));
        await worker.RunRoundAsync(Ct);
        Assert.Equal(PlatformCommandStatus.Verified, Assert.Single(Commands()).Status);
    }

    [Fact]
    public async Task AMenuThatShowsThePriceWithoutASuccessfulItem_IsNotVerified()
    {
        await Price(261m);
        _shop.ApplyOnSubmit = true;
        _shop.Prices[("STORE-1", Product)] = 261m;
        _shop.ReportsInProgress = int.MaxValue;
        await using var worker = Worker();

        _clock.Advance(TimeSpan.FromSeconds(15));
        await worker.RunRoundAsync(Ct);

        Assert.Equal(PlatformCommandStatus.Unknown, Assert.Single(Commands()).Status);
    }

    [Fact]
    public async Task AnItemTheProviderReportsFailed_IsRejected_WithoutAMenuRead()
    {
        await Price(261m);
        _shop.ItemFails = true;
        await using var worker = Worker();
        _clock.Advance(TimeSpan.FromSeconds(15));

        await worker.RunRoundAsync(Ct);

        var command = Assert.Single(Commands());
        Assert.Equal((PlatformCommandStatus.Failed, PlatformCommandOutcomes.ItemRejected), (command.Status, command.Outcome));
        Assert.Equal("PlatformCommand.Verify.Request.ItemFailed", command.LastError);
        Assert.Null(command.NextReadAt);
        Assert.Equal(["price-report"], _shop.Calls.Skip(2).Select(c => c.Kind));
        Assert.Equal(PlatformTargetReconciliation.Failed, Assert.Single(States(), s => s.TargetKind == PlatformTargetKind.ProductPrice).Reconciliation);
    }

    [Theory]
    [InlineData(400, PlatformCallOutcome.Rejected, "PlatformCommand.Rejected")]
    [InlineData(401, PlatformCallOutcome.AuthFailed, "PlatformCommand.AuthFailed")]
    [InlineData(429, PlatformCallOutcome.Throttled, "PlatformCommand.Throttled")]
    public async Task AWriteTheProviderRefuses_IsFailed_AtOnce(int status, PlatformCallOutcome outcome, string expected)
    {
        _shop.OnSubmit = () => new PlatformPriceSubmission(PlatformCallResult.Failed(outcome, PlatformCallFailure.Status, status), null);

        var result = await Price(261m);

        Assert.Equal(PlatformCommandStatus.Failed, result.Command!.Status);
        var command = Assert.Single(Commands());
        Assert.Equal((expected, status, (DateTime?)null, (string?)null), (command.Outcome, command.ProviderStatusCode, command.NextReadAt, command.ProviderRequestId));
        Assert.Single(IntegrationErrors());
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("server-error")]
    [InlineData("conflict")]
    [InlineData("accepted-without-id")]
    [InlineData("exception")]
    public async Task AWriteWithoutARequestId_StaysUncertain_IsNeverRead_AndIsNotResent(string answer)
    {
        _shop.OnSubmit = answer switch
        {
            "timeout" => () => new PlatformPriceSubmission(TimedOut, null),
            "server-error" => () => new PlatformPriceSubmission(ServerError, null),
            "conflict" => () => new PlatformPriceSubmission(Conflict, null),
            "accepted-without-id" => () => new PlatformPriceSubmission(Ok, null),
            _ => () => throw new HttpRequestException("connection reset")
        };

        var result = await Price(261m);

        Assert.True(result.IsResultUncertain);
        Assert.False(result.Command!.HasProviderRequest);
        var command = Assert.Single(Commands());
        Assert.Equal((PlatformCommandStatus.Unknown, (string?)null, (DateTime?)null), (command.Status, command.ProviderRequestId, command.NextReadAt));
        Assert.Single(IntegrationErrors());
        Assert.False(PlatformCommandWindow.AwaitsVerification(command.Status, command.NextReadAt, _clock.UtcNow));

        await using var worker = Worker();
        _clock.Advance(TimeSpan.FromMinutes(10));
        await worker.RunRoundAsync(Ct);

        Assert.Equal(1, _shop.Writes);
        Assert.Equal(1, _shop.Calls.Count(c => c.Kind == "menu-read"));
        Assert.DoesNotContain(_shop.Calls, c => c.Kind == "price-report");
        var after = Assert.Single(Commands());
        Assert.Equal((PlatformCommandStatus.Unknown, 0), (after.Status, after.VerificationAttempts));
    }

    [Fact]
    public async Task ARequestThatStoppedAfterSending_IsTakenOver_AndEndsUncertainWithoutARead()
    {
        // A request that stopped while Sending: the write may have left, its request id was never recorded.
        _databases.Seed(Tenant, db =>
        {
            db.PlatformTargetStates.Add(new PlatformTargetState
            {
                ConnectionId = _connectionId,
                TargetKind = PlatformTargetKind.ProductPrice,
                ProviderTargetId = Product,
                StoreIdSnapshot = "STORE-1",
                DesiredPrice = 261m,
                DesiredVersion = 1,
                DesiredByUserId = User,
                DesiredAt = _clock.UtcNow,
                Reconciliation = PlatformTargetReconciliation.Pending,
                CreatedAt = _clock.UtcNow,
                UpdatedAt = _clock.UtcNow
            });
            db.PlatformCommands.Add(new PlatformCommand
            {
                ConnectionId = _connectionId,
                TargetKind = PlatformTargetKind.ProductPrice,
                ProviderTargetId = Product,
                TargetPrice = 261m,
                DesiredVersion = 1,
                IdempotencyKey = "stopped",
                StoreIdSnapshot = "STORE-1",
                SupplierIdSnapshot = "SUPPLIER-1",
                Status = PlatformCommandStatus.Sending,
                RequestedByUserId = User,
                CreatedAt = _clock.UtcNow,
                UpdatedAt = _clock.UtcNow
            });
        });
        await using var worker = Worker();
        _clock.Advance(TimeSpan.FromMinutes(3));

        await worker.RunRoundAsync(Ct);

        var command = Assert.Single(Commands());
        Assert.Equal((PlatformCommandStatus.Unknown, 1, (DateTime?)null), (command.Status, command.VerificationAttempts, command.NextReadAt));
        Assert.Empty(_shop.Calls);
    }

    [Fact]
    public async Task AWorkerRestart_ContinuesWithTheStoredRequestId()
    {
        await Price(261m);
        var requestId = Assert.Single(Commands()).ProviderRequestId;
        _shop.ReportsInProgress = 1;

        await using (var first = Worker())
        {
            _clock.Advance(TimeSpan.FromSeconds(15));
            await first.RunRoundAsync(Ct);
        }

        Assert.Equal((PlatformCommandStatus.Unknown, 1), (Assert.Single(Commands()).Status, Assert.Single(Commands()).VerificationAttempts));

        // The Worker was stopped past two due reads; a new process takes the overdue read up from the database.
        _clock.Advance(TimeSpan.FromMinutes(3));
        await using var second = Worker();
        await second.RunRoundAsync(Ct);

        var command = Assert.Single(Commands());
        Assert.Equal((PlatformCommandStatus.Verified, 2), (command.Status, command.VerificationAttempts));
        Assert.All(_shop.Calls.Where(c => c.Kind == "price-report"), c => Assert.Equal(requestId, c.Status));
        Assert.Equal(1, _shop.Writes);
    }

    [Fact]
    public async Task AWorkerThatStoppedDuringARead_LeavesTheAttemptForTheNextProcess()
    {
        await Price(261m);
        _clock.Advance(TimeSpan.FromSeconds(15));
        // A Worker claimed the read and stopped before recording it.
        var claim = _clock.UtcNow.AddMinutes(2);
        UpdateCommand(c => c.LockedUntil = claim);

        await using (var blocked = Worker())
            await blocked.RunRoundAsync(Ct);
        Assert.Equal(0, Assert.Single(Commands()).VerificationAttempts);

        _clock.UtcNow = claim.AddSeconds(1);
        await using var next = Worker();
        await next.RunRoundAsync(Ct);

        Assert.Equal(PlatformCommandStatus.Verified, Assert.Single(Commands()).Status);
    }

    [Fact]
    public async Task AConnectionWhoseStoreChanged_CancelsThePriceCommand_WithoutARead()
    {
        await Price(261m);
        UpdateConnection(c => c.StoreId = "STORE-2");
        await using var worker = Worker();
        _clock.Advance(TimeSpan.FromSeconds(15));

        await worker.RunRoundAsync(Ct);

        var command = Assert.Single(Commands());
        Assert.Equal((PlatformCommandStatus.Cancelled, PlatformCommandOutcomes.StoreChanged), (command.Status, command.Outcome));
        Assert.DoesNotContain(_shop.Calls, c => c.Kind == "price-report");
    }

    // ---- The sale status flow keeps working beside a price command ------------------------------------------------------

    [Fact]
    public async Task ASaleStatusCommand_OfTheSameProduct_NeitherSupersedesNorIsBlockedByAPriceCommand()
    {
        var price = await Price(261m, key: "price");
        _shop.SetStatus("STORE-1", Product, PlatformSaleStatus.Active);

        var status = await Service().SetProductSaleStatusAsync(
            new PlatformProductCommandRequest(Tenant, _connectionId, User, Product, PlatformTargetStatus.Passive, "status"),
            Ct);

        Assert.Equal(PlatformCommandStatus.Verified, status.Command!.Status);
        var priceCommand = Commands().Single(c => c.Id == price.Command!.Id);
        Assert.Equal(PlatformCommandStatus.Unknown, priceCommand.Status);
        Assert.NotNull(priceCommand.NextReadAt);
        Assert.Equal(2, States().Count);

        // And the other way round: a new price leaves the verified status command and its row alone.
        await using var worker = Worker();
        _clock.Advance(TimeSpan.FromSeconds(15));
        await worker.RunRoundAsync(Ct);
        Assert.Equal(PlatformCommandStatus.Verified, Commands().Single(c => c.Id == price.Command!.Id).Status);
        var statusRow = States().Single(s => s.TargetKind == PlatformTargetKind.Product);
        Assert.Equal((PlatformTargetStatus.Passive, (decimal?)null, PlatformTargetReconciliation.InSync), (statusRow.DesiredStatus, statusRow.DesiredPrice, statusRow.Reconciliation));
    }

    [Fact]
    public async Task APriceCommand_IsNotShownAsTheProductsSaleStatusRequest()
    {
        await Price(261m);
        var menuQuery = new PlatformMenuQuery(
            Gate(enabled: true, [Tenant], [Tenant]),
            _databases,
            [_shop],
            new PlatformTargetObservationRecorder(_databases, _clock, NullLogger<PlatformTargetObservationRecorder>.Instance),
            new PassthroughSecrets(),
            new PlatformMenuReadCache(_clock),
            _clock,
            NullLogger<PlatformMenuQuery>.Instance);

        var stored = await menuQuery.ReadStoredProductAsync(new PlatformStoredProductRequest(Tenant, _connectionId, Product), Ct);

        Assert.Equal(PlatformMenuReadAnswer.Read, stored.Answer);
        Assert.Null(stored.Observed);
        Assert.Null(stored.Request!.LatestCommand);
        Assert.Null(stored.Request.DesiredStatus);
    }

    // ---- Helpers --------------------------------------------------------------------------------------------------------

    private Task<PlatformPriceCommandResult> Price(decimal price, string key = "key-1", string productId = Product) =>
        Service().SetProductPriceAsync(Request(price, key, productId), Ct);

    private PlatformProductPriceCommandRequest Request(decimal price, string key, string productId = Product) =>
        new(Tenant, _connectionId, User, productId, price, key);

    private PlatformCommandService Service(IPlatformManagementGate? gate = null) =>
        new(
            gate ?? Gate(enabled: true, [Tenant], [Tenant]),
            _databases,
            [_store],
            [_shop],
            new PassthroughSecrets(),
            _clock,
            NullLogger<PlatformCommandService>.Instance,
            [_shop]);

    private WorkerProcess Worker() =>
        WorkerProcess.Create(_databases, Gate(enabled: true, [Tenant], [Tenant]), _clock, [_store], [_shop], [_shop]);

    private List<string> AllCalls() =>
        _store.Calls.Select(c => c.Kind).Concat(_shop.Calls.Select(c => c.Kind)).ToList();

    private List<PlatformCommand> Commands()
    {
        using var db = _databases.Open(Tenant);
        return db.PlatformCommands.AsNoTracking().OrderBy(c => c.CreatedAt).ToList();
    }

    private List<PlatformTargetState> States()
    {
        using var db = _databases.Open(Tenant);
        return db.PlatformTargetStates.AsNoTracking().ToList();
    }

    private List<IntegrationError> IntegrationErrors()
    {
        using var db = _databases.Open(Tenant);
        return db.IntegrationErrors.AsNoTracking().ToList();
    }

    private void UpdateConnection(Action<PlatformConnection> change)
    {
        using var db = _databases.Open(Tenant);
        var connection = db.PlatformConnections.Single(c => c.Id == _connectionId);
        change(connection);
        db.SaveChanges();
    }

    private void UpdateCommand(Action<PlatformCommand> change)
    {
        using var db = _databases.Open(Tenant);
        change(db.PlatformCommands.Single());
        db.SaveChanges();
    }
}

/// <summary>
/// A scripted Trendyol GO-like menu and price provider (WAS-295). A price write is accepted with a new request id and
/// queued; reading its report applies it (after <see cref="ReportsInProgress"/> reports in progress), and the menu shows
/// the new price after <see cref="MenuLagReads"/> more menu reads. Every request that would reach the provider is
/// counted; nothing leaves the process.
/// </summary>
internal sealed class QueuedPriceShop : IPlatformMenuClient, IPlatformProductPriceClient
{
    private readonly ConcurrentQueue<ProviderCall> _calls = new();
    private readonly ConcurrentDictionary<(string Store, string Product), PlatformSaleStatus> _statuses = new();
    private readonly ConcurrentDictionary<string, (string Store, string Product, decimal Price)> _requests = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private TaskCompletionSource _written = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _reportsSeen;
    private int _menuLag = -1;
    private (string Store, string Product, decimal Price)? _applying;
    private int _requestNumber;

    public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;

    public ConcurrentDictionary<(string Store, string Product), decimal?> Prices { get; } = new();

    /// <summary>The names the menu shows, by product id; a product without one shows its id.</summary>
    public ConcurrentDictionary<string, string> Names { get; } = new(StringComparer.Ordinal);

    /// <summary>The menu's sections; none lists every product outside a section.</summary>
    public List<PlatformMenuSection> Sections { get; } = [];

    public int ReportsInProgress { get; set; }

    public int MenuLagReads { get; set; }

    public bool ItemFails { get; set; }

    public bool ApplyOnSubmit { get; set; }

    public bool HoldWrites { get; set; }

    public string? LastRequestId { get; private set; }

    public Func<PlatformPriceSubmission>? OnSubmit { get; set; }

    public Func<PlatformCallResult<PlatformMenu>>? OnRead { get; set; }

    public Func<PlatformCallResult<PlatformPriceRequestState>>? OnReport { get; set; }

    public IReadOnlyList<ProviderCall> Calls => [.. _calls];

    public int Writes => Calls.Count(c => c.Kind == "price-write");

    public void Add(string store, string product, decimal price)
    {
        Prices[(store, product)] = price;
        _statuses[(store, product)] = PlatformSaleStatus.Active;
    }

    public void SetStatus(string store, string product, PlatformSaleStatus status) => _statuses[(store, product)] = status;

    public Task WaitForWriteAsync(CancellationToken ct) => _written.Task.WaitAsync(ct);

    public void Release() => _release.TrySetResult();

    public Task<PlatformCallResult<PlatformMenu>> ReadMenuAsync(ProviderConnectionContext connection, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _calls.Enqueue(new ProviderCall("menu-read", connection.ConnectionId, connection.StoreId, null, null, ct.CanBeCanceled));
        if (OnRead is not null)
            return Task.FromResult(OnRead());

        lock (_gate)
        {
            if (_applying is { } pending)
            {
                if (_menuLag <= 0)
                {
                    Prices[(pending.Store, pending.Product)] = pending.Price;
                    _applying = null;
                }
                else
                {
                    _menuLag--;
                }
            }
        }

        var products = Prices
            .Where(p => p.Key.Store == connection.StoreId)
            .OrderBy(p => p.Key.Product, StringComparer.Ordinal)
            .Select(p => new PlatformMenuProduct(p.Key.Product, Names.GetValueOrDefault(p.Key.Product, p.Key.Product), _statuses.GetValueOrDefault(p.Key), [], [], Price: p.Value))
            .ToList();
        return Task.FromResult(PlatformCallResult<PlatformMenu>.Success(new PlatformMenu([.. Sections], products, [], [])));
    }

    public Task<PlatformCallResult> SetProductSaleStatusAsync(ProviderConnectionContext connection, string productId, PlatformSaleStatus status, CancellationToken ct)
    {
        _calls.Enqueue(new ProviderCall("product-write", connection.ConnectionId, connection.StoreId, productId, status.ToString(), ct.CanBeCanceled));
        _statuses[(connection.StoreId, productId)] = status;
        return Task.FromResult(PlatformCommandTestKit.Ok);
    }

    public async Task<PlatformPriceSubmission> SubmitProductPriceAsync(ProviderConnectionContext connection, string productId, decimal price, CancellationToken ct)
    {
        _calls.Enqueue(new ProviderCall(
            "price-write",
            connection.ConnectionId,
            connection.StoreId,
            productId,
            price.ToString("F2", System.Globalization.CultureInfo.InvariantCulture),
            ct.CanBeCanceled));
        if (HoldWrites)
        {
            _written.TrySetResult();
            await _release.Task.ConfigureAwait(false);
        }

        if (OnSubmit is not null)
            return OnSubmit();

        var requestId = $"batch-{Interlocked.Increment(ref _requestNumber)}";
        _requests[requestId] = (connection.StoreId, productId, price);
        LastRequestId = requestId;
        if (ApplyOnSubmit)
            Prices[(connection.StoreId, productId)] = price;
        return new PlatformPriceSubmission(PlatformCommandTestKit.Ok, requestId);
    }

    public Task<PlatformCallResult<PlatformPriceRequestState>> ReadPriceRequestAsync(
        ProviderConnectionContext connection,
        string requestId,
        string productId,
        CancellationToken ct)
    {
        // The request id travels in the Status column of the recorded call, so a test can check which one was read.
        _calls.Enqueue(new ProviderCall("price-report", connection.ConnectionId, connection.StoreId, productId, requestId, ct.CanBeCanceled));
        if (OnReport is not null)
            return Task.FromResult(OnReport());

        if (!_requests.TryGetValue(requestId, out var request) || request.Store != connection.StoreId)
            return Task.FromResult(PlatformCallResult<PlatformPriceRequestState>.Failed(PlatformCallOutcome.Rejected, PlatformCallFailure.Status, 404));

        if (Interlocked.Increment(ref _reportsSeen) <= ReportsInProgress)
            return Task.FromResult(PlatformCallResult<PlatformPriceRequestState>.Success(
                new PlatformPriceRequestState(PlatformPriceRequestProgress.InProgress, PlatformPriceItemOutcome.Missing, 0)));

        if (ItemFails)
            return Task.FromResult(PlatformCallResult<PlatformPriceRequestState>.Success(
                new PlatformPriceRequestState(PlatformPriceRequestProgress.Completed, PlatformPriceItemOutcome.Failed, 1)));

        lock (_gate)
        {
            if (_applying is null && Prices.GetValueOrDefault((request.Store, request.Product)) != request.Price)
            {
                _applying = request;
                _menuLag = MenuLagReads;
            }
        }

        return Task.FromResult(PlatformCallResult<PlatformPriceRequestState>.Success(
            new PlatformPriceRequestState(PlatformPriceRequestProgress.Completed, PlatformPriceItemOutcome.Succeeded, 0)));
    }
}
