using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Wasla.Application.Abstractions.Orders;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Integrations.Platform;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// Reads whether a tenant's Yemeksepeti orders reach Wasla (WAS-344): the shared result of the public address check, the
/// tenant's own setup in CentralDb (its Remote ID, where it stands and its last order Wasla could not take) and its latest
/// stored order.
/// One statement per database, whatever the number of orders.
/// </summary>
public sealed class YemeksepetiOrderIntakeReader(
    CentralDbContext central,
    ITenantDbContextFactory tenants,
    YemeksepetiWebhookCheckState check,
    IConfiguration configuration) : IYemeksepetiOrderIntakeReader
{
    public async Task<YemeksepetiOrderIntake> GetAsync(Guid tenantId, CancellationToken ct)
    {
        DateTime? lastOrder;
        await using (var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false))
            lastOrder = await db.Orders.AsNoTracking().MaxAsync(o => (DateTime?)o.OrderedAt, ct).ConfigureAwait(false);

        if (ProviderModeResolver.Resolve(configuration).IsMock)
            return new YemeksepetiOrderIntake { OrdersArePushed = false, LastOrderUtc = lastOrder };

        var setup = await central.YemeksepetiRestaurantLinks.AsNoTracking()
            .Where(l => l.TenantId == tenantId && l.RetiredAtUtc == null)
            .Select(l => new { l.RemoteId, l.Status, l.LastOrderFailureAtUtc })
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return new YemeksepetiOrderIntake
        {
            OrdersArePushed = true,
            WebhookCheck = check.Latest,
            RoutedRemoteId = setup?.RemoteId,
            SetupStatus = setup?.Status,
            LastOrderFailureUtc = setup?.LastOrderFailureAtUtc,
            LastOrderUtc = lastOrder
        };
    }
}
