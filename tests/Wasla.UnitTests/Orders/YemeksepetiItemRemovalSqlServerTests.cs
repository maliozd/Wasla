using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.UnitTests.Platform;
using Wasla.UnitTests.Realtime;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-375 for Yemeksepeti on a real SQL Server (a throwaway database, see <see cref="SqlServerTenantDatabase"/>): people,
/// Workers and notices at the same moment never send a request twice, never apply a change twice and never undo a
/// cancellation. Every caller has its own connection pool, as the separate processes of Web, Api and Worker would.
/// </summary>
public sealed class YemeksepetiItemRemovalSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string Store = "store-ys";
    private const int Rounds = 3;
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly YsProduct Burger = new("p1", "Hardal Burger", 2, 100m);
    private static readonly YsProduct Ayran = new("p2", "Ayran", 1, 50m);
    private static readonly YsProduct Kunefe = new("p3", "Künefe", 1, 120m);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SeveralPeopleAtOnce_AskThePlatformOnce()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var middleware = new FakeYemeksepetiMiddleware { DuringModification = () => Task.Delay(150, Ct) };
            var (orderId, _) = await AcceptedAsync(middleware);
            var token = OrderItemRemovals.TokenFor([("Hardal Burger", 2, []), ("Ayran", 1, []), ("Künefe", 1, [])]);

            // Half of them the same product, half another one.
            var results = await AllAtOnceAsync(Enumerable.Range(0, 6).Select<int, Func<Task<OrderActionResult>>>(i => () => Actions(middleware, $"web-{i}")
                .RemoveItemsAsync(Tenant, orderId, [new OrderItemRemovalChoice(1 + i % 2, 1)], token, read: null, wait: _ => Task.CompletedTask, Ct)));

            Assert.Equal(OrderItemRemovals.WaitingKey, Assert.Single(results, r => r.Succeeded).MessageKey);
            Assert.All(results.Where(r => !r.Succeeded), r => Assert.Contains(r.MessageKey, new[] { OrderActionResult.AnotherStepRunningKey, OrderItemRemovals.WaitingKey }));
            Assert.Single(middleware.Modifications);
            Assert.Equal(OrderItemRemovalState.Calling, (await ReadAsync(orderId)).ItemRemovalState);
        }
    }

    /// <summary>
    /// A notice is overdue, and it comes in the moment in which several Workers want to ask again, together with a person who
    /// asks for another product: at most one repetition, one change, and nothing that sends the first request a third time.
    /// </summary>
    [Fact]
    public async Task SeveralWorkersAndTheLateNotice_AskOnceMoreAtMost_AndChangeTheOrderOnce()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var middleware = new FakeYemeksepetiMiddleware { DuringModification = () => Task.Delay(50, Ct) };
            var (orderId, externalId) = await AcceptedAsync(middleware);
            await OverdueAsync(orderId, OrderItemRemovalState.Calling);
            var withoutAyran = FakeYemeksepetiMiddleware.Order(externalId, Burger, Kunefe);

            await AllAtOnceAsync<bool>(
            [
                .. Enumerable.Range(0, 4).Select<int, Func<Task<bool>>>(i => async () =>
                {
                    await Actions(middleware, $"worker-{i}").FollowUpMissingNoticeAsync(Tenant, orderId, DateTime.UtcNow, Ct);
                    return true;
                }),
                () => Sync(middleware, "api-1").ApplyItemChangeAsync(Tenant, orderId, withoutAyran, Ct),
                () => Sync(middleware, "api-2").ApplyItemChangeAsync(Tenant, orderId, withoutAyran, Ct),
                () => Sync(middleware, "api-3").RefuseItemChangeAsync(Tenant, orderId, Ct)
            ]);

            Assert.InRange(middleware.Modifications.Count, 0, 1);
            var order = await ReadAsync(orderId);
            Assert.Equal([("Hardal Burger", 2), ("Künefe", 1)], order.Items.OrderBy(i => i.Sequence).Select(i => (i.ProductName, i.Quantity)));
            Assert.Equal([new OrderRemovedItem("Ayran", 1, 50m, 1, true)], OrderItemRemovals.Read<OrderRemovedItem>(order.RemovedItemsJson));
            Assert.Equal((352m, 407m, OrderStatus.Preparing, null), (order.TotalAmount, order.TotalBeforeItemsChanged, order.InternalStatus, order.ItemRemovalState));
        }
    }

    /// <summary>Several Workers find the overdue request at once, and no notice comes: one of them sends it, once.</summary>
    [Fact]
    public async Task SeveralWorkers_SendTheRepetitionOnce_AndThenEndTheRequest()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var middleware = new FakeYemeksepetiMiddleware { DuringModification = () => Task.Delay(50, Ct) };
            var (orderId, _) = await AcceptedAsync(middleware);
            await OverdueAsync(orderId, OrderItemRemovalState.Calling);

            await FollowUpAsync();
            Assert.Single(middleware.Modifications);
            Assert.Equal(OrderItemRemovalState.Checking, (await ReadAsync(orderId)).ItemRemovalState);

            await OverdueAsync(orderId, OrderItemRemovalState.Checking);
            await FollowUpAsync();
            Assert.Single(middleware.Modifications);
            Assert.Equal(OrderItemRemovalState.Unconfirmed, (await ReadAsync(orderId)).ItemRemovalState);

            Task FollowUpAsync() => AllAtOnceAsync(Enumerable.Range(0, 5).Select<int, Func<Task<bool>>>(i => async () =>
            {
                await Actions(middleware, $"worker-{i}").FollowUpMissingNoticeAsync(Tenant, orderId, DateTime.UtcNow, Ct);
                return true;
            }));
        }
    }

    /// <summary>The cancellation and the notice arrive together, in either order: the order is cancelled and has its products once.</summary>
    [Fact]
    public async Task ACancellationBesideTheNotice_AlwaysStays()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var middleware = new FakeYemeksepetiMiddleware();
            var (orderId, externalId) = await AcceptedAsync(middleware);
            await OverdueAsync(orderId, OrderItemRemovalState.Calling);
            var connectionId = await ConnectionIdAsync();
            var cancelled = new OrderStatusObservation(FoodPlatform.Yemeksepeti, externalId, OrderStatus.Cancelled, "CANCELLED");

            await AllAtOnceAsync<bool>(
            [
                async () => (await Sync(middleware, "api-1").ApplyStatusObservationAsync(Tenant, connectionId, cancelled, milestonesObservedLive: true, Ct)).Updated,
                () => Sync(middleware, "api-2").ApplyItemChangeAsync(Tenant, orderId, FakeYemeksepetiMiddleware.Order(externalId, Burger, Kunefe), Ct),
                async () =>
                {
                    await Actions(middleware, "worker").FollowUpMissingNoticeAsync(Tenant, orderId, DateTime.UtcNow, Ct);
                    return true;
                }
            ]);

            var order = await ReadAsync(orderId);
            Assert.Equal(OrderStatus.Cancelled, order.InternalStatus);
            Assert.Equal(order.ItemsChangedAt is null ? 3 : 2, order.Items.Count);
        }
    }

    private static async Task<List<T>> AllAtOnceAsync<T>(IEnumerable<Func<Task<T>>> callers)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = callers.Select(caller => Task.Run(async () =>
        {
            await start.Task;
            return await caller();
        }, Ct)).ToList();
        start.SetResult();
        return [.. await Task.WhenAll(running)];
    }

    /// <summary>An accepted order of three products, stored as Wasla.Api stores a dispatched one.</summary>
    private async Task<(Guid Id, string ExternalId)> AcceptedAsync(FakeYemeksepetiMiddleware middleware)
    {
        await using (var db = database.Open())
        {
            await db.PlatformConnections.ExecuteDeleteAsync(Ct);
            db.PlatformConnections.Add(new PlatformConnection
            {
                Platform = FoodPlatform.Yemeksepeti, StoreId = Store, EncryptedApiKey = "", EncryptedApiSecret = "", IsActive = true
            });
            await db.SaveChangesAsync(Ct);
        }

        var externalId = $"tok-{Guid.NewGuid():N}";
        var order = YemeksepetiDispatchMapper.TryMap(Store, FakeYemeksepetiMiddleware.Order(externalId, Burger, Ayran, Kunefe), out var problem);
        Assert.Null(problem);
        await Sync(middleware, "api").IngestPushedOrderAsync(Tenant, await ConnectionIdAsync(), order!, Ct);
        await using var after = database.Open();
        await after.Orders.Where(o => o.ExternalOrderId == externalId).ExecuteUpdateAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.Preparing), Ct);
        return (await after.Orders.Where(o => o.ExternalOrderId == externalId).Select(o => o.Id).SingleAsync(Ct), externalId);
    }

    /// <summary>The Ayran was asked for, and its notice is overdue.</summary>
    private async Task OverdueAsync(Guid orderId, OrderItemRemovalState state)
    {
        DateTime? at = DateTime.UtcNow - OrderItemRemovals.NoticeWaitsFor - TimeSpan.FromSeconds(1);
        var asked = OrderItemRemovals.Write<OrderItemRemovalLine>([new OrderItemRemovalLine(1, "Ayran", 1, 1)]);
        await using var db = database.Open();
        await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.ItemRemovalState, state)
            .SetProperty(o => o.ItemRemovalRequestedAt, at)
            .SetProperty(o => o.ItemRemovalSentAt, at)
            .SetProperty(o => o.ItemRemovalRequestJson, asked), Ct);
    }

    private async Task<Guid> ConnectionIdAsync()
    {
        await using var db = database.Open();
        return await db.PlatformConnections.Select(c => c.Id).SingleAsync(Ct);
    }

    private async Task<Order> ReadAsync(Guid orderId)
    {
        await using var db = database.Open();
        return await db.Orders.AsNoTracking().Include(o => o.Items).SingleAsync(o => o.Id == orderId, Ct);
    }

    private OrderActionService Actions(FakeYemeksepetiMiddleware middleware, string instance) => new(
        database.Instance(instance),
        [middleware.Client()],
        new PassthroughSecrets(),
        new RecordingTenantChangeNotifier(),
        NullLogger<OrderActionService>.Instance,
        yemeksepetiPlugin: FakeYemeksepetiMiddleware.Credentials());

    private OrderSyncService Sync(FakeYemeksepetiMiddleware middleware, string instance) => new(
        database.Instance(instance),
        [middleware.Client()],
        new PassthroughSecrets(),
        new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
        new NoAutoApprove(),
        new NoReceipts(),
        new RecordingTenantChangeNotifier(),
        NullLogger<OrderSyncService>.Instance,
        packages: Actions(middleware, instance));

    private sealed class NoReceipts : IOrderReceiptCreationService
    {
        public Task TryCreateOnOrderAcceptedAsync(Guid tenantId, Guid orderId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NoAutoApprove : IOrderAutoApproveService
    {
        public Task ProcessNewlyInsertedOrderAsync(Guid tenantId, Guid orderId, OrderStatus insertedStatus, CancellationToken ct) => Task.CompletedTask;
    }
}
