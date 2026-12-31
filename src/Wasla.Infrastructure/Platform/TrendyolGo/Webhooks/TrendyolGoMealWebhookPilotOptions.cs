using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.TrendyolGo;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

/// <summary>
/// The test shop's connection to the Trendyol GO stage API, on the existing Wasla deployment: exactly one seller, store and
/// platform connection, configured explicitly. Every request of that connection goes to the stage API
/// (<see cref="ProviderApiBaseUrl"/>), so the stage seller's credentials never go to another one; every other connection keeps
/// the deployment's <c>Platform:TrendyolGo:BaseUrl</c>. The section keeps the name of the webhook pilot it came with. Webhook
/// events are received for every restaurant alike (<see cref="TrendyolGoMealWebhookOptions"/>), the test shop included.
/// </summary>
public sealed class TrendyolGoMealWebhookPilotOptions
{
    public const string SectionName = "TrendyolGoMealWebhookPilot";

    /// <summary>The only Trendyol GO API host the test shop's connection may use.</summary>
    public const string StageApiHost = "stageapi.tgoapis.com";

    /// <summary>The tenant of the connection. Read only by the operator's <c>meal-webhook-integrator</c> command.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The tenant's Trendyol GO platform connection that uses the stage API.</summary>
    public Guid PlatformConnectionId { get; set; }

    /// <summary>The Trendyol GO seller (supplier) id of the connection.</summary>
    public string? SellerId { get; set; }

    /// <summary>The seller's store the connection serves.</summary>
    public string? StoreId { get; set; }

    /// <summary>
    /// The public receiver URL the operator's command registers with the stage integrator, exactly
    /// <c>https://&lt;host&gt;/webhooks/trendyol-go/meal</c>, or during the move to the webhook host the previous
    /// <c>https://&lt;host&gt;/api/webhooks/trendyol-go/meal</c> (see <see cref="TrendyolGoMealIntegratorExpectation"/>).
    /// </summary>
    public string? ReceiverBaseUrl { get; set; }

    /// <summary>
    /// The Trendyol GO API the configured <see cref="PlatformConnectionId"/> alone talks to, instead of the deployment's
    /// <c>Platform:TrendyolGo:BaseUrl</c>: exactly <c>https://stageapi.tgoapis.com</c>, and nothing else is accepted.
    /// It covers every request for that connection: polling, the reads webhook events ask for, and order actions. See
    /// <see cref="ProviderApiFor"/>.
    /// </summary>
    public string? ProviderApiBaseUrl { get; set; }

    private static readonly Uri StageApi = new(TrendyolGoMealIntegratorExpectation.StageApiBaseUrl + "/");

    /// <summary>Whether a seller id is the configured seller (all-digit ids compare as numbers).</summary>
    public bool IsPilotSeller(string? sellerId) =>
        !string.IsNullOrWhiteSpace(sellerId) && !string.IsNullOrWhiteSpace(SellerId)
        && ProviderIdentifier.Same(sellerId, SellerId);

    /// <summary>Whether a store id is the configured store (all-digit ids compare as numbers).</summary>
    public bool IsPilotStore(string? storeId) =>
        !string.IsNullOrWhiteSpace(storeId) && !string.IsNullOrWhiteSpace(StoreId)
        && ProviderIdentifier.Same(storeId, StoreId);

    /// <summary>
    /// Whether <paramref name="connection"/> is the pilot's: the configured, active Trendyol GO connection of the configured
    /// seller (its <c>SupplierId</c>, or its <c>StoreId</c> when it has none, as polling uses it) and store.
    /// </summary>
    public bool IsPilotConnection(PlatformConnection? connection) =>
        connection is not null
        && IsPilotConnection(connection.Id, connection.Platform, connection.IsActive, connection.SupplierId, connection.StoreId);

