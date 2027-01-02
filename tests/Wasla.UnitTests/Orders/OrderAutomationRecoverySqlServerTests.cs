using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Platform;
using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Infrastructure.Printing;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.UnitTests.Platform;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-178 on a real SQL Server: the Worker's recovery of pending new-order automation and the operator's approval race
/// each other and themselves. Every caller has its own services, contexts and connection pool, as separate Worker and
/// Web processes would. The first automatic receipt is created at most once, and never while the order has a receipt in
/// any status; the pending receipt is cleared in the same transaction. An automatic approval calls the provider at most
/// once, and an approval whose call is still running is left alone.
/// </summary>
public sealed class OrderAutomationRecoverySqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>, IDisposable
{
    private const int Rounds = 5;
    private static readonly Guid SettingsId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly RecordingProvider _provider = new();
    private readonly List<SqliteConnection> _centralConnections = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TwoWorkerRecoveries_CreateTheFirstReceiptOnce_AndClearThePendingReceipt()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var orderId = await SeedOrderAsync(OrderStatus.Preparing, approval: null, receiptDue: true);

            await RaceAsync(
                () => Worker("worker-a").RecoverPendingAutomationAsync(_tenant, Ct),
                () => Worker("worker-b").RecoverPendingAutomationAsync(_tenant, Ct));

