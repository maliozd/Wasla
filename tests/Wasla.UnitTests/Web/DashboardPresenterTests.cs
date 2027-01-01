using System.Globalization;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Dashboard;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Reports;
using Wasla.Application.Time;
using Wasla.Domain.Enums;
using Wasla.Web.Models.Dashboard;

namespace Wasla.UnitTests.Web;

/// <summary>
/// What the Panel says from what was read (<see cref="DashboardPresenter"/>): which work stands first, when the page may
/// say that nothing waits, the comparison with last week and the chart's hours and scale. Texts are their resource keys
/// with the values after them.
/// </summary>
public sealed class DashboardPresenterTests
{
    // Wednesday 30 December 2026, 19:42 in Türkiye.
    private static readonly DateTime Now = DashboardPanelSeed.Now;
    private static readonly DashboardUser Owner = new(MayApprove: true, MayManageConnections: true, MayOpenDevices: true);
    private static readonly DashboardUser Viewer = new(MayApprove: false, MayManageConnections: false, MayOpenDevices: false);

    [Fact]
    public void WaitingOrders_HaveTheOneButton_AndItsWordsFollowThePolicy()
    {
        var panel = Panel(kitchen: Kitchen(waiting: new(2, Now.AddMinutes(-6))), printing: Receipts(waiting: 1, failed: 1));

        var owner = Build(panel, Owner).Work!;
        Assert.Equal(DashboardTone.Waiting, owner.Tone);
        Assert.Equal(["Dashboard.Work.Approval(2)", "Dashboard.Work.NotPrinted(2)"], owner.Items.Select(i => i.Title));
        Assert.Equal("Dashboard.Work.OldestMinutes(6)", owner.Items[0].Note);
        Assert.Equal("/print-bridge/devices#recent-print-activity", owner.Items[1].Link!.Href);
        Assert.Equal(("Dashboard.Work.Approve", true), (owner.ActionText, owner.ActionIsPrimary));

        var viewer = Build(panel, Viewer).Work!;
        Assert.Equal(("Dashboard.Work.See", true), (viewer.ActionText, viewer.ActionIsPrimary));
        Assert.All(viewer.Items, item => Assert.Null(item.Link));
    }

    [Fact]
    public void AStoppedPrinter_StandsFirst_NamesItsComputer_AndSaysHowManyReceiptsWait()
    {
        var gone = Receipts(waiting: 3, presence: LiveScreenPrintBridgePresence.NotSeen) with { LastSeenDevice = new("KASA-PC", Now.AddMinutes(-11)) };

        var work = Build(Panel(kitchen: Kitchen(waiting: new(2, Now.AddMinutes(-6))), printing: gone)).Work!;

        Assert.Equal(DashboardTone.Bad, work.Tone);
        Assert.Equal(["Dashboard.Health.PrinterNotConnected", "Dashboard.Work.Approval(2)"], work.Items.Select(i => i.Title));
        Assert.Equal("Dashboard.Work.PrinterSeen(KASA-PC|19:31) Dashboard.Work.NotPrinted(3).", work.Items[0].Note);
        Assert.Equal("/print-bridge/devices", work.Items[0].Link!.Href);

        // Without an order to approve there is nothing for the orange button.
        var alone = Build(Panel(printing: gone with { LastSeenDevice = null, Status = gone.Status with { WaitingReceipts = 0 } })).Work!;
        Assert.Equal("Dashboard.Work.PrinterStopped", Assert.Single(alone.Items).Note);
        Assert.False(alone.ActionIsPrimary);
    }

    /// <summary>A setup that was started and never finished is no printer that stopped.</summary>
    [Fact]
    public void APrinterThatNeverConnected_AndARestaurantWithoutOne_AreNoAlarm()
    {
        foreach (var printing in new[]
                 {
                     Receipts(presence: LiveScreenPrintBridgePresence.NotSeen) with { NeverConnected = true },
                     Receipts(presence: LiveScreenPrintBridgePresence.NoDevice)
                 })
        {
            var page = Build(Panel(printing: printing));
            Assert.Equal(DashboardTone.Good, page.Work!.Tone);
            Assert.Contains(new DashboardHealthLabel(DashboardTone.Off, "Dashboard.Health.PrinterNotConnected"), page.Health);
        }
    }

