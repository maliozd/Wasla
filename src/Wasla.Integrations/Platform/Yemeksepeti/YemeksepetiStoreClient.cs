using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Wasla.Integrations.Diagnostics;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.Integrations.Platform.TrendyolGo;

namespace Wasla.Integrations.Platform.Yemeksepeti;

/// <summary>
/// The Yemeksepeti branch calls (WAS-334): the restaurant's availability at the Delivery Hero POS middleware
/// (<c>docs/integrations/yemeksepeti-store-menu.md</c>).
/// <list type="bullet">
/// <item><b>Read.</b> <c>GET /v2/chains/{chainCode}/remoteVendors/{posVendorId}/availability</c>. The chain code is the
/// connection's <c>SupplierId</c>, the vendor its <c>StoreId</c> (the Remote ID). Only an answer with exactly one platform
/// entry is used: none is <see cref="PlatformCallFailure.StoreNotFound"/>, several are unreadable, because Wasla does not
/// guess which platform is meant. A <c>204</c> ("not yet available") is read again at most <see cref="NotReadyRetries"/>
/// times, <see cref="NotReadyDelay"/> apart, inside the same read.</item>
/// <item><b>Write.</b> <c>PUT</c> on the same path, sent once. It needs the entry's <c>platformKey</c> and
/// <c>platformRestaurantId</c>, so a write reads first. It sends nothing when the read fails (its result is returned, as
/// the Trendyol GO client returns a failed lookup), and throws, sending nothing, when the platform does not let the
/// restaurant change the state (<c>changeable</c> false) or did not offer the requested state, reason or minutes.</item>
/// </list>
/// Credentials and the bearer token come from <see cref="YemeksepetiFoodPlatformClient.AuthorizeAsync"/>, the path the
/// order status updates use. Requests go through the Yemeksepeti named client and take a permit from this client's own
/// limiter, so they never share a budget with another provider. A response body is read only for a successful read, and
/// is never logged.
/// </summary>
/// <remarks>
/// A singleton that keeps no provider data. Not registered yet: Real mode adds it only once Delivery Hero allows
/// availability calls and the owner approves (WAS-333). Mock mode never creates it.
/// </remarks>
internal sealed class YemeksepetiStoreClient : IPlatformStoreClient
{
    internal const string ReadOperation = "ReadAvailability";
    internal const string WriteOperation = "SetAvailability";

    /// <summary>How many times a <c>204</c> read is repeated: "Please retry in a couple of seconds" (the middleware API).</summary>
    internal const int NotReadyRetries = 2;

    internal static readonly TimeSpan NotReadyDelay = TimeSpan.FromSeconds(2);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly YemeksepetiFoodPlatformClient _authorization;
    private readonly Func<HttpClient> _createClient;
    private readonly TrendyolRequestRateLimiter _limiter;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly ILogger<YemeksepetiStoreClient> _logger;

    public YemeksepetiStoreClient(
        YemeksepetiFoodPlatformClient authorization,
        IHttpClientFactory httpClientFactory,
        TimeProvider time,
        ILogger<YemeksepetiStoreClient> logger)
        : this(
            authorization,
            () => httpClientFactory.CreateClient(YemeksepetiFoodPlatformClient.YemeksepetiHttpClientName),
            // The generic rolling-window limiter, as an instance of its own: the middleware documents no limit, so this
            // only keeps Wasla's own volume bounded and defers after a 429.
            new TrendyolRequestRateLimiter(time),
            time,
            logger)
    {
    }

    /// <param name="createClient">Gives the client for one request; the factory pools handlers, so a client is never kept.</param>
    /// <param name="delay">Waits between reads of a <c>204</c>. Tests pass one that does not sleep.</param>
    internal YemeksepetiStoreClient(
        YemeksepetiFoodPlatformClient authorization,
        Func<HttpClient> createClient,
        TrendyolRequestRateLimiter limiter,
        TimeProvider time,
        ILogger<YemeksepetiStoreClient> logger,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _authorization = authorization;
        _createClient = createClient;
        _limiter = limiter;
        _time = time;
        _logger = logger;
        _delay = delay ?? ((wait, ct) => Task.Delay(wait, time, ct));
    }

    public ProviderPlatform Platform => ProviderPlatform.Yemeksepeti;

    public bool ClosingTakesDetails => true;

