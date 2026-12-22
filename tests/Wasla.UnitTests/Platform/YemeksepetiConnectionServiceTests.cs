using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.PlatformConnections;
using Wasla.Application.PlatformConnections.Yemeksepeti;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Tenant;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// A restaurant connects Yemeksepeti with only its link or code (WAS-328), over a SQLite CentralDb and SQLite tenant
/// databases: Wasla generates the Remote ID, no restaurant row holds a credential, two restaurants never share a Remote
/// ID, and the generic connection path cannot create or edit a Yemeksepeti connection. Synthetic values only.
/// </summary>
public sealed class YemeksepetiConnectionServiceTests : IDisposable
{
    private const string Link = "https://www.yemeksepeti.com/restaurant/ab12/ornek-lokanta";

    private readonly TenantSessionStorage _storage = new();
    private readonly RecordingTenantDbFactory _tenants;

    public YemeksepetiConnectionServiceTests() => _tenants = _storage.OpenTenants();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _tenants.Dispose();
        _storage.Dispose();
    }

    [Fact]
    public async Task ARequest_CreatesTheSetupWithAGeneratedRemoteId_AndAConnectionWithoutCredentials()
    {
        var result = await Service().RequestAsync(_storage.AlphaId, Link, Ct);

        Assert.True(result.Succeeded);
        var setup = Assert.Single(Setups());
        Assert.Equal(_storage.AlphaId, setup.TenantId);
        Assert.Equal("wasla-alpha", setup.RemoteId);
        Assert.Equal(Link, setup.RestaurantReference);
        Assert.Equal("ab12", setup.VendorCode);
        Assert.Equal("TR", setup.CountryCode);
        Assert.Equal(YemeksepetiLinkStatus.Requested, setup.Status);

        var connection = Assert.Single(Connections(_storage.AlphaId));
        Assert.Equal(FoodPlatform.Yemeksepeti, connection.Platform);
        Assert.Equal("wasla-alpha", connection.StoreId);
        Assert.True(connection.IsActive);
        Assert.Equal(string.Empty, connection.EncryptedApiKey);
        Assert.Equal(string.Empty, connection.EncryptedApiSecret);
    }

    [Fact]
    public async Task WhatTheRestaurantSees_HoldsItsLinkAndStatus_ButNoRemoteIdOrCredential()
    {
        await Service().RequestAsync(_storage.AlphaId, Link, Ct);

        var view = await Service().GetAsync(_storage.AlphaId, Ct);

        Assert.NotNull(view);
        Assert.True(view.ConnectionIsActive);
        Assert.Equal(Link, view.Setup!.RestaurantReference);
        Assert.Equal(YemeksepetiLinkStatus.Requested, view.Setup.Status);
        Assert.True(view.Setup.RestaurantMayCorrect);
        Assert.Null(view.LastOrderAtUtc);
        var json = JsonSerializer.Serialize(view);
        Assert.DoesNotContain("wasla-alpha", json, StringComparison.Ordinal);
        Assert.DoesNotContain("ab12\"", json.Replace(Link, string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwoRestaurants_NeverShareARemoteId_EvenWhenTheirSlugsReadTheSame()
    {
        var gamma = _storage.Central.AddTenant("alpha_").Id;
        _tenants.CreateTenantDatabase(gamma);

        Assert.True((await Service().RequestAsync(_storage.AlphaId, Link, Ct)).Succeeded);
        Assert.True((await Service().RequestAsync(gamma, "x7kq", Ct)).Succeeded);

        var setups = Setups().ToDictionary(s => s.TenantId);
        Assert.Equal("wasla-alpha", setups[_storage.AlphaId].RemoteId);
        Assert.Equal("wasla-alpha-2", setups[gamma].RemoteId);
        Assert.Equal("wasla-alpha-2", Assert.Single(Connections(gamma)).StoreId);

        // The database refuses a second row with a Remote ID that is taken, whatever writes it.
        await using var central = _storage.Central.CreateContext();
        central.YemeksepetiRestaurantLinks.Add(NewSetup(_storage.BetaId, "wasla-alpha"));
        await Assert.ThrowsAsync<DbUpdateException>(() => central.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task ARetiredRemoteId_IsNeverGivenAgain_AndATenantHasOneOpenSetupAtMost()
    {
        await using (var central = _storage.Central.CreateContext())
        {
            var retired = NewSetup(_storage.BetaId, "wasla-alpha");
            retired.RetiredAtUtc = DateTime.UtcNow;
            central.YemeksepetiRestaurantLinks.Add(retired);
            central.YemeksepetiRestaurantLinks.Add(NewSetup(_storage.BetaId, "wasla-beta-open"));
            await central.SaveChangesAsync(Ct);

            central.YemeksepetiRestaurantLinks.Add(NewSetup(_storage.BetaId, "wasla-beta-second"));
            await Assert.ThrowsAsync<DbUpdateException>(() => central.SaveChangesAsync(Ct));
        }

        Assert.True((await Service().RequestAsync(_storage.AlphaId, Link, Ct)).Succeeded);

        Assert.Equal("wasla-alpha-2", Setups().Single(s => s.TenantId == _storage.AlphaId).RemoteId);
    }

    [Fact]
    public async Task TheRestaurant_CorrectsItsLink_KeepingItsRemoteId_UntilYemeksepetiMapsIt()
    {
        var service = Service();
        await service.RequestAsync(_storage.AlphaId, "aa11", Ct);
        await SetStatusAsync(YemeksepetiLinkStatus.Problem, YemeksepetiLinkProblem.RestaurantNotFound, sent: true);

        var corrected = await service.RequestAsync(_storage.AlphaId, Link, Ct);

        Assert.True(corrected.Succeeded);
        var setup = Assert.Single(Setups());
        Assert.Equal("wasla-alpha", setup.RemoteId);
        Assert.Equal("ab12", setup.VendorCode);
        Assert.Equal(YemeksepetiLinkStatus.Requested, setup.Status);
        Assert.Null(setup.Problem);
        Assert.Null(setup.SentAtUtc);
        Assert.Single(Connections(_storage.AlphaId));
    }

    [Theory]
    [InlineData(YemeksepetiLinkStatus.AwaitingFirstOrder, null)]
    [InlineData(YemeksepetiLinkStatus.Connected, null)]
    [InlineData(YemeksepetiLinkStatus.Problem, YemeksepetiLinkProblem.FirstOrderNotRouted)]
    public async Task OnceMapped_TheRestaurantCannotChangeTheLink(YemeksepetiLinkStatus status, YemeksepetiLinkProblem? problem)
    {
        var service = Service();
        await service.RequestAsync(_storage.AlphaId, "aa11", Ct);
        await SetStatusAsync(status, problem, sent: true);

        var refused = await service.RequestAsync(_storage.AlphaId, Link, Ct);

        Assert.Equal(YemeksepetiRequestError.NotCorrectable, refused.Error);
        var setup = Assert.Single(Setups());
        Assert.Equal("aa11", setup.VendorCode);
        Assert.Equal(status, setup.Status);
    }

    [Fact]
    public async Task RemovingTheConnection_RetiresTheSetup_AndConnectingAgainGivesANewRemoteId()
    {
        var service = Service();
        await service.RequestAsync(_storage.AlphaId, Link, Ct);
        var connectionId = Assert.Single(Connections(_storage.AlphaId)).Id;

        Assert.True(await GenericService().RemoveAsync(_storage.AlphaId, connectionId, Ct));
        Assert.NotNull(Assert.Single(Setups()).RetiredAtUtc);
        Assert.Null(await service.GetAsync(_storage.AlphaId, Ct));

        Assert.True((await service.RequestAsync(_storage.AlphaId, "x7kq", Ct)).Succeeded);

        var open = Setups().Single(s => s.RetiredAtUtc is null);
        Assert.Equal("wasla-alpha-2", open.RemoteId);
        Assert.Equal("wasla-alpha-2", Assert.Single(Connections(_storage.AlphaId)).StoreId);
    }

    [Fact]
    public async Task ConcurrentRequests_CreateOneSetupAndOneConnection()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            await using var central = _storage.Central.CreateContext();
            return await Service(central).RequestAsync(_storage.AlphaId, Link, Ct);
        }, Ct)));

        Assert.Contains(results, r => r.Succeeded);
        Assert.All(results, r => Assert.True(r.Succeeded || r.Error == YemeksepetiRequestError.Duplicate || r.Error == YemeksepetiRequestError.NotCorrectable, r.Error.ToString()));
        var open = Assert.Single(Setups().Where(s => s.RetiredAtUtc is null));
        // The connection names the open setup's Remote ID, so orders reach it.
        Assert.Equal(open.RemoteId, Assert.Single(Connections(_storage.AlphaId)).StoreId);
    }

    [Theory]
    [InlineData(null, YemeksepetiReferenceError.Required)]
    [InlineData("Örnek Lokanta", YemeksepetiReferenceError.NotRecognised)]
    public async Task AnUnusableLink_CreatesNothing(string? input, YemeksepetiReferenceError reason)
    {
        var result = await Service().RequestAsync(_storage.AlphaId, input, Ct);

        Assert.Equal(YemeksepetiRequestError.InvalidReference, result.Error);
        Assert.Equal(reason, result.ReferenceError);
        Assert.Empty(Setups());
        Assert.Empty(Connections(_storage.AlphaId));
    }

    [Fact]
    public async Task ATenantNotAssignedToOrders_IsNotServed()
    {
        await using (var central = _storage.Central.CreateContext())
        {
            await central.Tenants.Where(t => t.Id == _storage.AlphaId).ExecuteUpdateAsync(s => s.SetProperty(t => t.Product, TenantProduct.Pos), Ct);
        }

        Assert.Equal(YemeksepetiRequestError.NotFound, (await Service().RequestAsync(_storage.AlphaId, Link, Ct)).Error);
        Assert.Null(await Service().GetAsync(_storage.AlphaId, Ct));
        Assert.Empty(Setups());
        Assert.Empty(Connections(_storage.AlphaId));
    }

    [Fact]
    public async Task TheGenericPath_NeitherCreatesNorEditsAYemeksepetiConnection_SoNoRowHoldsItsCredentials()
    {
        var generic = GenericService();

        var created = await generic.CreateAsync(
            _storage.AlphaId,
            new CreatePlatformConnectionCommand(FoodPlatform.Yemeksepeti, "wasla-alpha", "plugin-user", "plugin-password", true),
            Ct);
        Assert.False(created.Succeeded);
        Assert.Equal(PlatformConnectionService.YemeksepetiConnectsByLinkKey, created.ErrorMessage);
        Assert.Empty(Connections(_storage.AlphaId));

        await Service().RequestAsync(_storage.AlphaId, Link, Ct);
        var id = Assert.Single(Connections(_storage.AlphaId)).Id;
        var edited = await generic.UpdateAsync(
            _storage.AlphaId,
            id,
            new UpdatePlatformConnectionCommand(FoodPlatform.Yemeksepeti, "wasla-other", true, null, null, "plugin-user", "plugin-password"),
            Ct);

        Assert.False(edited.Succeeded);
        Assert.Equal(PlatformConnectionService.YemeksepetiConnectsByLinkKey, edited.ErrorMessage);
        var row = Assert.Single(Connections(_storage.AlphaId));
        Assert.Equal("wasla-alpha", row.StoreId);
        Assert.Equal(string.Empty, row.EncryptedApiKey);
        Assert.Equal(string.Empty, row.EncryptedApiSecret);
        var detail = await generic.GetByIdAsync(_storage.AlphaId, id, Ct);
        Assert.False(detail!.HasApiKey);
        Assert.False(detail.HasApiSecret);
    }

    [Fact]
    public async Task AConnectionMadeBeforeTheSetupFlow_IsShownWithoutSteps_AndCannotBeChangedHere()
    {
        _tenants.Seed(_storage.AlphaId, db => db.PlatformConnections.Add(new PlatformConnection
        {
            Platform = FoodPlatform.Yemeksepeti,
            StoreId = "wasla-test-hb-54",
            EncryptedApiKey = "fake-encrypted:stored-user",
            EncryptedApiSecret = "fake-encrypted:stored-password",
            IsActive = true
        }));

        var view = await Service().GetAsync(_storage.AlphaId, Ct);
        var request = await Service().RequestAsync(_storage.AlphaId, Link, Ct);

        Assert.NotNull(view);
        Assert.Null(view.Setup);
        Assert.Equal(YemeksepetiRequestError.NotCorrectable, request.Error);
        Assert.Empty(Setups());
    }

    [Fact]
    public async Task TheLastOrderTime_IsThatOfTheConnectionsOwnRemoteId()
    {
        await Service().RequestAsync(_storage.AlphaId, Link, Ct);
        var earlier = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        var later = earlier.AddHours(3);
        _tenants.Seed(_storage.AlphaId, db =>
        {
            db.Orders.Add(YemeksepetiOrder("ys-1", "wasla-alpha", earlier));
            db.Orders.Add(YemeksepetiOrder("ys-2", "wasla-alpha", later));
            // An order of a former Remote ID of this tenant is not this connection's.
            db.Orders.Add(YemeksepetiOrder("ys-3", "wasla-alpha-old", later.AddHours(1)));
        });

        var view = await Service().GetAsync(_storage.AlphaId, Ct);

        Assert.Equal(later, view!.LastOrderAtUtc);
        Assert.Equal(DateTimeKind.Utc, view.LastOrderAtUtc!.Value.Kind);
    }

    private YemeksepetiConnectionService Service(CentralDbContext? central = null)
    {
        var db = central ?? _storage.Central.CreateContext();
        return new YemeksepetiConnectionService(
            db,
            _tenants,
            new TenantProductReader(db),
            TimeProvider.System,
            NullLogger<YemeksepetiConnectionService>.Instance);
    }

    private PlatformConnectionService GenericService()
    {
        var central = _storage.Central.CreateContext();
        return new PlatformConnectionService(
            _tenants,
            new PassthroughSecrets(),
            new CreatePlatformConnectionCommandValidator(),
            new TenantProductReader(central),
            new YemeksepetiSetupRetirement(central, TimeProvider.System, NullLogger<YemeksepetiSetupRetirement>.Instance));
    }

    private async Task SetStatusAsync(YemeksepetiLinkStatus status, YemeksepetiLinkProblem? problem, bool sent)
    {
        await using var central = _storage.Central.CreateContext();
        await central.YemeksepetiRestaurantLinks.ExecuteUpdateAsync(
            s => s
                .SetProperty(l => l.Status, status)
                .SetProperty(l => l.Problem, problem)
                .SetProperty(l => l.SentAtUtc, sent ? DateTime.UtcNow : null),
            Ct);
    }

    private List<YemeksepetiRestaurantLink> Setups()
    {
        using var central = _storage.Central.CreateContext();
        return central.YemeksepetiRestaurantLinks.AsNoTracking().ToList();
    }

    private List<PlatformConnection> Connections(Guid tenantId)
    {
        using var db = _tenants.CreateAsync(tenantId, CancellationToken.None).GetAwaiter().GetResult();
        return db.PlatformConnections.AsNoTracking().ToList();
    }

    private static YemeksepetiRestaurantLink NewSetup(Guid tenantId, string remoteId) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenantId,
        RemoteId = remoteId,
        RestaurantReference = "zz99",
        VendorCode = "zz99",
        Status = YemeksepetiLinkStatus.Requested,
        RequestedAtUtc = DateTime.UtcNow,
        UpdatedAtUtc = DateTime.UtcNow
    };

    private static Order YemeksepetiOrder(string externalOrderId, string storeId, DateTime receivedAt)
    {
        var order = new Order
        {
            Platform = FoodPlatform.Yemeksepeti,
            ExternalOrderId = externalOrderId,
            ExternalOrderCode = externalOrderId,
            IdempotencyKey = "Yemeksepeti:" + externalOrderId,
            StoreId = storeId,
            CustomerName = "Synthetic",
            InternalStatus = OrderStatus.New,
            RawPayloadJson = "{}",
            ReceivedAt = receivedAt
        };
        return order;
    }
}
