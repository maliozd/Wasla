using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary><see cref="IOwnChannelPreviewReader"/> (WAS-410).</summary>
internal sealed class OwnChannelPreviewReader(
    ITenantDbContextFactory tenants,
    IPlatformMenuQuery platformMenu,
    TimeProvider time,
    ILogger<OwnChannelPreviewReader> logger) : IOwnChannelPreviewReader
{
    /// <summary>How long the page waits for the platform. The read itself goes on for a while, so the next visit may find it cached.</summary>
    internal static readonly TimeSpan MenuWait = TimeSpan.FromSeconds(6);

    /// <summary>More than the two pictures have room for.</summary>
    internal const int Sections = 4;
    internal const int ProductsPerSection = 6;
    internal const int BestSellers = 8;
    private const int OrderDays = 90;

    private static readonly OwnChannelPreview Example = new(OwnChannelPreviewSource.Example, []);

    public async Task<OwnChannelPreview> ReadAsync(Guid tenantId, CancellationToken ct) =>
        await TryAsync(tenantId, OwnChannelPreviewSource.Menu, MenuAsync, ct).ConfigureAwait(false)
        ?? await TryAsync(tenantId, OwnChannelPreviewSource.Orders, BestSellersAsync, ct).ConfigureAwait(false)
        ?? Example;

    private async Task<OwnChannelPreview?> TryAsync(
        Guid tenantId,
        OwnChannelPreviewSource source,
        Func<Guid, CancellationToken, Task<IReadOnlyList<OwnChannelPreviewSection>>> read,
        CancellationToken ct)
    {
        try
        {
            var sections = await read(tenantId, ct).ConfigureAwait(false);
            return sections.Count == 0 ? null : new OwnChannelPreview(source, sections);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation(
                "The order page preview goes on without a source. Source={Source} TenantId={TenantId} ExceptionType={ExceptionType}",
                source, tenantId, ex.GetType().Name);
            return null;
        }
    }

    private async Task<IReadOnlyList<OwnChannelPreviewSection>> MenuAsync(Guid tenantId, CancellationToken ct)
    {
        Guid? connectionId;
        await using (var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false))
        {
            connectionId = await db.PlatformConnections.AsNoTracking()
                .Where(c => c.Platform == FoodPlatform.TrendyolYemek && c.IsActive)
                .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)
                .Select(c => (Guid?)c.Id)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        }

        if (connectionId is not { } connection)
            return [];

        using var slow = new CancellationTokenSource(MenuWait, time);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, slow.Token);
        var read = await platformMenu.ReadMenuAsync(new PlatformMenuReadRequest(tenantId, connection), wait.Token).ConfigureAwait(false);
        return read.Menu is null
            ? []
            : read.Menu.Sections
                .Where(s => !s.IsOffSale && !string.IsNullOrWhiteSpace(s.Name))
                .Select(s => new OwnChannelPreviewSection(s.Name.Trim(), s.Products
                    .Where(p => p.Status == PlatformTargetStatus.Active && p.Price is > 0 && !string.IsNullOrWhiteSpace(p.Name))
                    .Take(ProductsPerSection)
                    .Select(p => new OwnChannelPreviewProduct(
                        p.Name.Trim(), string.IsNullOrWhiteSpace(p.Description) ? null : p.Description.Trim(), p.Price!.Value))
                    .ToList()))
                .Where(s => s.Products.Count > 0)
                .Take(Sections)
                .ToList();
    }

    private async Task<IReadOnlyList<OwnChannelPreviewSection>> BestSellersAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var since = time.GetUtcNow().UtcDateTime.AddDays(-OrderDays);
        var sold = db.OrderItems.AsNoTracking()
            .Where(i => i.Order!.ReceivedAt >= since
                && i.Order.InternalStatus != OrderStatus.Cancelled
                && i.Order.InternalStatus != OrderStatus.Failed
                && i.UnitPrice > 0
                && i.ProductName != "");
        var best = await sold
            .GroupBy(i => i.ProductName)
            .Select(g => new { Name = g.Key, Sold = g.Sum(i => i.Quantity) })
            .OrderByDescending(p => p.Sold).ThenBy(p => p.Name)
            .Take(BestSellers)
            // What it cost the last time.
            .Select(p => new
            {
                p.Name,
                Price = sold.Where(i => i.ProductName == p.Name).OrderByDescending(i => i.Order!.ReceivedAt).Select(i => i.UnitPrice).First()
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return best.Count == 0
            ? []
            : [new OwnChannelPreviewSection(null, best.Select(p => new OwnChannelPreviewProduct(p.Name.Trim(), null, p.Price)).ToList())];
    }
}
