using System.Globalization;
using System.Text.RegularExpressions;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

/// <summary>
/// What a Trendyol GO Meal webhook registration must be, exactly: the provider API it is made at, the receiver URL, the
/// timeout and the events. Every check fails closed: a value that is not exactly the expected one is a difference, never a
/// guess. Which sellers it must hold follows from the connections (<see cref="TrendyolGoMealSellerRegistration"/>).
/// </summary>
public static class TrendyolGoMealIntegratorExpectation
{
    /// <summary>The production Trendyol GO API: every restaurant's.</summary>
    public const string LiveApiBaseUrl = "https://api.tgoapis.com";

    /// <summary>The Trendyol GO stage API: the test shop's only.</summary>
    public const string StageApiBaseUrl = "https://" + TrendyolGoMealWebhookPilotOptions.StageApiHost;

    /// <summary>The receiver's path on the Wasla host; each event type is posted to it plus <c>/{eventType}</c>.</summary>
    public const string ReceiverPath = "/webhooks/trendyol-go/meal";

    /// <summary>
    /// The receiver path registered before the webhook host existed
    /// (<c>https://app.wasla.tr/api/webhooks/trendyol-go/meal</c>). Accepted only while the stage integrator moves to
    /// <see cref="ReceiverPath"/>: Nginx on the panel host forwards it to the same receiver without a redirect, so a
    /// registration with it still delivers and the operator can return the integrator to it. Remove it together with
    /// that forwarding once the registration on the webhook host is verified (WAS-305).
    /// </summary>
    public const string TransitionReceiverPath = "/api" + ReceiverPath;

    /// <summary>The webhook timeout registered with Trendyol GO, in milliseconds (the documented range is 10 to 5000).</summary>
    public const int WebhookTimeoutMs = 5000;

    /// <summary>
    /// Stands where the header secret goes in the text Trendyol GO makes the registration from. It is not a secret, so that
    /// text may travel by ordinary mail: Wasla accepts no event with it, and the real secret replaces it over Trendyol GO's
    /// API before the registration is switched on.
    /// </summary>
    public const string PlaceholderHeaderSecret = "replaced-by-wasla-before-it-is-enabled";

    // Trendyol GO requires a fully qualified HTTPS host and a base URL shorter than 100 characters. The receiver URL is
    // exactly https://<dns-name> plus one of the two receiver paths: no user info, port, query or fragment can match.
    private const int MaxReceiverBaseUrlLength = 99;
    private static readonly Regex ReceiverBaseUrlPattern = new(
        @"^https://(?<host>(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z]{2,63})"
        + "(?<path>" + Regex.Escape(ReceiverPath) + "|" + Regex.Escape(TransitionReceiverPath) + ")/?\\z",
        RegexOptions.CultureInvariant);

    /// <summary>Whether <paramref name="value"/> is exactly the stage API's base URL (one trailing slash allowed).</summary>
    public static bool IsStageApiBaseUrl(string? value) => IsExactly(value, StageApiBaseUrl);

    /// <summary>Whether <paramref name="value"/> is exactly the production API's base URL (one trailing slash allowed).</summary>
    public static bool IsLiveApiBaseUrl(string? value) => IsExactly(value, LiveApiBaseUrl);

