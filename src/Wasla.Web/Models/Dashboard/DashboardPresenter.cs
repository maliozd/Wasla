using System.Globalization;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Dashboard;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Orders;
using Wasla.Application.PlatformConnections;
using Wasla.Application.Reports;
using Wasla.Application.Time;
using Wasla.Domain.Enums;
using Wasla.Web.Models.Reports;
using Wasla.Web.Ui;

namespace Wasla.Web.Models.Dashboard;

/// <summary>
/// Turns what was read for the Panel into what the page draws: which work comes first, the words, and the chart's scale. It
/// adds no figure of its own; every number is a stored count or value, a share of two of them, or their difference.
/// </summary>
public sealed class DashboardPresenter(IStringLocalizer localizer, DashboardUser user)
{
    public const string LiveScreenPath = "/orders/live-display";
    public const string DevicesPath = "/print-bridge/devices";
    public const string ReceiptsPath = DevicesPath + "#recent-print-activity";

    private const int FirstHour = 10;
    private const int LastHour = 23;

    /// <param name="refunds">The waiting refund requests; null when they could not be read.</param>
    /// <param name="ownPage">Set while the restaurant's own order page is stopped (WAS-410); it comes before the work.</param>
    public DashboardViewModel Build(
        DashboardPanel panel,
        DashboardStartStep? startStep,
        IReadOnlyList<OrderRefundNotice>? refunds,
        IReadOnlyDictionary<Guid, OrderRefundState>? refundStates,
        OwnChannelStoppedNotice? ownPage = null)
    {
        var now = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(panel.ReadAtUtc, DateTimeKind.Utc), TimeZoneHelper.ResolveTurkeyTimeZone());
        var work = Work(panel, refunds, startStep is not null);
        if (ownPage is not null)
        {
            var closed = new DashboardWorkItem("bi-pause-circle", DashboardTone.Off, L("OwnChannel.Stopped"), ReopensOwnPage: ownPage.MayReopen);
            work = work is null ? new DashboardWork(DashboardTone.Off, [closed], ActionText: null, ActionIsPrimary: false) : work with { Items = [closed, .. work.Items] };
        }

