using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

/// <summary>
/// The Trendyol GO Meal webhook for every restaurant (WAS-175). Section <c>TrendyolGoMealWebhook</c>, read by Wasla.Api
/// (which receives) and Wasla.Worker (which keeps the routes). Off unless <see cref="Enabled"/> is true: the receiver then
/// answers 404 and the Worker writes nothing. Which restaurant an event belongs to is not configuration: it follows from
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
}

/// <summary>Stops the host when the webhook is on without a usable secret, or together with the stage pilot it replaces.</summary>
internal sealed class TrendyolGoMealWebhookOptionsValidator(IOptions<TrendyolGoMealWebhookPilotOptions> pilot)
    : IValidateOptions<TrendyolGoMealWebhookOptions>
{
    private static readonly Regex Sha256Hex = new("^[0-9a-fA-F]{64}\\z", RegexOptions.CultureInvariant);

    public ValidateOptionsResult Validate(string? name, TrendyolGoMealWebhookOptions options)
    {
        if (!options.Enabled)
            return ValidateOptionsResult.Success;

        const string section = TrendyolGoMealWebhookOptions.SectionName;
        var failures = new List<string>();
        var secrets = options.SecretSha256 ?? [];
        if (secrets.Length is 0 or > TrendyolGoMealWebhookOptions.MaxSecrets || !secrets.All(s => Sha256Hex.IsMatch(s ?? string.Empty)))
        {
            failures.Add($"{section}:SecretSha256 must hold one SHA-256 of the integrator's header secret as 64 hex digits, " +
                         "or two while the secret is being changed.");
        }

        // Both receive on the same address. The pilot's stage API routing does not depend on its Enabled and stays.
        if (pilot.Value.Enabled)
            failures.Add($"{section}:Enabled and {TrendyolGoMealWebhookPilotOptions.SectionName}:Enabled cannot both be true; turn the pilot off.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
