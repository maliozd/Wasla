using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.PlatformManagement;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Orders;
using Wasla.UnitTests.Platform;
using Wasla.Web.PlatformManagement;
using static Wasla.UnitTests.PlatformManagement.PlatformCommandTestKit;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-274: two menu reads of one connection that overlap, each with its own query, recorder and contexts as two requests
/// have, over the real <see cref="PlatformTargetObservationRecorder"/>. "The older read" started first. A read waits at the
/// provider until the test releases it, and the clock moves only by hand, so the order of every step is fixed. The scenarios
/// run on SQLite and on SQL Server, whose conditional updates decide them. Since WAS-297 a read that comes while another of
/// the same connection is under way waits for it, so the newer read here starts after a command cleared the entry, as it
/// does in one process; two Web processes overlap the same way without one.
/// </summary>
public abstract class PlatformMenuOverlapScenarios
{
    protected static readonly Guid Tenant = Guid.Parse("27400000-0000-4000-8000-0000000000d4");
    protected static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private readonly CapturedLogs _logs = new();

    /// <summary>When the newer read starts; the older one starts at <see cref="Start"/>.</summary>
    private static readonly DateTime NewerStart = Start.AddSeconds(1);

    internal ManualClock Clock { get; } = new();

    internal HeldMenuReads Provider { get; } = new();

    internal PlatformMenuReadCache Cache { get; }

    protected Guid ConnectionId { get; private set; }

    protected PlatformMenuOverlapScenarios() => Cache = new PlatformMenuReadCache(Clock);

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract TenantDbContext NewContext(string instance, IInterceptor? interceptor = null);

    /// <summary>One connection, and product 101 confirmed on sale three minutes ago. Product 102 was never changed by Wasla.</summary>
    protected void SeedConfirmedOnSale()
    {
        using var db = NewContext("Setup");
        db.PlatformCommands.ExecuteDelete();
        db.PlatformTargetStates.ExecuteDelete();
        db.IntegrationErrors.ExecuteDelete();
        db.PlatformConnections.ExecuteDelete();
        var connection = Connection();
        db.PlatformConnections.Add(connection);
        db.PlatformTargetStates.Add(WorkerSeed.State(
            connection.Id, PlatformTargetKind.Product, "101", PlatformTargetStatus.Active, PlatformTargetReconciliation.InSync, Start.AddMinutes(-3), observed: PlatformTargetStatus.Active));
        db.PlatformCommands.Add(WorkerSeed.Command(
            connection.Id, PlatformTargetKind.Product, "101", PlatformTargetStatus.Active, PlatformCommandStatus.Verified, Start.AddMinutes(-3)));
        db.SaveChanges();
        ConnectionId = connection.Id;
    }

    /// <summary>
    /// Case 1. The newer read sees the status the row already holds and finishes first. The older read, which the platform
    /// told something else, finishes last: it neither puts its status back nor marks a change made outside Wasla.
    /// </summary>
    [Fact]
    public async Task TheOlderRead_FinishingLast_DoesNotUndoTheNewerOneThatSawTheSameStatus()
    {
        await NewerReadRepeatsTheStatus_ThenOlderReadFinishesAsync();

        var row = Row();
        Assert.Equal((PlatformTargetStatus.Active, NewerStart, PlatformTargetReconciliation.InSync), (row.ObservedStatus, row.ObservedAt, row.Reconciliation));
        Assert.Empty(_logs.Containing("Platform target drifted"));
    }

    /// <summary>
    /// Case 2. The newer read has loaded the stored rows when the older read records its status and a drift; then the newer
    /// read goes on. It decides on the row as it is then: the newest status is stored and the false drift ends.
    /// </summary>
    [Fact]
    public async Task TheOlderRead_RecordedWhileTheNewerOneDecides_DoesNotLeaveItsStatus()
    {
        var older = await StartReadAsync("older", PlatformSaleStatus.Passive);
        Clock.UtcNow = NewerStart;
        PlatformMenuOverview? olderScreen = null;
        var afterLoading = new AfterFirstStateRead(async () => olderScreen = await older.FinishAsync());

        var newer = await StartNewerReadAsync(PlatformSaleStatus.Active, afterLoading);
        var newerScreen = await newer.FinishAsync();

        Assert.NotNull(olderScreen);
        var row = Row();
        Assert.Equal((PlatformTargetStatus.Active, NewerStart, PlatformTargetReconciliation.InSync), (row.ObservedStatus, row.ObservedAt, row.Reconciliation));
        AssertShown(newerScreen, PlatformTargetStatus.Active, drifted: false);
    }

