using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Integrations.Platform.TrendyolGo;

/// <summary>
/// The Trendyol GO branch calls (WAS-270), sent through <see cref="TrendyolGoStoreMenuTransport"/>, so they use the
/// Trendyol GO named client, the API router, the order calls' headers and the <c>/store/meal</c> family limiter only.
/// <list type="bullet">
/// <item><b>Read.</b> <c>GET /integrator/store/meal/suppliers/{supplierId}/stores?page&amp;size</c> lists the supplier's
/// restaurants; no single-store read is documented. A lookup reads <see cref="PageSize"/> stores a page from page 0
/// (0-based, as E1 read the first page on Stage) and stops at the page that holds the connection's store, at the last
/// page (<c>totalPages</c>) or after <see cref="MaxPages"/> pages. Only the restaurant whose <c>id</c> equals the
/// connection's <c>StoreId</c> is used; every other restaurant of the supplier is ignored. A lookup that ends without it
/// is <see cref="PlatformCallFailure.StoreNotFound"/>, never open or closed.</item>
/// <item><b>Write.</b> <c>PUT .../suppliers/{supplierId}/stores/{storeId}/status</c> with <c>{"status":"OPEN"}</c> or
/// <c>{"status":"CLOSED"}</c>, sent once.</item>
/// <item><b>Working hours</b> are read for display only; nothing here writes them.</item>
/// </list>
/// The status call names both ids, so the order calls' fallback that uses the store id as the supplier id is not used:
/// every store call needs the connection's own <c>SupplierId</c> and <c>StoreId</c>. Before the first write for a
/// connection, supplier and store, a lookup in this process must have found the store in the supplier's list; when none
/// has, the write first runs one and sends nothing unless it finds the store.
/// </summary>
/// <remarks>
/// A singleton. It keeps only which (connection, supplier, store) a lookup found, never provider data or credentials.
/// Real mode only: Mock mode never creates it.
/// </remarks>
internal sealed class TrendyolGoStoreClient : IPlatformStoreClient
{
    /// <summary>The documented maximum page size of the store list.</summary>
    internal const int PageSize = 50;

    /// <summary>The page cap of one lookup (1,000 stores), the cap package polling uses.</summary>
    internal const int MaxPages = 20;

    /// <summary>Above this many confirmed branches the record is cleared, so it cannot grow without bound.</summary>
    internal const int MaxConfirmedBranches = 10_000;

    internal const string ReadOperation = "ReadStores";
    internal const string WriteOperation = "SetBranchStatus";

    private readonly TrendyolGoStoreMenuTransport _transport;
    private readonly ILogger<TrendyolGoStoreClient> _logger;
    private readonly ConcurrentDictionary<BranchKey, byte> _found = new();

    public TrendyolGoStoreClient(TrendyolGoStoreMenuTransport transport, ILogger<TrendyolGoStoreClient> logger)
    {
        _transport = transport;
        _logger = logger;
    }

    public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;

    /// <summary>
    /// One lookup: however many pages it reads, it is one read of the branch. A page that fails ends the lookup with
    /// that page's result; nothing is repeated.
    /// </summary>
    public async Task<PlatformCallResult<PlatformBranch>> ReadBranchAsync(ProviderConnectionContext connection, CancellationToken ct)
    {
        var key = BranchKey.For(connection);
        var lookup = await LookUpAsync(connection, key, ct);
        if (!lookup.IsSuccess)
            return PlatformCallResult<PlatformBranch>.Failed(lookup.Call);

        var store = lookup.Value;
        var branch = new PlatformBranch(
            key.StoreId,
            TextOf(store.Name),
            StatusOf(connection, store.WorkingStatus),
            WorkingHoursOf(connection, store.WorkingHours));
        return PlatformCallResult<PlatformBranch>.Success(branch, lookup.StatusCode);
    }

    /// <summary>
    /// Sends the status write once. When no lookup in this process has found the branch under the supplier yet, one
    /// lookup runs first; if it does not succeed, no write is sent and its result is returned: a
    /// <see cref="PlatformCallFailure.StoreNotFound"/> or a failed list read on a write result therefore means nothing
    /// was written.
    /// </summary>
    public async Task<PlatformCallResult> SetBranchStatusAsync(ProviderConnectionContext connection, PlatformBranchStatus status, CancellationToken ct)
    {
        var key = BranchKey.For(connection);
        var value = status switch
        {
            PlatformBranchStatus.Open => "OPEN",
            PlatformBranchStatus.Closed => "CLOSED",
            _ => throw new ArgumentOutOfRangeException(nameof(status), status, "A branch can only be set to Open or Closed.")
        };

        if (!_found.ContainsKey(key))
        {
            var lookup = await LookUpAsync(connection, key, ct);
            if (!lookup.IsSuccess)
                return lookup.Call;
        }

        return await _transport.WriteAsync(connection, WriteOperation, HttpMethod.Put, StatusPath(key), new StatusBody(value), ct);
    }