    [Fact]
    public void AReceiptThatWasTakenAndNotReported_IsNotCalledUnprinted()
    {
        var only = Build(Panel(printing: Receipts(stuck: 1))).Work!;
        Assert.Equal("Orders.LiveDisplay.PrintStatus.Stuck(1)", Assert.Single(only.Items).Title);

        var both = Assert.Single(Build(Panel(printing: Receipts(failed: 1, stuck: 2))).Work!.Items);
        Assert.Equal(("Dashboard.Work.NotPrinted(1)", "Orders.LiveDisplay.PrintStatus.Stuck(2)"), (both.Title, both.Note));
    }

    [Fact]
    public void NoWaitingWork_IsSaidOnly_WhenEverythingWasReadAndNothingWaits()
    {
        Assert.Equal("Dashboard.Work.None", Title(Panel(), refunds: []));
        // A refund request waits, or could not be looked up.
        Assert.Equal("Dashboard.Work.NoApproval", Title(Panel(), refunds: [new(Guid.NewGuid(), null, FoodPlatform.TrendyolYemek, "1", null, Now.AddHours(1), Now)]));
        Assert.Equal("Dashboard.Work.NoApproval", Title(Panel(), refunds: null));
        Assert.Equal("Dashboard.Work.NoApproval", Title(Panel() with { Printing = null }, refunds: []));
        Assert.Equal("Dashboard.Work.ApprovalUnknown", Title(Panel() with { Kitchen = null }, refunds: []));

        static string Title(DashboardPanel panel, IReadOnlyList<OrderRefundNotice>? refunds)
        {
            var work = Build(panel, refunds: refunds).Work!;
            Assert.False(work.ActionIsPrimary);
            return Assert.Single(work.Items).Title;
        }
    }

    [Fact]
    public void TheStartSteps_TakeThePlaceOfTheCalmStrip_AndGiveTheirButtonToWaitingOrders()
    {
        var calm = Build(Panel(recent: []), start: DashboardStartStep.ConnectPrinter);
        Assert.Null(calm.Work);
        Assert.Equal(new DashboardStart(DashboardStartStep.ConnectPrinter, "Dashboard.Start.PlatformsDone", HasOrders: false, IsPrimary: true), calm.Start);

        var one = Panel(kitchen: Kitchen(waiting: new(1, Now))) with { Platforms = [new(FoodPlatform.Yemeksepeti, DashboardPlatformState.Connected)] };
        var busy = Build(one, start: DashboardStartStep.ConnectPrinter);
        Assert.True(busy.Work!.ActionIsPrimary);
        Assert.Equal(new DashboardStart(DashboardStartStep.ConnectPrinter, "Dashboard.Start.PlatformDone(Orders.PlatformYemeksepeti)", HasOrders: true, IsPrimary: false), busy.Start);
    }

    /// <summary>The first step has its tick only for a platform the labels call connected.</summary>
    [Fact]
    public void TheFirstStartStep_DoesNotCallAPlatformConnected_WhoseSetupIsUnderWayOrStopped()
    {
        var underWay = Start(new DashboardPlatform(FoodPlatform.Yemeksepeti, DashboardPlatformState.SettingUp));
        Assert.Null(underWay.PlatformDone);
        Assert.Equal(new DashboardStartPlatform("Orders.PlatformYemeksepeti", "PlatformConnections.Yemeksepeti.Subtitle.AwaitingApproval"), underWay.PlatformNotDone);

        var stopped = Start(new DashboardPlatform(FoodPlatform.Yemeksepeti, DashboardPlatformState.Problem));
        Assert.Null(stopped.PlatformDone);
        Assert.Equal(new DashboardStartPlatform("Dashboard.Health.PlatformProblem(Orders.PlatformYemeksepeti)", null), stopped.PlatformNotDone);

        // The one that is connected is named, not "your platforms".
        var both = Start(
            new DashboardPlatform(FoodPlatform.Yemeksepeti, DashboardPlatformState.SettingUp),
            new DashboardPlatform(FoodPlatform.TrendyolYemek, DashboardPlatformState.Connected));
        Assert.Equal(("Dashboard.Start.PlatformDone(Orders.PlatformTrendyolGoShort)", (DashboardStartPlatform?)null), (both.PlatformDone, both.PlatformNotDone));

        static DashboardStart Start(params DashboardPlatform[] platforms) =>
            Build(Panel() with { Platforms = platforms }, start: DashboardStartStep.ConnectPrinter).Start!;
    }