    /// <summary>Case 3. The next open within the cache's lifetime shows the newer read, whichever read finished last.</summary>
    [Fact]
    public async Task TheOlderRead_FinishingLast_DoesNotReplaceTheNewerOneInTheCache()
    {
        await NewerReadRepeatsTheStatus_ThenOlderReadFinishesAsync();

        var next = await Query("next").ReadMenuAsync(new PlatformMenuReadRequest(Tenant, ConnectionId), Ct);

        Assert.True(next.Menu!.FromCache);
        Assert.Equal(NewerStart, next.Menu.ReadAt);
        Assert.Equal(PlatformTargetStatus.Active, next.Menu.UnsectionedProducts.Single(p => p.Id == "102").Status);
    }

    /// <summary>
    /// Case 4. The screen the older read itself returns shows the newer status of a product with a state row, with that
    /// read's time and without "changed outside Wasla".
    /// </summary>
    [Fact]
    public async Task TheOlderRead_ShowsTheNewerStatus_WithoutAChangeMadeOutsideWasla()
    {
        var screen = await NewerReadRepeatsTheStatus_ThenOlderReadFinishesAsync();

        Assert.Equal(Start, screen.ReadAt);
        AssertShown(screen, PlatformTargetStatus.Active, drifted: false, readAt: NewerStart);
    }

