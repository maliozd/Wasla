using Wasla.Application.Abstractions.Admin;
using Wasla.Application.PlatformConnections.Yemeksepeti;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;

namespace Wasla.UnitTests.Admin;

/// <summary>What the Admin menu and overview count as waiting for the team, and since when.</summary>
public sealed class CentralAdminWaitingWorkServiceTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 27, 18, 0, 0, DateTimeKind.Utc);

    private readonly CentralTestDatabase _central = new();
    private readonly Guid _tenant;

    public CentralAdminWaitingWorkServiceTests() => _tenant = _central.AddTenant("a").Id;

    public void Dispose() => _central.Dispose();

    [Fact]
    public async Task NothingWaits_InAnEmptyCentralDatabase()
    {
        var work = await ReadAsync();

        Assert.Equal(new CentralAdminWaitingWork(WaitingWorkItem.None, WaitingWorkItem.None, WaitingWorkItem.None, WaitingWorkItem.None, WaitingWorkItem.None), work);
    }

    [Fact]
    public async Task Registrations_CountThePaidOnesWithoutATenant_FromTheirPayment()
    {
        _central.AddRegistration("old", PendingRegistrationStatus.PaymentSucceeded, paymentSucceededAt: Now.AddDays(-9));
        _central.AddRegistration("new", PendingRegistrationStatus.PaymentSucceeded, paymentSucceededAt: Now.AddHours(-1));
        _central.AddRegistration("linked", PendingRegistrationStatus.PaymentSucceeded, _tenant, paymentSucceededAt: Now.AddDays(-20));
        _central.AddRegistration("unpaid", PendingRegistrationStatus.AwaitingPayment);
        _central.AddRegistration("done", PendingRegistrationStatus.Provisioned, _tenant);

        Assert.Equal(new WaitingWorkItem(2, Now.AddDays(-9)), (await ReadAsync()).Registrations);
    }

    [Fact]
    public async Task YemeksepetiSetups_CountOnlyThoseWhoseNextStepIsTheOperators()
    {
        AddSetup(YemeksepetiLinkStatus.Requested, requestedAt: Now.AddHours(-5));
        AddSetup(YemeksepetiLinkStatus.Problem, YemeksepetiLinkProblem.FirstOrderNotRouted, requestedAt: Now.AddDays(-30), problemAt: Now.AddHours(-7));
        // Waiting for the restaurant, for Yemeksepeti, for an order; finished; removed.
        AddSetup(YemeksepetiLinkStatus.Problem, YemeksepetiLinkProblem.RestaurantNotFound, requestedAt: Now.AddDays(-30), problemAt: Now.AddDays(-10));
        AddSetup(YemeksepetiLinkStatus.SentToProvider, requestedAt: Now.AddDays(-10));
        AddSetup(YemeksepetiLinkStatus.AwaitingFirstOrder, requestedAt: Now.AddDays(-10));
        AddSetup(YemeksepetiLinkStatus.Connected, requestedAt: Now.AddDays(-10));
        AddSetup(YemeksepetiLinkStatus.Requested, requestedAt: Now.AddDays(-10), retired: true);

        Assert.Equal(new WaitingWorkItem(2, Now.AddHours(-7)), (await ReadAsync()).YemeksepetiSetups);
    }

    [Fact]
    public async Task YemeksepetiSetups_FollowTheRule_ForEveryStatusAndProblem()
    {
        var problems = Enum.GetValues<YemeksepetiLinkProblem>().Cast<YemeksepetiLinkProblem?>().Append(null).ToList();
        var expected = 0;
        foreach (var status in Enum.GetValues<YemeksepetiLinkStatus>())
        foreach (var problem in problems)
        {
            AddSetup(status, problem, requestedAt: Now);
            expected += YemeksepetiLinkRules.WaitsForOperator(status, problem) ? 1 : 0;
        }

        Assert.Equal(expected, (await ReadAsync()).YemeksepetiSetups.Count);
    }

    [Fact]
    public async Task StoreChanges_CountTheOpenOnes()
    {
        AddStoreChange(StoreChangeRequestStatus.Open, Now.AddHours(-3));
        AddStoreChange(StoreChangeRequestStatus.Declined, Now.AddDays(-3));

        Assert.Equal(new WaitingWorkItem(1, Now.AddHours(-3)), (await ReadAsync()).StoreChanges);
    }

    /// <summary>Only a request the team can answer: not one of an inactive business, and not one left open after the right ended.</summary>
    [Fact]
    public async Task OwnChannelRequests_CountTheOpenOnes_OfBusinessesWithTheRight()
    {
        var ended = _central.AddTenant("ended").Id;
        var inactive = _central.AddTenant("inactive", isActive: false).Id;
        await using (var db = _central.CreateContext())
        {
            foreach (var tenant in db.Tenants.Where(t => t.Id == _tenant || t.Id == inactive))
                tenant.HasOwnChannel = true;
            db.OwnChannelRequests.AddRange(
                OwnChannel.OwnChannelTestKit.Request(_tenant, atUtc: Now.AddHours(-2)),
                OwnChannel.OwnChannelTestKit.Request(_tenant, OwnChannelRequestStatus.Declined, Now.AddDays(-9)),
                OwnChannel.OwnChannelTestKit.Request(ended, atUtc: Now.AddDays(-5)),
                OwnChannel.OwnChannelTestKit.Request(inactive, atUtc: Now.AddDays(-5)));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal(new WaitingWorkItem(1, Now.AddHours(-2)), (await ReadAsync()).OwnChannelRequests);
    }

    [Fact]
    public async Task ContactNotifications_CountTheMessagesWhoseEmailDidNotArrive()
    {
        AddMessage(Now.AddMinutes(-40), m => m.MarkNotificationFailed(Now.AddMinutes(-39)));
        AddMessage(Now.AddMinutes(-20), m => m.MarkNotificationNotConfigured(Now.AddMinutes(-20)));
        AddMessage(Now.AddDays(-2), m => m.MarkNotificationSent(Now.AddDays(-2)));

        Assert.Equal(new WaitingWorkItem(2, Now.AddMinutes(-40)), (await ReadAsync()).ContactNotifications);
    }

    [Fact]
    public async Task OneRequest_ReadsTheFiveCountsOnce()
    {
        await using var db = _central.CreateContext(counted: true);
        var service = new CentralAdminWaitingWorkService(db, new CentralAdminTenantOperationsServiceTests.FixedTime(Now));

        var first = await service.GetAsync(TestContext.Current.CancellationToken);
        Assert.Same(first, await service.GetAsync(TestContext.Current.CancellationToken));

        Assert.Equal(5, _central.Counter.Count);
        Assert.All(_central.Counter.Commands, sql => Assert.Contains(CentralAdminWaitingWorkService.QueryTag, sql, StringComparison.Ordinal));
    }

    private async Task<CentralAdminWaitingWork> ReadAsync()
    {
        await using var db = _central.CreateContext();
        return await new CentralAdminWaitingWorkService(db, new CentralAdminTenantOperationsServiceTests.FixedTime(Now)).GetAsync(TestContext.Current.CancellationToken);
    }

    private void AddSetup(YemeksepetiLinkStatus status, YemeksepetiLinkProblem? problem = null, DateTime requestedAt = default, DateTime? problemAt = null, bool retired = false)
    {
        using var db = _central.CreateContext();
        db.YemeksepetiRestaurantLinks.Add(new YemeksepetiRestaurantLink
        {
            Id = Guid.NewGuid(),
            // One open setup per tenant.
            TenantId = Guid.NewGuid(),
            RemoteId = "wasla-" + Guid.NewGuid().ToString("N")[..12],
            RestaurantReference = "ab12",
            VendorCode = "ab12",
            Status = status,
            Problem = problem,
            RequestedAtUtc = requestedAt,
            ProblemAtUtc = problemAt,
            RetiredAtUtc = retired ? Now : null,
            UpdatedAtUtc = Now
        });
        db.SaveChanges();
    }

    private void AddStoreChange(StoreChangeRequestStatus status, DateTime requestedAt)
    {
        using var db = _central.CreateContext();
        db.StoreChangeRequests.Add(new StoreChangeRequest
        {
            Id = Guid.NewGuid(),
            TenantId = _tenant,
            Platform = FoodPlatform.TrendyolYemek,
            ConnectionId = Guid.NewGuid(),
            CurrentStoreId = "1",
            RequestedStoreId = "2",
            Reason = "Taşındık",
            Status = status,
            RequestedAtUtc = requestedAt,
            UpdatedAtUtc = requestedAt
        });
        db.SaveChanges();
    }

    private void AddMessage(DateTime receivedAt, Action<ContactMessage> outcome)
    {
        using var db = _central.CreateContext();
        var message = ContactMessage.Create("Sender", "Restaurant", "sender@example.test", null, ContactTopic.Other, "Question", "tr-TR", true, receivedAt);
        outcome(message);
        db.ContactMessages.Add(message);
        db.SaveChanges();
    }
}
