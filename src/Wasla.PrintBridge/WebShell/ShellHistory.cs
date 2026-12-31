using System.Security.Cryptography;
using Wasla.PrintBridge.Hosting;
using Wasla.PrintBridge.Localization;
using Wasla.PrintBridge.Models;
using Wasla.PrintBridge.Services;

namespace Wasla.PrintBridge.WebShell;

/// <summary>
/// The newest receipts, already localized and formatted for the page: everything from the newest one up to
/// the end of block <see cref="Page"/>. The list only grows, so asking again for the same block refreshes what is shown.
/// </summary>
/// <param name="Page">The last block that is included, counted from 0.</param>
/// <param name="PageSize">Receipts per block.</param>
/// <param name="Total">Kept receipts (that match the search), shown or not.</param>
/// <param name="CountLabel"><paramref name="Total"/> with its noun, in the language's own plural form.</param>
/// <param name="Empty">What to say when nothing matches, otherwise null.</param>
/// <param name="Days">The days of <paramref name="Items"/>, newest first, each with the number of all its receipts.</param>
public sealed record ShellHistoryPage(
    int Page,
    int PageSize,
    int Total,
    bool HasNext,
    bool Filtered,
    string CountLabel,
    string? Empty,
    IReadOnlyList<ShellHistoryDay> Days,
    IReadOnlyList<ShellReceipt> Items);

/// <param name="Day">The day as <see cref="ShellReceipt.Day"/> names it.</param>
public sealed record ShellHistoryDay(string Day, string CountLabel);

/// <summary>
/// Reads the engine's local print history for the page. Receipt content, raw error text, payloads, server job ids and
/// tokens are never included. Reprint requests refer to receipts through opaque handles that only this host can resolve.
/// </summary>
public sealed class ShellHistory
{
    /// <summary>Every resource key the list may show besides those of <see cref="ShellReceipts.ResourceKeys"/>.</summary>
    public static readonly IReadOnlyList<string> ResourceKeys =
    [
        "Shell.History.Count.One",
        "Shell.History.Count.Few",
        "Shell.History.Count.Many",
        "Shell.History.Count.Other",
        "PrintHistory.Empty",
        "PrintHistory.EmptyFiltered"
    ];

    public const int PageSize = 20;

    /// <summary>Enough for the longest list the page can ask for, so no receipt on the screen loses its handle.</summary>
    private const int MaxHandles = (ShellMessageContract.MaxHistoryPage + 1) * PageSize;

    private readonly IPrintBridgeEngine _engine;
    private readonly PrintBridgeLocalizer _localizer;
    private readonly PrintBridgeCultureService _culture;
    private readonly object _sync = new();
    private readonly Dictionary<Guid, string> _refByJob = [];
    private readonly Dictionary<string, Guid> _jobByRef = new(StringComparer.Ordinal);

    public ShellHistory(
        IPrintBridgeEngine engine,
        PrintBridgeLocalizer localizer,
        PrintBridgeCultureService culture,
        Func<DateTime>? localNow = null)
    {
        _engine = engine;
        _localizer = localizer;
        _culture = culture;
        Receipts = new ShellReceipts(localizer, culture, HandleFor, localNow);
    }

    /// <summary>Projects single receipts with the same handles as the list.</summary>
    public ShellReceipts Receipts { get; }

    /// <summary>
    /// The receipts up to and including block <paramref name="page"/>, read from the engine in bounded requests (WAS-61:
    /// the service pages; the app never loads the whole history).
    /// </summary>
    public async Task<ShellHistoryPage> QueryAsync(int page, string? search, CancellationToken ct = default)
    {
        var trimmedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var wanted = (Math.Max(page, 0) + 1) * PageSize;
        // Rows move down while the requests run when a receipt comes in; a row seen twice is kept once.
        var jobs = new Dictionary<Guid, LocalPrintJobRecord>();
        int total;
        IReadOnlyList<PrintBridgeHistoryDay> days;
        for (var request = 0; ; request++)
        {
            var result = await _engine
                .QueryPrintHistoryAsync(trimmedSearch, request, PrintBridgeEngineHost.MaxHistoryPageSize, ct)
                .ConfigureAwait(true);
            total = result.Total;
            days = result.Days;
            foreach (var job in result.Rows)
                jobs[job.JobId] = job;

            var requested = (request + 1) * PrintBridgeEngineHost.MaxHistoryPageSize;
            if (result.Rows.Count == 0 || requested >= Math.Min(total, wanted))
                break;
        }

        var lastPage = total == 0 ? 0 : (total - 1) / PageSize;
        var current = Math.Clamp(page, 0, lastPage);
        var shown = jobs.Values
            .OrderByDescending(j => j.DisplayTimeUtc)
            .Take((current + 1) * PageSize)
            .Select(Receipts.Create)
            .ToArray();

        return new ShellHistoryPage(
            Page: current,
            PageSize: PageSize,
            Total: total,
            HasNext: current < lastPage,
            Filtered: trimmedSearch is not null,
            CountLabel: _localizer.GetPlural("Shell.History.Count", total),
            Empty: shown.Length > 0 ? null : _localizer[trimmedSearch is null ? "PrintHistory.Empty" : "PrintHistory.EmptyFiltered"],
            Days: days
                .Select(d => new ShellHistoryDay(Receipts.DescribeDay(d.Day), _localizer.GetPlural("Shell.History.Count", d.Count)))
                .Where(d => shown.Any(r => r.Day == d.Day))
                .ToArray(),
            Items: shown);
    }

    /// <summary>Server job id for a handle issued by this host, or null for anything else.</summary>
    public Guid? Resolve(string itemRef)
    {
        lock (_sync)
            return _jobByRef.TryGetValue(itemRef, out var jobId) ? jobId : null;
    }

    private string HandleFor(Guid jobId)
    {
        lock (_sync)
        {
            if (_refByJob.TryGetValue(jobId, out var existing))
                return existing;

            if (_refByJob.Count >= MaxHandles)
            {
                _refByJob.Clear();
                _jobByRef.Clear();
            }

            string handle;
            do
            {
                handle = "h" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            }
            while (_jobByRef.ContainsKey(handle));

            _refByJob[jobId] = handle;
            _jobByRef[handle] = jobId;
            return handle;
        }
    }
}