    /// <summary>Real drift: the newest read finds it, and an older read that still saw the confirmed status cannot hide it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DriftFoundByTheNewestRead_IsRecordedAndShown_WhicheverReadFinishesLast(bool newestFinishesLast)
    {
        var older = await StartReadAsync("older", PlatformSaleStatus.Active);
        Clock.UtcNow = NewerStart;
        var newer = await StartNewerReadAsync(PlatformSaleStatus.Passive);

        if (newestFinishesLast)
        {
            AssertShown(await older.FinishAsync(), PlatformTargetStatus.Active, drifted: false);
            AssertShown(await newer.FinishAsync(), PlatformTargetStatus.Passive, drifted: true);
        }
        else
        {
            AssertShown(await newer.FinishAsync(), PlatformTargetStatus.Passive, drifted: true);
            AssertShown(await older.FinishAsync(), PlatformTargetStatus.Passive, drifted: true, readAt: NewerStart);
        }

        var row = Row();
        Assert.Equal((PlatformTargetStatus.Passive, NewerStart, PlatformTargetReconciliation.Drifted), (row.ObservedStatus, row.ObservedAt, row.Reconciliation));
        Assert.Equal(PlatformTargetStatus.Active, row.DesiredStatus);
        Assert.Single(_logs.Containing("Platform target drifted"));
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    private async Task<PlatformMenuOverview> NewerReadRepeatsTheStatus_ThenOlderReadFinishesAsync()
    {
        var older = await StartReadAsync("older", PlatformSaleStatus.Passive);
        Clock.UtcNow = NewerStart;
        var newer = await StartNewerReadAsync(PlatformSaleStatus.Active);
        Clock.Advance(TimeSpan.FromSeconds(1));
        AssertShown(await newer.FinishAsync(), PlatformTargetStatus.Active, drifted: false);
        Clock.Advance(TimeSpan.FromSeconds(1));
        return await older.FinishAsync();
    }

    /// <summary>
    /// Starts the newer read the way two reads of one connection still overlap in one process since WAS-297: a command
    /// cleared the connection's entry after the older read started, so the newer read does not wait for the older one.
    /// </summary>
    private Task<RunningRead> StartNewerReadAsync(PlatformSaleStatus status, IInterceptor? interceptor = null)
    {
        Cache.Invalidate(Tenant, ConnectionId);
        return StartReadAsync("newer", status, interceptor);
    }

    /// <summary>Starts a refresh and waits until it is at the provider, which will answer <paramref name="status"/> for every product.</summary>
    private async Task<RunningRead> StartReadAsync(string instance, PlatformSaleStatus status, IInterceptor? interceptor = null)
    {
        var held = Provider.Next(status);
        var read = Task.Run(() => Query(instance, interceptor).ReadMenuAsync(new PlatformMenuReadRequest(Tenant, ConnectionId, Refresh: true), Ct), Ct);
        await held.Entered.Task.WaitAsync(Deadline, Ct);
        return new RunningRead(held, read);
    }

    protected PlatformMenuQuery Query(string instance, IInterceptor? interceptor = null)
    {
        var databases = Databases(() => NewContext(instance, interceptor));
        var loggers = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs));
        return new PlatformMenuQuery(
            Gate(enabled: true, [Tenant], [Tenant]),
            databases,
            [Provider],
            new PlatformTargetObservationRecorder(databases, Clock, loggers.CreateLogger<PlatformTargetObservationRecorder>()),
            new PassthroughSecrets(),
            Cache,
            loggers.CreateLogger<PlatformMenuQuery>());
    }

    private protected static ITenantDbContextFactory Databases(Func<TenantDbContext> open) => new OpenedDatabases(open);

    private PlatformTargetState Row()
    {
        using var db = NewContext("Check");
        return db.PlatformTargetStates.AsNoTracking().Single();
    }

    private static void AssertShown(PlatformMenuOverview menu, PlatformTargetStatus status, bool drifted, DateTime? readAt = null)
    {
        var product = menu.UnsectionedProducts.Single(p => p.Id == "101");
        Assert.Equal((status, readAt), (product.Status, product.StatusReadAt));
        Assert.Equal(drifted, PlatformCommandBadges.For(product.Request, DateTime.UtcNow).Any(badge => badge.Kind == PlatformCommandBadgeKind.Drifted));
    }

    private sealed record RunningRead(HeldMenuReads.Held Held, Task<PlatformMenuReadResult> Read)
    {
        public async Task<PlatformMenuOverview> FinishAsync()
        {
            Held.Released.TrySetResult();
            return (await Read.WaitAsync(Deadline, Ct)).Menu!;
        }
    }

    private sealed class OpenedDatabases(Func<TenantDbContext> open) : ITenantDbContextFactory
    {
        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct)
        {
            Assert.Equal(Tenant, tenantId);
            return Task.FromResult(open());
        }
    }

    /// <summary>Runs <paramref name="action"/> once, when the first query of <c>PlatformTargetStates</c> has been read to its end.</summary>
    private sealed class AfterFirstStateRead(Func<Task> action) : DbCommandInterceptor
    {
        private int _done;

        public override async ValueTask<InterceptionResult> DataReaderClosingAsync(
            DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            if (command.CommandText.Contains("PlatformTargetStates", StringComparison.Ordinal) && Interlocked.Exchange(ref _done, 1) == 0)
                await action();
            return result;
        }
    }
}

/// <summary>A menu provider whose reads wait until the test releases them, each with the status it was told before.</summary>
internal sealed class HeldMenuReads : IPlatformMenuClient
{
    private readonly Queue<Held> _next = new();

    public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;

    public Held Next(PlatformSaleStatus status)
    {
        var held = new Held(status);
        lock (_next)
            _next.Enqueue(held);
        return held;
    }

    public async Task<PlatformCallResult<PlatformMenu>> ReadMenuAsync(ProviderConnectionContext connection, CancellationToken ct)
    {
        Held held;
        lock (_next)
            held = _next.Dequeue();
        held.Entered.TrySetResult();
        await held.Released.Task.WaitAsync(ct);
        return PlatformCallResult<PlatformMenu>.Success(new PlatformMenu([], [Product("101", held.Status), Product("102", held.Status)], [], []));
    }

