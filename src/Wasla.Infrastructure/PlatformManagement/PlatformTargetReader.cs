using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Platform;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// The one read of a branch or product target at the provider (decision record
/// <c>docs/integrations/platform-store-management.md</c>, "Unknown resolution window": one branch lookup for a branch,
/// one menu request for a product). The request's check read and read-back (<see cref="PlatformCommandService"/>,
/// WAS-269) and the Worker's verification attempts and branch observation (<see cref="PlatformCommandRound"/>, WAS-272)
/// all read through it, so a provider status is mapped to <see cref="PlatformTargetStatus"/> the same way everywhere.
/// It only reads: it has no write.
/// </summary>
internal sealed class PlatformTargetReader(
    IEnumerable<IPlatformStoreClient> storeClients,
    IEnumerable<IPlatformMenuClient> menuClients,
    IEnumerable<IPlatformProductPriceClient>? priceClients = null)
{
    /// <summary>
    /// The platform's price client (WAS-295), or null when the platform does not offer price management. A price is read
    /// through the platform's menu client.
    /// </summary>
    public IPlatformProductPriceClient? PriceClient(ProviderPlatform platform) => priceClients?.FirstOrDefault(c => c.Platform == platform);

    /// <summary>The platform's branch client, or null when the platform does not offer branch management.</summary>
    public IPlatformStoreClient? StoreClient(ProviderPlatform platform) => storeClients.FirstOrDefault(c => c.Platform == platform);

    /// <summary>The platform's menu client, or null when the platform does not offer menu management.</summary>
    public IPlatformMenuClient? MenuClient(ProviderPlatform platform) => menuClients.FirstOrDefault(c => c.Platform == platform);

    /// <summary>
    /// One menu request, and the product's selling price in it (WAS-295): <see cref="PlatformPriceRead.Listed"/> is false
    /// when the read failed or does not list the product, and <see cref="PlatformPriceRead.Price"/> is null when the
    /// product reports no price.
    /// </summary>
    public static async Task<PlatformPriceRead> ReadProductPriceAsync(
        IPlatformMenuClient menu,
        ProviderConnectionContext connection,
        string productId,
        CancellationToken ct)
    {
        var read = await menu.ReadMenuAsync(connection, ct).ConfigureAwait(false);
        if (!read.IsSuccess)
            return new PlatformPriceRead(read.Call, false, null);

        var product = read.Value.Products.FirstOrDefault(p => ProviderIdentifier.Same(p.Id, productId));
        return new PlatformPriceRead(read.Call, product is not null, product?.Price);
    }

    /// <summary>The read of one status target, or null when no client of the platform offers it.</summary>
    public Func<ProviderConnectionContext, CancellationToken, Task<PlatformTargetRead>>? ReadFor(
        ProviderPlatform platform,
        PlatformTargetKind kind,
        string targetId)
    {
        if (kind == PlatformTargetKind.Store)
        {
            return StoreClient(platform) is { } store
                ? (connection, ct) => ReadBranchAsync(store, connection, ct)
                : null;
        }

        return MenuClient(platform) is { } menu
            ? (connection, ct) => ReadProductAsync(menu, connection, targetId, ct)
            : null;
    }

    /// <summary>One branch lookup, however many store-list pages it reads.</summary>
    public static async Task<PlatformTargetRead> ReadBranchAsync(IPlatformStoreClient store, ProviderConnectionContext connection, CancellationToken ct)
    {
        var read = await store.ReadBranchAsync(connection, ct).ConfigureAwait(false);
        return read.IsSuccess
            ? new PlatformTargetRead(read.Call, ToTargetStatus(read.Value.Status), HoursOf(read.Value))
            : new PlatformTargetRead(read.Call, null);
    }

    /// <summary>The weekly working hours of a branch read, or null when it shows none.</summary>
    internal static IReadOnlyList<PlatformWorkingPeriodView>? HoursOf(PlatformBranch branch) => branch.WorkingHours?.Periods
        .Select(p => new PlatformWorkingPeriodView(p.Day, p.Opens, p.Closes))
        .ToList();

    /// <summary>One menu request, and the product's status in it.</summary>
    public static async Task<PlatformTargetRead> ReadProductAsync(
        IPlatformMenuClient menu,
        ProviderConnectionContext connection,
        string productId,
        CancellationToken ct)
    {
        var read = await menu.ReadMenuAsync(connection, ct).ConfigureAwait(false);
        if (!read.IsSuccess)
            return new PlatformTargetRead(read.Call, null);

        // A product missing from the menu is a read that does not show it: never active or passive.
        var product = read.Value.Products.FirstOrDefault(p => ProviderIdentifier.Same(p.Id, productId));
        return new PlatformTargetRead(read.Call, product is null ? null : ToTargetStatus(product.Status));
    }

    internal static PlatformTargetStatus ToTargetStatus(PlatformBranchStatus status) => status switch
    {
        PlatformBranchStatus.Open => PlatformTargetStatus.Open,
        PlatformBranchStatus.Closed => PlatformTargetStatus.Closed,
        _ => PlatformTargetStatus.Unrecognized
    };

    internal static PlatformTargetStatus ToTargetStatus(PlatformSaleStatus status) => status switch
    {
        PlatformSaleStatus.Active => PlatformTargetStatus.Active,
        PlatformSaleStatus.Passive => PlatformTargetStatus.Passive,
        _ => PlatformTargetStatus.Unrecognized
    };
}

/// <summary>One read of a target: its status, or null when the read failed or did not show the target. A branch read also has the working hours it showed.</summary>
internal readonly record struct PlatformTargetRead(
    PlatformCallResult Call,
    PlatformTargetStatus? Status,
    IReadOnlyList<PlatformWorkingPeriodView>? WorkingHours = null);

/// <summary>One menu read of a product's price: whether the read listed the product, and the price it showed (WAS-295).</summary>
internal readonly record struct PlatformPriceRead(PlatformCallResult Call, bool Listed, decimal? Price);
