using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Security;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Tenant;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

/// <summary>One restaurant's connection that uses a seller.</summary>
public sealed record TrendyolGoWantedConnection(Guid TenantId, string TenantSlug, Guid ConnectionId);

/// <summary>A seller whose events Wasla wants, and the restaurants that use it.</summary>
public sealed record TrendyolGoWantedSeller(long SellerId, IReadOnlyList<TrendyolGoWantedConnection> Connections)
{
    public string Restaurants => string.Join(", ", Connections.Select(c => c.TenantSlug));
}

/// <summary>
/// The wanted sellers, and the restaurants whose connection names a seller that is not a number, which Trendyol GO cannot
/// register.
/// </summary>
public sealed record TrendyolGoWantedSellers(IReadOnlyList<TrendyolGoWantedSeller> Sellers, IReadOnlyList<string> WithoutNumber);

/// <summary>A registration as Trendyol GO reports it, beside what it should be.</summary>
public sealed record TrendyolGoMealRegistrationState(
    TrendyolGoMealIntegratorView View,
    IReadOnlyList<string> Differences,
    TrendyolGoWantedSellers Wanted)
{
    public IReadOnlyList<TrendyolGoWantedSeller> ToAdd { get; } =
        Wanted.Sellers.Where(seller => !View.SellerIds.Contains(seller.SellerId)).ToList();

    /// <summary>Registered sellers no restaurant uses. The last seller of a registration is among them but stays (<see cref="LastOne"/>).</summary>
    public IReadOnlyList<long> ToRemove { get; } =
        View.SellerIds.Except(Wanted.Sellers.Select(seller => seller.SellerId)).Order().ToList();

    /// <summary>The seller that stays although no restaurant uses it, because without any the registration would be switched off.</summary>
    public long? LastOne => ToAdd.Count == 0 && ToRemove.Count > 0 && ToRemove.Count == View.SellerIds.Count ? ToRemove[^1] : null;

    /// <summary>Whether the registration holds a seller a restaurant uses.</summary>
    public bool ServesARestaurant => Wanted.Sellers.Any(seller => View.SellerIds.Contains(seller.SellerId));

    /// <summary>
    /// Whether nothing is left to do: on, for exactly the wanted sellers, with the expected address and events. While no
    /// restaurant uses Trendyol GO, off is as it should be.
    /// </summary>
    public bool AsWanted => Wanted.Sellers.Count == 0 && Wanted.WithoutNumber.Count == 0
        ? !View.Enabled
        : View.Enabled && Differences.Count == 0 && ToAdd.Count == 0 && ToRemove.Count == 0 && Wanted.WithoutNumber.Count == 0;
}

public enum TrendyolGoSellerChangeResult
{
    Added,
    NotAdded,
    Removed,
    NotRemoved,

    /// <summary>Not removed: it is the registration's last seller.</summary>
    Kept
}

/// <summary>What became of one seller, and why not when it did not work.</summary>
public sealed record TrendyolGoSellerChange(long SellerId, TrendyolGoSellerChangeResult Result, string? Reason = null);

/// <summary>A connection whose credentials must not be used for a registration; the message says why.</summary>
public sealed class TrendyolGoSellerCredentialsException(string message) : Exception(message);

