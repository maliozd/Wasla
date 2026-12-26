using Wasla.PrintBridge.Localization;
using Wasla.PrintBridge.Models;
using Wasla.PrintBridge.Services;

namespace Wasla.PrintBridge.WebShell;

/// <summary>
/// One receipt as the page may show it, in the list and on the paper under the printer: the order's codes, the platform,
/// the time and the outcome. Never the receipt's content, the customer, a raw error text or a server id.
/// </summary>
/// <param name="Ref">Opaque per-session handle; the page never sees the server job id.</param>
/// <param name="Day">The receipt's day as a heading: today, yesterday with its date, or the date.</param>
/// <param name="Today">Whether <paramref name="Day"/> is today on this computer.</param>
/// <param name="Time">Hours and minutes; the same in every language.</param>
/// <param name="Number">The restaurant's own order number (WAS-358), or empty for an order without one.</param>
/// <param name="Codes">The platform's codes, or a short job code when nothing else is known. Reads left to right.</param>
/// <param name="Platform">The platform's short name, or empty when it is not known.</param>
/// <param name="Logo">One of <see cref="ShellPlatformLogos"/>, or null for a platform the page has no logo for.</param>
/// <param name="Status">One of <see cref="ShellReceiptStatuses"/>.</param>
/// <param name="Detail">What the user should know or do about this receipt, or null when there is nothing to add.</param>
/// <param name="CanResolve">The user can say here whether this receipt printed (WAS-61).</param>
public sealed record ShellReceipt(
    string Ref,
    string Day,
    bool Today,
    string Time,
    string Number,
    string Codes,
    string Platform,
    string? Logo,
    string Status,
    string StatusLabel,
    string? Detail,
    bool CanReprint,
    bool CanResolve);

/// <summary>The platform logos the page has (<c>shell-ui/platforms</c>, the files Wasla Web serves).</summary>
public static class ShellPlatformLogos
{
    public const string TrendyolGo = "trendyol-go";

    public const string Yemeksepeti = "yemeksepeti";

    public static string? For(string? platform) => platform switch
    {
        "TrendyolYemek" => TrendyolGo,
        "Yemeksepeti" => Yemeksepeti,
        _ => null
    };
}

public static class ShellReceiptStatuses
{
    /// <summary>Sent to the printer.</summary>
    public const string Printed = "printed";

    public const string Printing = "printing";

    /// <summary>Received, or waiting in the Windows print queue.</summary>
    public const string Pending = "pending";

    /// <summary>Not printed.</summary>
    public const string Failed = "failed";

    /// <summary>Sent to the printer, but Wasla refused the report of it.</summary>
    public const string Unreported = "unreported";

    /// <summary>Handled elsewhere or no longer waiting.</summary>
    public const string Skipped = "skipped";

    /// <summary>Whether it printed is not known; somebody has to look at the printer.</summary>
    public const string Uncertain = "uncertain";

    public static readonly IReadOnlyList<string> All = [Printed, Printing, Pending, Failed, Unreported, Skipped, Uncertain];
}

/// <summary>Projects a record of the engine's local print history into a <see cref="ShellReceipt"/>.</summary>
public sealed class ShellReceipts
{
    /// <summary>Every resource key a receipt may show.</summary>
    public static readonly IReadOnlyList<string> ResourceKeys =
    [
        "PrintHistory.Filter.Today",
        "Shell.History.Yesterday",
        "JobStatus.Printed",
        "JobStatus.Printing",
        "JobStatus.Pending",
        "JobStatus.Failed",
        "JobStatus.Unreported",
        "JobStatus.Skipped",
        "JobStatus.Uncertain",
        "Shell.History.Error.Printer",
        "Shell.History.Error.Server",
        "Shell.History.Error.CheckedByUser",
        "Shell.History.Error.Generic",
        "Shell.History.Error.Unreported",
        "Shell.History.Skipped",
        "Shell.History.DryRun",
        "Shell.History.InWindowsQueue",
        "Shell.History.Uncertain",
        "Shell.History.UncertainInWasla"
    ];

    private const string CodeSeparator = " · ";
    private const string DryRunNote = "Dry run";

    private readonly PrintBridgeLocalizer _localizer;
    private readonly PrintBridgeCultureService _culture;
    private readonly Func<Guid, string> _refFor;
    private readonly Func<DateTime> _localNow;

    /// <param name="refFor">Gives a job its opaque handle.</param>
    /// <param name="localNow">The computer's local time; a seam for tests.</param>
    public ShellReceipts(
        PrintBridgeLocalizer localizer,
        PrintBridgeCultureService culture,
        Func<Guid, string> refFor,
        Func<DateTime>? localNow = null)
    {
        _localizer = localizer;
        _culture = culture;
        _refFor = refFor;
        _localNow = localNow ?? (() => DateTime.Now);
    }

