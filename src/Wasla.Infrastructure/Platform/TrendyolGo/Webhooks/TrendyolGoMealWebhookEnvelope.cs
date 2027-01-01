using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Sync;
using Wasla.Integrations.Platform.TrendyolGo;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

/// <summary>
/// The parts of a Trendyol GO Meal webhook body Wasla reads: the package id, the event's own time, the seller and the
/// store (only <c>created</c> is documented to name them) and a cancellation's status and reason code. Everything else in
/// the body, the customer included, stays unread.
/// </summary>
internal readonly record struct TrendyolGoMealWebhookEnvelope(
    string PackageId,
    long? TimestampMs,
    string? SupplierId,
    string? StoreId,
    string? PackageStatus,
    int? CancelReasonCode)
{
    /// <summary>The longest package id accepted; Trendyol GO's are 64 characters.</summary>
    private const int MaxPackageIdLength = 128;

    /// <summary>The largest Unix time in milliseconds a <see cref="DateTimeOffset"/> can hold (9999-12-31T23:59:59.999Z).</summary>
    private static readonly long MaxUnixTimeMilliseconds = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    /// <summary>False when the body is not a JSON object with a package <c>id</c> given as text.</summary>
    public static bool TryRead(ReadOnlyMemory<byte> body, out TrendyolGoMealWebhookEnvelope envelope)
    {
        envelope = default;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.String
                || id.GetString() is not { Length: > 0 and <= MaxPackageIdLength } packageId
                || string.IsNullOrWhiteSpace(packageId))
            {
                return false;
            }

            long? timestamp = root.TryGetProperty("timestamp", out var ts) && ts.ValueKind == JsonValueKind.Number && ts.TryGetInt64(out var value) && value > 0
                ? value
                : null;
            envelope = new TrendyolGoMealWebhookEnvelope(
                packageId.Trim(),
                timestamp,
                Identifier(root, "supplierId"),
                Identifier(root, "storeId"),
                root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String ? status.GetString() : null,
                root.TryGetProperty("cancelInfo", out var cancelInfo) ? TrendyolGoCancelInfo.ReasonCode(cancelInfo) : null);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Not JSON, or a text in it is no valid Unicode (half of an emoji): GetString refuses that.
            return false;
        }
    }

    /// <summary>
    /// The event's provider time, or null when the <c>timestamp</c> is missing, outside what a date can hold, before
    /// 2000 or more than the provider clock tolerance after <paramref name="nowUtc"/>
    /// (<see cref="OrderIngestion.PlausibleProviderTime"/>). Never throws: a bad timestamp never refuses an event, which
    /// is then stored with its receipt time. The dedup key still uses the raw value, so every delivery matches.
    /// </summary>
    public static DateTime? EventTime(long? timestampMs, DateTime nowUtc) =>
        timestampMs is { } ms and > 0 && ms <= MaxUnixTimeMilliseconds
            ? OrderIngestion.PlausibleProviderTime(DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime, nowUtc)
            : null;

    /// <summary>
    /// One event, whatever the number of deliveries: SHA-256 of the platform, the event type, the package id and the
    /// provider's <c>timestamp</c> as sent (plausible or not); for an event without one, of the exact body.
    /// </summary>
    public static string DedupKey(string eventType, string packageId, long? timestampMs, ReadOnlySpan<byte> body)
    {
        var instant = timestampMs is { } ms
            ? ms.ToString(CultureInfo.InvariantCulture)
            : "body:" + Convert.ToHexString(SHA256.HashData(body));
        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{FoodPlatform.TrendyolYemek}|{eventType}|{packageId}|{instant}")));
    }

    /// <summary>An event type taken from the address, for a log or a column: trimmed and at most 64 characters.</summary>
    public static string Bounded(string? eventTypeSegment)
    {
        var text = (eventTypeSegment ?? string.Empty).Trim();
        return text.Length <= 64 ? text : text[..64];
    }

    /// <summary>An identifier given as a JSON number or a non-blank string; anything else is treated as absent.</summary>
    private static string? Identifier(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.String when !string.IsNullOrWhiteSpace(value.GetString()) => value.GetString()!.Trim(),
            _ => null
        };
    }
}

/// <summary>
/// The check of the integrator's header secret. Wasla is configured with the secret's SHA-256 only, so neither the
/// configuration nor a log can give the secret away.
/// </summary>
public static class TrendyolGoMealWebhookSecret
{
    /// <summary>The header the integrator sends its secret in, set in the registration's <c>secrets.httpHeaders</c>.</summary>
    public const string HeaderName = "X-Wasla-Webhook-Key";

    /// <summary>Whether <paramref name="headerValue"/> is the secret of one of <paramref name="hashes"/>, compared in constant time.</summary>
    public static bool Matches(IReadOnlyList<byte[]> hashes, string? headerValue)
    {
        if (hashes.Count == 0 || string.IsNullOrEmpty(headerValue))
            return false;

        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(headerValue));
        var matches = false;
        foreach (var hash in hashes)
            matches |= CryptographicOperations.FixedTimeEquals(presented, hash);
        return matches;
    }
}
