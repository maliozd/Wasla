using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Platform;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Services;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.UnitTests.Platform;
using Wasla.UnitTests.Realtime;
using Wasla.UnitTests.Setup;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-356: the preparation time an accept hands to the provider client, for the operator's Approve and for Auto Approve. Trendyol
/// GO gets the restaurant's setting, or the default while none is chosen; Yemeksepeti gets 0 as before, whatever the
/// setting is. The accept that is repeated after a partial cancellation is in <see cref="OrderItemRemovalTests"/>.
/// </summary>
public sealed class AcceptPreparationTimeTests : IDisposable
{
    private readonly OperationalModeTestDatabases _tenants = new();
    private readonly Guid _tenant = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _tenants.Dispose();

    [Theory]
    [InlineData(FoodPlatform.TrendyolYemek, false, 35, 35)]
    [InlineData(FoodPlatform.TrendyolYemek, true, 35, 35)]
    [InlineData(FoodPlatform.TrendyolYemek, false, null, TrendyolGoPreparationTime.DefaultMinutes)]
    [InlineData(FoodPlatform.TrendyolYemek, true, null, TrendyolGoPreparationTime.DefaultMinutes)]
    [InlineData(FoodPlatform.Yemeksepeti, false, 35, 0)]
    [InlineData(FoodPlatform.Yemeksepeti, true, 35, 0)]
    public async Task AnAccept_StatesTheSetting_ToTrendyolGoOnly(FoodPlatform platform, bool automatic, int? chosen, int sent)
    {
        await _tenants.SeedSettingsAsync(_tenant, TenantOperationalMode.Live, autoApprove: automatic);
        var client = new AcceptRecorder(platform.ToProviderPlatform());
        var order = await SeedOrderAsync(platform, automatic, chosen);

        var result = await AcceptAsync(client, order, automatic);

        Assert.True(result.Succeeded, result.MessageKey);
        Assert.Equal([sent], client.Minutes);
    }

    /// <summary>A tenant without a settings row is on the defaults, this one included.</summary>
    [Fact]
    public async Task AnAccept_WithoutASettingsRow_StatesTheDefault()
    {
        var client = new AcceptRecorder(ProviderPlatform.TrendyolYemek);
        var order = await SeedOrderAsync(FoodPlatform.TrendyolYemek, automatic: false, chosen: null);

        Assert.True((await AcceptAsync(client, order, automatic: false)).Succeeded);
        Assert.Equal([TrendyolGoPreparationTime.DefaultMinutes], client.Minutes);
    }

    /// <summary>The setting is read before the call is recorded, so a failed read calls nobody and the approval is still due.</summary>
    [Fact]
    public async Task AnAutomaticApproval_WhoseSettingCannotBeRead_StaysDue()
    {
        await _tenants.SeedSettingsAsync(_tenant, TenantOperationalMode.Live, autoApprove: true);
        var client = new AcceptRecorder(ProviderPlatform.TrendyolYemek);
        var order = await SeedOrderAsync(FoodPlatform.TrendyolYemek, automatic: true, chosen: 35);
        _tenants.FailNextStatementContaining = "\"TrendyolGoPreparationMinutes\"";

        await Assert.ThrowsAnyAsync<Exception>(() => AcceptAsync(client, order, automatic: true));

        Assert.Empty(client.Minutes);
        await using (var db = await _tenants.CreateAsync(_tenant, Ct))
            Assert.Equal(OrderAutoApproveState.Due, (await db.Orders.AsNoTracking().SingleAsync(Ct)).AutoApproveState);
        Assert.True((await AcceptAsync(client, order, automatic: true)).Succeeded);
        Assert.Equal([35], client.Minutes);
    }

    private Task<Wasla.Application.Abstractions.Orders.OrderActionResult> AcceptAsync(AcceptRecorder client, Guid orderId, bool automatic)
    {
        var actions = new OrderActionService(
            _tenants, [client], new PassthroughSecrets(), NullTenantChangeNotifier.Instance, NullLogger<OrderActionService>.Instance);
        return automatic ? actions.TryAutoApproveAsync(_tenant, orderId, Ct) : actions.TryApproveAsync(_tenant, orderId, Ct);
    }

    private async Task<Guid> SeedOrderAsync(FoodPlatform platform, bool automatic, int? chosen)
    {
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        if (chosen is not null)
            (await db.TenantOperationalSettings.SingleAsync(Ct)).TrendyolGoPreparationMinutes = chosen;
        db.PlatformConnections.Add(new PlatformConnection
        {
            Platform = platform, StoreId = "store-preparation", EncryptedApiKey = "fake", EncryptedApiSecret = "fake", IsActive = true
        });
        var order = new Order
        {
            Platform = platform,
            StoreId = "store-preparation",
            ExternalOrderId = "order-preparation",
            ExternalOrderCode = "P-1",
            IdempotencyKey = "order-preparation",
            InternalStatus = OrderStatus.New,
            AutoApproveState = automatic ? OrderAutoApproveState.Due : null,
            PlatformStatus = "Created",
            CustomerName = "Test",
            CustomerPhone = "",
            CustomerAddress = "Test",
            RawPayloadJson = "{}",
            ReceivedAt = DateTime.UtcNow
        };
        db.Orders.Add(order);
        await db.SaveChangesAsync(Ct);
        return order.Id;
    }

    /// <summary>The minutes of every accept call; nothing else is expected to be called.</summary>
    private sealed class AcceptRecorder(ProviderPlatform platform) : IFoodPlatformClient
    {
        public List<int> Minutes { get; } = [];

        public ProviderPlatform Platform => platform;
        public TimeSpan? MaxFetchWindow => null;

        public Task AcceptOrderAsync(ProviderConnectionContext connection, string externalOrderId, int preparationMinutes, CancellationToken ct)
        {
            Minutes.Add(preparationMinutes);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(ProviderConnectionContext connection, OrderFetchWindow window, CancellationToken ct) => throw new NotSupportedException();
        public Task MarkInvoicedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => throw new NotSupportedException();
        public Task MarkShippedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => throw new NotSupportedException();
        public Task MarkDeliveredAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => throw new NotSupportedException();
        public Task RejectOrderAsync(ProviderConnectionContext connection, ProviderOrderReference order, int? reasonId, CancellationToken ct) => throw new NotSupportedException();
    }
}