    public async Task<PlatformCallResult<PlatformBranch>> ReadBranchAsync(ProviderConnectionContext connection, CancellationToken ct)
    {
        var key = VendorKey.For(connection);
        var read = await ReadEntryAsync(connection, key, ct);
        if (!read.IsSuccess)
            return PlatformCallResult<PlatformBranch>.Failed(read.Call);

        var entry = read.Value;
        var branch = new PlatformBranch(
            key.VendorId,
            Name: null,
            StatusOf(connection, entry.AvailabilityState),
            WorkingHours: null,
            AvailabilityOf(entry));
        return PlatformCallResult<PlatformBranch>.Success(branch, read.StatusCode);
    }

    /// <summary>
    /// Opens the restaurant. A close needs a reason and a duration: <see cref="CloseBranchAsync"/>; a plain close throws
    /// before anything is sent.
    /// </summary>
    public Task<PlatformCallResult> SetBranchStatusAsync(ProviderConnectionContext connection, PlatformBranchStatus status, CancellationToken ct)
    {
        var key = VendorKey.For(connection);
        return status switch
        {
            PlatformBranchStatus.Open => WriteAsync(connection, key, close: null, ct),
            PlatformBranchStatus.Closed => throw new ArgumentException(
                "A Yemeksepeti close needs a reason and a duration from the availability read.", nameof(status)),
            _ => throw new ArgumentOutOfRangeException(nameof(status), status, "A branch can only be set to Open or Closed.")
        };
    }

    public Task<PlatformCallResult> CloseBranchAsync(ProviderConnectionContext connection, PlatformBranchClose close, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(close);
        var key = VendorKey.For(connection);
        if (!close.IsWellFormed)
            throw new ArgumentException("The close needs a recognized reason and a well-formed duration.", nameof(close));

        return WriteAsync(connection, key, close, ct);
    }

    // ── Write ────────────────────────────────────────────────────────────────

    private async Task<PlatformCallResult> WriteAsync(ProviderConnectionContext connection, VendorKey key, PlatformBranchClose? close, CancellationToken ct)
    {
        // The write names the platform entry, and the documentation asks to check `changeable` first: read once.
        var read = await ReadEntryAsync(connection, key, ct);
        if (!read.IsSuccess)
            return read.Call;

        var body = BodyFor(read.Value, close);
        return await SendWriteAsync(connection, key, body, ct);
    }

    /// <summary>The write's body, or an exception (nothing sent) when the read does not allow it.</summary>
    private static AvailabilityWrite BodyFor(AvailabilityEntry entry, PlatformBranchClose? close)
    {
        var platformKey = Text(entry.PlatformKey);
        var platformRestaurantId = Text(entry.PlatformRestaurantId);
        if (platformKey is null || platformRestaurantId is null)
            throw new InvalidOperationException("The availability read names no platform restaurant; nothing was sent.");
        if (entry.Changeable.ValueKind != JsonValueKind.True)
            throw new InvalidOperationException("The platform does not let the restaurant change its availability now; nothing was sent.");

        var offeredStates = Codes(entry.AvailabilityStates);
        if (close is null)
        {
            if (!offeredStates.Contains("OPEN"))
                throw new InvalidOperationException("The availability read does not offer OPEN; nothing was sent.");
            return new AvailabilityWrite("OPEN", null, null, platformKey, platformRestaurantId);
        }

        var state = close.Closing.Kind switch
        {
            PlatformBranchClosingKind.UntilReopened => "CLOSED",
            PlatformBranchClosingKind.ForToday => "CLOSED_TODAY",
            _ => "CLOSED_UNTIL"
        };
        if (!offeredStates.Contains(state))
            throw new InvalidOperationException("The availability read does not offer the requested duration; nothing was sent.");

        var reason = ReasonCode(close.Reason);
        if (reason is null || !Codes(entry.ClosingReasons).Contains(reason))
            throw new InvalidOperationException("The availability read does not offer the requested reason; nothing was sent.");

        int? minutes = null;
        if (close.Closing.Kind == PlatformBranchClosingKind.ForMinutes)
        {
            if (!Minutes(entry.ClosingMinutes).Contains(close.Closing.Minutes!.Value))
                throw new InvalidOperationException("The availability read does not offer the requested minutes; nothing was sent.");
            minutes = close.Closing.Minutes;
        }

        return new AvailabilityWrite(state, reason, minutes, platformKey, platformRestaurantId);
    }