    private static bool IsExactly(string? value, string apiBaseUrl) =>
        value is not null
        && (string.Equals(value, apiBaseUrl, StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, apiBaseUrl + "/", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The canonical receiver base URL (<c>https://host/webhooks/trendyol-go/meal</c>, or during the move
    /// <c>https://host/api/webhooks/trendyol-go/meal</c>; host in lower case), or null when <paramref name="value"/> is
    /// not exactly one of those shapes.
    /// </summary>
    public static string? CanonicalReceiverBaseUrl(string? value)
    {
        if (value is null || value.Length > MaxReceiverBaseUrlLength + 1)
            return null;

        var match = ReceiverBaseUrlPattern.Match(value);
        if (!match.Success)
            return null;

        var canonical = "https://" + match.Groups["host"].Value.ToLowerInvariant() + match.Groups["path"].Value;
        return canonical.Length <= MaxReceiverBaseUrlLength ? canonical : null;
    }

    /// <summary>The <c>destinationUrl</c> registered for an event type.</summary>
    public static string DestinationFor(string eventType) => "/" + eventType;

    /// <summary>
    /// The Create Integrator request body for Trendyol GO, who makes the live registration, switched off, from it
    /// (their mail of 2026-12-29). It holds nothing secret (<see cref="PlaceholderHeaderSecret"/>).
    /// </summary>
    public static IReadOnlyDictionary<string, object> CreateRequest(string integratorName, string receiverBaseUrl, long sellerId)
    {
        var body = new Dictionary<string, object> { ["name"] = integratorName, ["sellerId"] = sellerId };
        foreach (var (key, value) in ReceiverConfiguration(receiverBaseUrl, PlaceholderHeaderSecret))
            body[key] = value;
        return body;
    }

    /// <summary>The part Create and Update Integrator share: where the events go, how long they wait and what proves them.</summary>
    internal static IReadOnlyDictionary<string, object> ReceiverConfiguration(string receiverBaseUrl, string headerSecret) => new Dictionary<string, object>
    {
        ["httpConfigs"] = new { baseUrl = receiverBaseUrl, timeout = WebhookTimeoutMs },
        ["eventTypes"] = TrendyolGoMealWebhookEvents.Documented.ToDictionary(type => type, type => new { destinationUrl = DestinationFor(type) }),
        ["secrets"] = new { httpHeaders = new Dictionary<string, string> { [TrendyolGoMealWebhookSecret.HeaderName] = headerSecret } }
    };

    /// <summary>
    /// Every way Get Integrator's view differs from the expected registration apart from its sellers: the receiver base
    /// URL, the timeout, exactly the documented event types each to its own destination, and a header secret that is no longer
    /// the placeholder. Empty when it is as expected.
    /// </summary>
    public static IReadOnlyList<string> Differences(TrendyolGoMealIntegratorView view, string expectedReceiverBaseUrl)
    {
        var problems = new List<string>();

        var registered = CanonicalReceiverBaseUrl(view.BaseUrl);
        if (registered is null)
            problems.Add($"The registered address {Shown(view.BaseUrl)} is not an https receiver URL without user info, port, query or fragment.");
        else if (!string.Equals(registered, expectedReceiverBaseUrl, StringComparison.Ordinal))
            problems.Add($"The registered address {Shown(view.BaseUrl)} is not the configured receiver {expectedReceiverBaseUrl}.");

        if (view.TimeoutMs != WebhookTimeoutMs)
            problems.Add($"The registered timeout is {view.TimeoutMs?.ToString(CultureInfo.InvariantCulture) ?? "missing"}, not {WebhookTimeoutMs} ms.");

        foreach (var eventType in TrendyolGoMealWebhookEvents.Documented)
        {
            if (!view.EventDestinations.TryGetValue(eventType, out var destination))
                problems.Add($"Event {eventType} is not registered.");
            else if (!string.Equals(destination, DestinationFor(eventType), StringComparison.Ordinal))
                problems.Add($"Event {eventType} goes to {Shown(destination)}, not {DestinationFor(eventType)}.");
        }

        foreach (var eventType in view.EventDestinations.Keys
                     .Where(k => !TrendyolGoMealWebhookEvents.Documented.Contains(k, StringComparer.Ordinal))
                     .Order(StringComparer.Ordinal))
        {
            problems.Add($"Event {Shown(eventType)} is registered but is not a documented Meal event.");
        }

        if (view.HasPlaceholderSecret)
            problems.Add("The header secret is still the placeholder, so Wasla would refuse every event.");

        return problems;
    }

    /// <summary>A provider-reported value for a message: quoted, single-line and bounded.</summary>
    private static string Shown(string? value)
    {
        if (value is null)
            return "(none)";
        var line = value.Replace('\r', ' ').Replace('\n', ' ');
        return "\"" + (line.Length <= 120 ? line : line[..120] + "…") + "\"";
    }
}