    private async Task<PlatformCallResult<TrendyolGoStore>> LookUpAsync(ProviderConnectionContext connection, BranchKey key, CancellationToken ct)
    {
        int? statusCode = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var read = await _transport.ReadAsync<TrendyolGoStoresPage>(connection, ReadOperation, StoresPath(key, page), ct);
            if (!read.IsSuccess)
                return PlatformCallResult<TrendyolGoStore>.Failed(read.Call);

            statusCode = read.StatusCode;
            if (read.Value.Restaurants is not { } restaurants)
            {
                _logger.LogWarning(
                    "Provider store list has no restaurant list; the read is unreadable. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} Page={Page}",
                    "TrendyolGo",
                    ReadOperation,
                    connection.ConnectionId,
                    page);
                return PlatformCallResult<TrendyolGoStore>.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.UnreadableResponse, statusCode);
            }

            // Only the connection's own store: the supplier's other restaurants are never read further.
            var store = restaurants.FirstOrDefault(r => r is not null && string.Equals(IdOf(r.Id), key.StoreId, StringComparison.Ordinal));
            if (store is not null)
            {
                RecordFound(key);
                return PlatformCallResult<TrendyolGoStore>.Success(store, statusCode);
            }

            if (!HasAnotherPage(read.Value.TotalPages, page, restaurants.Count))
                return NotFound(connection, key, pagesRead: page + 1, "ListEnded", statusCode);
        }

        return NotFound(connection, key, MaxPages, "PageCapReached", statusCode);
    }

    private PlatformCallResult<TrendyolGoStore> NotFound(ProviderConnectionContext connection, BranchKey key, int pagesRead, string reason, int? statusCode)
    {
        _found.TryRemove(key, out _);
        _logger.LogWarning(
            "Branch lookup ended without the connection's store; the branch is neither open nor closed. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} PagesRead={PagesRead} Reason={Reason}",
            "TrendyolGo",
            ReadOperation,
            connection.ConnectionId,
            pagesRead,
            reason);
        return PlatformCallResult<TrendyolGoStore>.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.StoreNotFound, statusCode);
    }

    private void RecordFound(BranchKey key)
    {
        if (_found.Count >= MaxConfirmedBranches)
            _found.Clear();
        _found[key] = 0;
    }

    /// <summary>
    /// Another page exists when the list says so (<c>totalPages</c>), or, without that field, when this page was full.
    /// An empty page ends the list.
    /// </summary>
    private static bool HasAnotherPage(int? totalPages, int page, int count)
    {
        if (count == 0)
            return false;
        return totalPages is { } total ? page + 1 < total : count >= PageSize;
    }

    /// <summary>Only <c>OPEN</c> and <c>CLOSED</c>, trimmed and compared case-sensitively; anything else is Unknown and logged.</summary>
    private PlatformBranchStatus StatusOf(ProviderConnectionContext connection, JsonElement workingStatus)
    {
        var text = workingStatus.ValueKind == JsonValueKind.String ? workingStatus.GetString()?.Trim() : null;
        switch (text)
        {
            case "OPEN":
                return PlatformBranchStatus.Open;
            case "CLOSED":
                return PlatformBranchStatus.Closed;
        }

        _logger.LogWarning(
            "Provider reported a branch status Wasla does not recognize; it reads as Unknown, never open or closed. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} WorkingStatus={WorkingStatus}",
            "TrendyolGo",
            ReadOperation,
            connection.ConnectionId,
            Describe(workingStatus));
        return PlatformBranchStatus.Unknown;
    }

    /// <summary>
    /// The documented <c>workingHours[]</c> (<c>dayOfWeek</c> <c>MONDAY</c>…<c>SUNDAY</c>, <c>openingTime</c> and
    /// <c>closingTime</c> as <c>HH:mm:ss</c> or <c>HH:mm</c>), for display only. Missing or empty is null (no hours
    /// reported, as on Stage). One entry that does not have that shape makes the whole schedule null, with a warning: a
    /// partial schedule would show a missing day as a closed one.
    /// </summary>
    private PlatformWeeklyHours? WorkingHoursOf(ProviderConnectionContext connection, JsonElement workingHours)
    {
        if (workingHours.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return null;

        var periods = new List<PlatformWorkingPeriod>();
        if (workingHours.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in workingHours.EnumerateArray())
            {
                if (PeriodOf(entry) is not { } period)
                {
                    periods = null;
                    break;
                }

                periods.Add(period);
            }
        }
        else
        {
            periods = null;
        }

        if (periods is null)
        {
            _logger.LogWarning(
                "Provider reported working hours in a format Wasla does not recognize; none are shown. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId}",
                "TrendyolGo",
                ReadOperation,
                connection.ConnectionId);
            return null;
        }

        return periods.Count == 0 ? null : new PlatformWeeklyHours(periods);
    }

    private static PlatformWorkingPeriod? PeriodOf(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            return null;

        DayOfWeek? day = StringProperty(entry, "dayOfWeek")?.Trim().ToUpperInvariant() switch
        {
            "MONDAY" => DayOfWeek.Monday,
            "TUESDAY" => DayOfWeek.Tuesday,
            "WEDNESDAY" => DayOfWeek.Wednesday,
            "THURSDAY" => DayOfWeek.Thursday,
            "FRIDAY" => DayOfWeek.Friday,
            "SATURDAY" => DayOfWeek.Saturday,
            "SUNDAY" => DayOfWeek.Sunday,
            _ => null
        };

        if (day is not { } dayOfWeek
            || TimeOf(StringProperty(entry, "openingTime")) is not { } opens
            || TimeOf(StringProperty(entry, "closingTime")) is not { } closes)
            return null;

        return new PlatformWorkingPeriod(dayOfWeek, opens, closes);
    }

    private static string? StringProperty(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static TimeOnly? TimeOf(string? text) =>
        text is not null && TimeOnly.TryParseExact(text.Trim(), ["HH:mm:ss", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time
            : null;

    /// <summary>An id given as a JSON number (as documented) or a string, as text; anything else matches no store.</summary>
    private static string? IdOf(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.Number => id.GetRawText(),
        JsonValueKind.String => id.GetString()?.Trim(),
        _ => null
    };

    private static string? TextOf(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;

    /// <summary>
    /// A value for the unknown-status warning: a short enum-like token as it is (it tells which value to add), anything
    /// else only by its kind and length, so provider text never reaches the log.
    /// </summary>
    private static string Describe(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Undefined:
                return "(missing)";
            case JsonValueKind.String:
                var text = value.GetString() ?? string.Empty;
                return text.Length is > 0 and <= 40 && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
                    ? text
                    : $"(text of {text.Length} characters)";
            default:
                return $"({value.ValueKind})";
        }
    }

    private static string StoresPath(BranchKey key, int page) => string.Create(
        CultureInfo.InvariantCulture,
        $"{TrendyolGoStoreMenuTransport.StorePathPrefix}suppliers/{Uri.EscapeDataString(key.SupplierId)}/stores?page={page}&size={PageSize}");

    private static string StatusPath(BranchKey key) =>
        $"{TrendyolGoStoreMenuTransport.StorePathPrefix}suppliers/{Uri.EscapeDataString(key.SupplierId)}/stores/{Uri.EscapeDataString(key.StoreId)}/status";

    /// <summary>A connection's branch as a store call addresses it.</summary>
    private readonly record struct BranchKey(Guid ConnectionId, string SupplierId, string StoreId)
    {
        /// <summary>Throws before anything is read or sent for a connection a store call cannot address.</summary>
        public static BranchKey For(ProviderConnectionContext connection)
        {
            ArgumentNullException.ThrowIfNull(connection);
            if (connection.Platform != ProviderPlatform.TrendyolYemek)
                throw new ArgumentException("The connection is not a Trendyol GO connection.", nameof(connection));

            // The status call needs both ids, so the store id never stands in for a missing supplier id here.
            if (string.IsNullOrWhiteSpace(connection.SupplierId))
                throw new InvalidOperationException("SupplierId is not set on the PlatformConnection; Trendyol GO store calls need it");
            if (string.IsNullOrWhiteSpace(connection.StoreId))
                throw new InvalidOperationException("StoreId is not set on the PlatformConnection; Trendyol GO store calls need it");

            return new BranchKey(connection.ConnectionId, connection.SupplierId.Trim(), connection.StoreId.Trim());
        }
    }

    private sealed record StatusBody(string Status);

    private sealed class TrendyolGoStoresPage
    {
        public List<TrendyolGoStore?>? Restaurants { get; set; }

        public int? TotalPages { get; set; }
    }

    /// <summary>
    /// One restaurant of the list. The fields this client reads are kept as JSON so a value of an unexpected type affects
    /// only that field, never the whole page.
    /// </summary>
    private sealed class TrendyolGoStore
    {
        public JsonElement Id { get; set; }

        public JsonElement Name { get; set; }

        public JsonElement WorkingStatus { get; set; }

        public JsonElement WorkingHours { get; set; }
    }
}
