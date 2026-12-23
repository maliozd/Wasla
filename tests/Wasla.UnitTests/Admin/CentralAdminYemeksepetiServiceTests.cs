using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Admin;
using Wasla.Application.PlatformConnections.Yemeksepeti;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;

namespace Wasla.UnitTests.Admin;

/// <summary>
/// The operator's Yemeksepeti steps in Central Admin (WAS-328) over a SQLite CentralDb: each step only from the states
/// <see cref="YemeksepetiLinkRules"/> allows, one winner when two operators act at once, and the general list of orders for
/// unknown Remote IDs with a hint by restaurant code. Synthetic values only; SQLite does not prove SQL Server locking.
/// </summary>
public sealed class CentralAdminYemeksepetiServiceTests : IDisposable
{
    private readonly CentralTestDatabase _central = new();
    private readonly Guid _tenantId;

    public CentralAdminYemeksepetiServiceTests() => _tenantId = _central.AddTenant("ornek-lokanta", name: "Örnek Lokanta").Id;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _central.Dispose();

    public static TheoryData<YemeksepetiLinkStatus> AllStatuses => new(Enum.GetValues<YemeksepetiLinkStatus>());

    [Theory]
    [MemberData(nameof(AllStatuses))]
    public async Task MarkSent_MovesToSentToProvider_OnlyFromTheStatesTheRulesAllow(YemeksepetiLinkStatus status)
    {
        var id = AddSetup(status, mapped: true);

        var result = await Service().MarkSentAsync(id, Ct);

        var setup = Setup(id);
        if (YemeksepetiLinkRules.MayMarkSent(status))
        {
            Assert.Equal(AdminYemeksepetiActionResult.Done, result);
            Assert.Equal(YemeksepetiLinkStatus.SentToProvider, setup.Status);
            Assert.NotNull(setup.SentAtUtc);
            // Sent again means mapped again: an earlier mapping no longer counts.
            Assert.Null(setup.MappedAtUtc);
            Assert.Null(setup.Problem);
        }
        else
        {
            Assert.Equal(AdminYemeksepetiActionResult.NotAllowed, result);
            Assert.Equal(status, setup.Status);
        }
    }

    [Theory]
    [MemberData(nameof(AllStatuses))]
    public async Task MarkMapped_AwaitsTheFirstOrder_OnlyFromTheStatesTheRulesAllow(YemeksepetiLinkStatus status)
    {
        var id = AddSetup(status, mapped: false);

        var result = await Service().MarkMappedAsync(id, Ct);

        var setup = Setup(id);
        if (YemeksepetiLinkRules.MayMarkMapped(status))
        {
            Assert.Equal(AdminYemeksepetiActionResult.Done, result);
            Assert.Equal(YemeksepetiLinkStatus.AwaitingFirstOrder, setup.Status);
            Assert.NotNull(setup.MappedAtUtc);
            Assert.NotNull(setup.SentAtUtc);
        }
        else
        {
            Assert.Equal(AdminYemeksepetiActionResult.NotAllowed, result);
            Assert.Equal(status, setup.Status);
        }
    }

    [Theory]
    [MemberData(nameof(AllStatuses))]
    public async Task ReportProblem_RecordsTheProblemOfTheCurrentStep(YemeksepetiLinkStatus status)
    {
        var id = AddSetup(status, mapped: status == YemeksepetiLinkStatus.AwaitingFirstOrder);

        var result = await Service().ReportProblemAsync(id, Ct);

        var setup = Setup(id);
        if (YemeksepetiLinkRules.MayReportProblem(status))
        {
            Assert.Equal(AdminYemeksepetiActionResult.Done, result);
            Assert.Equal(YemeksepetiLinkStatus.Problem, setup.Status);
            Assert.Equal(YemeksepetiLinkRules.ProblemFor(status), setup.Problem);
            Assert.NotNull(setup.ProblemAtUtc);
        }
        else
        {
            Assert.Equal(AdminYemeksepetiActionResult.NotAllowed, result);
            Assert.Equal(status, setup.Status);
        }
    }

    [Fact]
    public async Task TwoOperatorsMarkingMappedAtOnce_OneWins_TheOtherIsToldItMovedOn()
    {
        var id = AddSetup(YemeksepetiLinkStatus.SentToProvider, mapped: false);

        var first = await Service().MarkMappedAsync(id, Ct);
        var second = await Service().MarkMappedAsync(id, Ct);

        Assert.Equal(AdminYemeksepetiActionResult.Done, first);
        Assert.Equal(AdminYemeksepetiActionResult.NotAllowed, second);
    }