    /// <summary>The second step says what the printer's label says, and stays a step to do until a printer was connected once (WAS-400).</summary>
    [Fact]
    public void TheSecondStartStep_IsDone_WithAPrinterThatWasSetUpBeforeThePlatform()
    {
        Assert.Equal(new DashboardStartPrinter("Dashboard.Health.PrinterConnected", IsConnected: true), Printer(LiveScreenPrintBridgePresence.Seen));
        Assert.Equal(new DashboardStartPrinter("Dashboard.Health.PrinterNotConnected", IsConnected: false), Printer(LiveScreenPrintBridgePresence.NotSeen));

        Assert.Null(Printer(LiveScreenPrintBridgePresence.NotSeen, neverConnected: true));
        Assert.Null(Printer(LiveScreenPrintBridgePresence.NoDevice));
        Assert.Null(Printer(LiveScreenPrintBridgePresence.Unknown));
        Assert.Null(Build(Panel() with { Printing = null }, start: DashboardStartStep.ConnectPlatform).Start!.Printer);
        // Where the printer is the next step, it is the step to do.
        Assert.Null(Build(Panel(), start: DashboardStartStep.ConnectPrinter).Start!.Printer);

        static DashboardStartPrinter? Printer(LiveScreenPrintBridgePresence presence, bool neverConnected = false) =>
            Build(Panel(printing: Receipts(presence: presence) with { NeverConnected = neverConnected }) with { Platforms = [] }, start: DashboardStartStep.ConnectPlatform).Start!.Printer;
    }

    [Fact]
    public void EachStage_ShowsItsOldestWait_AndNoneWhereItIsNotKnown()
    {
        var kitchen = Build(Panel(kitchen: new(new(1, Now.AddSeconds(-30)), new(6, Now.AddMinutes(-79)), new(3, null), new(1, null)))).Kitchen!;

        Assert.Equal(11, kitchen.OrderCount);
        Assert.Equal(
            [("new", null), ("preparing", "Dashboard.Kitchen.Oldest(1/19)"), ("ready", null), ("way", (string?)null)],
            kitchen.Stages.Select(s => (s.Key, s.Oldest)));

        // Nothing to approve: the row goes, unless the whole kitchen is empty.
        Assert.DoesNotContain(Build(Panel(kitchen: Kitchen(waiting: DashboardStage.Empty) with { Preparing = new(1, Now) })).Kitchen!.Stages, s => s.Key == "new");
        Assert.Equal(4, Build(Panel()).Kitchen!.Stages.Count);
    }

    [Theory]
    [InlineData(112, 100, true, "12")]
    [InlineData(88, 100, false, "12")]
    [InlineData(300, 100, true, "200")]
    public void TheValue_IsComparedWithTheSamePartOfLastWeeksDay(int today, int before, bool more, string percent)
    {
        var day = Build(Panel(value: today, weekAgo: WeekAgo(before, 4))).Day!;

        Assert.Equal((more, $"%{percent}"), (day.Change!.IsMore, day.Change.Percent));
        Assert.Equal($"Dashboard.Day.WeekAgoValue(Dashboard.LastWeekday.Wednesday|₺{before},00)", day.ValueNote);
        Assert.Equal("Dashboard.Day.WeekAgo(4)", day.Measures[0].Note);
        Assert.Equal($"Dashboard.Day.WeekAgo(₺{before / 4})", day.Measures[1].Note);
    }

    [Fact]
    public void WithoutAnythingToCompare_NoChangeIsShown()
    {
        // The day had orders, none of them until this hour: a zero has no percentage.
        var later = Build(Panel(value: 50, weekAgo: new(new(2026, 12, 23), 0, 0m, Hours((21, 3))))).Day!;
        Assert.Null(later.Change);
        Assert.Equal("Dashboard.LastWeekday.Wednesday", later.LastWeekday);
        Assert.Null(later.Measures[1].Note);

        // No order on that day, a day that could not be read, and the same value.
        foreach (var weekAgo in new[] { WeekAgo(0, 0), null })
        {
            var none = Build(Panel(value: 50, weekAgo: weekAgo)).Day!;
            Assert.Null(none.Change);
            Assert.Null(none.ValueNote);
            Assert.Null(none.LastWeekday);
            Assert.All(none.Chart.Hours, hour => Assert.Null(hour.LastWeekCount));
        }
        Assert.Null(Build(Panel(value: 100, weekAgo: WeekAgo(100, 4))).Day!.Change);
    }

