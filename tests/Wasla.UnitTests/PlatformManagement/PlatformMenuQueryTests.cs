using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.PlatformManagement;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Platform;
using static Wasla.UnitTests.PlatformManagement.PlatformCommandTestKit;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-274: the menu screen's read (<see cref="PlatformMenuQuery"/>) over in-memory SQLite tenant databases and a scripted
/// <see cref="IPlatformMenuClient"/>. It checks the gate and the tenant boundary before any provider call, that every
/// shown sale status is a provider read, that a fresh read is recorded through the real
/// <see cref="PlatformTargetObservationRecorder"/> with the time it started, the short cache (scoped to tenant and
/// connection, cleared by every command on the connection, never across a store change), the stored requests loaded with a
/// fixed number of queries for the current store only, the grouping by section, and the warning for the last active 0 TL
/// option of a required choice. WAS-297: a Refresh within the refresh interval gets the last read, reads at the same time
/// share one provider read, and neither holds another tenant's read nor survives a command. Reads that overlap are in
/// <see cref="PlatformMenuOverlapScenarios"/>. No provider is called.
/// </summary>
public sealed class PlatformMenuQueryTests : IDisposable
{
    private static readonly Guid Tenant = Guid.Parse("27400000-0000-4000-8000-0000000000a1");
    private static readonly Guid OtherTenant = Guid.Parse("27400000-0000-4000-8000-0000000000b2");
    private static readonly Guid User = Guid.Parse("27400000-0000-4000-8000-0000000000c3");

    private readonly InMemoryTenantDatabases _databases = new();
    private readonly ManualClock _clock = new();
    private readonly ScriptedMenuClient _menu = new();
    private readonly ScriptedStoreClient _store = new();
    private readonly PlatformMenuReadCache _cache;
    private readonly Guid _connectionId;

    public PlatformMenuQueryTests()
    {
        _cache = new PlatformMenuReadCache(_clock);
        _databases.CreateTenantDatabase(Tenant);
        _databases.CreateTenantDatabase(OtherTenant);
        var connection = Connection();
        _databases.Seed(Tenant, db => db.PlatformConnections.Add(connection));
        _connectionId = connection.Id;
        _menu.AddProduct("STORE-1", "101", PlatformSaleStatus.Active);
        _menu.AddProduct("STORE-1", "102", PlatformSaleStatus.Passive);
    }

    public void Dispose() => _databases.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- Checks before any provider call -------------------------------------------------------------------------

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task OutsideTheGate_NothingIsOpened_AndNothingIsRead(bool enabled, bool listed)
    {
        var query = Query(Gate(enabled, listed ? [Tenant] : [OtherTenant], [Tenant, OtherTenant]));

        var result = await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);

