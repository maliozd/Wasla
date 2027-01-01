using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

/// <summary>
/// The Trendyol GO Meal webhook for every restaurant (WAS-175). Section <c>TrendyolGoMealWebhook</c>, read by Wasla.Api
/// (which receives) and Wasla.Worker (which processes, and keeps the routes). Off unless <see cref="Enabled"/> is true:
/// otherwise the receiver answers 404 and the Worker does nothing. Which restaurant an event belongs to is not configuration: it follows from
/// the platform connections (<see cref="TrendyolGoWebhookRoutePublisher"/>).
/// </summary>
public sealed class TrendyolGoMealWebhookOptions
{
    public const string SectionName = "TrendyolGoMealWebhook";

    /// <summary>
    /// The largest body read: 1 MiB, the public proxy's limit and the size the provider capture keeps in memory. An order is
    /// a few kilobytes.
    /// </summary>
    public const int MaxBodyBytes = 1024 * 1024;

    /// <summary>The secret in use and, while it is being changed, the next one.</summary>
    internal const int MaxSecrets = 2;

    public bool Enabled { get; set; }

    /// <summary>
    /// SHA-256 of the integrator's header secret, as 64 hex digits. Two while the secret is being changed, so no event is
    /// refused in between. The secret itself is never configured or stored by Wasla.
    /// </summary>
    public string[] SecretSha256 { get; set; } = [];

    /// <summary>
    /// The receiver's public address, exactly <c>https://&lt;host&gt;/webhooks/trendyol-go/meal</c>: what the operator's
    /// <c>meal-webhook-registration</c> command registers at Trendyol GO. Only that command reads it.
    /// </summary>
    public string? PublicBaseUrl { get; set; }
}

/// <summary>Stops the host when the webhook is on without a usable secret.</summary>
internal sealed class TrendyolGoMealWebhookOptionsValidator : IValidateOptions<TrendyolGoMealWebhookOptions>
{
    private static readonly Regex Sha256Hex = new("^[0-9a-fA-F]{64}\\z", RegexOptions.CultureInvariant);

    public ValidateOptionsResult Validate(string? name, TrendyolGoMealWebhookOptions options)
    {
        if (!options.Enabled)
            return ValidateOptionsResult.Success;

        const string section = TrendyolGoMealWebhookOptions.SectionName;
        var secrets = options.SecretSha256 ?? [];
        return secrets.Length is 0 or > TrendyolGoMealWebhookOptions.MaxSecrets || !secrets.All(s => Sha256Hex.IsMatch(s ?? string.Empty))
            ? ValidateOptionsResult.Fail($"{section}:SecretSha256 must hold one SHA-256 of the integrator's header secret as 64 hex digits, " +
                                         "or two while the secret is being changed.")
            : ValidateOptionsResult.Success;
    }
}