    public Task<PlatformCallResult> SetProductSaleStatusAsync(ProviderConnectionContext connection, string productId, PlatformSaleStatus status, CancellationToken ct) =>
        throw new InvalidOperationException("A menu read sent a product write.");

    private static PlatformMenuProduct Product(string id, PlatformSaleStatus status) => new(id, $"Product {id}", status, [], []);

    internal sealed class Held(PlatformSaleStatus status)
    {
        public PlatformSaleStatus Status { get; } = status;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>The overlapping reads on in-memory SQLite.</summary>
public sealed class PlatformMenuOverlapTests : PlatformMenuOverlapScenarios, IDisposable
{
    private readonly InMemoryTenantDatabases _databases = new();

    public PlatformMenuOverlapTests()
    {
        _databases.CreateTenantDatabase(Tenant);
        SeedConfirmedOnSale();
    }

    public void Dispose() => _databases.Dispose();

    protected override TenantDbContext NewContext(string instance, IInterceptor? interceptor = null)
    {
        var builder = new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(_databases.ConnectionStringFor(Tenant));
        return new TenantDbContext((interceptor is null ? builder : builder.AddInterceptors(interceptor)).Options);
    }
}

/// <summary>
/// The overlapping reads on a real SQL Server (a throwaway LocalDB database), each read from its own connection pool as
/// separate Web processes would.
/// </summary>
public sealed class PlatformMenuOverlapSqlServerTests : PlatformMenuOverlapScenarios, IClassFixture<SqlServerTenantDatabase>
{
    private readonly SqlServerTenantDatabase _database;

    public PlatformMenuOverlapSqlServerTests(SqlServerTenantDatabase database)
    {
        _database = database;
        SeedConfirmedOnSale();
    }

