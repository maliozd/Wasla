using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// Moving the Yemeksepeti connection made before WAS-328 (the test tenant's, Remote ID <c>wasla-test-hb-54</c>) to the
/// setup model with <c>adopt-yemeksepeti-connection</c>: a plan first, then the setup with the same Remote ID, its first
/// stored order's time and no credential left in the connection row; the receiver routes it afterwards. Synthetic values
/// over SQLite; nothing here touches a shared or production database.
/// </summary>
public sealed class YemeksepetiConnectionAdoptionTests : IDisposable
{
    private const string RemoteId = "wasla-test-hb-54";
    private static readonly DateTime FirstOrderUtc = new(2026, 12, 21, 17, 1, 0, DateTimeKind.Utc);

    private readonly TenantSessionStorage _storage = new();
    private readonly RecordingTenantDbFactory _tenants;

    public YemeksepetiConnectionAdoptionTests() => _tenants = _storage.OpenTenants();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _tenants.Dispose();
        _storage.Dispose();
    }

    [Fact]
    public async Task ThePlan_WritesNothing_ThenApplyMovesTheConnection_AndTheReceiverRoutesIt()
    {
        SeedLegacyConnection(withOrders: true);

        var plan = await Adoption().AdoptAsync("alpha", "x7kq", apply: false, Ct);

        Assert.False(plan.Applied);
        Assert.Equal((RemoteId, "x7kq", YemeksepetiLinkStatus.Connected, 2, true, false),
            (plan.Plan!.RemoteId, plan.Plan.VendorCode, plan.Plan.Status, plan.Plan.StoredOrders, plan.Plan.ClearsStoredCredentials, plan.Plan.AlreadyAdopted));
        Assert.Empty(Setups());
        Assert.NotEqual(string.Empty, Connection().EncryptedApiKey);

        var applied = await Adoption().AdoptAsync("alpha", "x7kq", apply: true, Ct);

        Assert.True(applied.Applied);
        var setup = Assert.Single(Setups());
        Assert.Equal((_storage.AlphaId, RemoteId, "x7kq", YemeksepetiLinkStatus.Connected), (setup.TenantId, setup.RemoteId, setup.VendorCode, setup.Status));
        Assert.Equal(FirstOrderUtc, DateTime.SpecifyKind(setup.FirstOrderAtUtc!.Value, DateTimeKind.Utc));
        var connection = Connection();
        Assert.Equal((RemoteId, string.Empty, string.Empty, true), (connection.StoreId, connection.EncryptedApiKey, connection.EncryptedApiSecret, connection.IsActive));

        await using var central = _storage.Central.CreateContext();
        var route = await new YemeksepetiRestaurantLinkStore(central, TimeProvider.System, NullLogger<YemeksepetiRestaurantLinkStore>.Instance)
            .FindRouteAsync(RemoteId, Ct);
        Assert.Equal(_storage.AlphaId, route!.TenantId);
    }

    [Fact]
    public async Task WithoutStoredOrders_TheSetupAwaitsTheFirstOrder()
    {
        SeedLegacyConnection(withOrders: false);

        var result = await Adoption().AdoptAsync("alpha", "https://www.yemeksepeti.com/restaurant/x7kq/hardal-burger", apply: true, Ct);

        var setup = Assert.Single(Setups());
        Assert.Equal((YemeksepetiLinkStatus.AwaitingFirstOrder, (DateTime?)null), (setup.Status, setup.FirstOrderAtUtc));
        Assert.NotNull(setup.MappedAtUtc);
        Assert.True(result.Applied);
    }

    [Fact]
    public async Task RunningItAgain_ChangesNothingMore_AndFinishesAPartialMove()
    {
        SeedLegacyConnection(withOrders: true);
        await Adoption().AdoptAsync("alpha", "x7kq", apply: true, Ct);
        // A partial run: the setup was written, the credentials were not cleared.
        _tenants.Execute(_storage.AlphaId, "UPDATE \"PlatformConnections\" SET \"EncryptedApiKey\" = 'left-over'");

        var again = await Adoption().AdoptAsync("alpha", null, apply: true, Ct);

        Assert.True(again.Plan!.AlreadyAdopted);
        Assert.Single(Setups());
        Assert.Equal(string.Empty, Connection().EncryptedApiKey);
        var third = await Adoption().AdoptAsync("alpha", null, apply: false, Ct);
        Assert.False(third.Plan!.ClearsStoredCredentials);
    }

    [Fact]
    public async Task ARemoteIdAnotherSetupHolds_IsRefused_AndNothingIsWritten()
    {
        SeedLegacyConnection(withOrders: false);
        await using (var central = _storage.Central.CreateContext())
        {
            central.YemeksepetiRestaurantLinks.Add(new YemeksepetiRestaurantLink
            {
                Id = Guid.NewGuid(),
                TenantId = _storage.BetaId,
                RemoteId = RemoteId,
                RestaurantReference = "zz99",
                VendorCode = "zz99",
                Status = YemeksepetiLinkStatus.Connected,
                RequestedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            });
            await central.SaveChangesAsync(Ct);
        }

        var result = await Adoption().AdoptAsync("alpha", "x7kq", apply: true, Ct);

        Assert.Null(result.Plan);
        Assert.Contains("Another setup holds this Remote ID", result.Error, StringComparison.Ordinal);
        Assert.Single(Setups());
        Assert.NotEqual(string.Empty, Connection().EncryptedApiKey);
    }

    [Theory]
    [InlineData("nobody", "x7kq", "Tenant not found.")]
    [InlineData("beta", "x7kq", "The tenant has no Yemeksepeti connection.")]
    [InlineData("alpha", "not a link", "--restaurant must be")]
    [InlineData("alpha", null, "--restaurant must be")]
    public async Task WhatCannotBeMoved_IsRefused(string slug, string? restaurant, string error)
    {
        SeedLegacyConnection(withOrders: false);

        var result = await Adoption().AdoptAsync(slug, restaurant, apply: true, Ct);

        Assert.Null(result.Plan);
        Assert.StartsWith(error, result.Error, StringComparison.Ordinal);
        Assert.Empty(Setups());
    }

    private YemeksepetiConnectionAdoption Adoption() =>
        new(_storage.Central.CreateContext(), _tenants, TimeProvider.System);

    private void SeedLegacyConnection(bool withOrders) =>
        _tenants.Seed(_storage.AlphaId, db =>
        {
            db.PlatformConnections.Add(new PlatformConnection
            {
                Platform = FoodPlatform.Yemeksepeti,
                StoreId = RemoteId,
                EncryptedApiKey = "fake-encrypted:plugin-user",
                EncryptedApiSecret = "fake-encrypted:plugin-password",
                IsActive = true
            });
            if (withOrders)
            {
                db.Orders.Add(Order("ys-1", FirstOrderUtc));
                db.Orders.Add(Order("ys-2", FirstOrderUtc.AddHours(12)));
            }
        });

    private static Order Order(string token, DateTime receivedAt) => new()
    {
        Platform = FoodPlatform.Yemeksepeti,
        ExternalOrderId = token,
        ExternalOrderCode = token,
        IdempotencyKey = "Yemeksepeti:" + token,
        StoreId = RemoteId,
        CustomerName = "Synthetic",
        RawPayloadJson = "{}",
        ReceivedAt = receivedAt
    };

    private List<YemeksepetiRestaurantLink> Setups()
    {
        using var central = _storage.Central.CreateContext();
        return central.YemeksepetiRestaurantLinks.AsNoTracking().ToList();
    }

    private PlatformConnection Connection()
    {
        using var db = _tenants.CreateAsync(_storage.AlphaId, CancellationToken.None).GetAwaiter().GetResult();
        return db.PlatformConnections.AsNoTracking().Single();
    }
}