        Assert.Equal(PlatformMenuReadAnswer.NotAvailable, result.Answer);
        Assert.Null(result.Menu);
        Assert.Empty(_databases.Opened);
        Assert.Equal(0, _menu.Reads);
    }

    [Fact]
    public async Task ATenantNotOnOrders_IsNotAvailable_AndNothingIsRead()
    {
        var query = Query(Gate(true, [Tenant], ordersTenants: []));

        Assert.Equal(PlatformMenuReadAnswer.NotAvailable, (await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Answer);
        Assert.Empty(_databases.Opened);
        Assert.Equal(0, _menu.Reads);
    }

    /// <summary>Another tenant's connection id reads that tenant's database only, and gets the answer of an unknown id.</summary>
    [Fact]
    public async Task AnotherTenantsConnection_IsNotFound_AndNothingIsRead()
    {
        var query = Query();

        var foreign = await query.ReadMenuAsync(new PlatformMenuReadRequest(OtherTenant, _connectionId), Ct);
        var unknown = await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, Guid.NewGuid()), Ct);

        Assert.Equal(PlatformMenuReadAnswer.ConnectionNotFound, foreign.Answer);
        Assert.Equal(foreign, unknown);
        Assert.Equal([OtherTenant, Tenant], _databases.Opened);
        Assert.Equal(0, _menu.Reads);
    }

    [Fact]
    public async Task AnInactiveConnection_IsRefused_WithoutARead()
    {
        var inactive = Connection(storeId: "STORE-9", isActive: false);
        _databases.Seed(OtherTenant, db => db.PlatformConnections.Add(inactive));

        var result = await Query().ReadMenuAsync(new PlatformMenuReadRequest(OtherTenant, inactive.Id), Ct);

        Assert.Equal(PlatformMenuReadAnswer.ConnectionInactive, result.Answer);
        Assert.Equal(0, _menu.Reads);
    }

    [Fact]
    public async Task APlatformWithoutAMenuClient_IsNotSupported_WithoutARead()
    {
        var yemeksepeti = Connection(FoodPlatform.Yemeksepeti, storeId: "YS-1");
        _databases.Seed(Tenant, db => db.PlatformConnections.Add(yemeksepeti));

        var result = await Query().ReadMenuAsync(new PlatformMenuReadRequest(Tenant, yemeksepeti.Id), Ct);

        Assert.Equal(PlatformMenuReadAnswer.CapabilityNotSupported, result.Answer);
        Assert.Equal(FoodPlatform.Yemeksepeti, result.Platform);
        Assert.Equal(0, _menu.Reads);
    }

    public static TheoryData<string, PlatformMenuReadFailure> Failures => new()
    {
        { "throttled", PlatformMenuReadFailure.Throttled },
        { "unauthorized", PlatformMenuReadFailure.AuthFailed },
        { "forbidden", PlatformMenuReadFailure.AuthFailed },
        { "plain-text-404", PlatformMenuReadFailure.NotSupported },
        { "bad-request", PlatformMenuReadFailure.Rejected },
        { "timeout", PlatformMenuReadFailure.Unknown },
        { "server-error", PlatformMenuReadFailure.Unknown },
        { "unreadable", PlatformMenuReadFailure.Unknown },
        { "throws", PlatformMenuReadFailure.Unknown }
    };

    /// <summary>
    /// A read that failed shows no product and no status, and is not cached as a menu. An open within the refresh interval
    /// gets the same failure without a provider read (WAS-297); the first open after it asks the provider again.
    /// </summary>
    [Theory]
    [MemberData(nameof(Failures))]
    public async Task AFailedRead_ShowsNoStatus_AndIsNotCached(string failure, PlatformMenuReadFailure expected)
    {
        _menu.OnRead = _ => failure switch
        {
            "throttled" => Failed(Throttled),
            "unauthorized" => Failed(Unauthorized),
            "forbidden" => Failed(Forbidden),
            "plain-text-404" => Failed(PlainTextNotFound),
            "bad-request" => Failed(BadRequest),
            "timeout" => Failed(TimedOut),
            "server-error" => Failed(ServerError),
            "unreadable" => Failed(PlatformCallResult.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.UnreadableResponse, 200)),
            _ => throw new InvalidOperationException("The client refused the connection.")
        };
        var query = Query();

        var first = await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);
        var held = await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);
        _clock.Advance(_cache.RefreshInterval);
        var second = await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);

        Assert.Equal(PlatformMenuReadAnswer.ReadFailed, first.Answer);
        Assert.Equal(expected, first.Failure);
        Assert.Null(first.Menu);
        Assert.Equal((PlatformMenuReadAnswer.ReadFailed, expected, (DateTime?)Start.Add(_cache.RefreshInterval)), (held.Answer, held.Failure, held.NextRefreshAt));
        Assert.Null(held.Menu);
        Assert.Equal(PlatformMenuReadAnswer.ReadFailed, second.Answer);
        Assert.Null(second.NextRefreshAt);
        Assert.Equal(2, _menu.Reads);
        Assert.Equal(0, _cache.Count);
    }

    // ---- Acceptance 1: every shown status is a provider read -----------------------------------------------------

    /// <summary>
    /// A product's status is the menu read's, whatever a user asked for: an Unknown command that asked for Passive leaves
    /// the read's Active, and a status the client does not recognize stays unrecognized. The stored request beside it
    /// carries the latest command, and none that belongs to an earlier supplier.
    /// </summary>
    [Fact]
    public async Task EveryShownStatus_IsTheProviderRead_NeverTheRequest()
    {
        _menu.AddProduct("STORE-1", "103", PlatformSaleStatus.Unknown);
        SeedState("101", PlatformTargetReconciliation.Unknown, desired: PlatformTargetStatus.Passive, observed: PlatformTargetStatus.Passive, version: 2);
        SeedState("102", PlatformTargetReconciliation.Pending, desired: PlatformTargetStatus.Active, observed: PlatformTargetStatus.Active);
        SeedCommand("101", PlatformCommandStatus.Verified, version: 1);
        var latest = SeedCommand("101", PlatformCommandStatus.Unknown, version: 2);
        SeedCommand("102", PlatformCommandStatus.Failed, version: 1, supplier: "SUPPLIER-OLD");

        var menu = (await Query().ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!;
        var products = menu.UnsectionedProducts.ToDictionary(p => p.Id);

        Assert.Equal(_clock.UtcNow, menu.ReadAt);
        Assert.False(menu.FromCache);
        Assert.Equal(PlatformTargetStatus.Active, products["101"].Status);
        Assert.Equal(PlatformTargetReconciliation.Unknown, products["101"].Request!.Reconciliation);
        Assert.Equal(PlatformTargetStatus.Passive, products["101"].Request!.DesiredStatus);
        Assert.Equal(latest, products["101"].Request!.LatestCommand!.Id);
        Assert.Equal(PlatformCommandStatus.Unknown, products["101"].Request!.LatestCommand!.Status);
        Assert.Equal(PlatformTargetStatus.Passive, products["102"].Status);
        Assert.Null(products["102"].Request!.LatestCommand);
        Assert.Equal(PlatformTargetStatus.Unrecognized, products["103"].Status);
        Assert.Null(products["103"].Request);
    }

    // ---- The read is recorded (WAS-272's recorder) -----------------------------------------------------------------

    /// <summary>
    /// A change made outside Wasla shows on the read that found it: the product with a state row is marked drifted with the
    /// time the read started. A product Wasla never changed gets no row: there is no catalog copy.
    /// </summary>
    [Fact]
    public async Task AChangeMadeOutsideWasla_IsRecorded_AndShownOnTheReadThatFoundIt()
    {
        SeedState("101", PlatformTargetReconciliation.InSync, desired: PlatformTargetStatus.Passive, observed: PlatformTargetStatus.Passive);
        SeedCommand("101", PlatformCommandStatus.Verified);
        _menu.OnRead = connection =>
        {
            _clock.Advance(TimeSpan.FromSeconds(4));
            return Task.FromResult(PlatformCallResult<PlatformMenu>.Success(_menu.Current(connection)));
        };

        var menu = (await Query().ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!;

        Assert.Equal(Start, menu.ReadAt);
        var product = menu.UnsectionedProducts.Single(p => p.Id == "101");
        Assert.Equal(PlatformTargetStatus.Active, product.Status);
        Assert.Null(product.StatusReadAt);
        Assert.Equal(PlatformTargetReconciliation.Drifted, product.Request!.Reconciliation);
        using var db = _databases.Open(Tenant);
        var row = Assert.Single(db.PlatformTargetStates);
        Assert.Equal(PlatformTargetReconciliation.Drifted, row.Reconciliation);
        Assert.Equal(PlatformTargetStatus.Active, row.ObservedStatus);
        Assert.Equal(Start, row.ObservedAt);
        // Never re-applied.
        Assert.Equal(PlatformTargetStatus.Passive, row.DesiredStatus);
        Assert.Equal(0, _menu.Writes);
    }

    /// <summary>
    /// The platform answered the menu read with "on sale" before a command took the product off sale, and the answer arrives
    /// after it. The read carries the time it started, so it neither undoes the verified command nor looks like a change made
    /// outside Wasla, in the database or on the screen.
    /// </summary>
    [Fact]
    public async Task ACommandVerifiedDuringASlowRead_IsNotUndoneByIt_AndDoesNotLookLikeDrift()
    {
        var gate = Gate(true, [Tenant], [Tenant]);
        var slow = true;
        _menu.OnRead = async connection =>
        {
            if (!slow)
                return PlatformCallResult<PlatformMenu>.Success(_menu.Current(connection));
            slow = false;
            var before = _menu.Current(connection);
            _clock.Advance(TimeSpan.FromSeconds(2));
            var off = await Commands(gate, [_menu]).SetProductSaleStatusAsync(
                new PlatformProductCommandRequest(Tenant, _connectionId, User, "101", PlatformTargetStatus.Passive, "press-1"), Ct);
            Assert.Equal(PlatformCommandStatus.Verified, off.Command!.Status);
            _clock.Advance(TimeSpan.FromSeconds(3));
            return PlatformCallResult<PlatformMenu>.Success(before);
        };
        var query = Query(gate);

        var menu = (await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!;

        Assert.Equal(Start, menu.ReadAt);
        var product = menu.UnsectionedProducts.Single(p => p.Id == "101");
        Assert.Equal(PlatformTargetStatus.Passive, product.Status);
        Assert.Equal(Start.AddSeconds(2), product.StatusReadAt);
        Assert.Equal(PlatformTargetReconciliation.InSync, product.Request!.Reconciliation);
        Assert.Equal(PlatformCommandStatus.Verified, product.Request.LatestCommand!.Status);
        using (var db = _databases.Open(Tenant))
        {
            var row = Assert.Single(db.PlatformTargetStates);
            Assert.Equal(PlatformTargetReconciliation.InSync, row.Reconciliation);
            Assert.Equal(PlatformTargetStatus.Passive, row.ObservedStatus);
            Assert.Equal(Start.AddSeconds(2), row.ObservedAt);
        }

        // The overtaken read is not served again: the next open reads the provider.
        var next = (await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!;
        Assert.False(next.FromCache);
        Assert.Equal(PlatformTargetStatus.Passive, next.UnsectionedProducts.Single(p => p.Id == "101").Status);
        Assert.Null(next.UnsectionedProducts.Single(p => p.Id == "101").StatusReadAt);
    }

    /// <summary>
    /// An uncertain result whose window has ended stays shown after a read that happens to show what was asked for: only a
    /// verification inside the window verifies a command.
    /// </summary>
    [Fact]
    public async Task AnUncertainResult_StaysShown_WhenALaterReadShowsWhatWasAskedFor()
    {
        SeedState("102", PlatformTargetReconciliation.Unknown, desired: PlatformTargetStatus.Passive, observed: PlatformTargetStatus.Active);
        SeedCommand("102", PlatformCommandStatus.Unknown);

        var menu = (await Query().ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!;

        var request = menu.UnsectionedProducts.Single(p => p.Id == "102").Request!;
        Assert.Equal(PlatformTargetReconciliation.InSync, request.Reconciliation);
        Assert.Equal(PlatformCommandStatus.Unknown, request.LatestCommand!.Status);
    }

    /// <summary>
    /// The recorder gets every product of a fresh read, under the store and with the start time of that read. A cached menu
    /// and a failed read give it nothing.
    /// </summary>
    [Fact]
    public async Task OnlyAFreshRead_IsHandedToTheRecorder()
    {
        var recorder = new StubRecorder();
        var query = Query(recorder: recorder);

        await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);

        var report = Assert.Single(recorder.Reports);
        Assert.Equal((_connectionId, "STORE-1", "SUPPLIER-1", Start), (report.ConnectionId, report.StoreId, report.SupplierId, report.ObservedAt));
        Assert.Equal([new("101", PlatformTargetStatus.Active), new("102", PlatformTargetStatus.Passive)], report.Products);

        Assert.True((await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!.FromCache);
        _clock.Advance(PlatformMenuReadCache.Lifetime);
        _menu.OnRead = _ => Failed(TimedOut);
        Assert.Equal(PlatformMenuReadAnswer.ReadFailed, (await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId, Refresh: true), Ct)).Answer);
        Assert.Equal(2, _menu.Reads);
        Assert.Single(recorder.Reports);
    }

    /// <summary>The screen does not depend on the recording: it shows the read, and the failure is logged.</summary>
    [Fact]
    public async Task ARecordingThatFails_DoesNotBreakTheScreen_AndIsLogged()
    {
        SeedState("101", PlatformTargetReconciliation.InSync, desired: PlatformTargetStatus.Passive, observed: PlatformTargetStatus.Passive);
        SeedState("102", PlatformTargetReconciliation.InSync, desired: PlatformTargetStatus.Active, observed: PlatformTargetStatus.Active);
        var failing = new StubRecorder(new InvalidOperationException("the tenant database is busy"));
        var logger = new FakeLogger();

        var menu = (await Query(recorder: failing, logger: logger).ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!;

        Assert.Equal(PlatformTargetStatus.Active, menu.UnsectionedProducts.Single(p => p.Id == "101").Status);
        Assert.Equal(PlatformTargetStatus.Passive, menu.UnsectionedProducts.Single(p => p.Id == "102").Status);
        Assert.Single(failing.Reports);
        Assert.Contains("observations not recorded", Assert.Single(logger.Warnings), StringComparison.Ordinal);
    }

    // ---- Acceptance 2: the cache ----------------------------------------------------------------------------------

    [Fact]
    public async Task ASecondOpen_IsServedFromTheCache_WithTheFirstReadsTime()
    {
        var query = Query();

        var first = (await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!;
        _clock.Advance(TimeSpan.FromSeconds(10));
        _menu.AddProduct("STORE-1", "101", PlatformSaleStatus.Passive);
        var second = (await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!;

        Assert.Equal(1, _menu.Reads);
        Assert.True(second.FromCache);
        Assert.Equal(first.ReadAt, second.ReadAt);
        // The cached read, with its own time: never a status the provider did not report at that time.
        Assert.Equal(PlatformTargetStatus.Active, second.UnsectionedProducts.Single(p => p.Id == "101").Status);
    }

    /// <summary>
    /// The key is the tenant and the connection: the same connection id in two tenant databases gives two entries, and
    /// another connection of the same tenant gives its own.
    /// </summary>
    [Fact]
    public async Task TheCache_IsScopedToTenantAndConnection()
    {
        var sameIdElsewhere = Connection(storeId: "STORE-2");
        sameIdElsewhere.Id = _connectionId;
        _databases.Seed(OtherTenant, db => db.PlatformConnections.Add(sameIdElsewhere));
        _menu.AddProduct("STORE-2", "201", PlatformSaleStatus.Active);
        var yemeksepeti = Connection(FoodPlatform.Yemeksepeti, storeId: "YS-1");
        _databases.Seed(Tenant, db => db.PlatformConnections.Add(yemeksepeti));
        var yemeksepetiMenu = new ScriptedMenuClient(ProviderPlatform.Yemeksepeti);
        yemeksepetiMenu.AddProduct("YS-1", "301", PlatformSaleStatus.Active);
        var query = Query(menus: [_menu, yemeksepetiMenu]);

        var tenantMenu = (await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!;
        var otherMenu = (await query.ReadMenuAsync(new PlatformMenuReadRequest(OtherTenant, _connectionId), Ct)).Menu!;
        var yemeksepetiRead = (await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, yemeksepeti.Id), Ct)).Menu!;

        Assert.Equal(2, _menu.Reads);
        Assert.Equal(1, yemeksepetiMenu.Reads);
        Assert.Equal(["101", "102"], tenantMenu.UnsectionedProducts.Select(p => p.Id));
        Assert.Equal(["201"], otherMenu.UnsectionedProducts.Select(p => p.Id));
        Assert.Equal(["301"], yemeksepetiRead.UnsectionedProducts.Select(p => p.Id));
        Assert.False(otherMenu.FromCache);
        Assert.Equal(3, _cache.Count);

        // Each is then served from its own entry.
        Assert.Equal(["201"], (await query.ReadMenuAsync(new PlatformMenuReadRequest(OtherTenant, _connectionId), Ct)).Menu!.UnsectionedProducts.Select(p => p.Id));
        Assert.Equal(["101", "102"], (await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!.UnsectionedProducts.Select(p => p.Id));
        Assert.Equal(2, _menu.Reads);
        Assert.Equal(1, yemeksepetiMenu.Reads);
    }

    /// <summary>
    /// Every command on the connection clears its entry, through the registered <see cref="IPlatformCommandService"/>:
    /// a product command, a branch command, and a refused one. Another tenant's entry for the same connection id and
    /// another connection's entry stay.
    /// </summary>
    [Fact]
    public async Task EveryCommandOnTheConnection_ClearsItsEntry_AndOnlyThatEntry()
    {
        var sameIdElsewhere = Connection(storeId: "STORE-2");
        sameIdElsewhere.Id = _connectionId;
        _databases.Seed(OtherTenant, db => db.PlatformConnections.Add(sameIdElsewhere));
        _menu.AddProduct("STORE-2", "201", PlatformSaleStatus.Active);
        var yemeksepeti = Connection(FoodPlatform.Yemeksepeti, storeId: "YS-1");
        _databases.Seed(Tenant, db => db.PlatformConnections.Add(yemeksepeti));
        var yemeksepetiMenu = new ScriptedMenuClient(ProviderPlatform.Yemeksepeti);
        var gate = Gate(true, [Tenant, OtherTenant], [Tenant, OtherTenant]);
        var query = Query(gate, [_menu, yemeksepetiMenu]);
        var commands = Commands(gate, [_menu, yemeksepetiMenu]);

        await ReadAllAsync();
        Assert.Equal(2, _menu.Reads);
        Assert.Equal(1, yemeksepetiMenu.Reads);

        // A product command: its own check read and read-back are provider reads too; count only the screen's.
        var product = await commands.SetProductSaleStatusAsync(
            new PlatformProductCommandRequest(Tenant, _connectionId, User, "101", PlatformTargetStatus.Passive, "press-1"), Ct);
        Assert.Equal(PlatformCommandStatus.Verified, product.Command!.Status);
        var afterCommand = _menu.Reads;
        var reread = (await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!;
        Assert.Equal(afterCommand + 1, _menu.Reads);
        Assert.False(reread.FromCache);
        Assert.Equal(PlatformTargetStatus.Passive, reread.UnsectionedProducts.Single(p => p.Id == "101").Status);
        // The other tenant's entry and the other connection's entry were not touched.
        Assert.True((await query.ReadMenuAsync(new PlatformMenuReadRequest(OtherTenant, _connectionId), Ct)).Menu!.FromCache);
        Assert.True((await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, yemeksepeti.Id), Ct)).Menu!.FromCache);
        Assert.Equal(afterCommand + 1, _menu.Reads);
        Assert.Equal(1, yemeksepetiMenu.Reads);

        // A branch command on the connection clears it as well.
        await commands.SetBranchStatusAsync(new PlatformBranchCommandRequest(Tenant, _connectionId, User, PlatformTargetStatus.Closed, "press-2"), Ct);
        Assert.False((await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!.FromCache);

        // So does a refused one: the cache never outlives a command attempt.
        var refused = await commands.SetProductSaleStatusAsync(
            new PlatformProductCommandRequest(Tenant, _connectionId, User, "101", PlatformTargetStatus.Active, ""), Ct);
        Assert.Equal(PlatformCommandAnswer.InvalidRequest, refused.Answer);
        Assert.False((await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!.FromCache);
        Assert.True((await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!.FromCache);

        async Task ReadAllAsync()
        {
            await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);
            await query.ReadMenuAsync(new PlatformMenuReadRequest(OtherTenant, _connectionId), Ct);
            await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, yemeksepeti.Id), Ct);
        }
    }

    // ---- WAS-297: refreshes and reads at the same time ------------------------------------------------------------

    /// <summary>
    /// A Refresh within the refresh interval of the last read gets that read again, however often it is pressed, with when
    /// a Refresh reads the platform again. It is an ordinary answer, not a failure. An open says nothing about refreshing.
    /// </summary>
    [Fact]
    public async Task RefreshesWithinTheInterval_MakeOneProviderRead_AndSayWhenTheNextOneCan()
    {
        var query = Query();
        var first = await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);
        _menu.AddProduct("STORE-1", "101", PlatformSaleStatus.Passive);

        for (var i = 0; i < 5; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(5));
            var refreshed = await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId, Refresh: true), Ct);

            Assert.Equal(PlatformMenuReadAnswer.Read, refreshed.Answer);
            Assert.True(refreshed.Menu!.FromCache);
            Assert.Equal(first.Menu!.ReadAt, refreshed.Menu.ReadAt);
            Assert.Equal(first.Menu.ReadAt + PlatformMenuReadCache.Lifetime, refreshed.NextRefreshAt);
            Assert.Equal(PlatformTargetStatus.Active, refreshed.Menu.UnsectionedProducts.Single(p => p.Id == "101").Status);
        }

        Assert.Equal(1, _menu.Reads);
        Assert.Null(first.NextRefreshAt);
        Assert.Null((await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).NextRefreshAt);
    }

    /// <summary>
    /// A failed attempt holds every read of the connection for the refresh interval, opens and Refreshes alike: they get
    /// that failure and when the provider is read again, and nothing is sent, so a provider outage does not make a stuck tab
    /// spend the shared budget. After the interval the provider is read again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedAttempt_HoldsEveryReadForTheInterval(bool refresh)
    {
        var query = Query();
        _menu.OnRead = _ => Failed(ServerError);

        var failed = await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId, refresh), Ct);
        for (var i = 0; i < 5; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(5));
            var held = await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId, refresh), Ct);
            Assert.Equal((PlatformMenuReadAnswer.ReadFailed, failed.Failure, (DateTime?)Start.Add(PlatformMenuReadCache.Lifetime)), (held.Answer, held.Failure, held.NextRefreshAt));
        }

        Assert.Null(failed.NextRefreshAt);
        Assert.Equal(1, _menu.Reads);
        _menu.OnRead = null;
        _clock.Advance(TimeSpan.FromSeconds(5));
        var read = await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId, refresh), Ct);
        Assert.Equal((PlatformMenuReadAnswer.Read, (DateTime?)null), (read.Answer, read.NextRefreshAt));
        Assert.Equal(2, _menu.Reads);
    }

    /// <summary>
    /// A Refresh after the interval that fails leaves the stored read shown while it lives: the next Refresh within the
    /// interval gets that read, not the failure, and sends nothing.
    /// </summary>
    [Fact]
    public async Task AFailedRefresh_KeepsTheStoredReadShown_AndHoldsTheNextRefresh()
    {
        var cache = new PlatformMenuReadCache(_clock, Options.Create(new PlatformManagementOptions { MenuRefreshInterval = TimeSpan.FromSeconds(10) }));
        var query = Query(cache: cache);
        await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);
        _clock.Advance(TimeSpan.FromSeconds(12));
        _menu.OnRead = _ => Failed(ServerError);

        Assert.Equal(PlatformMenuReadAnswer.ReadFailed, (await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId, Refresh: true), Ct)).Answer);
        _clock.Advance(TimeSpan.FromSeconds(3));
        var held = await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId, Refresh: true), Ct);

        Assert.Equal(2, _menu.Reads);
        Assert.Equal((PlatformMenuReadAnswer.Read, true, Start), (held.Answer, held.Menu!.FromCache, held.Menu.ReadAt));
        Assert.Equal(Start.AddSeconds(22), held.NextRefreshAt);
    }

    /// <summary>A command on the connection ends the wait after a failed attempt: the next read asks the provider.</summary>
    [Fact]
    public async Task ACommand_EndsTheWaitAfterAFailedAttempt()
    {
        var query = Query();
        _menu.OnRead = _ => Failed(ServerError);
        await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);
        _menu.OnRead = null;

        _cache.Invalidate(Tenant, _connectionId);
        var read = await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);

        Assert.Equal(PlatformMenuReadAnswer.Read, read.Answer);
        Assert.Equal(2, _menu.Reads);
    }

    /// <summary>
    /// Once the last read started the refresh interval ago, a Refresh reads the provider and replaces the entry, while an
    /// open still gets the entry for the rest of its lifetime.
    /// </summary>
    [Fact]
    public async Task ARefresh_AfterTheInterval_ReadsTheProvider_AndReplacesTheEntry()
    {
        var cache = new PlatformMenuReadCache(_clock, Options.Create(new PlatformManagementOptions { MenuRefreshInterval = TimeSpan.FromSeconds(10) }));
        var query = Query(cache: cache);
        await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);
        _menu.AddProduct("STORE-1", "101", PlatformSaleStatus.Passive);

        _clock.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal(Start.AddSeconds(10), (await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId, Refresh: true), Ct)).NextRefreshAt);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True((await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!.FromCache);
        var refreshResult = await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId, Refresh: true), Ct);
        var refreshed = refreshResult.Menu!;
        var next = (await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!;

        Assert.Equal(2, _menu.Reads);
        Assert.False(refreshed.FromCache);
        Assert.Null(refreshResult.NextRefreshAt);
        Assert.Equal(_clock.UtcNow, refreshed.ReadAt);
        Assert.Equal(PlatformTargetStatus.Passive, refreshed.UnsectionedProducts.Single(p => p.Id == "101").Status);
        Assert.True(next.FromCache);
        Assert.Equal(refreshed.ReadAt, next.ReadAt);
    }

    /// <summary>
    /// Opens and Refreshes that come while a read of the connection is at the provider wait for it: one provider read and
    /// one recording, and each of them shows that read, or its failure.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadsAtTheSameTime_ShareOneProviderRead(bool succeeds)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _menu.OnRead = async connection =>
        {
            await release.Task;
            return succeeds ? PlatformCallResult<PlatformMenu>.Success(_menu.Current(connection)) : PlatformCallResult<PlatformMenu>.Failed(TimedOut);
        };
        var recorder = new StubRecorder();

        var reads = new[] { false, true, false, true }
            .Select(refresh => Task.Run(() => Query(recorder: recorder).ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId, refresh), Ct), Ct))
            .ToList();
        await WaitUntilAsync(() => _cache.Waiting(Tenant, _connectionId) == reads.Count);
        release.SetResult();
        var results = await Task.WhenAll(reads).WaitAsync(Deadline, Ct);

        Assert.Equal(1, _menu.Reads);
        Assert.Equal(0, _cache.Waiting(Tenant, _connectionId));
        if (succeeds)
        {
            Assert.All(results, result =>
            {
                Assert.Equal(PlatformMenuReadAnswer.Read, result.Answer);
                Assert.Equal((Start, false, (DateTime?)null), (result.Menu!.ReadAt, result.Menu.FromCache, result.NextRefreshAt));
            });
            Assert.Single(recorder.Reports);
        }
        else
        {
            Assert.All(results, result => Assert.Equal((PlatformMenuReadAnswer.ReadFailed, results[0].Failure), (result.Answer, result.Failure)));
            Assert.Empty(recorder.Reports);
            Assert.Equal(0, _cache.Count);
        }
    }

    /// <summary>
    /// One tenant's read at the provider does not hold another tenant's read of the same connection id, even with the same
    /// store and supplier: the key is the tenant and the connection, so the other tenant neither waits for it nor gets it.
    /// </summary>
    [Fact]
    public async Task AReadUnderWay_DoesNotHoldAnotherTenantsRead()
    {
        var sameConnectionElsewhere = Connection();
        sameConnectionElsewhere.Id = _connectionId;
        _databases.Seed(OtherTenant, db => db.PlatformConnections.Add(sameConnectionElsewhere));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = 1;
        _menu.OnRead = async connection =>
        {
            if (Interlocked.Exchange(ref first, 0) == 1)
                await release.Task;
            return PlatformCallResult<PlatformMenu>.Success(_menu.Current(connection));
        };

        var held = Task.Run(() => Query().ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId, Refresh: true), Ct), Ct);
        await WaitUntilAsync(() => _cache.Waiting(Tenant, _connectionId) == 1 && _menu.Reads == 1);
        var other = await Query().ReadMenuAsync(new PlatformMenuReadRequest(OtherTenant, _connectionId, Refresh: true), Ct).WaitAsync(Deadline, Ct);

        Assert.Equal(PlatformMenuReadAnswer.Read, other.Answer);
        Assert.Equal(2, _menu.Reads);
        Assert.Equal(0, _cache.Waiting(OtherTenant, _connectionId));
        Assert.False(held.IsCompleted);
        release.SetResult();
        Assert.Equal(PlatformMenuReadAnswer.Read, (await held.WaitAsync(Deadline, Ct)).Answer);
        Assert.Equal(2, _menu.Reads);
    }

    /// <summary>
    /// The recording of a shared read does not belong to the request that started it: when that request leaves during the
    /// recording, the recording still ends, and a request that waited for the same read loads the stored rows after it.
    /// </summary>
    [Fact]
    public async Task ARequestThatLeavesDuringTheRecording_DoesNotTakeItAwayFromTheOthers()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _menu.OnRead = async connection =>
        {
            await release.Task;
            return PlatformCallResult<PlatformMenu>.Success(_menu.Current(connection));
        };
        // Each request has its own recorder, so the one that records names the request that started the recording.
        var requests = Enumerable.Range(0, 2)
            .Select(_ => (Recorder: new HeldRecorder(), Leaving: CancellationTokenSource.CreateLinkedTokenSource(Ct)))
            .ToList();
        try
        {
            var reads = new List<Task<PlatformMenuReadResult>>();
            foreach (var (recorder, leaving) in requests)
            {
                reads.Add(Task.Run(() => Query(recorder: recorder).ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), leaving.Token), Ct));
                await WaitUntilAsync(() => _cache.Waiting(Tenant, _connectionId) == reads.Count);
            }

            release.SetResult();
            await Task.WhenAny(requests.Select(r => r.Recorder.Entered.Task)).WaitAsync(Deadline, Ct);
            var starter = requests.FindIndex(r => r.Recorder.Entered.Task.IsCompleted);
            var other = 1 - starter;
            requests[starter].Leaving.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reads[starter].WaitAsync(Deadline, Ct));
            Assert.False(requests[starter].Recorder.Token.IsCancellationRequested);
            Assert.False(reads[other].IsCompleted, "The other request loaded the stored rows before the recording ended.");
            requests[starter].Recorder.Released.SetResult();
            Assert.Equal(PlatformMenuReadAnswer.Read, (await reads[other].WaitAsync(Deadline, Ct)).Answer);
            Assert.Equal((1, 0), (requests[starter].Recorder.Calls, requests[other].Recorder.Calls));
        }
        finally
        {
            foreach (var (_, leaving) in requests)
                leaving.Dispose();
        }
    }

    /// <summary>
    /// A command on the connection makes the next Refresh ask the provider, also within the refresh interval; the Refresh
    /// after that gets this new read.
    /// </summary>
    [Fact]
    public async Task ACommand_MakesTheNextRefreshAskTheProvider_WithinTheInterval()
    {
        var gate = Gate(true, [Tenant, OtherTenant], [Tenant, OtherTenant]);
        var query = Query(gate);
        await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);
        _clock.Advance(TimeSpan.FromSeconds(5));

        var command = await Commands(gate, [_menu]).SetProductSaleStatusAsync(
            new PlatformProductCommandRequest(Tenant, _connectionId, User, "101", PlatformTargetStatus.Passive, "press-1"), Ct);
        Assert.Equal(PlatformCommandStatus.Verified, command.Command!.Status);
        var afterCommand = _menu.Reads;
        var refreshed = await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId, Refresh: true), Ct);
        var again = await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId, Refresh: true), Ct);

        Assert.Equal(afterCommand + 1, _menu.Reads);
        Assert.Equal((false, (DateTime?)null), (refreshed.Menu!.FromCache, refreshed.NextRefreshAt));
        Assert.Equal(PlatformTargetStatus.Passive, refreshed.Menu.UnsectionedProducts.Single(p => p.Id == "101").Status);
        Assert.Equal((true, (DateTime?)(refreshed.Menu.ReadAt + PlatformMenuReadCache.Lifetime)), (again.Menu!.FromCache, again.NextRefreshAt));
    }

    /// <summary>
    /// A read that comes after a command cleared the entry does not wait for a read that started before the command: it asks
    /// the provider itself, and only its read is stored.
    /// </summary>
    [Fact]
    public async Task AReadAfterAnInvalidation_DoesNotWaitForTheOlderReadUnderWay()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = 1;
        _menu.OnRead = async connection =>
        {
            // What the platform shows when the read arrives, answered when the test releases it.
            var menu = _menu.Current(connection);
            if (Interlocked.Exchange(ref held, 0) == 1)
                await release.Task;
            return PlatformCallResult<PlatformMenu>.Success(menu);
        };

        var older = Task.Run(() => Query().ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct), Ct);
        await WaitUntilAsync(() => _menu.Reads == 1);
        // As every command on the connection does (EveryCommandOnTheConnection_ClearsItsEntry_AndOnlyThatEntry).
        _cache.Invalidate(Tenant, _connectionId);
        _menu.AddProduct("STORE-1", "101", PlatformSaleStatus.Passive);
        var newer = await Query().ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId, Refresh: true), Ct).WaitAsync(Deadline, Ct);
        release.SetResult();
        var olderScreen = await older.WaitAsync(Deadline, Ct);
        var next = (await Query().ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!;

        Assert.Equal(2, _menu.Reads);
        Assert.Equal(PlatformMenuReadAnswer.Read, olderScreen.Answer);
        Assert.Equal(PlatformTargetStatus.Passive, newer.Menu!.UnsectionedProducts.Single(p => p.Id == "101").Status);
        Assert.True(next.FromCache);
        Assert.Equal(PlatformTargetStatus.Passive, next.UnsectionedProducts.Single(p => p.Id == "101").Status);
    }

    /// <summary>A request that leaves does not end the read for the others that wait for it.</summary>
    [Fact]
    public async Task ARequestThatLeaves_DoesNotEndTheReadOthersWaitFor()
    {
        var provider = new HeldMenuReads();
        var held = provider.Next(PlatformSaleStatus.Active);
        using var leaving = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var first = Task.Run(() => Query(menus: [provider]).ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), leaving.Token), Ct);
        await held.Entered.Task.WaitAsync(Deadline, Ct);
        var second = Task.Run(() => Query(menus: [provider]).ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId, Refresh: true), Ct), Ct);
        await WaitUntilAsync(() => _cache.Waiting(Tenant, _connectionId) == 2);
        leaving.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Deadline, Ct));
        held.Released.SetResult();

        var shown = await second.WaitAsync(Deadline, Ct);
        Assert.Equal(PlatformMenuReadAnswer.Read, shown.Answer);
        Assert.Equal(["101", "102"], shown.Menu!.UnsectionedProducts.Select(p => p.Id));
        Assert.Equal(1, _cache.Count);
    }

    /// <summary>
    /// When every request waiting for a read has left, as when a user reloads the page before the answer, the provider read
    /// goes on: the next Refresh waits for it instead of sending its own, and the one after gets its stored answer. Pressing
    /// Refresh again and again before each answer sends one read.
    /// </summary>
    [Fact]
    public async Task WhenEveryRequestHasLeft_TheReadGoesOn_AndTheNextRefreshWaitsForIt()
    {
        var provider = new HeldMenuReads();
        var held = provider.Next(PlatformSaleStatus.Active);
        using var leaving = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var left = Task.Run(() => Query(menus: [provider]).ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId, Refresh: true), leaving.Token), Ct);
        await held.Entered.Task.WaitAsync(Deadline, Ct);
        leaving.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left.WaitAsync(Deadline, Ct));
        Assert.Equal(0, _cache.Waiting(Tenant, _connectionId));

        var again = Task.Run(() => Query(menus: [provider]).ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId, Refresh: true), Ct), Ct);
        await WaitUntilAsync(() => _cache.Waiting(Tenant, _connectionId) == 1);
        held.Released.SetResult();
        var answered = await again.WaitAsync(Deadline, Ct);
        var next = await Query(menus: [provider]).ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId, Refresh: true), Ct);

        // HeldMenuReads answers one read only: a second provider read would have failed.
        Assert.Equal((PlatformMenuReadAnswer.Read, false), (answered.Answer, answered.Menu!.FromCache));
        Assert.Equal((PlatformMenuReadAnswer.Read, true), (next.Answer, next.Menu!.FromCache));
        Assert.Equal(answered.Menu.ReadAt, next.Menu.ReadAt);
    }

    /// <summary>
    /// A read nobody waits for is cancelled once nobody has waited for it for the refresh interval, such as a read queued
    /// behind the provider's pause: it is not sent for nobody. The next read then sends its own.
    /// </summary>
    [Fact]
    public async Task AReadNobodyWaitsFor_IsCancelledAfterTheInterval_AndTheNextReadSendsItsOwn()
    {
        var timers = new ManualTimers();
        var cache = new PlatformMenuReadCache(timers, Options.Create(new PlatformManagementOptions { MenuRefreshInterval = TimeSpan.FromSeconds(10) }));
        var provider = new NeverAnsweringMenuClient();
        using var leaving = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var left = Task.Run(() => Query(menus: [provider], cache: cache).ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), leaving.Token), Ct);
        await provider.Entered.Task.WaitAsync(Deadline, Ct);
        leaving.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left.WaitAsync(Deadline, Ct));

        Assert.False(provider.Cancelled.Task.IsCompleted, "The read was cancelled when its request left.");
        Assert.Equal(1, timers.FireDue(TimeSpan.FromSeconds(10)));
        await provider.Cancelled.Task.WaitAsync(Deadline, Ct);
        await WaitUntilAsync(() => cache.Waiting(Tenant, _connectionId) == 0);
        Assert.Equal(PlatformMenuReadAnswer.Read, (await Query(cache: cache).ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Answer);
        Assert.Equal(1, _menu.Reads);
    }

    /// <summary>
    /// A read that ends after every request waiting for it has left is stored and recorded: the first request that gets it
    /// from the cache shows it as a new read and records it, once; the next shows it as a recent read shown again.
    /// </summary>
    [Fact]
    public async Task AReadThatEndsAfterItsRequestsLeft_IsRecordedByTheFirstRequestThatGetsIt_AndShownAsNew()
    {
        var provider = new HeldMenuReads();
        var held = provider.Next(PlatformSaleStatus.Passive);
        var recorder = new StubRecorder();
        using var leaving = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var left = Task.Run(() => Query(menus: [provider], recorder: recorder).ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), leaving.Token), Ct);
        await held.Entered.Task.WaitAsync(Deadline, Ct);
        leaving.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left.WaitAsync(Deadline, Ct));
        held.Released.SetResult();
        await WaitUntilAsync(() => _cache.Count == 1);
        Assert.Empty(recorder.Reports);

        var first = await Query(menus: [provider], recorder: recorder).ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);
        var second = await Query(menus: [provider], recorder: recorder).ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);

        Assert.Equal((PlatformMenuReadAnswer.Read, false), (first.Answer, first.Menu!.FromCache));
        Assert.Equal((PlatformMenuReadAnswer.Read, true), (second.Answer, second.Menu!.FromCache));
        Assert.Single(recorder.Reports);
    }

    /// <summary>
    /// A cancellation already under way when a caller stopped it, as a timer that had fired just before, ends the read the
    /// caller joined: the caller then reads again and gets that read, instead of failing.
    /// </summary>
    [Fact]
    public async Task AReadCancelledJustAsACallerJoinedIt_IsReadAgainForThatCaller()
    {
        var timers = new ManualTimers();
        var cache = new PlatformMenuReadCache(timers, Options.Create(new PlatformManagementOptions { MenuRefreshInterval = TimeSpan.FromSeconds(10) }));
        var provider = new HeldMenuReads();
        var abandoned = provider.Next(PlatformSaleStatus.Active);
        var again = provider.Next(PlatformSaleStatus.Passive);
        using var leaving = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var left = Task.Run(() => Query(menus: [provider], cache: cache).ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), leaving.Token), Ct);
        await abandoned.Entered.Task.WaitAsync(Deadline, Ct);
        leaving.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left.WaitAsync(Deadline, Ct));
        var joined = Task.Run(() => Query(menus: [provider], cache: cache).ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct), Ct);
        await WaitUntilAsync(() => cache.Waiting(Tenant, _connectionId) == 1);

        Assert.True(timers.FireLate() > 0);
        await again.Entered.Task.WaitAsync(Deadline, Ct);
        again.Released.SetResult();
        var result = await joined.WaitAsync(Deadline, Ct);

        Assert.Equal(PlatformMenuReadAnswer.Read, result.Answer);
        Assert.Equal(PlatformTargetStatus.Passive, result.Menu!.UnsectionedProducts.Single(p => p.Id == "101").Status);
    }

    /// <summary>A caller that joins a read nobody waited for stops its cancellation: the read goes on for it.</summary>
    [Fact]
    public async Task ACallerThatJoinsAnAbandonedRead_KeepsItFromBeingCancelled()
    {
        var timers = new ManualTimers();
        var cache = new PlatformMenuReadCache(timers, Options.Create(new PlatformManagementOptions { MenuRefreshInterval = TimeSpan.FromSeconds(10) }));
        var provider = new HeldMenuReads();
        var held = provider.Next(PlatformSaleStatus.Active);
        using var leaving = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var left = Task.Run(() => Query(menus: [provider], cache: cache).ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), leaving.Token), Ct);
        await held.Entered.Task.WaitAsync(Deadline, Ct);
        leaving.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left.WaitAsync(Deadline, Ct));
        var joined = Task.Run(() => Query(menus: [provider], cache: cache).ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct), Ct);
        await WaitUntilAsync(() => cache.Waiting(Tenant, _connectionId) == 1);

        Assert.Equal(0, timers.FireDue(TimeSpan.FromSeconds(10)));
        held.Released.SetResult();
        Assert.Equal(PlatformMenuReadAnswer.Read, (await joined.WaitAsync(Deadline, Ct)).Answer);
    }

    [Fact]
    public async Task AnEntry_EndsWithItsLifetime()
    {
        var query = Query();
        await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);

        _clock.Advance(PlatformMenuReadCache.Lifetime - TimeSpan.FromSeconds(1));
        Assert.True((await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!.FromCache);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False((await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!.FromCache);
        Assert.Equal(2, _menu.Reads);
    }

    /// <summary>A connection whose store or supplier changed never gets the earlier store's cached menu.</summary>
    [Theory]
    [InlineData("store")]
    [InlineData("supplier")]
    public async Task AStoreChange_IsNeverServedFromTheCache(string change)
    {
        var query = Query();
        await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);
        _menu.AddProduct("STORE-7", "701", PlatformSaleStatus.Active);

        using (var db = _databases.Open(Tenant))
        {
            var connection = db.PlatformConnections.Single(c => c.Id == _connectionId);
            if (change == "store")
                connection.StoreId = "STORE-7";
            else
                connection.SupplierId = "SUPPLIER-7";
            db.SaveChanges();
        }

        var menu = (await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!;

        Assert.False(menu.FromCache);
        Assert.Equal(2, _menu.Reads);
        Assert.Equal(change == "store" ? ["701"] : ["101", "102"], menu.UnsectionedProducts.Select(p => p.Id));
    }

    /// <summary>A read that was running when a command cleared the entry is shown once but not stored.</summary>
    [Fact]
    public async Task AReadThatOverlapsAnInvalidation_IsNotStored()
    {
        var query = Query();
        _menu.OnRead = connection =>
        {
            _cache.Invalidate(Tenant, _connectionId);
            return Task.FromResult(PlatformCallResult<PlatformMenu>.Success(_menu.Current(connection)));
        };

        var overlapped = await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);
        _menu.OnRead = null;
        var next = await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);
        var third = await query.ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct);

        Assert.Equal(PlatformMenuReadAnswer.Read, overlapped.Answer);
        Assert.False(next.Menu!.FromCache);
        Assert.True(third.Menu!.FromCache);
        Assert.Equal(2, _menu.Reads);
    }

    /// <summary>A read that started before a stored one is never served, even when the stored one has ended meanwhile.</summary>
    [Fact]
    public void AnOlderRead_IsNotStored_AfterANewerOne_EvenWhenThatOneEnded()
    {
        var menu = new PlatformMenu([], [], [], []);
        var olderStart = _clock.UtcNow;
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(_cache.TryStore(Tenant, _connectionId, 0, new CachedMenuRead(menu, _clock.UtcNow, _clock.UtcNow, "STORE-1", "SUPPLIER-1")));
        var connection = Connection();
        connection.Id = _connectionId;
        _clock.Advance(PlatformMenuReadCache.Lifetime);
        Assert.Null(_cache.TryGet(Tenant, connection));

        Assert.False(_cache.TryStore(Tenant, _connectionId, 0, new CachedMenuRead(menu, olderStart, _clock.UtcNow, "STORE-1", "SUPPLIER-1")));
        Assert.Null(_cache.TryGet(Tenant, connection));
    }

    [Fact]
    public void TheCache_KeepsAtMostItsLimit_DroppingTheOldest()
    {
        var cache = new PlatformMenuReadCache(_clock);
        var menu = new PlatformMenu([], [], [], []);
        var first = Guid.NewGuid();
        Assert.True(cache.TryStore(Tenant, first, 0, new CachedMenuRead(menu, _clock.UtcNow, _clock.UtcNow, "S", null)));
        for (var i = 0; i < PlatformMenuReadCache.MaxEntries; i++)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(1));
            cache.TryStore(Tenant, Guid.NewGuid(), 0, new CachedMenuRead(menu, _clock.UtcNow, _clock.UtcNow, "S", null));
        }

        Assert.Equal(PlatformMenuReadCache.MaxEntries, cache.Count);
        var connection = Connection(storeId: "S", supplierId: null);
        connection.Id = first;
        Assert.Null(cache.TryGet(Tenant, connection));
    }

    // ---- Acceptance 5: a fixed number of queries for the stored requests; grouping -----------------------------------

    /// <summary>
    /// A long menu (600 products, 300 with a state row and a command each) whose statuses did not change costs as many
    /// queries as a menu with one row per state: the recorder reads the rows once and dates them with one update per state,
    /// and the screen reads the rows and their latest commands. Only rows of the current store are given.
    /// </summary>
    [Theory]
    [InlineData(5)]
    [InlineData(300)]
    public async Task AMenuThatDidNotChange_CostsAFixedNumberOfQueries_ForTheCurrentStoreOnly(int rows)
    {
        var sections = new List<PlatformMenuSection>();
        var products = new List<PlatformMenuProduct>();
        for (var s = 0; s < 30; s++)
        {
            var ids = Enumerable.Range(0, 20).Select(p => (1000 + s * 20 + p).ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
            sections.Add(new PlatformMenuSection($"S{s}", $"Section {s}", PlatformSaleStatus.Active, ids, s));
            products.AddRange(ids.Select(id => new PlatformMenuProduct(id, $"Product {id}", PlatformSaleStatus.Active, [], [])));
        }
        _menu.OnRead = _ => Task.FromResult(PlatformCallResult<PlatformMenu>.Success(new PlatformMenu(sections, products, [], [])));
        var reconciliations = new[]
        {
            PlatformTargetReconciliation.InSync, PlatformTargetReconciliation.Pending, PlatformTargetReconciliation.Unknown,
            PlatformTargetReconciliation.Failed, PlatformTargetReconciliation.Drifted
        };
        _databases.Seed(Tenant, db =>
        {
            for (var i = 0; i < rows; i++)
            {
                var id = (1000 + i * 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
                var state = State(id, reconciliations[i % 5], i % 50 == 49 ? "STORE-OLD" : "STORE-1");
                if (state.Reconciliation == PlatformTargetReconciliation.InSync)
                    state.DesiredStatus = PlatformTargetStatus.Active;
                db.PlatformTargetStates.Add(state);
                db.PlatformCommands.Add(Command(id, PlatformCommandStatus.Unknown));
            }
        });
        var counter = new StateQueryCounter();
        _databases.Intercept(Tenant, counter);

        var menu = (await Query().ReadMenuAsync(new PlatformMenuReadRequest(Tenant, _connectionId), Ct)).Menu!;

        Assert.Equal(1 + reconciliations.Length + 2, counter.Queries);
        Assert.Equal(1, _menu.Reads);
        Assert.Equal(600, menu.ProductCount);
        Assert.Equal(30, menu.Sections.Count);
        Assert.Empty(menu.UnsectionedProducts);
        var shown = menu.Sections.SelectMany(s => s.Products).Where(p => p.Request is not null).ToList();
        for (var i = 0; i < rows; i++)
        {
            var id = (1000 + i * 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var product = menu.Sections.SelectMany(s => s.Products).Single(p => p.Id == id);
            var expected = i % 50 != 49;
            Assert.Equal(expected, product.Request is not null);
            if (expected)
            {
                Assert.Equal(reconciliations[i % 5], product.Request!.Reconciliation);
                Assert.Equal(PlatformCommandStatus.Unknown, product.Request.LatestCommand!.Status);
            }
        }
        Assert.Equal(shown.Count, shown.DistinctBy(p => p.Id).Count());

        // Every row of the store has the time of this read.
        using var db = _databases.Open(Tenant);
        Assert.Equal(shown.Count, db.PlatformTargetStates.Count(s => s.ObservedAt == Start));
    }

    /// <summary>
    /// Sections in the platform's order with their products in its order; a product two sections list appears in both and
    /// counts once; products no section lists are kept apart; a section without a known product is left out.
    /// </summary>
    [Fact]
    public void Grouping_FollowsThePlatformsSections()
    {
        var menu = new PlatformMenu(
            [
                new PlatformMenuSection("S1", "Soups", PlatformSaleStatus.Active, ["2", "1", "2"], 1),
                new PlatformMenuSection("S2", "Drinks", PlatformSaleStatus.Passive, ["3", "1"], 2),
                new PlatformMenuSection("S3", "Ghost", PlatformSaleStatus.Active, ["99"], 3)
            ],
            [
                Product("1"), Product("2"), Product("3"), Product("4"), Product("5")
            ],
            [],
            []);

        var overview = PlatformMenuOverviewBuilder.Build(menu, Start, fromCache: false, new Dictionary<string, StoredMenuProduct>());

        Assert.Equal(["Soups", "Drinks"], overview.Sections.Select(s => s.Name));
        Assert.Equal(["2", "1"], overview.Sections[0].Products.Select(p => p.Id));
        Assert.Equal(["3", "1"], overview.Sections[1].Products.Select(p => p.Id));
        Assert.Equal(["4", "5"], overview.UnsectionedProducts.Select(p => p.Id));
        Assert.Equal(5, overview.ProductCount);
    }

    // ---- The 0 TL warning ----------------------------------------------------------------------------------------

    public static TheoryData<string, string[]> FreeOptionCases => new()
    {
        // The product is the only active option at exactly 0 of a group with min 1.
        { "only-free-active", ["Sauce"] },
        // Another active option at 0: nothing to warn.
        { "two-free-active", [] },
        // The other option at 0 is passive: still the last active free one.
        { "other-free-passive", ["Sauce"] },
        // The other option's price is not reported: null is not 0, so it does not keep the group free.
        { "other-price-null", ["Sauce"] },
        // The product's own price is not reported: it is not a free option, so no warning.
        { "own-price-null", [] },
        // The product costs something: no warning.
        { "own-price-paid", [] },
        // min 0, or min not reported: the platform's rule does not apply.
        { "min-zero", [] },
        { "min-null", [] },
        // Two required groups depend on it: both are named.
        { "two-groups", ["Sauce", "Side"] }
    };

    [Theory]
    [MemberData(nameof(FreeOptionCases))]
    public void TheFreeOptionWarning_FollowsThePlatformsRule(string scenario, string[] expected)
    {
        PlatformMenuModifierOption Option(string id, decimal? price, PlatformSaleStatus status = PlatformSaleStatus.Active) =>
            new(id, $"Option {id}", status, price);

        var groups = scenario switch
        {
            "only-free-active" => [Group("Sauce", 1, Option("10", 0m), Option("11", 5m))],
            "two-free-active" => [Group("Sauce", 1, Option("10", 0m), Option("11", 0m))],
            "other-free-passive" => [Group("Sauce", 1, Option("10", 0m), Option("11", 0m, PlatformSaleStatus.Passive))],
            "other-price-null" => [Group("Sauce", 1, Option("10", 0m), Option("11", null))],
            "own-price-null" => [Group("Sauce", 1, Option("10", null), Option("11", 5m))],
            "own-price-paid" => [Group("Sauce", 1, Option("10", 2.5m), Option("11", 0m, PlatformSaleStatus.Passive))],
            "min-zero" => [Group("Sauce", 0, Option("10", 0m))],
            "min-null" => [Group("Sauce", null, Option("10", 0m))],
            "two-groups" => new[] { Group("Sauce", 1, Option("10", 0m)), Group("Side", 2, Option("10", 0m), Option("12", 4m)) },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        var menu = new PlatformMenu([], [Product("10"), Product("11"), Product("12")], [], groups);

        var overview = PlatformMenuOverviewBuilder.Build(menu, Start, fromCache: false, new Dictionary<string, StoredMenuProduct>());

        Assert.Equal(expected, overview.UnsectionedProducts.Single(p => p.Id == "10").RequiredFreeOptionGroups);
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    private static PlatformMenuProduct Product(string id) => new(id, $"Product {id}", PlatformSaleStatus.Active, [], []);

    private static PlatformMenuModifierGroup Group(string name, int? min, params PlatformMenuModifierOption[] options) =>
        new($"G-{name}", name, PlatformSaleStatus.Unknown, options, min, Max: 3);

    private static Task<PlatformCallResult<PlatformMenu>> Failed(PlatformCallResult call) =>
        Task.FromResult(PlatformCallResult<PlatformMenu>.Failed(call));

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    /// <summary>Waits until <paramref name="condition"/> holds; fails after <see cref="Deadline"/>.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Deadline;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "The condition did not hold in time.");
            await Task.Delay(5, Ct);
        }
    }

    private PlatformMenuQuery Query(
        IPlatformManagementGate? gate = null,
        IEnumerable<IPlatformMenuClient>? menus = null,
        IPlatformTargetObservationRecorder? recorder = null,
        ILogger<PlatformMenuQuery>? logger = null,
        PlatformMenuReadCache? cache = null) =>
        new(
            gate ?? Gate(true, [Tenant, OtherTenant], [Tenant, OtherTenant]),
            _databases,
            menus ?? [_menu],
            recorder ?? new PlatformTargetObservationRecorder(_databases, _clock, NullLogger<PlatformTargetObservationRecorder>.Instance),
            new PassthroughSecrets(),
            cache ?? _cache,
            logger ?? NullLogger<PlatformMenuQuery>.Instance);

    private MenuCacheClearingPlatformCommandService Commands(IPlatformManagementGate gate, IEnumerable<IPlatformMenuClient> menus) =>
        new(NewService(_databases, gate, _clock, [_store], menus), _cache);

    private void SeedState(
        string productId,
        PlatformTargetReconciliation reconciliation,
        PlatformTargetStatus desired,
        PlatformTargetStatus observed,
        int version = 1) =>
        _databases.Seed(Tenant, db =>
        {
            var state = State(productId, reconciliation, "STORE-1");
            state.DesiredStatus = desired;
            state.DesiredVersion = version;
            state.ObservedStatus = observed;
            db.PlatformTargetStates.Add(state);
        });

    private PlatformTargetState State(string productId, PlatformTargetReconciliation reconciliation, string store) => new()
    {
        ConnectionId = _connectionId,
        TargetKind = PlatformTargetKind.Product,
        ProviderTargetId = productId,
        StoreIdSnapshot = store,
        DesiredStatus = PlatformTargetStatus.Passive,
        DesiredVersion = 1,
        DesiredByUserId = User,
        DesiredAt = Start.AddMinutes(-3),
        ObservedStatus = PlatformTargetStatus.Active,
        ObservedAt = Start.AddMinutes(-3),
        Reconciliation = reconciliation,
        CreatedAt = Start.AddMinutes(-3),
        UpdatedAt = Start.AddMinutes(-3)
    };

    private Guid SeedCommand(string productId, PlatformCommandStatus status, int version = 1, string supplier = "SUPPLIER-1")
    {
        var command = Command(productId, status, version, supplier);
        _databases.Seed(Tenant, db => db.PlatformCommands.Add(command));
        return command.Id;
    }

    private PlatformCommand Command(string productId, PlatformCommandStatus status, int version = 1, string supplier = "SUPPLIER-1") => new()
    {
        ConnectionId = _connectionId,
        TargetKind = PlatformTargetKind.Product,
        ProviderTargetId = productId,
        TargetStatus = PlatformTargetStatus.Passive,
        DesiredVersion = version,
        IdempotencyKey = Guid.NewGuid().ToString("N"),
        StoreIdSnapshot = "STORE-1",
        SupplierIdSnapshot = supplier,
        Status = status,
        RequestedByUserId = User,
        CreatedAt = Start.AddMinutes(-3),
        UpdatedAt = Start.AddMinutes(-3)
    };

    /// <summary>A menu provider that never answers: its read ends only when its token is cancelled.</summary>
    private sealed class NeverAnsweringMenuClient : IPlatformMenuClient
    {
        public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<PlatformCallResult<PlatformMenu>> ReadMenuAsync(ProviderConnectionContext connection, CancellationToken ct)
        {
            using var registration = ct.Register(() => Cancelled.TrySetResult());
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("An infinite delay ended.");
        }

        public Task<PlatformCallResult> SetProductSaleStatusAsync(ProviderConnectionContext connection, string productId, PlatformSaleStatus status, CancellationToken ct) =>
            throw new InvalidOperationException("A menu read sent a product write.");
    }

    /// <summary>
    /// A clock whose timers fire only when the test says so. Its time stands at <see cref="PlatformCommandTestKit.Start"/>.
    /// </summary>
    private sealed class ManualTimers : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];

        public override DateTimeOffset GetUtcNow() => new(Start);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, dueTime);
            lock (_timers)
                _timers.Add(timer);
            return timer;
        }

        /// <summary>
        /// Runs every timer's callback now, whatever it was changed to since: a callback already under way when its timer
        /// was stopped. Returns how many.
        /// </summary>
        public int FireLate()
        {
            List<ManualTimer> firing;
            lock (_timers)
                firing = [.. _timers];
            foreach (var timer in firing)
                timer.Fire();
            return firing.Count;
        }

        /// <summary>Fires every timer set to <paramref name="due"/> now; returns how many.</summary>
        public int FireDue(TimeSpan due)
        {
            List<ManualTimer> firing;
            lock (_timers)
                firing = _timers.Where(t => t.Due == due).ToList();
            foreach (var timer in firing)
                timer.Fire();
            return firing.Count;
        }

        private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan due) : ITimer
        {
            public TimeSpan Due { get; private set; } = due;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Due = dueTime;
                return true;
            }

            public void Fire()
            {
                Due = Timeout.InfiniteTimeSpan;
                callback(state);
            }

            public void Dispose() => Due = Timeout.InfiniteTimeSpan;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>A recorder whose product recording waits until the test releases it.</summary>
    private sealed class HeldRecorder : IPlatformTargetObservationRecorder
    {
        private int _calls;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken Token { get; private set; }

        public int Calls => Volatile.Read(ref _calls);

        public Task<PlatformTargetObservationResult> RecordAsync(Guid tenantId, PlatformTargetObservationReport report, CancellationToken ct) =>
            throw new InvalidOperationException("The menu read records its products together.");

        public async Task RecordProductsAsync(Guid tenantId, PlatformProductObservationsReport report, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            Token = ct;
            Entered.TrySetResult();
            await Released.Task.WaitAsync(ct);
        }
    }

    private sealed class StubRecorder(Exception? failure = null) : IPlatformTargetObservationRecorder
    {
        public List<PlatformProductObservationsReport> Reports { get; } = [];

        public Task<PlatformTargetObservationResult> RecordAsync(Guid tenantId, PlatformTargetObservationReport report, CancellationToken ct) =>
            throw new InvalidOperationException("The menu read records its products together.");

        public Task RecordProductsAsync(Guid tenantId, PlatformProductObservationsReport report, CancellationToken ct)
        {
            Assert.Equal(Tenant, tenantId);
            Reports.Add(report);
            return failure is null ? Task.CompletedTask : Task.FromException(failure);
        }
    }

    private sealed class FakeLogger : ILogger<PlatformMenuQuery>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }

    /// <summary>Counts the statements that read or write <c>PlatformTargetStates</c> or <c>PlatformCommands</c>.</summary>
    private sealed class StateQueryCounter : DbCommandInterceptor
    {
        private int _queries;

        public int Queries => Volatile.Read(ref _queries);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Count(DbCommand command)
        {
            if (command.CommandText.Contains("\"PlatformTargetStates\"", StringComparison.Ordinal)
                || command.CommandText.Contains("\"PlatformCommands\"", StringComparison.Ordinal))
                Interlocked.Increment(ref _queries);
        }
    }
}
