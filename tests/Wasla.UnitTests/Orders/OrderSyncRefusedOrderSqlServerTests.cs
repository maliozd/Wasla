using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Orders.Services;
using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Diagnostics;
using Wasla.UnitTests.Platform;
using Wasla.UnitTests.Setup;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-358: orders of one fetch are stored oldest first, so an order whose values SQL Server refuses must not keep the
/// newer ones out. The refusals are real (a throwaway database per test, see <see cref="SqlServerTenantDatabase"/>):
/// SQLite enforces no column lengths. The window still fails as before; a timeout or a lost connection still ends it at
/// once.
/// </summary>
public sealed class OrderSyncRefusedOrderSqlServerTests : IAsyncLifetime
{
    private const string Seller = "107385";
    private const string Store = "1331";
    private static readonly DateTime Now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Checkpoint = Now.AddMinutes(-10);

    /// <summary>A customer name longer than its column. SQL Server quotes its beginning in the error text.</summary>
    private static readonly string TooLongName = "Gizlisoy " + new string('x', 300);

    private readonly SqlServerTenantDatabase _database = new();
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly OperationalModeTestClock _clock = new() { Now = Now };
    private readonly ListedOrders _provider = new();
    private readonly CollectingLogger<OrderSyncService> _log = new();
    private Guid _connectionId;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _database.InitializeAsync();
        await using var db = _database.Open();
        db.TenantOperationalSettings.Add(new TenantOperationalSettings
        {
            Id = TenantOperationalModes.SettingsId, OperationalMode = TenantOperationalMode.Live, CreatedAt = Now, UpdatedAt = Now
        });
        var connection = new PlatformConnection
        {
            Platform = FoodPlatform.TrendyolYemek,
            StoreId = Store,
            SupplierId = Seller,
            EncryptedApiKey = "fake-key",
            EncryptedApiSecret = "fake-secret",
            IsActive = true,
            SyncIntervalSeconds = 0,
            LastSuccessfulSync = Checkpoint
        };
        db.PlatformConnections.Add(connection);
        await db.SaveChangesAsync(Ct);
        _connectionId = connection.Id;
    }

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    [Fact]
    public async Task ARefusedOldestOrder_DoesNotKeepTheNewerOnesOut_OnThisCycleOrTheNext()
    {
        var refused = Package("refused", minutesAgo: 9) with { CustomerName = TooLongName };
        _provider.Orders = [Package("newer-2", minutesAgo: 2), Package("newer-1", minutesAgo: 5), refused];

        var first = await PollAsync();

        Assert.Equal((1, 3, 2, 0), (first.FailedConnections, first.FetchedCount, first.InsertedCount, first.UpdatedCount));
        Assert.Equal(["newer-1=1", "newer-2=2"], await NumbersAsync());
        await AssertFailedWindowAsync(failures: 1, fetched: 3, inserted: 2, "1 of 3 fetched orders could not be saved. First: SQL error 2628.");

        // The next cycle fetches the same window again, with one more order.
        _clock.Now = _clock.Now.AddMinutes(1);
        _provider.Orders = [Package("newer-3", minutesAgo: 0), .. _provider.Orders];

        var second = await PollAsync();

        Assert.Equal((1, 1), (second.FailedConnections, second.InsertedCount));
        Assert.Equal(["newer-1=1", "newer-2=2", "newer-3=3"], await NumbersAsync());
        await AssertFailedWindowAsync(failures: 2, fetched: 4, inserted: 1, "1 of 4 fetched orders could not be saved. First: SQL error 2628.");

        // Once its value fits, the order is stored like any other and the window completes.
        _provider.Orders = [.. _provider.Orders.Where(o => o.ExternalOrderId != "refused"), refused with { CustomerName = "Synthetic Customer" }];
        Assert.Equal((0, 1), await PollAsync() is var third ? (third.FailedConnections, third.InsertedCount) : default);
        Assert.Equal(["newer-1=1", "newer-2=2", "newer-3=3", "refused=4"], await NumbersAsync());
        await using var db = _database.Open();
        var connection = await db.PlatformConnections.AsNoTracking().SingleAsync(Ct);
        Assert.Equal((0, _clock.UtcNow), (connection.ConsecutiveFailures, connection.LastSuccessfulSync));
    }

    [Fact]
    public async Task SeveralRefusedOrders_AreLeftOutOneByOne_AndTheFirstReasonAndTheirNumberAreReported()
    {
        _provider.Orders = [Package("stored-before", minutesAgo: 8)];
        Assert.Equal(1, (await PollAsync()).InsertedCount);
        var stored = await SnapshotAsync("stored-before");
        await using (var db = _database.Open())
            await db.PlatformConnections.ExecuteUpdateAsync(s => s.SetProperty(c => c.LastSuccessfulSync, Checkpoint), Ct);

        // An amount the driver already rejects, an update refused in its item after the order row was written, and a name.
        var before = Package("stored-before", minutesAgo: 8);
        _provider.Orders =
        [
            Package("newest", minutesAgo: 1),
            Package("refused-name", minutesAgo: 3) with { CustomerName = TooLongName },
            Package("between", minutesAgo: 5),
            before with { CustomerName = "Changed Customer", Items = [before.Items.Single() with { ProductName = new string('y', 5000) }] },
            Package("refused-amount", minutesAgo: 9) with { Total = 100_000_000_000_000_000_000m }
        ];

        var result = await PollAsync();

        Assert.Equal((1, 2, 0), (result.FailedConnections, result.InsertedCount, result.UpdatedCount));
        Assert.Equal(["stored-before=1", "between=2", "newest=3"], await NumbersAsync());
        Assert.Equal(stored, await SnapshotAsync("stored-before"));
        await AssertFailedWindowAsync(failures: 1, fetched: 5, inserted: 2, "3 of 5 fetched orders could not be saved. First: ArgumentException.");
        Assert.Equal(
            ["refused-amount", "stored-before", "refused-name"],
            RefusalLogs().Select(l => new[] { "refused-amount", "stored-before", "refused-name" }.Single(id => l.Contains($"ExternalOrderId={id},", StringComparison.Ordinal))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATimeoutOrALostConnection_EndsTheWindowAtOnce(bool lostConnection)
    {
        _provider.Orders = [Package("newest", minutesAgo: 1), Package("middle", minutesAgo: 2), Package("oldest", minutesAgo: 3)];
        var fault = new FailingOrderInsert(lostConnection ? _database.ConnectionString("Killer") : null);

        var result = await PollAsync(fault);

        Assert.Equal((1, 0), (result.FailedConnections, result.InsertedCount));
        Assert.Equal(1, fault.OrderInserts);
        Assert.Empty(await NumbersAsync());
        Assert.Empty(RefusalLogs());
        await AssertFailedWindowAsync(failures: 1, fetched: 3, inserted: 0, expectedMessage: null, lostConnection);

        // Nothing is left behind: the next cycle stores all three, without a gap in the numbers.
        Assert.Equal((0, 3), await PollAsync() is var retry ? (retry.FailedConnections, retry.InsertedCount) : default);
        Assert.Equal(["oldest=1", "middle=2", "newest=3"], await NumbersAsync());
    }

    /// <summary>
    /// Two webhook events share one read (WAS-175), and the database refuses the order of one of them. The other's order is
    /// stored and its event is done; only the refused one's event has failed and is tried again.
    /// </summary>
    [Fact]
    public async Task AReadForWebhookEvents_StoresTheOtherOrders_AndOnlyTheRefusedOnesEventFails()
    {
        _provider.Orders =
        [
            Package("announced", minutesAgo: 1),
            Package("newer", minutesAgo: 4),
            Package("refused", minutesAgo: 9) with { CustomerName = TooLongName }
        ];
        using var central = new CentralTestDatabase();
        var tenant = central.AddTenant("refused-order").Id;
        await using var events = central.CreateContext();
        foreach (var package in new[] { "announced", "refused" })
        {
            events.TrendyolGoWebhookEvents.Add(new TrendyolGoWebhookEvent
            {
                Id = Guid.NewGuid(),
                TenantId = tenant,
                ConnectionId = _connectionId,
                EventType = "created",
                ExternalOrderId = package,
                DedupKey = package,
                ReceivedAtUtc = _clock.GetUtcNow().UtcDateTime,
                LastDeliveredAtUtc = _clock.GetUtcNow().UtcDateTime,
                NextAttemptAtUtc = _clock.GetUtcNow().UtcDateTime
            });
        }

        await events.SaveChangesAsync(Ct);
        var processor = new TrendyolGoMealWebhookProcessor(
            events, _database.Instance("Webhook"), Sync(null), new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            new TrendyolGoWebhookReadLimit(TimeProvider.System), NullLogger<TrendyolGoMealWebhookProcessor>.Instance, _clock);

        Assert.Equal(2, await processor.ProcessAsync(Assert.Single(await processor.FindDueAsync([], 5, Ct)), Ct));

        Assert.Equal(["newer=1", "announced=2"], await NumbersAsync());
        await using var db = _database.Open();
        var stored = await events.TrendyolGoWebhookEvents.AsNoTracking().ToDictionaryAsync(e => e.ExternalOrderId, Ct);
        Assert.Equal((ProviderWebhookEventStatus.Processed, "Reconciled", 1), (stored["announced"].Status, stored["announced"].Outcome, stored["announced"].Attempts));
        Assert.Equal((ProviderWebhookEventStatus.Pending, "Error", 1), (stored["refused"].Status, stored["refused"].Outcome, stored["refused"].Attempts));
        Assert.Equal("1 of 3 fetched orders could not be saved. First: SQL error 2628.", stored["refused"].LastError);
        Assert.Contains("ExternalOrderId=refused,", Assert.Single(RefusalLogs()), StringComparison.Ordinal);
        AssertNoCustomerData();
        // The polling state is not the reconciliation's to change.
        var connection = await db.PlatformConnections.AsNoTracking().SingleAsync(Ct);
        Assert.Equal((0, Checkpoint), (connection.ConsecutiveFailures, connection.LastSuccessfulSync));
    }

    /// <summary>Only a refusal of the order's values lets the loop go on; everything else, known or not, ends it.</summary>
    [Fact]
    public void AFailureThatIsNotAboutTheOrdersValues_IsNoRefusal()
    {
        Assert.Null(OrderIngestion.RefusedValueReason(new DbUpdateConcurrencyException("no row")));
        foreach (var inner in new Exception?[] { null, new TimeoutException(), new InvalidOperationException("closed"), new IOException() })
            Assert.Null(OrderIngestion.RefusedValueReason(new DbUpdateException("save failed", inner)));
    }

    private Task<OrderSyncTenantResult> PollAsync(IInterceptor? interceptor = null) => Sync(interceptor).SyncTenantWithResultAsync(_tenantId, Ct);

    private OrderSyncService Sync(IInterceptor? interceptor) =>
        new(
            interceptor is null ? _database.Instance("Worker") : new InterceptedFactory(_database.ConnectionString("Worker"), interceptor),
            [_provider],
            new PassthroughSecrets(),
            new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            new NoAutoApprove(),
            new NoReceipts(),
            NullTenantChangeNotifier.Instance,
            _log,
            time: _clock);

    /// <summary>The window failed exactly as any failed window: checkpoint kept, one more failure, one log and one error for this pass.</summary>
    private async Task AssertFailedWindowAsync(int failures, int fetched, int inserted, string? expectedMessage, bool lostConnection = false)
    {
        await using var db = _database.Open();
        var connection = await db.PlatformConnections.AsNoTracking().SingleAsync(Ct);
        Assert.Equal((failures, Checkpoint), (connection.ConsecutiveFailures, connection.LastSuccessfulSync));
        var log = await db.SyncLogs.AsNoTracking().OrderByDescending(l => l.StartedAt).FirstAsync(Ct);
        Assert.Equal((SyncStatus.Failed, fetched, inserted, 0), (log.Status, log.OrdersFetched, log.OrdersInserted, log.OrdersUpdated));
        var errors = await db.IntegrationErrors.AsNoTracking().OrderBy(e => e.CreatedAt).ToListAsync(Ct);
        Assert.Equal(failures, errors.Count);
        Assert.Equal(log.ErrorMessage, errors[^1].ErrorMessage);
        // A killed session answers with one of several errors, depending on the moment. EF Core wraps the ones it calls
        // transient in an InvalidOperationException (no retrying strategy is configured); both end the window.
        string[] errorTypes = lostConnection ? [nameof(DbUpdateException), nameof(InvalidOperationException)] : [nameof(DbUpdateException)];
        Assert.Contains(errors[^1].ErrorType, errorTypes);
        if (expectedMessage is not null)
            Assert.Equal(expectedMessage, log.ErrorMessage);
        // Every stored order has its one item: nothing of a refused order was written by a later save.
        Assert.Equal(await db.Orders.CountAsync(Ct), await db.OrderItems.CountAsync(Ct));
        AssertNoCustomerData();
    }

    private IReadOnlyList<string> RefusalLogs() =>
        _log.Entries.Select(e => e.Message).Where(m => m.StartsWith("Order could not be saved", StringComparison.Ordinal)).ToList();

    private void AssertNoCustomerData() =>
        Assert.All(_log.Entries, e => Assert.DoesNotContain("Gizlisoy", e.Message + e.Exception, StringComparison.Ordinal));

    /// <summary>The stored orders as "id=number", by number; the counter is where they end, so no number is used up.</summary>
    private async Task<List<string>> NumbersAsync()
    {
        await using var db = _database.Open();
        var orders = await db.Orders.AsNoTracking().OrderBy(o => o.WaslaOrderNumber).Select(o => new { o.ExternalOrderId, o.WaslaOrderNumber }).ToListAsync(Ct);
        Assert.Equal(orders.Count, (await db.OrderNumberCounters.AsNoTracking().SingleAsync(c => c.Sequence == 0, Ct)).LastNumber);
        return orders.Select(o => $"{o.ExternalOrderId}={o.WaslaOrderNumber}").ToList();
    }

    private async Task<string> SnapshotAsync(string externalOrderId)
    {
        await using var db = _database.Open();
        var order = await db.Orders.AsNoTracking().Include(o => o.Items).SingleAsync(o => o.ExternalOrderId == externalOrderId, Ct);
        return $"{order.Id} {order.CustomerName} {order.UpdatedAt:O} {order.ChangeVersion} {string.Join(",", order.Items.Select(i => $"{i.Id}:{i.ProductName}"))}";
    }

    private ExternalOrderDto Package(string externalId, int minutesAgo) =>
        new(
            ProviderPlatform.TrendyolYemek,
            externalId,
            externalId,
            _clock.UtcNow.AddMinutes(-minutesAgo),
            "Synthetic Customer",
            "5551110000",
            "Synthetic Street 1",
            100m,
            0m,
            0m,
            100m,
            ProviderPaymentMethod.CreditCard,
            ProviderPaymentStatus.Paid,
            "Created",
            "{}",
            [new ExternalOrderItemDto(externalId + "-line", "Synthetic Dish", 1, 100m, 100m, null, [])]);

    /// <summary>
    /// The first order insert meets a real fault: it runs into its command timeout, or its session is ended by another
    /// connection. Counts the order inserts that were tried.
    /// </summary>
    private sealed class FailingOrderInsert(string? killerConnectionString) : DbCommandInterceptor
    {
        public int OrderInserts { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.Contains("INSERT INTO [Orders]", StringComparison.Ordinal) || ++OrderInserts > 1)
                return result;

            if (killerConnectionString is null)
            {
                command.CommandText = "WAITFOR DELAY '00:00:20'; " + command.CommandText;
                command.CommandTimeout = 1;
                return result;
            }

            await using var session = command.Connection!.CreateCommand();
            session.Transaction = command.Transaction;
            session.CommandText = "SELECT @@SPID";
            var id = Convert.ToInt32(await session.ExecuteScalarAsync(cancellationToken));
            await using var killer = new SqlConnection(killerConnectionString);
            await killer.OpenAsync(cancellationToken);
            await using var kill = killer.CreateCommand();
            kill.CommandText = $"KILL {id}";
            await kill.ExecuteNonQueryAsync(cancellationToken);
            return result;
        }
    }

    private sealed class InterceptedFactory(string connectionString, IInterceptor interceptor) : ITenantDbContextFactory
    {
        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantDbContext(
                new DbContextOptionsBuilder<TenantDbContext>().UseSqlServer(connectionString).AddInterceptors(interceptor).Options));
    }

    private sealed class ListedOrders : IFoodPlatformClient
    {
        public IReadOnlyCollection<ExternalOrderDto> Orders { get; set; } = [];

        public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;

        public TimeSpan? MaxFetchWindow => TimeSpan.FromHours(1);

        public Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(ProviderConnectionContext connection, OrderFetchWindow window, CancellationToken ct) =>
            Task.FromResult(Orders);

        public Task AcceptOrderAsync(ProviderConnectionContext connection, string externalOrderId, int preparationMinutes, CancellationToken ct) => throw new NotSupportedException();
        public Task MarkInvoicedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => throw new NotSupportedException();
        public Task MarkShippedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => throw new NotSupportedException();
        public Task MarkDeliveredAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => throw new NotSupportedException();
        public Task RejectOrderAsync(ProviderConnectionContext connection, ProviderOrderReference order, int? reasonId, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class NoAutoApprove : IOrderAutoApproveService
    {
        public Task ProcessNewlyInsertedOrderAsync(Guid tenantId, Guid orderId, OrderStatus insertedStatus, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NoReceipts : IOrderReceiptCreationService
    {
        public Task TryCreateOnOrderAcceptedAsync(Guid tenantId, Guid orderId, CancellationToken ct) => Task.CompletedTask;
    }
}
