using System.Security.Claims;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Setup;
using Wasla.Web.Areas.Tenant.Controllers;
using Wasla.Web.Security;
using static Wasla.UnitTests.Admin.CentralAdminTenantOperationsServiceTests;
using static Wasla.UnitTests.Web.TenantWebFakes;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-340: the Live Screen tells the restaurant when receipts are not printing. Owner's thresholds (2026-12-23): a
/// receipt Pending for a minute, Printing for three minutes, failed within two hours (still the order's latest receipt,
/// order not cancelled), or no active Print Bridge device seen for two minutes. Every Live Screen role sees it, Kitchen
/// included; the orders on the screen whose receipt has a problem carry a marker. Read from the tenant's own database in
/// two statements whatever the number of orders, and the devices from a short cache of this tenant only.
/// </summary>
public sealed class LiveScreenPrintStatusTests : IDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly DateTime Now = new(2026, 10, 13, 9, 30, 0, DateTimeKind.Utc);

    private readonly OperationalModeTestDatabases _tenants = new();
    private readonly FakePrintBridgeDevices _devices = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _otherTenant = Guid.NewGuid();
    private readonly Guid _user = Guid.NewGuid();
    private int _orderNumber;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The rules ------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheThresholds_AreTheOwnersDecision()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), LiveScreenPrintRules.WaitingAfter);
        Assert.Equal(TimeSpan.FromMinutes(3), LiveScreenPrintRules.StuckAfter);
        Assert.Equal(TimeSpan.FromMinutes(2), LiveScreenPrintRules.PrintBridgeUnseenAfter);
        Assert.Equal(TimeSpan.FromHours(2), LiveScreenPrintRules.FailedShownFor);
    }

    public static TheoryData<string, (bool, DateTime?)[], LiveScreenPrintBridgePresence> Devices => new()
    {
        { "no device", [], LiveScreenPrintBridgePresence.NoDevice },
        // A device turned off in Wasla is not expected to print.
        { "only a turned-off device", [(false, Now.AddSeconds(-5))], LiveScreenPrintBridgePresence.NoDevice },
        { "seen 5 seconds ago", [(true, Now.AddSeconds(-5))], LiveScreenPrintBridgePresence.Seen },
        { "seen exactly at the threshold", [(true, Now.AddMinutes(-2))], LiveScreenPrintBridgePresence.Seen },
        { "seen just over the threshold", [(true, Now.AddMinutes(-2).AddSeconds(-1))], LiveScreenPrintBridgePresence.NotSeen },
        { "never connected", [(true, null)], LiveScreenPrintBridgePresence.NotSeen },
        { "one of two seen", [(true, Now.AddHours(-3)), (true, Now.AddSeconds(-10))], LiveScreenPrintBridgePresence.Seen },
        // A turned-off device that is still polling does not stand in for the active one.
        { "only the turned-off one seen", [(true, Now.AddHours(-3)), (false, Now.AddSeconds(-10))], LiveScreenPrintBridgePresence.NotSeen }
    };

    [Theory]
    [MemberData(nameof(Devices))]
    public void PrintBridgeIsSeen_OnlyWhenAnActiveDeviceMadeARequestWithinTwoMinutes(
        string scenario, (bool, DateTime?)[] devices, LiveScreenPrintBridgePresence expected)
    {
        Assert.True(expected == LiveScreenPrintRules.Presence(devices, Now), scenario);
    }

    [Fact]
    public void TheWarningIsShown_ForEachProblem_AndNotForAMissingOrUnreadableDevice()
    {
        Assert.False(new LiveScreenPrintingStatus(0, 0, 0, LiveScreenPrintBridgePresence.Seen).HasProblem);
        Assert.False(new LiveScreenPrintingStatus(0, 0, 0, LiveScreenPrintBridgePresence.NoDevice).HasProblem);
        Assert.False(new LiveScreenPrintingStatus(0, 0, 0, LiveScreenPrintBridgePresence.Unknown).HasProblem);
        Assert.True(new LiveScreenPrintingStatus(0, 0, 0, LiveScreenPrintBridgePresence.NotSeen).HasProblem);
        Assert.True(new LiveScreenPrintingStatus(1, 0, 0, LiveScreenPrintBridgePresence.NoDevice).HasProblem);
        Assert.True(new LiveScreenPrintingStatus(0, 1, 0, LiveScreenPrintBridgePresence.Seen).HasProblem);
        Assert.True(new LiveScreenPrintingStatus(0, 0, 1, LiveScreenPrintBridgePresence.Seen).HasProblem);
    }

    [Fact]
    public void Apply_MarksOnlyTheOrdersWithAProblem()
    {
        var marked = LiveOrder(Guid.NewGuid());
        var clean = LiveOrder(Guid.NewGuid());
        var snapshot = new LiveScreenSnapshotResult(Now, [marked, clean], 2, 0);
        var status = new LiveScreenPrintingStatus(0, 0, 1, LiveScreenPrintBridgePresence.Seen);

        var applied = LiveScreenPrintRules.Apply(snapshot, new LiveScreenPrintReading(status,
            new Dictionary<Guid, LiveScreenReceiptProblem> { [marked.Id] = LiveScreenReceiptProblem.Failed }));

        Assert.Same(status, applied.Printing);
        Assert.Equal([LiveScreenReceiptProblem.Failed, null], applied.Orders.Select(order => order.ReceiptProblem));

        var none = LiveScreenPrintRules.Apply(snapshot, new LiveScreenPrintReading(status, new Dictionary<Guid, LiveScreenReceiptProblem>()));
        Assert.Same(snapshot.Orders, none.Orders);
    }

    // The reader -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ReceiptsThatPrintNormally_RaiseNoWarning()
    {
        var order = await SeedOrderAsync(OrderStatus.Preparing);
        // Just created, just taken, printed, and a failure older than two hours.
        await SeedJobAsync(order, PrintJobStatus.Pending, createdAt: Now.AddSeconds(-50));
        var other = await SeedOrderAsync(OrderStatus.Preparing);
        await SeedJobAsync(other, PrintJobStatus.Printing, createdAt: Now.AddMinutes(-3), lockedAt: Now.AddMinutes(-2).AddSeconds(-50));
        var printed = await SeedOrderAsync(OrderStatus.Delivered);
        await SeedJobAsync(printed, PrintJobStatus.Printed, createdAt: Now.AddMinutes(-20), updatedAt: Now.AddMinutes(-19));
        var old = await SeedOrderAsync(OrderStatus.Delivered);
        await SeedJobAsync(old, PrintJobStatus.Failed, createdAt: Now.AddHours(-3), updatedAt: Now.AddHours(-2).AddSeconds(-1));
        _devices.Add(_tenant, "Kitchen", lastSeenAtUtc: Now.AddSeconds(-5));

        var reading = await ReadAsync([order, other, printed, old]);

        Assert.Equal(new LiveScreenPrintingStatus(0, 0, 0, LiveScreenPrintBridgePresence.Seen), reading.Status);
        Assert.Empty(reading.OrderProblems);
    }

    [Fact]
    public async Task WaitingStuckAndFailedReceipts_AreCounted_AndMarkedOnTheirOrders()
    {
        var waiting = await SeedOrderAsync(OrderStatus.Preparing);
        await SeedJobAsync(waiting, PrintJobStatus.Pending, createdAt: Now.AddMinutes(-1));
        var stuck = await SeedOrderAsync(OrderStatus.ReadyForPickup);
        await SeedJobAsync(stuck, PrintJobStatus.Printing, createdAt: Now.AddMinutes(-5), lockedAt: Now.AddMinutes(-3));
        var failed = await SeedOrderAsync(OrderStatus.Delivered);
        await SeedJobAsync(failed, PrintJobStatus.Failed, createdAt: Now.AddMinutes(-40), updatedAt: Now.AddMinutes(-39));
        // Off the screen: counted for the header, not marked.
        var offScreen = await SeedOrderAsync(OrderStatus.Preparing);
        await SeedJobAsync(offScreen, PrintJobStatus.Pending, createdAt: Now.AddHours(-6));

        var reading = await ReadAsync([waiting, stuck, failed]);

        Assert.Equal(new LiveScreenPrintingStatus(2, 1, 1, LiveScreenPrintBridgePresence.NoDevice), reading.Status);
        Assert.Equal(
            new Dictionary<Guid, LiveScreenReceiptProblem>
            {
                [waiting] = LiveScreenReceiptProblem.Waiting,
                [stuck] = LiveScreenReceiptProblem.Stuck,
                [failed] = LiveScreenReceiptProblem.Failed
            },
            reading.OrderProblems);
    }

    /// <summary>
    /// A receipt that will not be printed any more (WAS-341: it waited when its order ended) is no longer waiting for
    /// anybody. One asked for after the end is, and so is every receipt of an order that goes on, however old.
    /// </summary>
    [Fact]
    public async Task AWaitingReceipt_StopsCounting_WhenItsOrderEnded_ButNotOneAskedForAfterwards()
    {
        // Delivered a minute ago, with a known time; the cancelled and the failed order have none and changed a minute ago.
        var ended = new List<Guid>();
        foreach (var status in new[] { OrderStatus.Delivered, OrderStatus.Cancelled, OrderStatus.Failed })
        {
            var order = await SeedOrderAsync(status, updatedAt: Now.AddMinutes(-1));
            await SeedJobAsync(order, PrintJobStatus.Pending, createdAt: Now.AddMinutes(-70));
            ended.Add(order);
        }

        var none = await ReadAsync(ended);
        Assert.Equal(new LiveScreenPrintingStatus(0, 0, 0, LiveScreenPrintBridgePresence.NoDevice), none.Status);
        Assert.Empty(none.OrderProblems);

        var later = await SeedOrderAsync(OrderStatus.Cancelled, updatedAt: Now.AddMinutes(-30));
        await SeedJobAsync(later, PrintJobStatus.Pending, createdAt: Now.AddMinutes(-5));
        var current = await SeedOrderAsync(OrderStatus.OnTheWay);
        await SeedJobAsync(current, PrintJobStatus.Pending, createdAt: Now.AddHours(-3));

        var reading = await ReadAsync([.. ended, later, current]);
        Assert.Equal(new LiveScreenPrintingStatus(2, 0, 0, LiveScreenPrintBridgePresence.NoDevice), reading.Status);
        Assert.Equal(new[] { later, current }.Order(), reading.OrderProblems.Keys.Order());
    }

    /// <summary>One waiting receipt is named by its order's own number; several are only counted, whatever else is wrong.</summary>
    [Fact]
    public async Task OneWaitingReceipt_IsNamedByItsOrdersNumber_AndSeveralAreNot()
    {
        var failed = await SeedOrderAsync(OrderStatus.Preparing, number: 9);
        await SeedJobAsync(failed, PrintJobStatus.Failed, createdAt: Now.AddMinutes(-10), updatedAt: Now.AddMinutes(-9));
        Assert.Null((await ReadAsync([])).Status.WaitingOrderNumber);

        var six = await SeedOrderAsync(OrderStatus.Preparing, number: 6);
        await SeedJobAsync(six, PrintJobStatus.Pending, createdAt: Now.AddMinutes(-5));
        var one = await ReadAsync([]);
        Assert.Equal((1, 6), (one.Status.WaitingReceipts, one.Status.WaitingOrderNumber));

        var seven = await SeedOrderAsync(OrderStatus.Preparing, number: 7);
        await SeedJobAsync(seven, PrintJobStatus.Pending, createdAt: Now.AddMinutes(-4));
        var two = await ReadAsync([]);
        Assert.Equal((2, (int?)null), (two.Status.WaitingReceipts, two.Status.WaitingOrderNumber));

        // An order stored before Wasla gave numbers has none to name.
        var unnumbered = await SeedOrderAsync(OrderStatus.Preparing, _otherTenant);
        await SeedJobAsync(unnumbered, PrintJobStatus.Pending, createdAt: Now.AddMinutes(-5), tenantId: _otherTenant);
        var other = await ReadAsync([], _otherTenant);
        Assert.Equal((1, (int?)null), (other.Status.WaitingReceipts, other.Status.WaitingOrderNumber));
    }

    [Fact]
    public async Task AFailedReceipt_StopsCounting_WhenTheOrderIsPrintedAgainOrCancelled()
    {
        // Printed again: the new receipt replaces the failed one, whatever its status.
        var reprinted = await SeedOrderAsync(OrderStatus.Preparing);
        await SeedJobAsync(reprinted, PrintJobStatus.Failed, createdAt: Now.AddMinutes(-10), updatedAt: Now.AddMinutes(-9), version: 3);
        await SeedJobAsync(reprinted, PrintJobStatus.Printed, createdAt: Now.AddMinutes(-8), updatedAt: Now.AddMinutes(-8), version: 6);
        // A reprint that is still waiting less than a minute: neither failed nor waiting.
        var reprinting = await SeedOrderAsync(OrderStatus.Preparing);
        await SeedJobAsync(reprinting, PrintJobStatus.Failed, createdAt: Now.AddMinutes(-10), updatedAt: Now.AddMinutes(-9), version: 3);
        await SeedJobAsync(reprinting, PrintJobStatus.Pending, createdAt: Now.AddSeconds(-20), version: 4);
        // A cancelled or failed order needs no receipt.
        var cancelled = await SeedOrderAsync(OrderStatus.Cancelled);
        await SeedJobAsync(cancelled, PrintJobStatus.Failed, createdAt: Now.AddMinutes(-10), updatedAt: Now.AddMinutes(-9));
        var failedOrder = await SeedOrderAsync(OrderStatus.Failed);
        await SeedJobAsync(failedOrder, PrintJobStatus.Failed, createdAt: Now.AddMinutes(-10), updatedAt: Now.AddMinutes(-9));

        var reading = await ReadAsync([reprinted, reprinting, cancelled, failedOrder]);

        Assert.Equal(new LiveScreenPrintingStatus(0, 0, 0, LiveScreenPrintBridgePresence.NoDevice), reading.Status);
        Assert.Empty(reading.OrderProblems);
    }

    [Fact]
    public async Task TheWarningClears_OnTheFirstReadAfterTheCauseIsGone()
    {
        var order = await SeedOrderAsync(OrderStatus.Preparing);
        var job = await SeedJobAsync(order, PrintJobStatus.Pending, createdAt: Now.AddMinutes(-4));
        _devices.Add(_tenant, "Kitchen", lastSeenAtUtc: Now.AddMinutes(-10));

        var broken = await ReadAsync([order]);
        Assert.Equal(new LiveScreenPrintingStatus(1, 0, 0, LiveScreenPrintBridgePresence.NotSeen), broken.Status);
        Assert.Equal(LiveScreenReceiptProblem.Waiting, broken.OrderProblems[order]);

        // Print Bridge comes back (a device request is recorded) and prints the receipt. The device cache window has
        // passed (its entry is dropped here instead of waiting 15 seconds).
        await UpdateJobAsync(job, j => { j.Status = PrintJobStatus.Printed; j.PrintedAt = Now; j.UpdatedAt = Now; });
        _devices.Add(_tenant, "Kitchen (seen again)", lastSeenAtUtc: Now.AddSeconds(-3));
        _cache.Remove(LiveScreenPrintStatusReader.DeviceCacheKey(_tenant));

        var fixedReading = await ReadAsync([order]);
        Assert.Equal(new LiveScreenPrintingStatus(0, 0, 0, LiveScreenPrintBridgePresence.Seen), fixedReading.Status);
        Assert.Empty(fixedReading.OrderProblems);
    }

    [Fact]
    public async Task TheReceiptsAreReadInTwoStatements_WhateverTheNumberOfOrders()
    {
        var one = new List<Guid> { await SeedOrderAsync(OrderStatus.Preparing) };
        await SeedJobAsync(one[0], PrintJobStatus.Pending, createdAt: Now.AddMinutes(-5));
        var oneOrder = await CountStatementsAsync(() => ReadAsync(one));

        var many = new List<Guid>();
        for (var i = 0; i < 25; i++)
        {
            var order = await SeedOrderAsync(OrderStatus.Preparing);
            await SeedJobAsync(order, i % 2 == 0 ? PrintJobStatus.Pending : PrintJobStatus.Failed,
                createdAt: Now.AddMinutes(-5), updatedAt: Now.AddMinutes(-4));
            many.Add(order);
        }
        var manyOrders = await CountStatementsAsync(() => ReadAsync(many));

        Assert.Equal(2, oneOrder);
        Assert.Equal(oneOrder, manyOrders);

        // Nothing wrong (another tenant, whose database already exists): the count alone.
        var clean = await SeedOrderAsync(OrderStatus.Preparing, _otherTenant);
        Assert.Equal(1, await CountStatementsAsync(() => ReadAsync([clean], _otherTenant)));
    }

    [Fact]
    public async Task EachTenantReadsOnlyItsOwnReceiptsAndDevices()
    {
        var mine = await SeedOrderAsync(OrderStatus.Preparing);
        await SeedJobAsync(mine, PrintJobStatus.Failed, createdAt: Now.AddMinutes(-10), updatedAt: Now.AddMinutes(-9));
        _devices.Add(_tenant, "Kitchen", lastSeenAtUtc: Now.AddSeconds(-5));
        var theirs = await SeedOrderAsync(OrderStatus.Preparing, _otherTenant);
        await SeedJobAsync(theirs, PrintJobStatus.Pending, createdAt: Now.AddMinutes(-10), tenantId: _otherTenant);
        _devices.Add(_otherTenant, "Front", lastSeenAtUtc: Now.AddHours(-1));

        var myReading = await ReadAsync([mine, theirs]);
        var theirReading = await ReadAsync([mine, theirs], _otherTenant);

        Assert.Equal(new LiveScreenPrintingStatus(0, 0, 1, LiveScreenPrintBridgePresence.Seen), myReading.Status);
        Assert.Equal([mine], myReading.OrderProblems.Keys);
        Assert.Equal(new LiveScreenPrintingStatus(1, 0, 0, LiveScreenPrintBridgePresence.NotSeen), theirReading.Status);
        Assert.Equal([theirs], theirReading.OrderProblems.Keys);
        Assert.Equal([_tenant, _otherTenant], _devices.ListedTenants);
        Assert.NotEqual(LiveScreenPrintStatusReader.DeviceCacheKey(_tenant), LiveScreenPrintStatusReader.DeviceCacheKey(_otherTenant));
    }

    [Fact]
    public async Task TheDevicesAreReadOncePerCacheWindow_AndAFailedReadIsUnknown_NotAWarning()
    {
        var order = await SeedOrderAsync(OrderStatus.Preparing);
        await SeedJobAsync(order, PrintJobStatus.Pending, createdAt: Now.AddMinutes(-2));
        _devices.Add(_tenant, "Kitchen", lastSeenAtUtc: Now.AddSeconds(-5));

        await ReadAsync([order]);
        await ReadAsync([order]);
        Assert.Equal([_tenant], _devices.ListedTenants);
        Assert.Equal(TimeSpan.FromSeconds(15), LiveScreenPrintStatusReader.DeviceCacheDuration);

        _cache.Remove(LiveScreenPrintStatusReader.DeviceCacheKey(_tenant));
        _devices.FailReads = true;
        var reading = await ReadAsync([order]);

        // The receipts still count; whether a device is seen cannot be told.
        Assert.Equal(new LiveScreenPrintingStatus(1, 0, 0, LiveScreenPrintBridgePresence.Unknown), reading.Status);
        Assert.Equal(LiveScreenReceiptProblem.Waiting, reading.OrderProblems[order]);
    }

    // The Live Screen snapshot --------------------------------------------------------------------------------------

    /// <summary>
    /// Every Live Screen role, Kitchen included, gets the same counts and markers, and only counts, a device state, the
    /// number of the one waiting order and a problem per order travel: no error text, printer, device, machine or installation.
    /// </summary>
    [Theory]
    [InlineData(UserRole.Owner)]
    [InlineData(UserRole.Manager)]
    [InlineData(UserRole.Kitchen)]
    [InlineData(UserRole.Cashier)]
    [InlineData(UserRole.Viewer)]
    public async Task EveryLiveScreenRole_SeesTheWarningAndTheMarkers(UserRole role)
    {
        await _tenants.SeedSettingsAsync(_tenant, TenantOperationalMode.Live);
        await _tenants.SeedUserAsync(_tenant, _user, role);
        var failed = await SeedOrderAsync(OrderStatus.Preparing);
        await SeedJobAsync(failed, PrintJobStatus.Failed, createdAt: Now.AddMinutes(-6), updatedAt: Now.AddMinutes(-5),
            error: "Printer 'KITCHEN-HPRT' is offline", printer: "KITCHEN-HPRT");
        var clean = await SeedOrderAsync(OrderStatus.New);
        _devices.Add(_tenant, "Kitchen printer", lastSeenAtUtc: Now.AddMinutes(-30));

        var snapshot = await LiveDataAsync(role);
        var json = JsonSerializer.Serialize(snapshot, Web);
        using var document = JsonDocument.Parse(json);
        var printing = document.RootElement.GetProperty("printing");

        Assert.Equal(["failedReceipts", "printBridge", "stuckReceipts", "waitingOrderNumber", "waitingReceipts"],
            printing.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(1, printing.GetProperty("failedReceipts").GetInt32());
        Assert.Equal("NotSeen", printing.GetProperty("printBridge").GetString());
        var orders = document.RootElement.GetProperty("orders").EnumerateArray().ToList();
        Assert.Equal("Failed", orders.Single(o => o.GetProperty("id").GetGuid() == failed).GetProperty("receiptProblem").GetString());
        Assert.Equal(JsonValueKind.Null, orders.Single(o => o.GetProperty("id").GetGuid() == clean).GetProperty("receiptProblem").ValueKind);
        foreach (var forbidden in new[] { "KITCHEN-HPRT", "offline", "Kitchen printer", "errorMessage", "lockedBy", "installation", "token" })
            Assert.DoesNotContain(forbidden, json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WhenTheReceiptsCannotBeRead_PrintingIsNull_AndTheOrdersStillArrive()
    {
        await _tenants.SeedSettingsAsync(_tenant, TenantOperationalMode.Live);
        var order = await SeedOrderAsync(OrderStatus.New);

        var snapshot = await LiveDataAsync(UserRole.Kitchen, printStatus: new FakeLiveScreenPrintStatus { FailReads = true });

        Assert.Null(snapshot.Printing);
        Assert.Contains(snapshot.Orders, o => o.Id == order && o.ReceiptProblem is null);
        Assert.NotNull(snapshot.Sync);
    }

    [Fact]
    public async Task TheSnapshotAsksForTheResolvedTenantAndTheOrdersOnTheScreen()
    {
        await _tenants.SeedSettingsAsync(_tenant, TenantOperationalMode.Live);
        var first = await SeedOrderAsync(OrderStatus.New);
        var second = await SeedOrderAsync(OrderStatus.Preparing);
        var fake = new FakeLiveScreenPrintStatus();

        await LiveDataAsync(UserRole.Kitchen, printStatus: fake);

        var call = Assert.Single(fake.Calls);
        Assert.Equal(_tenant, call.TenantId);
        Assert.Equal(new[] { first, second }.Order(), call.OrderIds.Order());
        Assert.Equal(Now, call.NowUtc);
    }

    // Copy and markup ------------------------------------------------------------------------------------------------

    [Fact]
    public void EveryCulture_HasWordsForEachProblem_AndThePageRendersNoWarningUntilTheServerReportsOne()
    {
        var header = new[]
        {
            "Orders.LiveDisplay.PrintStatus.PrintBridgeNotSeen",
            "Orders.LiveDisplay.PrintStatus.Failed",
            "Orders.LiveDisplay.PrintStatus.Stuck",
            "Orders.LiveDisplay.PrintStatus.Waiting",
            "Orders.LiveDisplay.PrintStatus.WaitingOrder"
        };
        var cards = new[]
        {
            "Orders.LiveScreen.ReceiptProblem.Waiting",
            "Orders.LiveScreen.ReceiptProblem.Stuck",
            "Orders.LiveScreen.ReceiptProblem.Failed"
        };
        foreach (var culture in new[] { "", ".tr-TR", ".en-US", ".ar-SA", ".ru-RU" })
        {
            var values = Resources(culture);
            foreach (var key in header.Concat(cards))
                Assert.False(string.IsNullOrWhiteSpace(values.GetValueOrDefault(key)), $"{key} is missing in SharedResource{culture}.resx");
            // Each problem has its own words: the meaning never depends on the color.
            Assert.Equal(header.Length, header.Select(key => values[key]).Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(cards.Length, cards.Select(key => values[key]).Distinct(StringComparer.Ordinal).Count());
            foreach (var key in header.Skip(1))
                Assert.Contains("{0}", values[key], StringComparison.Ordinal);
        }
        foreach (var culture in new[] { ".en-US", ".ar-SA", ".ru-RU" })
            Assert.NotEqual(Resources(".tr-TR")["Orders.LiveDisplay.PrintStatus.Failed"], Resources(culture)["Orders.LiveDisplay.PrintStatus.Failed"]);

        var view = File.ReadAllText(RepoFile("src", "Wasla.Web", "Areas", "Tenant", "Views", "Orders", "LiveDisplay.cshtml"));
        var warning = File.ReadAllText(RepoFile("src", "Wasla.Web", "Areas", "Tenant", "Views", "Orders", "_LivePrintStatus.cshtml"));
        // Beside the connection state; only the Owner (who may manage Print Bridge devices) gets the link.
        Assert.Contains("</span>\n                        <partial name=\"_LiveOwnPageStatus\" model=\"navPermissions.CanManageOrderSettings\" />\n                        <partial name=\"_LivePrintStatus\" model=\"navPermissions.CanManagePrintBridgeDevices\" />",
            view.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("<span id=\"ordersLiveDisplayPrintStatus\" class=\"wasla-live-print-status\" data-print-state=\"pending\" role=\"status\">", warning, StringComparison.Ordinal);
        // Both chips start hidden and empty, and only the Owner's links to the devices page.
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(warning, "data-print-status-chip hidden>").Count);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(warning, "<span data-print-status-text></span>").Count);
        Assert.Contains("@if (Model)", warning, StringComparison.Ordinal);
        Assert.Contains("href=\"/print-bridge/devices\"", warning, StringComparison.Ordinal);
        Assert.Contains("orders-live-print-status.js", view, StringComparison.Ordinal);
        foreach (var (message, key) in new[]
                 {
                     ("printStatusPrintBridgeNotSeen", "Orders.LiveDisplay.PrintStatus.PrintBridgeNotSeen"),
                     ("printStatusFailed", "Orders.LiveDisplay.PrintStatus.Failed"),
                     ("printStatusStuck", "Orders.LiveDisplay.PrintStatus.Stuck"),
                     ("printStatusWaiting", "Orders.LiveDisplay.PrintStatus.Waiting"),
                     ("printStatusWaitingOrder", "Orders.LiveDisplay.PrintStatus.WaitingOrder"),
                     ("receiptProblemWaiting", "Orders.LiveScreen.ReceiptProblem.Waiting"),
                     ("receiptProblemStuck", "Orders.LiveScreen.ReceiptProblem.Stuck"),
                     ("receiptProblemFailed", "Orders.LiveScreen.ReceiptProblem.Failed")
                 })
            Assert.Contains($"[\"{message}\"] = L[\"{key}\"].Value", view, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        _cache.Dispose();
        _tenants.Dispose();
    }

    // Helpers --------------------------------------------------------------------------------------------------------

    private Task<LiveScreenPrintReading> ReadAsync(IReadOnlyCollection<Guid> orderIds, Guid? tenantId = null) =>
        new LiveScreenPrintStatusReader(_tenants, _devices, _cache, NullLogger<LiveScreenPrintStatusReader>.Instance)
            .ReadAsync(tenantId ?? _tenant, orderIds, Now, Ct);

    private async Task<int> CountStatementsAsync(Func<Task> read)
    {
        var before = _tenants.StatementCount;
        await read();
        return _tenants.StatementCount - before;
    }

    private static LiveScreenOrderDto LiveOrder(Guid id) =>
        new(id, "YS-1", FoodPlatform.Yemeksepeti, OrderStatus.Preparing, Now.AddMinutes(-5), null, "Test Customer", "Test Address", null, 100m, []);

    private async Task<Guid> SeedOrderAsync(OrderStatus status, Guid? tenantId = null, int? number = null, DateTime? updatedAt = null)
    {
        var id = Guid.NewGuid();
        var code = "print-status-" + ++_orderNumber;
        await using var db = await _tenants.CreateAsync(tenantId ?? _tenant, Ct);
        db.Orders.Add(new Order
        {
            Id = id,
            Platform = FoodPlatform.Yemeksepeti,
            ExternalOrderId = code,
            ExternalOrderCode = code,
            IdempotencyKey = code,
            InternalStatus = status,
            PlatformStatus = "Created",
            CustomerName = "Test Customer",
            CustomerPhone = "+905550000000",
            CustomerAddress = "Test Address",
            TotalAmount = 100m,
            PaymentMethod = PaymentMethod.CreditCard,
            PaymentStatus = PaymentStatus.Paid,
            CreatedAtPlatform = Now.AddMinutes(-15),
            ReceivedAt = Now.AddMinutes(-15),
            DeliveredAt = status == OrderStatus.Delivered ? Now.AddMinutes(-1) : null,
            UpdatedAt = updatedAt ?? Now.AddMinutes(-15),
            WaslaOrderNumber = number,
            WaslaOrderNumberSequence = number is null ? null : 0
        });
        await db.SaveChangesAsync(Ct);
        return id;
    }

    private async Task<Guid> SeedJobAsync(
        Guid orderId,
        PrintJobStatus status,
        DateTime createdAt,
        DateTime? updatedAt = null,
        DateTime? lockedAt = null,
        long version = 1,
        string? error = null,
        string? printer = null,
        Guid? tenantId = null)
    {
        await using var db = await _tenants.CreateAsync(tenantId ?? _tenant, Ct);
        var job = new PrintJob
        {
            OrderId = orderId,
            Type = PrintJobType.Receipt,
            Status = status,
            PayloadJson = "{}",
            CreatedAt = createdAt,
            UpdatedAt = updatedAt ?? lockedAt ?? createdAt,
            LockedAt = lockedAt ?? (status == PrintJobStatus.Pending ? null : createdAt),
            LockedBy = status == PrintJobStatus.Pending ? null : "print-bridge",
            ErrorMessage = error,
            PrinterName = printer,
            StatusVersion = version
        };
        db.PrintJobs.Add(job);
        await db.SaveChangesAsync(Ct);
        return job.Id;
    }

    private async Task UpdateJobAsync(Guid id, Action<PrintJob> change)
    {
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        change(await db.PrintJobs.SingleAsync(j => j.Id == id, Ct));
        await db.SaveChangesAsync(Ct);
    }

    private async Task<LiveScreenSnapshotResult> LiveDataAsync(UserRole role, ILiveScreenPrintStatusReader? printStatus = null)
    {
        var controller = new OrdersController(
            new FixedTenant(_tenant),
            new OrderReadService(_tenants, new FixedTime(Now), NullLogger<OrderReadService>.Instance),
            actions: null!,
            orderSettings: null!,
            receiptCreation: null!,
            manualPrint: null!,
            receiptTemplateSettings: null!,
            authorization: RealPolicies(_tenant),
            orderSettingsValidator: null!,
            logger: NullLogger<OrdersController>.Instance,
            localizer: null!)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = Principal(role) }
            }
        };

        var ok = Assert.IsType<OkObjectResult>(await controller.LiveData(
            new TenantOperationalModeService(_tenants),
            new FakePlatformConnections(),
            new FakeYemeksepetiOrderIntake(),
            printStatus ?? new LiveScreenPrintStatusReader(_tenants, _devices, _cache, NullLogger<LiveScreenPrintStatusReader>.Instance),
            new FakeOrderRefunds(), new OwnChannel.NoOwnChannel(), new OwnChannel.NoOwnChannelPublishing(),
            Ct));
        return Assert.IsType<LiveScreenSnapshotResult>(ok.Value);
    }

    private ClaimsPrincipal Principal(UserRole role) =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, _user.ToString()),
                new Claim("TenantId", _tenant.ToString()),
                new Claim(ClaimTypes.Role, role.ToString())
            ],
            authenticationType: "Tenant"));

    private static Dictionary<string, string> Resources(string culture) =>
        XDocument.Load(RepoFile("src", "Wasla.Web", "Resources", $"SharedResource{culture}.resx"))
            .Root!
            .Elements("data")
            .Where(element => element.Attribute("name") is not null)
            .ToDictionary(element => element.Attribute("name")!.Value, element => element.Element("value")?.Value ?? string.Empty, StringComparer.Ordinal);

    private static string RepoFile(params string[] segments) =>
        Wasla.UnitTests.Admin.TenantOperationsRulesTests.RepoFile(segments);
}

/// <summary>
/// A receipt printing reader for Live Screen tests that are about something else: nothing is wrong. It records what it
/// was asked and can fail like a database.
/// </summary>
internal sealed class FakeLiveScreenPrintStatus : ILiveScreenPrintStatusReader
{
    public bool FailReads { get; set; }

    public List<(Guid TenantId, IReadOnlyCollection<Guid> OrderIds, DateTime NowUtc)> Calls { get; } = new();

    public Task<LiveScreenPrintReading> ReadAsync(Guid tenantId, IReadOnlyCollection<Guid> orderIds, DateTime nowUtc, CancellationToken ct)
    {
        Calls.Add((tenantId, orderIds, nowUtc));
        if (FailReads)
            throw new InvalidOperationException("database unavailable");
        return Task.FromResult(new LiveScreenPrintReading(
            new LiveScreenPrintingStatus(0, 0, 0, LiveScreenPrintBridgePresence.Seen),
            new Dictionary<Guid, LiveScreenReceiptProblem>()));
    }
}