    [Fact]
    public void TheChart_StartsAtTenOrTheFirstOrder_LeavesTheHoursToComeEmpty_AndSharesOneAxis()
    {
        var chart = Build(Panel(hours: Hours((9, 1), (13, 13), (19, 11)), weekAgo: new(new(2026, 12, 23), 5, 10m, Hours((8, 2), (19, 12), (21, 3))))).Day!.Chart;

        Assert.Equal(Enumerable.Range(8, 16), chart.Hours.Select(h => h.Hour));
        Assert.Equal(["0", "4", "8", "12", "16"], chart.Ticks.Select(t => t.Label));
        Assert.Equal(0, chart.Hours[0].Count);
        Assert.Null(chart.Hours.Single(h => h.Hour == 20).Count);
        Assert.Equal(3, chart.Hours.Single(h => h.Hour == 21).LastWeekCount);
        var now = chart.Hours.Single(h => h.IsNow);
        Assert.Equal((19, 11d / 16 * 100), (now.Hour, now.Percent));
        // Only the busiest hour and the hour now have their number, above whichever is higher.
        Assert.Equal([(13, 13d / 16 * 100), (19, 12d / 16 * 100)], chart.Hours.Where(h => h.ValuePercent is not null).Select(h => (h.Hour, h.ValuePercent!.Value)));
        Assert.False(now.IsMinor);
        Assert.Contains("19:00-20:00: 11 Dashboard.Orders, Dashboard.LastWeekday.Wednesday 12", now.Tip, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "0 4 8 12")]
    [InlineData(1, "0 1 2 3")]
    [InlineData(12, "0 4 8 12")]
    [InlineData(37, "0 10 20 30 40")]
    [InlineData(900, "0 400 800 1.200")]
    public void TheAxis_HasWholeSteps_ThatHoldTheBusiestHour(int most, string ticks) =>
        Assert.Equal(ticks, string.Join(' ', Build(Panel(hours: Hours((12, most)))).Day!.Chart.Ticks.Select(t => t.Label)));