    private async Task<PlatformCallResult> SendWriteAsync(ProviderConnectionContext connection, VendorKey key, AvailabilityWrite body, CancellationToken ct)
    {
        // Everything up to the send may stop on ct: nothing has been sent.
        await _limiter.AcquireAsync(ct);
        var access = await AuthorizeAsync(connection, ct);
        if (access.Failure is { } refused)
            return refused;

        using var request = new HttpRequestMessage(HttpMethod.Put, AvailabilityPath(key))
        {
            Content = JsonContent.Create(body, options: JsonOptions)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.Access!.Value.Token.AccessToken);

        var sw = Stopwatch.StartNew();
        HttpResponseMessage response;
        try
        {
            // Once sent it may be applied, so it is never cut off half-way: the client's request timeout bounds it.
            response = await _createClient().SendAsync(request, CancellationToken.None);
        }
        catch (OperationCanceledException ex)
        {
            return Unanswered(connection, WriteOperation, PlatformCallFailure.Timeout, ex, isWrite: true, sw.ElapsedMilliseconds);
        }
        catch (HttpRequestException ex)
        {
            return Unanswered(connection, WriteOperation, PlatformCallFailure.ConnectionFailed, ex, isWrite: true, sw.ElapsedMilliseconds);
        }

        using (response)
        {
            return Classified(connection, WriteOperation, response, access.Access.Value, sw.ElapsedMilliseconds);
        }
    }

    // ── Read ─────────────────────────────────────────────────────────────────

    private async Task<PlatformCallResult<AvailabilityEntry>> ReadEntryAsync(ProviderConnectionContext connection, VendorKey key, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await _limiter.AcquireAsync(ct);
            var access = await AuthorizeAsync(connection, ct);
            if (access.Failure is { } refused)
                return PlatformCallResult<AvailabilityEntry>.Failed(refused);

            using var request = new HttpRequestMessage(HttpMethod.Get, AvailabilityPath(key));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.Access!.Value.Token.AccessToken);

            var sw = Stopwatch.StartNew();
            HttpResponseMessage response;
            try
            {
                response = await _createClient().SendAsync(request, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                return PlatformCallResult<AvailabilityEntry>.Failed(
                    Unanswered(connection, ReadOperation, PlatformCallFailure.Timeout, ex, isWrite: false, sw.ElapsedMilliseconds));
            }
            catch (HttpRequestException ex)
            {
                return PlatformCallResult<AvailabilityEntry>.Failed(
                    Unanswered(connection, ReadOperation, PlatformCallFailure.ConnectionFailed, ex, isWrite: false, sw.ElapsedMilliseconds));
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.NoContent)
                {
                    if (attempt < NotReadyRetries)
                    {
                        _logger.LogDebug(
                            "Provider availability not ready yet; reading again. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} Attempt={Attempt}",
                            "Yemeksepeti",
                            ReadOperation,
                            connection.ConnectionId,
                            attempt + 1);
                        await _delay(NotReadyDelay, ct);
                        continue;
                    }

                    _logger.LogWarning(
                        "Provider availability still not ready after its retries; the state is unknown. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} Attempts={Attempts}",
                        "Yemeksepeti",
                        ReadOperation,
                        connection.ConnectionId,
                        attempt + 1);
                    return PlatformCallResult<AvailabilityEntry>.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.Status, (int)response.StatusCode);
                }

                var result = Classified(connection, ReadOperation, response, access.Access.Value, sw.ElapsedMilliseconds);
                if (!result.IsSuccess)
                    return PlatformCallResult<AvailabilityEntry>.Failed(result);

