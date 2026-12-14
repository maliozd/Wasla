using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.PlatformManagement;

/// <summary>
/// Sets the selling price of one existing product on the connection's own branch (WAS-295, first slice: Trendyol GO).
/// It follows "Rule for every write" of the decision record <c>docs/integrations/platform-store-management.md</c> with
/// the price rules of its section "Product price (WAS-295)". Web will call it; Web never calls a provider client or EF.
/// </summary>
/// <remarks>
/// <para>
/// The same checks, connection lock and idempotency as <see cref="IPlatformCommandService"/>; the caller has already
/// applied the <c>CanManagePlatformStoreAndMenu</c> policy and antiforgery. Before anything is recorded, under the lock,
/// the branch must be confirmed at the provider and a fresh menu read must list the product. A price the read already
/// shows records nothing and sends nothing.
/// </para>
/// <para>
/// A recorded command sends exactly one write. The provider queues it: an accepted write is recorded as
/// <see cref="PlatformCommandStatus.Unknown"/> awaiting verification, with the provider's request id, and the Worker
/// verifies it later. It is verified only when the provider reports the product's item succeeded and a menu read after
/// that shows the price. Nothing is ever resent.
/// </para>
/// </remarks>
public interface IPlatformProductPriceCommandService
{
    Task<PlatformPriceCommandResult> SetProductPriceAsync(PlatformProductPriceCommandRequest request, CancellationToken ct);
}

/// <summary>
/// A request to set the selling price of product <paramref name="ProductId"/> (an id from the connection's menu read)
/// on the branch of <paramref name="ConnectionId"/>. No store or supplier id is taken from a request.
/// </summary>
/// <param name="TenantId">The tenant resolved on the server, never one from the request body.</param>
/// <param name="UserId">The signed-in user who asked.</param>
/// <param name="TargetPrice">The new selling price (<see cref="PlatformPriceLimits.IsValidPrice"/>).</param>
/// <param name="IdempotencyKey">As on <see cref="PlatformBranchCommandRequest.IdempotencyKey"/>; bound to the price too.</param>
public sealed record PlatformProductPriceCommandRequest(
    Guid TenantId,
    Guid ConnectionId,
    Guid UserId,
    string ProductId,
    decimal TargetPrice,
    string IdempotencyKey);

/// <summary>The prices a price request may ask for. A request outside them is <see cref="PlatformCommandAnswer.InvalidRequest"/>.</summary>
public static class PlatformPriceLimits
{
    /// <summary>The highest price accepted: below the stored <c>decimal(18,2)</c> range and far above any menu price.</summary>
    public const decimal MaxPrice = 999_999.99m;

    /// <summary>
    /// Whether <paramref name="price"/> can be asked for: greater than 0, at most <see cref="MaxPrice"/>, with at most two
    /// decimals (kuruş), as stored and as Trendyol GO's <c>sellingPrice</c> takes it.
    /// </summary>
    public static bool IsValidPrice(decimal price) => price > 0m && price <= MaxPrice && decimal.Round(price, 2) == price;
}

/// <summary>
/// The answer to a price request. <see cref="Observed"/> is the price a provider read showed, never the requested one.
/// </summary>
public sealed record PlatformPriceCommandResult(
    PlatformCommandAnswer Answer,
    PlatformPriceCommandSummary? Command = null,
    PlatformPriceObservation? Observed = null,
    bool IsRepeat = false)
{
    /// <summary>True when the price may have been applied but was not verified ("Sonuç belirsiz" once no read is due).</summary>
    public bool IsResultUncertain => Command?.Status == PlatformCommandStatus.Unknown;
}

/// <summary>One recorded price command as a request sees it. <see cref="Outcome"/> is a dotted key (<see cref="PlatformCommandOutcomes"/>).</summary>
/// <param name="HasProviderRequest">
/// Whether the provider answered with a request id. Without one the command can never be verified.
/// </param>
/// <param name="NextReadAt">When its next verification read is due (UTC), or null when none remains.</param>
public sealed record PlatformPriceCommandSummary(
    Guid Id,
    Guid ConnectionId,
    string ProductId,
    decimal TargetPrice,
    PlatformCommandStatus Status,
    string? Outcome,
    decimal? ReadBackPrice,
    DateTime? ReadBackAt,
    DateTime CreatedAt,
    DateTime? NextReadAt,
    bool HasProviderRequest);

/// <summary>A price read from the provider and when it was read.</summary>
public sealed record PlatformPriceObservation(decimal Price, DateTime ObservedAt);