/// <summary>
/// Keeps the sellers of a Trendyol GO Meal webhook registration equal to those of the restaurants (WAS-175), for the
/// operator's <c>meal-webhook-registration</c> command. The wanted sellers are the routes' (<see cref="TrendyolGoWebhookRoutePublisher"/>),
/// so a seller is wanted exactly while the receiver would give its events to a restaurant, and one whose tenant database
/// cannot be read is never taken for one that left. A connection belongs to the registration at the API its orders are read
/// from: the test shop's to the stage one, every other to the live one, so no credentials reach the other API.
/// </summary>
public sealed class TrendyolGoMealSellerRegistration(
    CentralDbContext central,
    ITenantDbContextFactory tenants,
    ISecretManager secrets,
    TrendyolGoMealWebhookPilotOptions testShop)
{
    /// <summary>The sellers wanted at the live API, or at the stage API when <paramref name="stage"/> is true.</summary>
    public async Task<TrendyolGoWantedSellers> WantedAsync(bool stage, CancellationToken ct)
    {
        var routes = await (
                from route in central.TrendyolGoWebhookRoutes.AsNoTracking()
                join tenant in central.Tenants.AsNoTracking().ActiveOrdersTenants() on route.TenantId equals tenant.Id
                orderby tenant.Slug
                select new { route.SellerId, Connection = new TrendyolGoWantedConnection(route.TenantId, tenant.Slug, route.ConnectionId) })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var ofThisApi = routes.Where(route => testShop.IsRouted(route.Connection.ConnectionId) == stage)
            .Select(route => (Seller: SellerNumber(route.SellerId), route.Connection))
            .ToList();
        return new TrendyolGoWantedSellers(
            ofThisApi.Where(route => route.Seller is not null)
                .GroupBy(route => route.Seller!.Value, route => route.Connection)
                .OrderBy(seller => seller.Key)
                .Select(seller => new TrendyolGoWantedSeller(seller.Key, seller.ToList()))
                .ToList(),
            ofThisApi.Where(route => route.Seller is null).Select(route => route.Connection.TenantSlug).ToList());
    }

    /// <summary>
    /// Adds the missing sellers, then removes those no restaurant uses, one by one: a seller that is refused is reported and
    /// does not hold up the others. Never removes the last seller, also when adding its replacement failed.
    /// </summary>
    public async Task<IReadOnlyList<TrendyolGoSellerChange>> ApplyAsync(
        TrendyolGoMealIntegratorClient client,
        TrendyolGoMealRegistrationState state,
        bool stage,
        CancellationToken ct)
    {
        var changes = new List<TrendyolGoSellerChange>();
        var registered = state.View.SellerIds.Count;
        foreach (var seller in state.ToAdd)
        {
            var refusal = await AddAsync(client, seller, stage, ct).ConfigureAwait(false);
            if (refusal is null)
                registered++;
            changes.Add(new TrendyolGoSellerChange(seller.SellerId, refusal is null ? TrendyolGoSellerChangeResult.Added : TrendyolGoSellerChangeResult.NotAdded, refusal));
        }

        foreach (var sellerId in state.ToRemove)
        {
            if (registered <= 1)
            {
                changes.Add(new TrendyolGoSellerChange(sellerId, TrendyolGoSellerChangeResult.Kept));
                continue;
            }

            try
            {
                await client.RemoveSellerAsync(sellerId, ct).ConfigureAwait(false);
                registered--;
                changes.Add(new TrendyolGoSellerChange(sellerId, TrendyolGoSellerChangeResult.Removed));
            }
            catch (TrendyolGoMealIntegratorException ex)
            {
                changes.Add(new TrendyolGoSellerChange(sellerId, TrendyolGoSellerChangeResult.NotRemoved, ex.Message));
                // Without an answer it may be gone after all, so the count no longer protects the last one.
                if (ex.StatusCode is null)
                    registered--;
            }
        }

        return changes;
    }

    /// <summary>
    /// The stored credentials of a seller's connection, read for one call. Refuses a connection that changed since its route
    /// was written, and one whose orders are read from the other API.
    /// </summary>
    public async Task<TrendyolGoSellerCredentials> CredentialsAsync(long sellerId, TrendyolGoWantedConnection wanted, bool stage, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(wanted.TenantId, ct).ConfigureAwait(false);
        var connection = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == wanted.ConnectionId && c.Platform == FoodPlatform.TrendyolYemek && c.IsActive, ct)
            .ConfigureAwait(false);
        if (connection is null || SellerNumber(TrendyolGoWebhookRoutePublisher.SellerOf(connection.SupplierId, connection.StoreId)) != sellerId)
            throw new TrendyolGoSellerCredentialsException("its connection has just changed; try again in a minute");

        var context = connection.ToProviderContext(secrets);
        if (testShop.ProviderApiFor(context) is not null != stage)
            throw new TrendyolGoSellerCredentialsException("its connection belongs to the other Trendyol GO API");

        var credentials = await context.Credentials.GetCredentialsAsync(ct).ConfigureAwait(false);
        return new TrendyolGoSellerCredentials(sellerId, credentials.ApiKey, credentials.ApiSecret);
    }

    /// <summary>Adds the seller with the first of its restaurants' keys Trendyol GO accepts; null when it did, else why not.</summary>
    private async Task<string?> AddAsync(TrendyolGoMealIntegratorClient client, TrendyolGoWantedSeller seller, bool stage, CancellationToken ct)
    {
        var refusals = new List<string>();
        foreach (var connection in seller.Connections)
        {
            try
            {
                await client.AddSellerAsync(await CredentialsAsync(seller.SellerId, connection, stage, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                return null;
            }
            catch (Exception ex) when (ex is TrendyolGoMealIntegratorException or TrendyolGoSellerCredentialsException)
            {
                refusals.Add($"{connection.TenantSlug}: {ex.Message}");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // A database or a decryption error: its text may name a server or hold a value, its type does not.
                refusals.Add($"{connection.TenantSlug}: its stored key could not be read ({ex.GetType().Name})");
            }
        }

        return string.Join(" | ", refusals);
    }

    private static long? SellerNumber(string sellerId) =>
        long.TryParse(ProviderIdentifier.Canonical(sellerId), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 ? number : null;
}