    [Fact]
    public async Task ARetiredOrUnknownSetup_TakesNoStep()
    {
        var retired = AddSetup(YemeksepetiLinkStatus.SentToProvider, mapped: false, retired: true);

        Assert.Equal(AdminYemeksepetiActionResult.NotFound, await Service().MarkMappedAsync(retired, Ct));
        Assert.Equal(AdminYemeksepetiActionResult.NotFound, await Service().MarkSentAsync(Guid.NewGuid(), Ct));
        Assert.Equal(YemeksepetiLinkStatus.SentToProvider, Setup(retired).Status);
    }

    [Fact]
    public async Task TheList_ShowsWhatToSendToYemeksepeti_ThoseWaitingForAnOperatorFirst_AndNoRetiredSetup()
    {
        var connected = AddSetup(YemeksepetiLinkStatus.Connected, mapped: true, remoteId: "wasla-a");
        var other = _central.AddTenant("ikinci", name: "İkinci Lokanta").Id;
        var requested = AddSetup(YemeksepetiLinkStatus.Requested, mapped: false, remoteId: "wasla-b", tenantId: other);
        AddSetup(YemeksepetiLinkStatus.Requested, mapped: false, remoteId: "wasla-c", tenantId: other, retired: true);

        var rows = await Service().ListAsync(Ct);

        Assert.Equal([requested, connected], rows.Select(r => r.Id));
        var row = rows[0];
        Assert.Equal("İkinci Lokanta", row.TenantName);
        Assert.Equal("wasla-b", row.RemoteId);
        Assert.Equal("ab12", row.VendorCode);
        Assert.Equal("TR", row.CountryCode);
        Assert.Equal("Direct", AdminYemeksepetiSetupRow.Flow);
        Assert.Equal(DateTimeKind.Utc, row.RequestedAtUtc.Kind);
    }

    [Fact]
    public async Task UnknownRemoteIdOrders_AreListedNewestFirst_WithTheRestaurantWhoseCodeMatches()
    {
        AddSetup(YemeksepetiLinkStatus.AwaitingFirstOrder, mapped: true, vendorCode: "x7kq");
        await using (var db = _central.CreateContext())
        {
            db.YemeksepetiUnroutedOrders.Add(Unrouted("wasla-typo", "tok-1", "x7kq", new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc)));
            db.YemeksepetiUnroutedOrders.Add(Unrouted("someone-else", "tok-2", "zz99", new DateTime(2026, 12, 21, 13, 0, 0, DateTimeKind.Utc)));
            await db.SaveChangesAsync(Ct);
        }

        var rows = await Service().ListUnroutedOrdersAsync(100, Ct);

        Assert.Equal(["someone-else", "wasla-typo"], rows.Select(r => r.RemoteId));
        Assert.Null(rows[0].PossibleTenantName);
        Assert.Equal("Örnek Lokanta", rows[1].PossibleTenantName);
        Assert.Equal(DateTimeKind.Utc, rows[1].LastReceivedAtUtc.Kind);
    }

    private CentralAdminYemeksepetiService Service() =>
        new(_central.CreateContext(), TimeProvider.System, NullLogger<CentralAdminYemeksepetiService>.Instance);

    private Guid AddSetup(
        YemeksepetiLinkStatus status,
        bool mapped,
        string? remoteId = null,
        Guid? tenantId = null,
        bool retired = false,
        string vendorCode = "ab12")
    {
        using var db = _central.CreateContext();
        var now = DateTime.UtcNow;
        var setup = new YemeksepetiRestaurantLink
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId ?? _tenantId,
            RemoteId = remoteId ?? "wasla-" + Guid.NewGuid().ToString("N")[..8],
            RestaurantReference = "https://www.yemeksepeti.com/restaurant/" + vendorCode + "/ornek-lokanta",
            VendorCode = vendorCode,
            Status = status,
            Problem = status == YemeksepetiLinkStatus.Problem ? YemeksepetiLinkProblem.RestaurantNotFound : null,
            RequestedAtUtc = now,
            SentAtUtc = status == YemeksepetiLinkStatus.Requested ? null : now,
            MappedAtUtc = mapped ? now : null,
            RetiredAtUtc = retired ? now : null,
            UpdatedAtUtc = now
        };
        db.YemeksepetiRestaurantLinks.Add(setup);
        db.SaveChanges();
        return setup.Id;
    }

    private YemeksepetiRestaurantLink Setup(Guid id)
    {
        using var db = _central.CreateContext();
        return db.YemeksepetiRestaurantLinks.AsNoTracking().Single(l => l.Id == id);
    }

    private static YemeksepetiUnroutedOrder Unrouted(string remoteId, string token, string vendorCode, DateTime at) => new()
    {
        Id = Guid.NewGuid(),
        RemoteId = remoteId,
        ExternalOrderId = token,
        OrderCode = "c-" + token,
        VendorCode = vendorCode,
        FirstReceivedAtUtc = at,
        LastReceivedAtUtc = at,
        Attempts = 1
    };
}