            Assert.Equal([PrintJobStatus.Pending], await ReceiptStatusesAsync(orderId));
            Assert.False((await ReadAsync(orderId)).FirstReceiptDue);
        }
    }

    [Theory]
    [InlineData(PrintJobStatus.Pending)]
    [InlineData(PrintJobStatus.Printing)]
    [InlineData(PrintJobStatus.Printed)]
    [InlineData(PrintJobStatus.Failed)]
    [InlineData(PrintJobStatus.Cancelled)]
    public async Task TwoWorkerRecoveries_CreateNoReceipt_WhenTheOrderHasOne(PrintJobStatus existing)
    {
        for (var round = 0; round < Rounds; round++)
        {
            var orderId = await SeedOrderAsync(OrderStatus.Preparing, approval: null, receiptDue: true);
            await AddReceiptAsync(orderId, existing);

            await RaceAsync(
                () => Worker("worker-a").RecoverPendingAutomationAsync(_tenant, Ct),
                () => Worker("worker-b").RecoverPendingAutomationAsync(_tenant, Ct));

            Assert.Equal([existing], await ReceiptStatusesAsync(orderId));
            Assert.False((await ReadAsync(orderId)).FirstReceiptDue);
        }
    }

    /// <summary>
    /// The operator approves an order whose first receipt is pending, and the Web request creates the receipt right
    /// after the approval, as the Approve endpoint does. A Worker recovery polls the same order meanwhile and creates the
    /// receipt the moment the order is accepted. One receipt, one provider accept.
    /// </summary>
    [Fact]
    public async Task AWorkerRecovery_RacingTheOperatorsApproval_CreatesOneReceipt()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var orderId = await SeedOrderAsync(OrderStatus.New, approval: null, receiptDue: true);
            _provider.Reset();

            var web = Task.Run(async () =>
            {
                var result = await Actions("web").TryApproveAsync(_tenant, orderId, Ct);
                Assert.True(result.Succeeded, result.MessageKey);
                await Receipts("web").TryCreateOnOrderAcceptedAsync(_tenant, orderId, Ct);
            }, Ct);
            var worker = Task.Run(async () =>
            {
                var recovery = Worker("worker");
                var until = DateTime.UtcNow + Deadline;
                while (DateTime.UtcNow < until && (await ReadAsync(orderId)).FirstReceiptDue)
                    await recovery.RecoverPendingAutomationAsync(_tenant, Ct);
            }, Ct);

            await Task.WhenAll(web, worker).WaitAsync(Deadline, Ct);

            Assert.Equal([PrintJobStatus.Pending], await ReceiptStatusesAsync(orderId));
            var order = await ReadAsync(orderId);
            Assert.Equal(OrderStatus.Preparing, order.InternalStatus);
            Assert.False(order.FirstReceiptDue);
            Assert.Equal(1, _provider.AcceptCount(orderId));
        }
    }

    /// <summary>
    /// A Worker recovery has decided to create the receipt and is held right before its INSERT, inside its transaction.
    /// The operator's approval creates its receipt meanwhile. Whichever transaction SQL Server lets finish, the order ends
    /// with exactly one receipt and no pending one.
    /// </summary>
    [Fact]
    public async Task TheOperatorsReceipt_WhileAWorkerRecoveryIsCreatingIt_EndsWithOneReceipt()
    {
        var orderId = await SeedOrderAsync(OrderStatus.Preparing, approval: null, receiptDue: true);
        var held = new HoldBeforeReceiptInsert();

        var worker = Worker("worker-held", held).RecoverPendingAutomationAsync(_tenant, Ct);
        await held.Reached.WaitAsync(Deadline, Ct);

        var web = Receipts("web").TryCreateOnOrderAcceptedAsync(_tenant, orderId, Ct);
        await WaitUntilBlockedAsync("web", "worker-held", web);

        held.Resume();
        await Task.WhenAll(worker, web).WaitAsync(Deadline, Ct);

        Assert.Equal([PrintJobStatus.Pending], await ReceiptStatusesAsync(orderId));
        Assert.False((await ReadAsync(orderId)).FirstReceiptDue);
    }

    [Fact]
    public async Task TwoWorkerRecoveries_OfAPendingApproval_CallTheProviderOnce()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var orderId = await SeedOrderAsync(OrderStatus.New, OrderAutoApproveState.Due, receiptDue: true);
            _provider.Reset(delay: TimeSpan.FromMilliseconds(150));

            await RaceAsync(
                () => Worker("worker-a").RecoverPendingAutomationAsync(_tenant, Ct),
                () => Worker("worker-b").RecoverPendingAutomationAsync(_tenant, Ct));
            // A loser that found the approval still running tries again on its next pass; it calls nothing more.
            await Worker("worker-a").RecoverPendingAutomationAsync(_tenant, Ct);

            Assert.Equal(1, _provider.AcceptCount(orderId));
            var order = await ReadAsync(orderId);
            Assert.Equal(OrderStatus.Preparing, order.InternalStatus);
            Assert.Null(order.AutoApproveState);
            Assert.False(order.FirstReceiptDue);
            Assert.Equal([PrintJobStatus.Pending], await ReceiptStatusesAsync(orderId));
        }
    }

    /// <summary>
    /// WAS-339: a pushed order's approval runs in Wasla.Api right after its answer, and the Worker's recovery may find the
    /// same order owing it at that moment. The two race; the provider is called once.
    /// </summary>
    [Fact]
    public async Task TheApprovalAfterAPushedOrdersAnswer_RacingAWorkerRecovery_CallsTheProviderOnce()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var orderId = await SeedOrderAsync(OrderStatus.New, OrderAutoApproveState.Due, receiptDue: true);
            _provider.Reset(delay: TimeSpan.FromMilliseconds(150));

            await RaceAsync(
                () => Worker("api").RunPushedOrderAutomationAsync(_tenant, orderId, Ct),
                () => Worker("worker").RecoverPendingAutomationAsync(_tenant, Ct));
            // A loser that found the approval still running tries again on its next pass; it calls nothing more.
            await Worker("worker").RecoverPendingAutomationAsync(_tenant, Ct);
            await Worker("api").RunPushedOrderAutomationAsync(_tenant, orderId, Ct);

            Assert.Equal(1, _provider.AcceptCount(orderId));
            var order = await ReadAsync(orderId);
            Assert.Equal(OrderStatus.Preparing, order.InternalStatus);
            Assert.Null(order.AutoApproveState);
            Assert.False(order.FirstReceiptDue);
            Assert.Equal([PrintJobStatus.Pending], await ReceiptStatusesAsync(orderId));
        }
    }

    /// <summary>
    /// A call still running holds the order's action lock: a recovery leaves it alone. Once that process is gone (its
    /// session, and so its lock, ended without a recorded result), the recovery marks the order Unconfirmed without
    /// calling the provider, and the operator's Approve and Reject send nothing either.
    /// </summary>
    [Fact]
    public async Task ACallStillRunning_IsLeftAlone_AndAStoppedOne_BecomesUnconfirmed_WithoutASecondCall()
    {
        var orderId = await SeedOrderAsync(OrderStatus.New, OrderAutoApproveState.Calling, receiptDue: true);
        _provider.Reset();

        var holder = new SqlConnection(database.ConnectionString("calling-process"));
        await holder.OpenAsync(Ct);
        await using (var command = holder.CreateCommand())
        {
            command.CommandText =
                "DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = @resource, @LockMode = N'Exclusive', " +
                "@LockOwner = N'Session', @LockTimeout = 0; SELECT @r;";
            command.Parameters.AddWithValue("@resource", OrderActionLock.ResourceFor(orderId));
            Assert.True(Convert.ToInt32(await command.ExecuteScalarAsync(Ct)) >= 0);
        }

        await Worker("worker").RecoverPendingAutomationAsync(_tenant, Ct);
        Assert.Equal(OrderAutoApproveState.Calling, (await ReadAsync(orderId)).AutoApproveState);

        await database.EndSessionAsync(holder, OrderActionLock.ResourceFor(orderId), Ct);

        await Worker("worker").RecoverPendingAutomationAsync(_tenant, Ct);
        var approve = await Actions("web").TryApproveAsync(_tenant, orderId, Ct);
        var reject = await Actions("web").TryRejectAsync(_tenant, orderId, 621, Ct);

        var order = await ReadAsync(orderId);
        Assert.Equal(OrderAutoApproveState.Unconfirmed, order.AutoApproveState);
        Assert.Equal(OrderStatus.New, order.InternalStatus);
        Assert.Equal(new OrderActionResult(false, "Orders.AutoApproveUnconfirmed"), approve);
        Assert.Equal(new OrderActionResult(false, "Orders.AutoApproveUnconfirmed"), reject);
        Assert.Equal(0, _provider.AcceptCount(orderId));
        Assert.Equal(0, _provider.RejectCount(orderId));
        Assert.Empty(await ReceiptStatusesAsync(orderId));
    }

    public void Dispose()
    {
        foreach (var connection in _centralConnections)
            connection.Dispose();
    }

    private OrderSyncService Worker(string instance, IInterceptor? interceptor = null)
    {
        var tenants = Tenants(instance, interceptor);
        var receipts = Receipts(tenants);
        var actions = new OrderActionService(tenants, [_provider], new PassthroughSecrets(), NullTenantChangeNotifier.Instance, NullLogger<OrderActionService>.Instance);
        return new OrderSyncService(
            tenants,
            [_provider],
            new PassthroughSecrets(),
            new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            new OrderAutoApproveService(tenants, actions, receipts, new Plans.FixedPackageGate(), NullLogger<OrderAutoApproveService>.Instance),
            receipts,
            NullTenantChangeNotifier.Instance,
            NullLogger<OrderSyncService>.Instance);
    }

    private OrderActionService Actions(string instance) =>
        new(Tenants(instance), [_provider], new PassthroughSecrets(), NullTenantChangeNotifier.Instance, NullLogger<OrderActionService>.Instance);

    private OrderReceiptCreationService Receipts(string instance) => Receipts(Tenants(instance));

    private OrderReceiptCreationService Receipts(ITenantDbContextFactory tenants) =>
        new(
            tenants,
            EmptyCentral(),
            new ReceiptPrintJobService(tenants, new DefaultTemplates(), NullTenantChangeNotifier.Instance, NullLogger<ReceiptPrintJobService>.Instance),
            NullLogger<OrderReceiptCreationService>.Instance);

    private ITenantDbContextFactory Tenants(string instance, IInterceptor? interceptor = null) =>
        interceptor is null
            ? database.Instance(instance)
            : new InterceptedFactory(database.ConnectionString(instance), interceptor);

    /// <summary>A CentralDb without the tenant row: the receipt then carries no tenant name, which these tests do not read.</summary>
    private CentralDbContext EmptyCentral()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        lock (_centralConnections)
            _centralConnections.Add(connection);
        var central = new CentralDbContext(new DbContextOptionsBuilder<CentralDbContext>().UseSqlite(connection).Options);
        central.Database.EnsureCreated();
        return central;
    }

    /// <summary>Starts both callers at the same moment from their own threads and waits for both.</summary>
    private static async Task RaceAsync(Func<Task> first, Func<Task> second)
    {
        using var start = new Barrier(2);
        var tasks = new[] { first, second }
            .Select(call => Task.Run(async () =>
            {
                start.SignalAndWait(Ct);
                await call();
            }, Ct))
            .ToArray();
        await Task.WhenAll(tasks).WaitAsync(Deadline, Ct);
    }

    private async Task WaitUntilBlockedAsync(string waiter, string holder, Task waiting)
    {
        await using var inspector = database.Open("Inspector");
        var until = DateTime.UtcNow + Deadline;
        while (DateTime.UtcNow < until)
        {
            Assert.False(waiting.IsCompleted, "The operator's receipt was decided while the Worker's recovery held its decision.");
            var blocked = await inspector.Database
                .SqlQuery<int>($"""
                    SELECT COUNT(*) AS [Value] FROM sys.dm_exec_requests r
                    JOIN sys.dm_exec_sessions w ON w.session_id = r.session_id
                    JOIN sys.dm_exec_sessions h ON h.session_id = r.blocking_session_id
                    WHERE w.program_name = {"Wasla.ConcurrencyTests." + waiter}
                      AND h.program_name = {"Wasla.ConcurrencyTests." + holder}
                    """)
                .SingleAsync(Ct);
            if (blocked > 0)
                return;
            await Task.Delay(25, Ct);
        }

        Assert.Fail("The operator's receipt was never blocked by the Worker's transaction.");
    }

    private async Task<Guid> SeedOrderAsync(OrderStatus status, OrderAutoApproveState? approval, bool receiptDue)
    {
        await using var db = database.Open();
        if (!await db.TenantOperationalSettings.AnyAsync(s => s.Id == SettingsId, Ct))
        {
            db.TenantOperationalSettings.Add(new TenantOperationalSettings
            {
                Id = SettingsId,
                AutoApproveNewOrders = true,
                AutoPrintReceiptOnAutoApprove = true,
                ReceiptPrintCopyCount = 1,
                OperationalMode = TenantOperationalMode.Live,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
        }

        if (!await db.PlatformConnections.AnyAsync(c => c.Platform == FoodPlatform.TrendyolYemek, Ct))
        {
            db.PlatformConnections.Add(new PlatformConnection
            {
                Id = Guid.NewGuid(),
                Platform = FoodPlatform.TrendyolYemek,
                StoreId = "store-automation-race",
                EncryptedApiKey = "fake-key",
                EncryptedApiSecret = "fake-secret",
                IsActive = true,
                SyncIntervalSeconds = 0,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
        }

        var orderId = Guid.NewGuid();
        var externalId = $"AUTO-{orderId:N}";
        db.Orders.Add(new Order
        {
            Id = orderId,
            Platform = FoodPlatform.TrendyolYemek,
            ExternalOrderId = externalId,
            ExternalOrderCode = $"TY-{externalId[..14]}",
            IdempotencyKey = OrderIngestion.IdempotencyKey(FoodPlatform.TrendyolYemek, externalId),
            StoreId = "store-automation-race",
            InternalStatus = status,
            PlatformStatus = status == OrderStatus.New ? "Created" : "Picking",
            AutoApproveState = approval,
            AutoApproveCallStartedAt = approval == OrderAutoApproveState.Calling ? DateTime.UtcNow : null,
            FirstReceiptDue = receiptDue,
            CustomerName = "Race Customer",
            CustomerPhone = "+905555555555",
            CustomerAddress = "Test Address",
            TotalAmount = 100m,
            PaymentMethod = PaymentMethod.CreditCard,
            PaymentStatus = PaymentStatus.Paid,
            CreatedAtPlatform = DateTime.UtcNow.AddMinutes(-3),
            ReceivedAt = DateTime.UtcNow.AddMinutes(-2),
            AcceptedAt = status == OrderStatus.Preparing ? DateTime.UtcNow.AddMinutes(-1) : null,
            RawPayloadJson = "{}",
            ChangeVersion = 1,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Items =
            [
                new OrderItem
                {
                    Id = Guid.NewGuid(),
                    ProductName = "Lahmacun",
                    Quantity = 1,
                    UnitPrice = 100m,
                    TotalPrice = 100m,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                }
            ]
        });
        await db.SaveChangesAsync(Ct);
        return orderId;
    }

    private async Task AddReceiptAsync(Guid orderId, PrintJobStatus status)
    {
        await using var db = database.Open("Seed");
        db.PrintJobs.Add(new PrintJob
        {
            OrderId = orderId,
            Type = PrintJobType.Receipt,
            Status = status,
            CopyCount = 1,
            PayloadJson = "{}",
            AttemptCount = status == PrintJobStatus.Pending ? 0 : 1,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(Ct);
    }

    private async Task<Order> ReadAsync(Guid orderId)
    {
        await using var db = database.Open();
        return await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Ct);
    }

    private async Task<List<PrintJobStatus>> ReceiptStatusesAsync(Guid orderId)
    {
        await using var db = database.Open();
        return await db.PrintJobs
            .AsNoTracking()
            .Where(j => j.OrderId == orderId && j.Type == PrintJobType.Receipt)
            .Select(j => j.Status)
            .ToListAsync(Ct);
    }

    /// <summary>Holds the first receipt INSERT it sees, inside its transaction, until <see cref="Resume"/>.</summary>
    private sealed class HoldBeforeReceiptInsert : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;

        public void Resume() => _resume.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO [PrintJobs]", StringComparison.Ordinal) && _reached.TrySetResult())
                await _resume.Task.WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);

            return result;
        }
    }

    private sealed class InterceptedFactory(string connectionString, IInterceptor interceptor) : ITenantDbContextFactory
    {
        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantDbContext(
                new DbContextOptionsBuilder<TenantDbContext>().UseSqlServer(connectionString).AddInterceptors(interceptor).Options));
    }

    /// <summary>Counts accept and reject calls per order; an optional delay keeps an accept call running.</summary>
    private sealed class RecordingProvider : IFoodPlatformClient
    {
        private readonly ConcurrentDictionary<string, int> _accepts = new();
        private readonly ConcurrentDictionary<string, int> _rejects = new();
        private TimeSpan _delay;

        public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;
        public TimeSpan? MaxFetchWindow => null;

        public void Reset(TimeSpan delay = default)
        {
            _accepts.Clear();
            _rejects.Clear();
            _delay = delay;
        }

        public int AcceptCount(Guid orderId) => _accepts.GetValueOrDefault($"AUTO-{orderId:N}");

        public int RejectCount(Guid orderId) => _rejects.GetValueOrDefault($"AUTO-{orderId:N}");

        public Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(ProviderConnectionContext connection, OrderFetchWindow window, CancellationToken ct) =>
            Task.FromResult<IReadOnlyCollection<ExternalOrderDto>>([]);

        public async Task AcceptOrderAsync(ProviderConnectionContext connection, string externalOrderId, int preparationMinutes, CancellationToken ct)
        {
            _accepts.AddOrUpdate(externalOrderId, 1, (_, count) => count + 1);
            if (_delay > TimeSpan.Zero)
                await Task.Delay(_delay, CancellationToken.None).ConfigureAwait(false);
        }

        public Task MarkInvoicedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;

        public Task MarkShippedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;

        public Task MarkDeliveredAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;

        public Task RejectOrderAsync(ProviderConnectionContext connection, ProviderOrderReference order, int? reasonId, CancellationToken ct)
        {
            _rejects.AddOrUpdate(order.ExternalOrderId, 1, (_, count) => count + 1);
            return Task.CompletedTask;
        }
    }

    private sealed class DefaultTemplates : IReceiptTemplateSettingsService
    {
        public Task<ReceiptTemplateSettings> GetAsync(Guid tenantId, string? tenantDisplayName, string? defaultReceiptLanguage, CancellationToken ct) =>
            Task.FromResult(ReceiptTemplateSettings.CreateDefaults(tenantDisplayName, defaultReceiptLanguage));

        public Task<ReceiptTemplateSettings> UpdateAsync(Guid tenantId, string? tenantDisplayName, UpdateReceiptTemplateSettingsCommand command, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