    /// <summary>The one rule behind <see cref="IsPilotConnection(PlatformConnection?)"/> and <see cref="ProviderApiFor"/>.</summary>
    private bool IsPilotConnection(Guid connectionId, FoodPlatform platform, bool isActive, string? supplierId, string? storeId) =>
        isActive && platform == FoodPlatform.TrendyolYemek
        && connectionId == PlatformConnectionId
        && IsPilotSeller(string.IsNullOrWhiteSpace(supplierId) ? storeId : supplierId)
        && IsPilotStore(storeId);

    /// <summary>
    /// The API <paramref name="connection"/>'s Trendyol GO requests go to instead of the deployment's
    /// <c>Platform:TrendyolGo:BaseUrl</c>, or null when they go to the deployment's. Only the configured
    /// <see cref="PlatformConnectionId"/> is ever routed elsewhere, and only to exactly the stage API: any other
    /// connection, with whatever seller or store, gets null. It fails closed: when the configured connection is no longer
    /// the active connection of the configured seller and store, or the override is not exactly the stage API, it throws,
    /// and no API is called for that connection.
    /// </summary>
    public Uri? ProviderApiFor(ProviderConnectionContext connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (string.IsNullOrEmpty(ProviderApiBaseUrl) || PlatformConnectionId == Guid.Empty || connection.ConnectionId != PlatformConnectionId)
            return null;

        if (!TrendyolGoMealIntegratorExpectation.IsStageApiBaseUrl(ProviderApiBaseUrl))
        {
            throw new InvalidOperationException(
                $"{SectionName}:ProviderApiBaseUrl is not exactly {TrendyolGoMealIntegratorExpectation.StageApiBaseUrl}; no Trendyol GO API is called for the pilot's connection.");
        }

        if (!IsPilotConnection(connection.ConnectionId, connection.Platform.ToFoodPlatform(), connection.IsActive, connection.SupplierId, connection.StoreId))
        {
            throw new InvalidOperationException(
                "The webhook pilot's platform connection is inactive or no longer the configured Trendyol GO seller and store; no Trendyol GO API is called for it.");
        }

        return StageApi;
    }
}

/// <summary>
/// The Trendyol GO client's API routing in Orders (WAS-233): <see cref="TrendyolGoMealWebhookPilotOptions.ProviderApiFor"/>
/// for every request. The one configured connection goes to exactly the stage API, one that no longer matches is refused,
/// and every other connection uses the deployment's API.
/// </summary>
internal sealed class TrendyolGoMealWebhookPilotApiRouter(IOptions<TrendyolGoMealWebhookPilotOptions> pilot) : ITrendyolGoApiRouter
{
    public Uri? ApiFor(ProviderConnectionContext connection) => pilot.Value.ProviderApiFor(connection);
}

/// <summary>
/// Refuses a provider API override that is not exactly the stage API for one fully identified connection.
/// </summary>
internal sealed class TrendyolGoMealWebhookPilotOptionsValidator : IValidateOptions<TrendyolGoMealWebhookPilotOptions>
{
    private static readonly Regex Digits = new("^[0-9]{1,20}$", RegexOptions.CultureInvariant);

    public ValidateOptionsResult Validate(string? name, TrendyolGoMealWebhookPilotOptions options)
    {
        const string section = TrendyolGoMealWebhookPilotOptions.SectionName;
        var failures = new List<string>();

        if (string.IsNullOrEmpty(options.ProviderApiBaseUrl))
            return ValidateOptionsResult.Success;

        if (!TrendyolGoMealIntegratorExpectation.IsStageApiBaseUrl(options.ProviderApiBaseUrl))
        {
            failures.Add($"{section}:ProviderApiBaseUrl must be exactly {TrendyolGoMealIntegratorExpectation.StageApiBaseUrl}; " +
                         "the configured connection runs only against the stage API.");
        }

        if (options.PlatformConnectionId == Guid.Empty)
            failures.Add($"{section}:PlatformConnectionId is required.");
        if (!Digits.IsMatch(options.SellerId ?? string.Empty))
            failures.Add($"{section}:SellerId must be the seller's numeric id.");
        if (!Digits.IsMatch(options.StoreId ?? string.Empty))
            failures.Add($"{section}:StoreId must be the store's numeric id.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