    public ShellReceipt Create(LocalPrintJobRecord job)
    {
        var localTime = job.DisplayTimeUtc.ToLocalTime();
        var (number, codes) = SplitCodes(job);
        var status = StatusOf(job);
        return new ShellReceipt(
            Ref: _refFor(job.JobId),
            Day: DescribeDay(localTime),
            Today: localTime.Date == _localNow().Date,
            Time: PrintBridgeDateTimeFormatter.FormatTime(localTime),
            Number: number,
            Codes: codes,
            Platform: _localizer.GetShortPlatform(job.Platform),
            Logo: ShellPlatformLogos.For(job.Platform),
            Status: status,
            StatusLabel: _localizer[StatusKey(status)],
            Detail: Describe(job, status) is { } key ? _localizer[key] : null,
            CanReprint: job.Status == LocalPrintJobStatus.Printed,
            CanResolve: PrintBridgeRuntime.CanResolveHere(job));
    }

    /// <summary>Whether <paramref name="job"/>'s latest event was today on this computer.</summary>
    public bool IsToday(LocalPrintJobRecord job) => job.DisplayTimeUtc.ToLocalTime().Date == _localNow().Date;

    public static string StatusOf(LocalPrintJobRecord job) => job.Status switch
    {
        LocalPrintJobStatus.Received => ShellReceiptStatuses.Pending,
        LocalPrintJobStatus.Printing => IsInWindowsQueue(job) ? ShellReceiptStatuses.Pending : ShellReceiptStatuses.Printing,
        LocalPrintJobStatus.Printed => ShellReceiptStatuses.Printed,
        LocalPrintJobStatus.Failed => FailureOf(job) == LocalPrintJobFailureCategory.Report
            ? ShellReceiptStatuses.Unreported
            : ShellReceiptStatuses.Failed,
        LocalPrintJobStatus.Uncertain => ShellReceiptStatuses.Uncertain,
        _ => ShellReceiptStatuses.Skipped
    };

    private static string StatusKey(string status) =>
        "JobStatus." + char.ToUpperInvariant(status[0]) + status[1..];

    private static string? Describe(LocalPrintJobRecord job, string status) => status switch
    {
        ShellReceiptStatuses.Failed when string.Equals(job.StatusNote, PrintBridgeRuntime.NotPrintedByUserNote, StringComparison.Ordinal)
            => "Shell.History.Error.CheckedByUser",
        ShellReceiptStatuses.Failed => FailureOf(job) switch
        {
            LocalPrintJobFailureCategory.Printer => "Shell.History.Error.Printer",
            LocalPrintJobFailureCategory.Server => "Shell.History.Error.Server",
            _ => "Shell.History.Error.Generic"
        },
        ShellReceiptStatuses.Unreported => "Shell.History.Error.Unreported",
        ShellReceiptStatuses.Skipped => "Shell.History.Skipped",
        ShellReceiptStatuses.Uncertain => PrintBridgeRuntime.CanResolveHere(job) ? "Shell.History.Uncertain" : "Shell.History.UncertainInWasla",
        ShellReceiptStatuses.Printed when string.Equals(job.StatusNote, DryRunNote, StringComparison.Ordinal) => "Shell.History.DryRun",
        ShellReceiptStatuses.Pending when IsInWindowsQueue(job) => "Shell.History.InWindowsQueue",
        _ => null
    };

    /// <summary>
    /// The engine keeps an order's codes as one text: the restaurant's own number first when the order has one, then the
    /// platform's codes (<c>OrderCodeDisplay.Line</c>); a text without a separator is the platform's code alone.
    /// </summary>
    private static (string Number, string Codes) SplitCodes(LocalPrintJobRecord job)
    {
        if (string.IsNullOrWhiteSpace(job.OrderDisplay))
            return (string.Empty, job.ShortJobId);

        var text = job.OrderDisplay.Trim();
        var separator = text.IndexOf(CodeSeparator, StringComparison.Ordinal);
        return separator > 0 && text.AsSpan(0, separator).IndexOfAnyExceptInRange('0', '9') < 0
            ? (text[..separator], text[(separator + CodeSeparator.Length)..])
            : (string.Empty, text);
    }

    private string DescribeDay(DateTime localTime)
    {
        var days = (_localNow().Date - localTime.Date).Days;
        var date = PrintBridgeDateTimeFormatter.FormatDay(_culture.CurrentCulture, localTime);
        return days switch
        {
            0 => _localizer["PrintHistory.Filter.Today"],
            1 => $"{_localizer["Shell.History.Yesterday"]} · {date}",
            _ => date
        };
    }

    private static LocalPrintJobFailureCategory FailureOf(LocalPrintJobRecord job) =>
        job.FailureCategory ?? LocalPrintJobFailure.Classify(job.ErrorMessage);

    private static bool IsInWindowsQueue(LocalPrintJobRecord job) =>
        job.Status == LocalPrintJobStatus.Printing
        && string.Equals(job.StatusNote, PrintBridgeRuntime.InWindowsQueueNote, StringComparison.Ordinal);
}
