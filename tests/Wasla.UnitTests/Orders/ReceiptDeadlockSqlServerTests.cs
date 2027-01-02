using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.UnitTests.Contact;
using Wasla.UnitTests.Platform;
using Wasla.UnitTests.Realtime;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-401 on a real SQL Server: receipts created at the same moment never cost an order its receipt. The serializable
/// reads of two receipts lock the same gap in the index of a restaurant with few receipts, so SQL Server ends one of them
/// as a deadlock victim. The tests make that certain instead of likely: the orders' ids are neighbours in the index, and an
/// interceptor lets no receipt be inserted before every caller stands at its own insert, all reads done. Every caller has
/// its own services, contexts and connection pool, as separate requests and processes would. SQLite runs the transactions
/// one after the other, so only SQL Server shows this. Before WAS-401 one order got its receipt and all others got none.
/// </summary>
public sealed class ReceiptDeadlockSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>, IDisposable
{
    private const string TenantName = "Deadlock Restaurant";
    private const int NotADeadlock = 2628;
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    private readonly CapturingLogger<ReceiptPrintJobService> _receiptLog = new();
    private readonly CapturingLogger<PrintJobHistoryService> _reprintLog = new();
    private readonly CapturingLogger<OrderReceiptCreationService> _creationLog = new();
    private readonly RecordingTenantChangeNotifier _notifier = new();
    private readonly ScriptedPlatformClient _provider = new(FoodPlatform.TrendyolYemek);
    private readonly List<SqliteConnection> _centralConnections = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task DifferentOrdersApprovedAtTheSameMoment_EachGetTheirReceipt(int approvals)
    {
        var orders = await SeedOrdersAsync(approvals);
        var meeting = new Meeting(approvals);

        await Task.WhenAll(orders.Select((orderId, i) => Task.Run(
            () => ApproveAsync(new Caller($"web-{i}", database, new BeforeReceiptInsert(meeting.ArriveAsync)), orderId), Ct))).WaitAsync(Deadline, Ct);

        foreach (var orderId in orders)
        {
            Assert.Equal([PrintJobStatus.Pending], await ReceiptStatusesAsync(orderId));
            Assert.False(await IsReceiptDueAsync(orderId));
            Assert.Single(_notifier.PrintJobChanges, c => c.OrderId == orderId);
        }

        // All but one lost at least once, so the receipts did meet in a deadlock.
        AssertRetries(_receiptLog, atLeast: approvals - 1);
        Assert.Empty(_creationLog.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoPeopleWhoPrintOneOrderAtTheSameMoment_QueueOneReceipt_AndTheOtherReadsThatItIsQueued(bool reprint)
    {
        var orderId = Assert.Single(await SeedOrdersAsync(1, OrderStatus.Preparing));
        if (reprint)
            await AddReceiptAsync(orderId, PrintJobStatus.Printed);
        var meeting = new Meeting(2);

        var answers = await Task.WhenAll(Enumerable.Range(0, 2).Select(i => Task.Run(() =>
        {
            var print = Manual(new Caller($"print-{i}", database, new BeforeReceiptInsert(meeting.ArriveAsync)));
            return reprint
                ? print.QueueConfirmedReprintAsync(Tenant, orderId, TenantName, Ct)
                : print.QueueReceiptPrintAsync(Tenant, orderId, TenantName, Ct);
        }, Ct))).WaitAsync(Deadline, Ct);

        Assert.Single(answers, a => a.Outcome == (reprint ? ManualOrderPrintOutcome.Requeued : ManualOrderPrintOutcome.Queued));
        var second = Assert.Single(answers, a => a.Outcome == ManualOrderPrintOutcome.AlreadyQueued);
        Assert.Equal(ManualOrderPrintMessageKeys.AlreadyQueued, second.MessageKey);
        Assert.Equal(reprint ? [PrintJobStatus.Pending, PrintJobStatus.Printed] : [PrintJobStatus.Pending], await ReceiptStatusesAsync(orderId));
        Assert.Single(_notifier.PrintJobChanges);
        if (reprint)
            AssertRetries(_reprintLog, atLeast: 1);
        else
            AssertRetries(_receiptLog, atLeast: 1);
    }

    /// <summary>
    /// The new receipt of a changed order (WAS-375) becomes a deadlock victim after it has cancelled the old one in its
    /// transaction. Tried again, it cancels the old one once, and nobody hears of the attempt that was rolled back. The
    /// error stands in for SQL Server's own.
    /// </summary>
    [Fact]
    public async Task TheNewReceiptOfAChangedOrder_ThatLosesADeadlock_ReplacesTheOldOneOnce()
    {
        var orderId = Assert.Single(await SeedOrdersAsync(1, OrderStatus.Preparing));
        var oldReceipt = await AddReceiptAsync(orderId, PrintJobStatus.Pending);
        await using (var db = database.Open())
        {
            await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(
                s => s.SetProperty(o => o.ItemsChangedAt, DateTime.UtcNow.AddMinutes(-1)).SetProperty(o => o.ChangedReceiptDue, true), Ct);
        }

        var attempts = 0;
        var caller = new Caller("changed", database, new BeforeReceiptInsert((_, _) =>
            ++attempts == 1 ? throw SqlServerErrors.Create(SqlServerErrors.DeadlockVictim) : Task.CompletedTask));

        await Creation(caller).TryCreateOnItemsChangedAsync(Tenant, orderId, Ct);

        Assert.Equal(2, attempts);
        Assert.Equal([PrintJobStatus.Pending, PrintJobStatus.Cancelled], await ReceiptStatusesAsync(orderId));
        Assert.Equal([PrintJobStatus.Cancelled, PrintJobStatus.Pending], _notifier.PrintJobChanges.Select(c => c.Status));
        Assert.Equal(oldReceipt, _notifier.PrintJobChanges[0].PrintJobId);
        AssertRetries(_receiptLog, atLeast: 1);
    }

    /// <summary>
    /// A receipt that loses every attempt, or meets another database error, is not created and nobody hears of one. The
    /// approval stands and still owes it, and the Worker's next pass creates it once. Only a deadlock is tried again. The
    /// errors stand in for SQL Server's own, raised right before the insert.
    /// </summary>
    [Theory]
    [InlineData(SqlServerErrors.DeadlockVictim, ReceiptPrintJobService.MaxDeadlockAttempts)]
    [InlineData(NotADeadlock, 1)]
    public async Task AnApprovedOrderWhoseReceiptCannotBeStored_StillOwesIt_AndTheWorkerCreatesItOnce(int errorNumber, int expectedAttempts)
    {
        var orderId = Assert.Single(await SeedOrdersAsync(1));
        var attempts = 0;
        var web = new Caller("web", database, new BeforeReceiptInsert((_, _) =>
        {
            attempts++;
            throw SqlServerErrors.Create(errorNumber);
        }));

        await ApproveAsync(web, orderId);

        Assert.Equal(expectedAttempts, attempts);
        Assert.Equal(expectedAttempts - 1, _receiptLog.Entries.Count);
        Assert.Equal(LogLevel.Warning, Assert.Single(_creationLog.Entries).Level);
        Assert.Empty(await ReceiptStatusesAsync(orderId));
        Assert.Empty(_notifier.PrintJobChanges);
        Assert.True(await IsReceiptDueAsync(orderId));

        await RecoverAsync();
        await RecoverAsync();

        Assert.Equal([PrintJobStatus.Pending], await ReceiptStatusesAsync(orderId));
        Assert.False(await IsReceiptDueAsync(orderId));
        Assert.Single(_notifier.PrintJobChanges);
    }

    /// <summary>The person who pressed print is told that nothing was queued; the order keeps the receipts it had.</summary>
    [Theory]
    [InlineData(false, SqlServerErrors.DeadlockVictim, ReceiptPrintJobService.MaxDeadlockAttempts)]
    [InlineData(false, NotADeadlock, 1)]
    [InlineData(true, SqlServerErrors.DeadlockVictim, ReceiptPrintJobService.MaxDeadlockAttempts)]
    [InlineData(true, NotADeadlock, 1)]
    public async Task APrintThatCannotBeStored_AnswersThatNothingWasQueued(bool reprint, int errorNumber, int expectedAttempts)
    {
        var orderId = Assert.Single(await SeedOrdersAsync(1, OrderStatus.Preparing));
        if (reprint)
            await AddReceiptAsync(orderId, PrintJobStatus.Printed);
        var attempts = 0;
        var print = Manual(new Caller("print", database, new BeforeReceiptInsert((_, _) =>
        {
            attempts++;
            throw SqlServerErrors.Create(errorNumber);
        })));

        var answer = reprint
            ? await print.QueueConfirmedReprintAsync(Tenant, orderId, TenantName, Ct)
            : await print.QueueReceiptPrintAsync(Tenant, orderId, TenantName, Ct);

        Assert.Equal(ManualOrderPrintOutcome.Failed, answer.Outcome);
        Assert.False(answer.Success);
        Assert.Equal(expectedAttempts, attempts);
        Assert.Equal(reprint ? [PrintJobStatus.Printed] : [], await ReceiptStatusesAsync(orderId));
        Assert.Empty(_notifier.PrintJobChanges);
    }

    public void Dispose()
    {
        foreach (var connection in _centralConnections)
            connection.Dispose();
    }

    /// <summary>What the Approve endpoint does: the approval, then its automatic receipt.</summary>
    private async Task ApproveAsync(Caller caller, Guid orderId)
    {
        var approval = await OrderChangeFixtures.Actions(caller, _provider, _notifier).TryApproveAsync(Tenant, orderId, Ct);
        Assert.True(approval.Succeeded, approval.MessageKey);
        await Creation(caller).TryCreateOnOrderAcceptedAsync(Tenant, orderId, Ct);
    }

    /// <summary>The part of a Worker pass that finishes what a stopped or failed step left on the orders.</summary>
    private Task RecoverAsync()
    {
        var worker = new Caller("worker", database, null);
        var receipts = Creation(worker);
        return new OrderSyncService(
            worker,
            [_provider],
            new PassthroughSecrets(),
            new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            new OrderAutoApproveService(worker, OrderChangeFixtures.Actions(worker, _provider, _notifier), receipts, new Plans.FixedPackageGate(), NullLogger<OrderAutoApproveService>.Instance),
            receipts,
            _notifier,
            NullLogger<OrderSyncService>.Instance).RecoverPendingAutomationAsync(Tenant, Ct);
    }

    private OrderReceiptCreationService Creation(ITenantDbContextFactory tenants) =>
        new(tenants, EmptyCentral(), Receipts(tenants), _creationLog);

    private ReceiptPrintJobService Receipts(ITenantDbContextFactory tenants) =>
        new(tenants, new DefaultReceiptTemplates(), _notifier, _receiptLog);

    private ManualOrderPrintService Manual(ITenantDbContextFactory tenants) =>
        new(
            tenants,
            Receipts(tenants),
            new PrintJobHistoryService(tenants, new DefaultReceiptTemplates(), _notifier, _reprintLog),
            NullLogger<ManualOrderPrintService>.Instance);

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

    /// <summary>At least so many attempts were deadlock victims and tried again, and nothing else went wrong.</summary>
    private static void AssertRetries<T>(CapturingLogger<T> log, int atLeast)
    {
        var warnings = log.Entries.Where(e => e.Level >= LogLevel.Warning).Select(e => e.Text).ToList();
        Assert.True(warnings.Count >= atLeast, $"{warnings.Count} attempts were tried again, expected at least {atLeast}.");
        Assert.All(warnings, w => Assert.Contains("(SQL Server error 1205); trying again", w, StringComparison.Ordinal));
    }

    private async Task<List<PrintJobStatus>> ReceiptStatusesAsync(Guid orderId)
    {
        await using var db = database.Open();
        return await db.PrintJobs
            .AsNoTracking()
            .Where(j => j.OrderId == orderId && j.Type == PrintJobType.Receipt)
            .OrderBy(j => j.Status)
            .Select(j => j.Status)
            .ToListAsync(Ct);
    }

    private async Task<bool> IsReceiptDueAsync(Guid orderId)
    {
        await using var db = database.Open();
        return await db.Orders.Where(o => o.Id == orderId).Select(o => o.FirstReceiptDue).SingleAsync(Ct);
    }

    private async Task<Guid> AddReceiptAsync(Guid orderId, PrintJobStatus status)
    {
        await using var db = database.Open();
        var job = Receipt(orderId, status);
        db.PrintJobs.Add(job);
        await db.SaveChangesAsync(Ct);
        return job.Id;
    }

    private static PrintJob Receipt(Guid orderId, PrintJobStatus status) => new()
    {
        OrderId = orderId,
        Type = PrintJobType.Receipt,
        Status = status,
        CopyCount = 1,
        PayloadJson = "{}",
        AttemptCount = status == PrintJobStatus.Pending ? 0 : 1,
        CreatedAt = DateTime.UtcNow.AddMinutes(-3),
        UpdatedAt = DateTime.UtcNow.AddMinutes(-3),
        StatusVersion = 1
    };

    /// <summary>
    /// New orders whose ids stand next to each other in SQL Server's order of a uniqueidentifier (its last six bytes come
    /// first), after every other order of the database, so their receipts belong in the same gap of the index.
    /// </summary>
    private async Task<Guid[]> SeedOrdersAsync(int count, OrderStatus status = OrderStatus.New)
    {
        await using var db = database.Open();
        if (!await db.TenantOperationalSettings.AnyAsync(Ct))
            AddRestaurantWithFewOldReceipts(db);

        var lastBytes = $"ff{Guid.NewGuid():N}"[..12];
        var ids = Enumerable.Range(1, count).Select(i => Guid.Parse($"{i:x8}-0000-0000-0000-{lastBytes}")).ToArray();
        foreach (var id in ids)
        {
            var order = PrintServices.Order(id, Tenant, $"MEET-{id:N}");
            order.StoreId = OrderChangeFixtures.StoreIdOf(Tenant);
            order.InternalStatus = status;
            order.PlatformStatus = status == OrderStatus.New ? "Created" : "Picking";
            db.Orders.Add(order);
        }

        await db.SaveChangesAsync(Ct);
        return ids;
    }

    private static void AddRestaurantWithFewOldReceipts(TenantDbContext db)
    {
        db.TenantOperationalSettings.Add(new TenantOperationalSettings
        {
            Id = TenantOperationalModes.SettingsId,
            AutoPrintReceiptOnAutoApprove = true,
            ReceiptPrintCopyCount = 1,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        db.PlatformConnections.Add(new PlatformConnection
        {
            Platform = FoodPlatform.TrendyolYemek,
            StoreId = OrderChangeFixtures.StoreIdOf(Tenant),
            EncryptedApiKey = "fake",
            EncryptedApiSecret = "fake",
            IsActive = true
        });
        for (var i = 0; i < 30; i++)
        {
            var id = Guid.NewGuid();
            db.Orders.Add(PrintServices.Order(id, Tenant, $"OLD-{id:N}"));
            db.PrintJobs.Add(Receipt(id, PrintJobStatus.Printed));
        }
    }

    /// <summary>The first <paramref name="callers"/> to arrive wait for each other; whoever comes later goes straight on.</summary>
    private sealed class Meeting(int callers)
    {
        private readonly TaskCompletionSource _everyone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public async Task ArriveAsync(DbCommand insert, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _arrived) == callers)
                _everyone.SetResult();
            await _everyone.Task.WaitAsync(Deadline, ct);
        }
    }

    /// <summary>Runs a step on the caller's own connection right before it inserts a receipt.</summary>
    private sealed class BeforeReceiptInsert(Func<DbCommand, CancellationToken, Task> step) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO [PrintJobs]", StringComparison.Ordinal))
                await step(command, cancellationToken);
            return result;
        }
    }

    /// <summary>The tenant contexts of one simulated request or process, on its own connection pool.</summary>
    private sealed class Caller(string name, SqlServerTenantDatabase database, IInterceptor? interceptor) : ITenantDbContextFactory
    {
        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct)
        {
            var options = new DbContextOptionsBuilder<TenantDbContext>().UseSqlServer(database.ConnectionString(name));
            if (interceptor is not null)
                options.AddInterceptors(interceptor);
            return Task.FromResult(new TenantDbContext(options.Options));
        }
    }
}