                return await EntryOfAsync(connection, response, ct);
            }
        }
    }

    private async Task<PlatformCallResult<AvailabilityEntry>> EntryOfAsync(ProviderConnectionContext connection, HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        List<AvailabilityEntry?>? entries;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            entries = await JsonSerializer.DeserializeAsync<List<AvailabilityEntry?>>(stream, JsonOptions, ct);
        }
        catch (JsonException)
        {
            entries = null;
        }

        if (entries is null || entries.Any(e => e is null))
            return Unreadable(connection, status, "NotAnEntryList", count: null);

        switch (entries.Count)
        {
            case 0:
                _logger.LogWarning(
                    "Provider availability lists no platform for the restaurant; it is neither open nor closed. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId}",
                    "Yemeksepeti",
                    ReadOperation,
                    connection.ConnectionId);
                return PlatformCallResult<AvailabilityEntry>.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.StoreNotFound, status);
            case 1:
                return PlatformCallResult<AvailabilityEntry>.Success(entries[0]!, status);
            default:
                return Unreadable(connection, status, "SeveralPlatforms", entries.Count);
        }
    }

    private PlatformCallResult<AvailabilityEntry> Unreadable(ProviderConnectionContext connection, int status, string reason, int? count)
    {
        _logger.LogWarning(
            "Provider availability could not be used; the state is unknown. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} Reason={Reason} EntryCount={EntryCount}",
            "Yemeksepeti",
            ReadOperation,
            connection.ConnectionId,
            reason,
            count);
        return PlatformCallResult<AvailabilityEntry>.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.UnreadableResponse, status);
    }

    // ── Shared ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The bearer token, or the classified result of a login the middleware refused or did not answer: nothing else was
    /// sent then. Missing credentials throw, as before any request.
    /// </summary>
    private async Task<Authorization> AuthorizeAsync(ProviderConnectionContext connection, CancellationToken ct)
    {
        try
        {
            return new Authorization(await _authorization.AuthorizeAsync(connection, ct), null);
        }
        catch (ProviderRequestException ex)
        {
            var status = (int?)ex.StatusCode;
            var outcome = status is 400 or 401 or 403 ? PlatformCallOutcome.AuthFailed : PlatformCallOutcome.Unknown;
            return new Authorization(null, PlatformCallResult.Failed(outcome, PlatformCallFailure.Status, status));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            return new Authorization(null, Unanswered(connection, "Token", PlatformCallFailure.Timeout, ex, isWrite: false, 0));
        }
        catch (HttpRequestException ex)
        {
            return new Authorization(null, Unanswered(connection, "Token", PlatformCallFailure.ConnectionFailed, ex, isWrite: false, 0));
        }
    }

    private PlatformCallResult Classified(
        ProviderConnectionContext connection,
        string operation,
        HttpResponseMessage response,
        YemeksepetiFoodPlatformClient.MiddlewareAccess access,
        long elapsedMs)
    {
        var result = Classify(response.StatusCode);
        if (result.IsSuccess)
        {
            _logger.LogDebug(
                "Provider request succeeded. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} StatusCode={StatusCode} ElapsedMs={ElapsedMs}",
                "Yemeksepeti",
                operation,
                connection.ConnectionId,
                result.StatusCode,
                elapsedMs);
            return result;
        }

        // A rejected token is not reused: the next request logs in again.
        if (result.Outcome == PlatformCallOutcome.AuthFailed)
            _authorization.Discard(access);
        if (result.Outcome == PlatformCallOutcome.Throttled)
            _limiter.Defer(TrendyolGoRequests.ThrottleDelay(response.Headers.RetryAfter, _time).Delay);

        _logger.LogWarning(
            "Provider request failed. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} StatusCode={StatusCode} Outcome={Outcome} ElapsedMs={ElapsedMs}",
            "Yemeksepeti",
            operation,
            connection.ConnectionId,
            result.StatusCode,
            result.Outcome,
            elapsedMs);
        return result;
    }

    private PlatformCallResult Unanswered(
        ProviderConnectionContext connection,
        string operation,
        PlatformCallFailure failure,
        Exception ex,
        bool isWrite,
        long elapsedMs)
    {
        // The exception type only: a message may name the host.
        _logger.LogWarning(
            "Provider request got no answer. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} Failure={Failure} ExceptionType={ExceptionType} IsWrite={IsWrite} ElapsedMs={ElapsedMs}",
            "Yemeksepeti",
            operation,
            connection.ConnectionId,
            failure,
            ex.GetType().Name,
            isWrite,
            elapsedMs);
        return PlatformCallResult.Failed(PlatformCallOutcome.Unknown, failure);
    }

    /// <summary>
    /// 2xx succeeds; 401 and 403 are <see cref="PlatformCallOutcome.AuthFailed"/>; 409 <see cref="PlatformCallOutcome.Conflict"/>;
    /// 429 <see cref="PlatformCallOutcome.Throttled"/>; every other 4xx, 404 included, <see cref="PlatformCallOutcome.Rejected"/>;
    /// 5xx and anything else <see cref="PlatformCallOutcome.Unknown"/>. The middleware has no plain-text 404 of its own.
    /// </summary>
    internal static PlatformCallResult Classify(HttpStatusCode statusCode)
    {
        var status = (int)statusCode;
        if (status is >= 200 and <= 299)
            return PlatformCallResult.Success(status);

        var outcome = status switch
        {
            401 or 403 => PlatformCallOutcome.AuthFailed,
            409 => PlatformCallOutcome.Conflict,
            429 => PlatformCallOutcome.Throttled,
            >= 400 and <= 499 => PlatformCallOutcome.Rejected,
            _ => PlatformCallOutcome.Unknown
        };
        return PlatformCallResult.Failed(outcome, PlatformCallFailure.Status, status);
    }

    // ── Mapping ──────────────────────────────────────────────────────────────

    /// <summary><c>OPEN</c> is open; <c>CLOSED</c>, <c>CLOSED_UNTIL</c> and <c>CLOSED_TODAY</c> are closed; anything else is Unknown and logged.</summary>
    private PlatformBranchStatus StatusOf(ProviderConnectionContext connection, JsonElement value)
    {
        var state = Text(value);
        switch (state)
        {
            case "OPEN":
                return PlatformBranchStatus.Open;
            case "CLOSED" or "CLOSED_UNTIL" or "CLOSED_TODAY":
                return PlatformBranchStatus.Closed;
        }

        _logger.LogWarning(
            "Provider reported an availability Wasla does not read as open or closed; it reads as Unknown. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} AvailabilityState={AvailabilityState}",
            "Yemeksepeti",
            ReadOperation,
            connection.ConnectionId,
            Describe(state));
        return PlatformBranchStatus.Unknown;
    }

    private static PlatformBranchAvailability AvailabilityOf(AvailabilityEntry entry)
    {
        var reasons = Codes(entry.ClosingReasons)
            .Select(ReasonOf)
            .Where(r => r != PlatformBranchCloseReason.Unrecognized)
            .Distinct()
            .ToList();

        var closings = new List<PlatformBranchClosing>();
        var states = Codes(entry.AvailabilityStates);
        if (states.Contains("CLOSED"))
            closings.Add(new PlatformBranchClosing(PlatformBranchClosingKind.UntilReopened));
        if (states.Contains("CLOSED_TODAY"))
            closings.Add(new PlatformBranchClosing(PlatformBranchClosingKind.ForToday));
        if (states.Contains("CLOSED_UNTIL"))
        {
            closings.AddRange(Minutes(entry.ClosingMinutes)
                .Order()
                .Select(m => new PlatformBranchClosing(PlatformBranchClosingKind.ForMinutes, m)));
        }

        var closedReason = Text(entry.ClosedReason) is { } code ? ReasonOf(code) : (PlatformBranchCloseReason?)null;
        var closedUntil = Text(entry.ClosedUntil) is { } until
                          && DateTimeOffset.TryParse(until, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var end)
            ? end
            : (DateTimeOffset?)null;

        return new PlatformBranchAvailability(entry.Changeable.ValueKind == JsonValueKind.True, closedReason, closedUntil, reasons, closings);
    }

    internal static PlatformBranchCloseReason ReasonOf(string code) => code.Trim() switch
    {
        "TOO_BUSY_KITCHEN" => PlatformBranchCloseReason.BusyKitchen,
        "TOO_BUSY_NO_DRIVERS" => PlatformBranchCloseReason.NoCouriers,
        "UPDATES_IN_MENU" => PlatformBranchCloseReason.MenuUpdate,
        "TECHNICAL_PROBLEM" => PlatformBranchCloseReason.TechnicalProblem,
        "CLOSED" => PlatformBranchCloseReason.Closed,
        "OTHER" => PlatformBranchCloseReason.Other,
        "UNREACHABLE" => PlatformBranchCloseReason.Unreachable,
        "TOO_MANY_REJECTED_ORDERS" => PlatformBranchCloseReason.TooManyRejectedOrders,
        "HOLIDAY_SPECIAL_DAY" => PlatformBranchCloseReason.SpecialDay,
        _ => PlatformBranchCloseReason.Unrecognized
    };

    internal static string? ReasonCode(PlatformBranchCloseReason reason) => reason switch
    {
        PlatformBranchCloseReason.BusyKitchen => "TOO_BUSY_KITCHEN",
        PlatformBranchCloseReason.NoCouriers => "TOO_BUSY_NO_DRIVERS",
        PlatformBranchCloseReason.MenuUpdate => "UPDATES_IN_MENU",
        PlatformBranchCloseReason.TechnicalProblem => "TECHNICAL_PROBLEM",
        PlatformBranchCloseReason.Closed => "CLOSED",
        PlatformBranchCloseReason.Other => "OTHER",
        PlatformBranchCloseReason.Unreachable => "UNREACHABLE",
        PlatformBranchCloseReason.TooManyRejectedOrders => "TOO_MANY_REJECTED_ORDERS",
        PlatformBranchCloseReason.SpecialDay => "HOLIDAY_SPECIAL_DAY",
        _ => null
    };

    private static HashSet<string> Codes(List<JsonElement>? values) =>
        values is null
            ? []
            : values.Where(v => v.ValueKind == JsonValueKind.String)
                .Select(v => v.GetString()!.Trim())
                .Where(v => v.Length > 0)
                .ToHashSet(StringComparer.Ordinal);

    private static List<int> Minutes(List<JsonElement>? values) =>
        values is null
            ? []
            : values.Where(v => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var m) && m > 0)
                .Select(v => v.GetInt32())
                .Distinct()
                .ToList();

    private static string? Text(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;

    /// <summary>A short enum-like token as it is; anything else only by its length, so provider text never reaches the log.</summary>
    private static string Describe(string? value) =>
        value is null ? "(missing)"
        : value.Length is > 0 and <= 40 && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? value
        : $"(text of {value.Length} characters)";

    private static string AvailabilityPath(VendorKey key) =>
        $"/v2/chains/{Uri.EscapeDataString(key.ChainCode)}/remoteVendors/{Uri.EscapeDataString(key.VendorId)}/availability";

    /// <summary>A connection's restaurant as the availability calls address it.</summary>
    private readonly record struct VendorKey(string ChainCode, string VendorId)
    {
        /// <summary>Throws before anything is read or sent for a connection the calls cannot address.</summary>
        public static VendorKey For(ProviderConnectionContext connection)
        {
            ArgumentNullException.ThrowIfNull(connection);
            if (connection.Platform != ProviderPlatform.Yemeksepeti)
                throw new ArgumentException("The connection is not a Yemeksepeti connection.", nameof(connection));
            if (string.IsNullOrWhiteSpace(connection.SupplierId))
                throw new InvalidOperationException("SupplierId (the Delivery Hero chain code) is not set on the PlatformConnection; Yemeksepeti store calls need it");
            if (string.IsNullOrWhiteSpace(connection.StoreId))
                throw new InvalidOperationException("StoreId (the Remote ID) is not set on the PlatformConnection; Yemeksepeti store calls need it");

            return new VendorKey(connection.SupplierId.Trim(), connection.StoreId.Trim());
        }
    }

    private readonly record struct Authorization(YemeksepetiFoodPlatformClient.MiddlewareAccess? Access, PlatformCallResult? Failure);

    /// <summary>
    /// One platform entry of the availability read. Fields are kept as JSON where a value of an unexpected type should
    /// affect only that field, never the whole read.
    /// </summary>
    private sealed class AvailabilityEntry
    {
        [JsonPropertyName("availabilityState")]
        public JsonElement AvailabilityState { get; set; }

        [JsonPropertyName("changeable")]
        public JsonElement Changeable { get; set; }

        [JsonPropertyName("closedReason")]
        public JsonElement ClosedReason { get; set; }

        [JsonPropertyName("closedUntil")]
        public JsonElement ClosedUntil { get; set; }

        [JsonPropertyName("platformKey")]
        public JsonElement PlatformKey { get; set; }

        [JsonPropertyName("platformRestaurantId")]
        public JsonElement PlatformRestaurantId { get; set; }

        [JsonPropertyName("availabilityStates")]
        public List<JsonElement>? AvailabilityStates { get; set; }

        [JsonPropertyName("closingReasons")]
        public List<JsonElement>? ClosingReasons { get; set; }

        [JsonPropertyName("closingMinutes")]
        public List<JsonElement>? ClosingMinutes { get; set; }
    }

    /// <summary>The write's body: open, or close with a reason and, for <c>CLOSED_UNTIL</c>, minutes.</summary>
    private sealed record AvailabilityWrite(
        [property: JsonPropertyName("availabilityState")] string AvailabilityState,
        [property: JsonPropertyName("closedReason")] string? ClosedReason,
        [property: JsonPropertyName("closingMinutes")] int? ClosingMinutes,
        [property: JsonPropertyName("platformKey")] string PlatformKey,
        [property: JsonPropertyName("platformRestaurantId")] string PlatformRestaurantId);
}