        var hasOrders = panel.RecentOrders is not { Count: 0 };
        return new DashboardViewModel
        {
            Now = DayAndTime(now),
            Time = now.ToString("t", CultureInfo.CurrentCulture),
            Today = DateOnly.FromDateTime(now),
            Health = Health(panel),
            Work = work,
            Start = startStep is { } step ? new DashboardStart(step, ConnectedPlatforms(panel), hasOrders, IsPrimary: work is not { ActionIsPrimary: true }, PlatformNotDone(panel), PrinterSetUpFirst(panel, step)) : null,
            WaitingRefunds = refunds ?? [],
            Day = panel.Today is { } today ? Day(today, panel.WeekAgo, now, hasOrders) : null,
            Kitchen = panel.Kitchen is { } kitchen ? Kitchen(kitchen, panel.Today, panel.ReadAtUtc) : null,
            RecentOrders = panel.RecentOrders?.Select(o => new DashboardViewModel.RecentOrderRow
            {
                Id = o.Id,
                Platform = o.Platform,
                Codes = OrderCodeDisplay.For(o.WaslaOrderNumber, o.ExternalOrderCode, o.ShortOrderCode),
                Status = o.Status,
                CustomerName = o.CustomerName,
                CustomerDataRemoved = o.CustomerDataRemoved,
                TotalAmount = o.TotalAmount,
                TotalIsUnknown = o.TotalIsUnknown,
                OrderedAtUtc = o.OrderedAtUtc,
                OrderedAtIsFromPlatform = o.OrderedAtIsFromPlatform,
                RefundState = refundStates is not null && refundStates.TryGetValue(o.Id, out var state) ? state : null
            }).ToList(),
            // Said only when the connections were read and there is none; the steps may already offer to connect one.
            NoPlatform = panel.RecentOrders is { Count: 0 } && panel.Platforms is { Count: 0 }
                ? new NoPlatformNotice(user.MayManageConnections, ShowAction: startStep != DashboardStartStep.ConnectPlatform)
                : null,
            Platforms = Platforms(panel),
            BestSellers = panel.BestSellers is { } products
                ? products.Select(p => new DashboardProductRow(p.Name, p.Quantity, Percent(p.Quantity, products.Max(x => x.Quantity)))).ToList()
                : null
        };
    }

    private IReadOnlyList<DashboardHealthLabel> Health(DashboardPanel panel)
    {
        var labels = new List<DashboardHealthLabel>();
        if (panel.Platforms is { Count: 0 })
            labels.Add(new(DashboardTone.Off, L("Orders.LiveDisplay.SyncStatus.NotConnected")));
        labels.AddRange((panel.Platforms ?? []).OrderBy(p => ReportPresenter.PlatformOrder(p.Platform)).Select(PlatformLabel));

        // Nothing is said about a printer whose computer could not be looked up.
        if (panel.Printing is { Status.PrintBridge: not LiveScreenPrintBridgePresence.Unknown } printing)
        {
            labels.Add(printing.Status.PrintBridge == LiveScreenPrintBridgePresence.Seen
                ? new(DashboardTone.Good, L("Dashboard.Health.PrinterConnected"))
                : new(PrinterIsGone(printing) ? DashboardTone.Bad : DashboardTone.Off, L("Dashboard.Health.PrinterNotConnected")));
        }

        return labels;
    }

    private DashboardHealthLabel PlatformLabel(DashboardPlatform platform)
    {
        var (tone, key) = platform.State switch
        {
            DashboardPlatformState.Open => (DashboardTone.Good, "Dashboard.Health.PlatformOpen"),
            DashboardPlatformState.Closed => (DashboardTone.Off, "Dashboard.Health.PlatformClosed"),
            DashboardPlatformState.AwaitingFirstSync => (DashboardTone.Off, "Dashboard.Health.PlatformFirstSync"),
            DashboardPlatformState.SettingUp => (DashboardTone.Off, "Orders.LiveDisplay.SyncStatus.SettingUp"),
            DashboardPlatformState.Problem => (DashboardTone.Bad, "Dashboard.Health.PlatformProblem"),
            _ => (DashboardTone.Good, "Dashboard.Health.PlatformConnected")
        };
        return new(tone, L(key, Name(platform.Platform)));
    }

    /// <summary>A printer computer that worked before and is not seen now. One that never connected is a setup to finish.</summary>
    private static bool PrinterIsGone(DashboardPrinting? printing) =>
        printing is { Status.PrintBridge: LiveScreenPrintBridgePresence.NotSeen, NeverConnected: false };

    /// <summary>
    /// The strip under the heading: a printer that stopped comes first, then the orders to approve, then the receipts that
    /// did not print. Without any it says so, and says only what was read.
    /// </summary>
    private DashboardWork? Work(DashboardPanel panel, IReadOnlyList<OrderRefundNotice>? refunds, bool hasStartSteps)
    {
        var items = new List<DashboardWorkItem>();
        var receipts = panel.Printing?.Status;
        var notPrinted = receipts is null ? 0 : receipts.WaitingReceipts + receipts.FailedReceipts;
        var printerIsGone = PrinterIsGone(panel.Printing);

        if (printerIsGone)
        {
            var zone = TimeZoneHelper.ResolveTurkeyTimeZone();
            var seen = panel.Printing!.LastSeenDevice is { } device
                ? L("Dashboard.Work.PrinterSeen", device.Name, OrderUiHelper.FormatReceivedAtUtc(device.LastSeenAtUtc, zone, OrderReportFilters.LocalToday(panel.ReadAtUtc, zone)))
                : null;
            var stopped = notPrinted > 0 ? L("Dashboard.Work.NotPrinted", ReportFormat.Count(notPrinted)) + "." : L("Dashboard.Work.PrinterStopped");
            items.Add(new("bi-printer", DashboardTone.Bad, L("Dashboard.Health.PrinterNotConnected"), string.Join(" ", new[] { seen, stopped }.OfType<string>()),
                user.MayOpenDevices ? new DashboardLink(DevicesPath, L("Dashboard.Work.OpenDevices")) : null));
        }

        var waiting = panel.Kitchen?.New ?? DashboardStage.Empty;
        if (waiting.OrderCount > 0)
        {
            items.Add(new("bi-hourglass-split", DashboardTone.Waiting, L("Dashboard.Work.Approval", ReportFormat.Count(waiting.OrderCount)),
                printerIsGone ? null : Minutes(waiting, panel.ReadAtUtc) switch
                {
                    null => null,
                    < 60 and var minutes => L("Dashboard.Work.OldestMinutes", minutes),
                    { } minutes => L("Dashboard.Kitchen.Oldest", OrderUiHelper.FormatMinutes(minutes, localizer))
                }));
        }

        if (!printerIsGone && receipts is not null && notPrinted + receipts.StuckReceipts > 0)
        {
            // A receipt that was taken and not reported may have printed, so it is not counted as "not printed".
            var stuck = receipts.StuckReceipts > 0 ? L("Orders.LiveDisplay.PrintStatus.Stuck", ReportFormat.Count(receipts.StuckReceipts)) : null;
            items.Add(new("bi-printer", DashboardTone.Waiting,
                notPrinted > 0 ? L("Dashboard.Work.NotPrinted", ReportFormat.Count(notPrinted)) : stuck!,
                notPrinted > 0 ? stuck : null,
                user.MayOpenDevices ? new DashboardLink(ReceiptsPath, L("Dashboard.Work.SeeReceipts")) : null));
        }

        var tone = printerIsGone ? DashboardTone.Bad : DashboardTone.Waiting;
        if (panel.Kitchen is null)
        {
            items.Add(new("bi-question-circle", DashboardTone.Off, L("Dashboard.Work.ApprovalUnknown")));
            tone = items.Count > 1 ? tone : DashboardTone.Off;
        }
        else if (items.Count == 0)
        {
            if (hasStartSteps)
                return null;
            tone = DashboardTone.Good;
            items.Add(panel.Printing is null
                ? new("bi-check-circle-fill", tone, L("Dashboard.Work.NoApproval"), L("Dashboard.Work.ReceiptsUnknown"))
                // A refund request waits, or may wait, so "no waiting work" would not be true.
                : refunds is not { Count: 0 }
                    ? new("bi-check-circle-fill", tone, L("Dashboard.Work.NoApproval"), L("Dashboard.Work.NoUnprinted"))
                    : new("bi-check-circle-fill", tone, L("Dashboard.Work.None"), L("Dashboard.Work.NoneNote")));
        }

        return waiting.OrderCount > 0
            ? new DashboardWork(tone, items, L(user.MayApprove ? "Dashboard.Work.Approve" : "Dashboard.Work.See"), ActionIsPrimary: true)
            : new DashboardWork(tone, items, L("Setup.OpenLiveScreen"), ActionIsPrimary: false);
    }

    /// <summary>The first step never calls a platform connected whose label above it says otherwise.</summary>
    private static bool IsConnected(DashboardPlatform platform) =>
        platform.State is not (DashboardPlatformState.SettingUp or DashboardPlatformState.Problem);

    private string? ConnectedPlatforms(DashboardPanel panel) => panel.Platforms?.Where(IsConnected).ToList() switch
    {
        [var one] => L("Dashboard.Start.PlatformDone", Name(one.Platform)),
        { Count: > 1 } => L("Dashboard.Start.PlatformsDone"),
        _ => null
    };

    private DashboardStartPlatform? PlatformNotDone(DashboardPanel panel)
    {
        if (panel.Platforms is not { Count: > 0 } platforms || platforms.Any(IsConnected))
            return null;

        var platform = platforms.MinBy(p => ReportPresenter.PlatformOrder(p.Platform))!;
        return platform.State == DashboardPlatformState.SettingUp
            ? new(Name(platform.Platform), L(YemeksepetiSetupPresentation.SubtitleKey(PlatformConnectionListState.AwaitingApproval)))
            : new(PlatformLabel(platform).Text, Note: null);
    }

    /// <summary>A printer that was set up while the platform is still next. The step says what the printer's label above it says.</summary>
    private DashboardStartPrinter? PrinterSetUpFirst(DashboardPanel panel, DashboardStartStep step)
    {
        if (step != DashboardStartStep.ConnectPlatform)
            return null;

        return panel.Printing is { Status.PrintBridge: LiveScreenPrintBridgePresence.Seen }
            ? new(L("Dashboard.Health.PrinterConnected"), IsConnected: true)
            : PrinterIsGone(panel.Printing) ? new(L("Dashboard.Health.PrinterNotConnected"), IsConnected: false) : null;
    }

    private DashboardDayCard Day(DashboardDay today, DashboardWeekAgo? weekAgo, DateTime now, bool hasOrders)
    {
        var figures = today.Report.Summary;
        var before = weekAgo is { HasOrders: true } ? weekAgo : null;
        var weekday = before is null ? null : L($"Dashboard.LastWeekday.{before.Date.DayOfWeek}");

        return new DashboardDayCard(
            ReportFormat.Money(figures.OrderValue),
            before is null ? null : Change(figures.OrderValue, before.OrderValueUntilNow),
            before is not null
                ? L("Dashboard.Day.WeekAgoValue", weekday!, ReportFormat.Money(before.OrderValueUntilNow))
                : hasOrders ? null : L("Dashboard.Day.FirstOrder"),
            [
                new(L("Dashboard.Day.Orders"), ReportFormat.Count(figures.OrderCount),
                    before is null ? null : L("Dashboard.Day.WeekAgo", ReportFormat.Count(before.OrderCountUntilNow))),
                new(L("Dashboard.Day.Average"), ReportFormat.Money(Average(figures.OrderValue, figures.OrderCount)),
                    Average(before?.OrderValueUntilNow ?? 0m, before?.OrderCountUntilNow ?? 0) is { } average ? L("Dashboard.Day.WeekAgo", ReportFormat.WholeMoney(average)) : null),
                new(L("Dashboard.Day.Cancelled"), ReportFormat.Count(figures.CancelledOrderCount),
                    figures.CancellationRate is { } rate and > 0m ? L("Dashboard.Day.CancelledShare", WholePercent(rate)) : null)
            ],
            weekday,
            Chart(today.Hours, before?.Hours, now, weekday),
            LinksToReport: user.HasReports);
    }

    private static decimal? Average(decimal value, int count) => count == 0 ? null : value / count;

    private DashboardChange? Change(decimal value, decimal before)
    {
        if (before <= 0m)
            return null;
        var change = Math.Round((value - before) / before, 2, MidpointRounding.AwayFromZero);
        if (change == 0m)
            return null;
        var percent = WholePercent(Math.Abs(change));
        return new DashboardChange(change > 0m, percent, L(change > 0m ? "Dashboard.Day.More" : "Dashboard.Day.Less", percent));
    }

    private static string WholePercent(decimal fraction) => fraction.ToString("P0", CultureInfo.CurrentCulture);

    /// <summary>
    /// The hours from 10 to 23, and earlier ones back to the first hour with an order on either day. Both days share one
    /// axis, which starts at 0 and has whole steps.
    /// </summary>
    private DashboardChart Chart(IReadOnlyList<int> today, IReadOnlyList<int>? before, DateTime now, string? weekday)
    {
        var first = Enumerable.Range(0, 24).First(hour => hour == FirstHour || hour == now.Hour || today[hour] > 0 || before?[hour] > 0);
        var most = Math.Max(today.Max(), before?.Max() ?? 0);
        var step = AxisStep(most);
        var axis = step * Math.Max(3, (most + step - 1) / step);
        var busiest = today.Max() == 0 ? -1 : today.ToList().IndexOf(today.Max());

        var hours = Enumerable.Range(first, LastHour - first + 1).Select(hour =>
        {
            int? count = hour <= now.Hour ? today[hour] : null;
            var last = before?[hour];
            var isNow = hour == now.Hour;
            var tip = ReportFormat.HourRange(hour)
                + (count is { } c ? $": {ReportFormat.Count(c)} {L("Dashboard.Orders")}" : ":")
                + (last is { } l ? $"{(count is null ? "" : ",")} {weekday} {ReportFormat.Count(l)}" : "");
            return new DashboardChartHour(
                hour, count, Percent(count ?? 0, axis), last, Percent(last ?? 0, axis),
                count > 0 && (isNow || hour == busiest) ? Percent(Math.Max(count.Value, last ?? 0), axis) : null,
                isNow, IsMinor: !isNow && ((hour - first) % 2 == 1 || Math.Abs(hour - now.Hour) == 1), count is null && last is null ? ReportFormat.HourRange(hour) : tip);
        }).ToList();

        var ticks = Enumerable.Range(0, (axis / step) + 1).Select(i => new DashboardChartTick(ReportFormat.Count(i * step), Percent(i * step, axis))).ToList();
        return new DashboardChart(ticks, hours, IsEmpty: most == 0);
    }

    /// <summary>A step that puts at most four gridlines above 0. Without orders it is 4, as a small restaurant's day has it.</summary>
    private static int AxisStep(int most)
    {
        if (most == 0)
            return 4;
        for (var power = 1; ; power *= 10)
        {
            foreach (var factor in new[] { 1, 2, 4, 5 })
            {
                if (factor * power * 4 >= most)
                    return factor * power;
            }
        }
    }

    private DashboardKitchenCard Kitchen(DashboardKitchen kitchen, DashboardDay? today, DateTime readAtUtc)
    {
        DashboardStageRow Row(string key, string name, DashboardStage stage) =>
            new(key, name, stage.OrderCount, Minutes(stage, readAtUtc) is { } minutes ? L("Dashboard.Kitchen.Oldest", OrderUiHelper.FormatMinutes(minutes, localizer)) : null);

        var rows = new List<DashboardStageRow>();
        // Without an order to approve the row says nothing, unless every stage is empty.
        if (kitchen.New.OrderCount > 0 || kitchen.OrderCount == 0)
            rows.Add(Row("new", L("Dashboard.Kitchen.Approval"), kitchen.New));
        rows.Add(Row("preparing", L("OrderStatus.Preparing"), kitchen.Preparing));
        rows.Add(Row("ready", L("OrderStatus.ReadyForPickup"), kitchen.Ready));
        rows.Add(Row("way", L("OrderStatus.OnTheWay"), kitchen.OnTheWay));

        var figures = today?.Report.Summary;
        return new DashboardKitchenCard(kitchen.OrderCount, rows, figures?.CompletedOrderCount, figures?.CancelledOrderCount);
    }

    /// <summary>Whole minutes since the stage's oldest order waits; null when that is not known or not a minute yet.</summary>
    private static int? Minutes(DashboardStage stage, DateTime readAtUtc) =>
        stage.WaitingSinceUtc is { } since && (int)Math.Floor((readAtUtc - since).TotalMinutes) is > 0 and var minutes ? minutes : null;

    /// <summary>
    /// Every platform Wasla connects, with today's orders. One that is not connected and has none says so. When the
    /// connections could not be read only the platforms with orders are listed.
    /// </summary>
    private IReadOnlyList<DashboardPlatformRow>? Platforms(DashboardPanel panel)
    {
        if (panel.Today is null)
            return null;

        var report = panel.Today.Report;
        var figures = report.Platforms.ToDictionary(p => p.Platform, p => p.Figures);
        var connected = panel.Platforms?.Select(p => p.Platform).ToHashSet();
        return figures.Keys
            .Union(connected is null ? [] : PlatformConnectionListRules.DisplayOrder)
            .Union(connected ?? [])
            .OrderBy(ReportPresenter.PlatformOrder)
            .Select(platform =>
            {
                var of = figures.GetValueOrDefault(platform, OrderReportFigures.Empty);
                var isConnected = connected?.Contains(platform) ?? true;
                return new DashboardPlatformRow(
                    platform, isConnected, of.OrderCount, of.OrderValue, Percent(of.OrderValue, report.Summary.OrderValue),
                    !isConnected && user.MayManageConnections ? PlatformConnectionListPresentation.ConnectUrl(platform) : null);
            })
            .ToList();
    }

    /// <summary>"30 Aralık Çarşamba, 19:42", in the order each language writes it.</summary>
    public static string DayAndTime(DateTime local)
    {
        var culture = CultureInfo.CurrentCulture;
        var (day, comma) = culture.TwoLetterISOLanguageName switch
        {
            "tr" => ("d MMMM dddd", ", "),
            "ar" => ("dddd d MMMM", "، "),
            "ru" => ("dddd, d MMMM", ", "),
            _ => ("dddd, MMMM d", ", ")
        };
        return local.ToString(day, culture) + comma + local.ToString("t", culture);
    }

    private static double Percent(decimal part, decimal whole) => whole <= 0m ? 0d : (double)Math.Clamp(part / whole * 100m, 0m, 100m);

    private string Name(FoodPlatform platform) => L(ReportFormat.PlatformShortKey(platform));

    private string L(string key) => localizer[key].Value;

    private string L(string key, params object[] arguments) => localizer[key, arguments].Value;
}