    [Fact]
    public void ThePlatforms_KeepTheirOrder_AndOnlyWhoMayConnectGetsTheLink()
    {
        var panel = Panel() with { Platforms = [new(FoodPlatform.Yemeksepeti, DashboardPlatformState.Problem)] };

        var rows = Build(panel, Owner).Platforms!;
        Assert.Equal([(FoodPlatform.TrendyolYemek, false), (FoodPlatform.Yemeksepeti, true)], rows.Select(r => (r.Platform, r.IsConnected)));
        Assert.Equal("/platform-connections/create?platform=TrendyolYemek", rows[0].ConnectUrl);
        Assert.Null(rows[1].ConnectUrl);
        Assert.All(Build(panel, Viewer).Platforms!, row => Assert.Null(row.ConnectUrl));

        // Connections that could not be read are not called missing.
        Assert.Empty(Build(panel with { Platforms = null }).Platforms!);
        Assert.DoesNotContain(Build(panel with { Platforms = null }).Health, label => label.Text.Contains("Platform", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(DashboardPlatformState.Open, DashboardTone.Good, "PlatformOpen")]
    [InlineData(DashboardPlatformState.Connected, DashboardTone.Good, "PlatformConnected")]
    [InlineData(DashboardPlatformState.Closed, DashboardTone.Off, "PlatformClosed")]
    [InlineData(DashboardPlatformState.AwaitingFirstSync, DashboardTone.Off, "PlatformFirstSync")]
    [InlineData(DashboardPlatformState.Problem, DashboardTone.Bad, "PlatformProblem")]
    public void AHealthLabel_SaysWhatIsKnownOfThePlatform(DashboardPlatformState state, DashboardTone tone, string key) =>
        Assert.Contains(
            new DashboardHealthLabel(tone, $"Dashboard.Health.{key}(Orders.PlatformTrendyolGoShort)"),
            Build(Panel() with { Platforms = [new(FoodPlatform.TrendyolYemek, state)] }).Health);

    [Fact]
    public void ASetupUnderWay_IsAQuietLabel_InTheLiveScreensWords() =>
        Assert.Contains(
            new DashboardHealthLabel(DashboardTone.Off, "Orders.LiveDisplay.SyncStatus.SettingUp(Orders.PlatformYemeksepeti)"),
            Build(Panel() with { Platforms = [new(FoodPlatform.Yemeksepeti, DashboardPlatformState.SettingUp)] }).Health);

    [Theory]
    [InlineData("tr-TR", "30 Aralık Çarşamba, 19:42")]
    [InlineData("ru-RU", "среда, 30 декабря, 19:42")]
    [InlineData("ar-SA", "الأربعاء 30 ديسمبر، ")]
    [InlineData("en-US", "Wednesday, December 30, 7:42")]
    public void TheDay_IsWrittenAsEachLanguageWritesIt(string culture, string expected) =>
        Assert.StartsWith(expected, In(culture, () => DashboardPresenter.DayAndTime(new DateTime(2026, 12, 30, 19, 42, 0))), StringComparison.Ordinal);

    private static DashboardViewModel Build(
        DashboardPanel panel, DashboardUser? user = null, DashboardStartStep? start = null, IReadOnlyList<OrderRefundNotice>? refunds = null) =>
        In("tr-TR", () => new DashboardPresenter(new KeyLocalizer(), user ?? Owner).Build(panel, start, refunds, refundStates: null));

    private static T In<T>(string culture, Func<T> build)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = Wasla.Application.Printing.GregorianCulture.For(CultureInfo.GetCultureInfo(culture));
        try
        {
            return build();
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    /// <summary>A read of everything, with no work waiting and both platforms connected.</summary>
    private static DashboardPanel Panel(
        decimal value = 0m, IReadOnlyList<int>? hours = null, DashboardWeekAgo? weekAgo = null, DashboardKitchen? kitchen = null, DashboardPrinting? printing = null,
        IReadOnlyList<DashboardResult.RecentOrderRow>? recent = null)
    {
        var filter = new OrderReportFilter(OrderReportFilters.ForPreset(OrderReportPreset.Today, Now, TimeZoneHelper.ResolveTurkeyTimeZone()), null);
        var figures = OrderReportFigures.ForStatus(OrderStatus.Delivered, value == 0m ? 0 : 1, value);
        return new DashboardPanel(
            Now,
            new DashboardDay(new OrderReport(filter, "TRY", Now, figures, [], [], [], []), hours ?? new int[24]),
            weekAgo,
            kitchen ?? Kitchen(DashboardStage.Empty),
            recent ?? [new(Guid.NewGuid(), FoodPlatform.TrendyolYemek, "1", OrderStatus.Delivered, "A", 1m, Now, true)],
            [],
            [new(FoodPlatform.Yemeksepeti, DashboardPlatformState.Connected), new(FoodPlatform.TrendyolYemek, DashboardPlatformState.Open)],
            printing ?? Receipts());
    }

    private static DashboardKitchen Kitchen(DashboardStage waiting) => new(waiting, DashboardStage.Empty, DashboardStage.Empty, DashboardStage.Empty);

    private static DashboardPrinting Receipts(int waiting = 0, int stuck = 0, int failed = 0, LiveScreenPrintBridgePresence presence = LiveScreenPrintBridgePresence.Seen) =>
        new(new LiveScreenPrintingStatus(waiting, stuck, failed, presence), null, NeverConnected: false);

    private static DashboardWeekAgo WeekAgo(int value, int count) => new(new DateOnly(2026, 12, 23), count, value, Hours((12, count)));

    private static int[] Hours(params (int Hour, int Count)[] filled)
    {
        var hours = new int[24];
        foreach (var (hour, count) in filled)
            hours[hour] = count;
        return hours;
    }

    /// <summary>The key, and the values of a text with values.</summary>
    private sealed class KeyLocalizer : IStringLocalizer
    {
        public LocalizedString this[string name] => name switch
        {
            // The elapsed-time helper formats these itself.
            "Orders.LiveScreen.ElapsedMinutes" => new(name, "{0}"),
            "Orders.LiveScreen.ElapsedHoursMinutes" => new(name, "{0}/{1}"),
            _ => new(name, name)
        };

        public LocalizedString this[string name, params object[] arguments] => new(name, $"{name}({string.Join('|', arguments)})");

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }
}