    /// <summary>
    /// Four reads record 30 products at once, in five rounds, each read with its own start and status. Whatever the order of
    /// their writes, every row ends with the newest read's status, and no read fails.
    /// </summary>
    [Fact]
    public async Task ReadsRecordedAtTheSameTime_LeaveTheNewestOnesStatus()
    {
        const int reads = 4;
        var products = Enumerable.Range(1000, 30).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
        using (var db = NewContext("Setup"))
        {
            db.PlatformTargetStates.AddRange(products.Select(id => WorkerSeed.State(
                ConnectionId, PlatformTargetKind.Product, id, PlatformTargetStatus.Active, PlatformTargetReconciliation.InSync, Start.AddMinutes(-3), observed: PlatformTargetStatus.Active)));
            db.SaveChanges();
        }

        for (var round = 0; round < 5; round++)
        {
            using var barrier = new Barrier(reads);
            PlatformTargetStatus StatusOf(int read) => (round + read) % 2 == 0 ? PlatformTargetStatus.Active : PlatformTargetStatus.Passive;
            DateTime StartOf(int read) => Start.AddMinutes(round).AddSeconds(read);
            await Task.WhenAll(Enumerable.Range(0, reads).Select(read => Task.Factory.StartNew(
                async () =>
                {
                    var recorder = new PlatformTargetObservationRecorder(_database.Instance($"read-{read}"), Clock, NullLogger<PlatformTargetObservationRecorder>.Instance);
                    var report = new PlatformProductObservationsReport(
                        ConnectionId, "STORE-1", "SUPPLIER-1", StartOf(read), [.. products.Select(id => new PlatformProductObservation(id, StatusOf(read)))]);
                    Assert.True(barrier.SignalAndWait(Deadline, Ct));
                    await recorder.RecordProductsAsync(Tenant, report, Ct);
                },
                Ct,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap())).WaitAsync(Deadline, Ct);

            var newest = StatusOf(reads - 1);
            using var db = NewContext("Check");
            Assert.All(db.PlatformTargetStates.AsNoTracking().Where(s => products.Contains(s.ProviderTargetId)).ToList(), row => Assert.Equal(
                (newest, StartOf(reads - 1), newest == PlatformTargetStatus.Active ? PlatformTargetReconciliation.InSync : PlatformTargetReconciliation.Drifted),
                (row.ObservedStatus!.Value, row.ObservedAt!.Value, row.Reconciliation)));
        }
    }

    /// <summary>
    /// A command that replaces an open one locks that command and then the product's row. A menu read that meets it waits for
    /// the command while holding no row, so SQL Server ends neither of them as a deadlock.
    /// </summary>
    [Fact]
    public async Task AMenuRead_ThatMeetsACommandBeingRecorded_DoesNotDeadlockWithIt()
    {
        using (var db = NewContext("Setup"))
        {
            var state = db.PlatformTargetStates.Single();
            state.DesiredStatus = PlatformTargetStatus.Passive;
            state.Reconciliation = PlatformTargetReconciliation.Unknown;
            var open = db.PlatformCommands.Single();
            open.TargetStatus = PlatformTargetStatus.Passive;
            open.Status = PlatformCommandStatus.Unknown;
            open.UnknownAt = Start.AddMinutes(-1);
            open.NextReadAt = Start.AddMinutes(1);
            db.SaveChanges();
        }
        var provider = new ScriptedMenuClient();
        provider.AddProduct("STORE-1", "101", PlatformSaleStatus.Active);
        Task<PlatformMenuReadResult>? reading = null;
        var beforeTheRow = new BeforeFirstStateUpdate(async () =>
        {
            var held = Provider.Next(PlatformSaleStatus.Active);
            held.Released.TrySetResult();
            reading = Task.Run(() => Query("menu").ReadMenuAsync(new PlatformMenuReadRequest(Tenant, ConnectionId), Ct), Ct);
            await WaitUntilBlockedAsync(reading, waiter: "menu", holder: "command");
        });
        var commands = NewService(Databases(() => NewContext("command", beforeTheRow)), Gate(enabled: true, [Tenant], [Tenant]), Clock, [], [provider]);

        var sent = await commands.SetProductSaleStatusAsync(
            new PlatformProductCommandRequest(Tenant, ConnectionId, WorkerSeed.User, "101", PlatformTargetStatus.Passive, "press-1"), Ct).WaitAsync(Deadline, Ct);

        Assert.Equal(PlatformCommandStatus.Verified, sent.Command!.Status);
        Assert.Equal(PlatformMenuReadAnswer.Read, (await reading!.WaitAsync(Deadline, Ct)).Answer);
    }

    private async Task WaitUntilBlockedAsync(Task reading, string waiter, string holder)
    {
        await using var inspector = _database.Open("Inspector");
        var until = DateTime.UtcNow + Deadline;
        while (DateTime.UtcNow < until)
        {
            Assert.False(reading.IsCompleted, "The menu read did not meet the command.");
            var blocked = await inspector.Database
                .SqlQuery<int>($"""
                    SELECT COUNT(*) AS [Value] FROM sys.dm_exec_requests r
                    JOIN sys.dm_exec_sessions waiter ON waiter.session_id = r.session_id
                    JOIN sys.dm_exec_sessions holder ON holder.session_id = r.blocking_session_id
                    WHERE waiter.program_name = {"Wasla.ConcurrencyTests." + waiter}
                      AND holder.program_name = {"Wasla.ConcurrencyTests." + holder}
                    """)
                .SingleAsync(Ct);
            if (blocked > 0)
                return;
            await Task.Delay(25, Ct);
        }

        Assert.Fail("The menu read never waited for the command.");
    }

    /// <summary>Runs <paramref name="action"/> once, before the first statement that updates <c>PlatformTargetStates</c>.</summary>
    private sealed class BeforeFirstStateUpdate(Func<Task> action) : DbCommandInterceptor
    {
        private int _done;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE [PlatformTargetStates]", StringComparison.Ordinal) && Interlocked.Exchange(ref _done, 1) == 0)
                await action();
            return result;
        }
    }

    protected override TenantDbContext NewContext(string instance, IInterceptor? interceptor = null)
    {
        var builder = new DbContextOptionsBuilder<TenantDbContext>().UseSqlServer(_database.ConnectionString(instance));
        return new TenantDbContext((interceptor is null ? builder : builder.AddInterceptors(interceptor)).Options);
    }
}
