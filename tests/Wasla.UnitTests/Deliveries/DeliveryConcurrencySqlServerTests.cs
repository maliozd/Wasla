using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Application.Abstractions.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Deliveries;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Deliveries;

/// <summary>
/// WAS-373: courier deliveries under real simultaneous calls on SQL Server. Every caller has its own services, contexts and
/// connection pool, as separate Web, Api and Worker processes would. Free races release all callers at one barrier; the
/// contested windows are held open by an uncommitted transaction or a held platform call, never by a fixed time.
/// They run in both read modes a tenant database can have: readers that wait for writers, and row versioning
/// (<c>READ_COMMITTED_SNAPSHOT</c>), which EF Core turns on in every database it creates itself.
/// </summary>
public sealed class DeliveryConcurrencySqlServerTests(SqlServerTenantDatabase database) : DeliveryConcurrencyTests(database);

/// <inheritdoc/>
public sealed class DeliveryConcurrencyRowVersioningSqlServerTests(SqlServerTenantDatabase database) : DeliveryConcurrencyTests(database), IAsyncLifetime
{
    public async ValueTask InitializeAsync()
    {
        await using var db = Database.Open("Setup");
        await db.Database.ExecuteSqlRawAsync(
            "IF (SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID()) = 0 " +
            "ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;",
            TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <inheritdoc cref="DeliveryConcurrencySqlServerTests"/>
public abstract class DeliveryConcurrencyTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    protected SqlServerTenantDatabase Database { get; } = database;

    private const int Rounds = 5;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private readonly DeliveryTestKit _kit = new(database.Instance("inspector"), database.Instance);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Of eight people who give one order to eight couriers, one wins and seven are told that it is taken.</summary>
    [Fact]
    public async Task OneOrderGivenByEightPeopleAtOnce_GoesToOneCourier()
    {
        var couriers = await CouriersAsync(8);
        for (var round = 0; round < Rounds; round++)
        {
            var orderId = await _kit.OrderAsync();

            var results = await RaceAsync(8, async i => Assert.Single(
                await _kit.Deliveries($"person-{i}").AssignAsync(_kit.TenantId, couriers[i], [orderId], _kit.UserId, Ct)).Outcome);

            Assert.Single(results, DeliveryOutcome.Done);
            Assert.Equal(7, results.Count(r => r == DeliveryOutcome.AlreadyWithCourier));
            await using var db = await _kit.OpenAsync();
            Assert.Equal(1, await db.Deliveries.CountAsync(d => d.OrderId == orderId, Ct));
            Assert.Equal(2, (await _kit.ReadOrderAsync(orderId)).ChangeVersion);
            Assert.Equal([2L], _kit.Notifier.VersionsFor(orderId));
        }
    }

    /// <summary>
    /// WAS-384: the assignment page, an order's details and the notice are read without a pause while packages are given, leave, come
    /// back, are given again and closed: no read and no step fails, and a page never offers an order twice. One person takes
    /// the steps: the subject is a reader against a step, not two steps.
    /// </summary>
    [Fact]
    public async Task ThePages_AreReadWhileEveryStepRuns()
    {
        var couriers = await CouriersAsync(4);
        var orders = new List<Guid>();
        for (var i = 0; i < 4; i++)
            orders.Add(await _kit.OrderAsync(i % 2 == 0 ? FoodPlatform.TrendyolYemek : FoodPlatform.Yemeksepeti));

        using var stepsDone = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 4).Select(i => Task.Run(async () =>
        {
            var reader = new DeliveryReader(new OpenGate(), _kit.Databases($"screen-{i}"), Microsoft.Extensions.Logging.Abstractions.NullLogger<DeliveryReader>.Instance);
            var reads = 0;
            while (!stepsDone.IsCancellationRequested || reads == 0)
            {
                var board = (await reader.GetBoardAsync(_kit.TenantId, Ct))!;
                var offered = board.Ready.Concat(board.CameBack).Select(o => o.Id).ToList();
                Assert.Equal(offered.Count, offered.Distinct().Count());
                await reader.GetForOrderAsync(_kit.TenantId, orders[reads % orders.Count], Ct);
                await reader.GetUndeliveredAsync(_kit.TenantId, Ct);
                reads++;
            }
            return reads;
        }, Ct)).ToList();

        try
        {
            var steps = _kit.Deliveries("person");
            var actor = DeliveryActor.Restaurant(_kit.UserId);
            for (var round = 0; round < Rounds; round++)
            {
                for (var i = 0; i < orders.Count; i++)
                {
                    var delivery = Assert.Single(await steps.AssignAsync(_kit.TenantId, couriers[i], [orders[i]], _kit.UserId, Ct)).DeliveryId!.Value;
                    Assert.Equal(DeliveryOutcome.Done, Assert.Single(await steps.StartTripAsync(_kit.TenantId, couriers[i], [delivery], actor, Ct)).Outcome);
                    Assert.Equal(DeliveryOutcome.Done, await steps.ReportUndeliveredAsync(_kit.TenantId, delivery, UndeliveredReason.AddressNotFound, actor, Ct));
                }
            }

            foreach (var orderId in orders)
                Assert.Equal(DeliveryOutcome.Done, await steps.CloseUndeliveredAsync(_kit.TenantId, orderId, _kit.UserId, Ct));
        }
        finally
        {
            await stepsDone.CancelAsync();
        }

        Assert.All(await Task.WhenAll(readers).WaitAsync(Deadline, Ct), reads => Assert.True(reads > 1));

        // The low priority of the reads does not stay on their pooled connections.
        await using var next = await _kit.Databases("screen-0").CreateAsync(_kit.TenantId, Ct);
        Assert.Equal(0, await next.Database.SqlQueryRaw<int>("SELECT deadlock_priority AS [Value] FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync(Ct));
    }

    private sealed class OpenGate : ICourierModuleGate
    {
        public Task<bool> IsOpenAsync(Guid tenantId, CancellationToken ct) => Task.FromResult(true);
    }

    /// <summary>
    /// The platform's cancellation holds the order while somebody gives it away. The assignment waits, then sees the
    /// cancellation: no package is ever given for a cancelled order.
    /// </summary>
    [Fact]
    public async Task AnAssignmentDuringACancellation_WaitsAndIsRefused()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync();
        await using var platform = Database.Open("Holder");
        await using var tx = await platform.Database.BeginTransactionAsync(Ct);
        await platform.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.Cancelled), Ct);
        await DeliveryRecords.FollowOrderAsync(platform, orderId, OrderStatus.Cancelled, DeliveryActor.Platform, DateTime.UtcNow, Ct);

        var assignment = _kit.Deliveries("Waiter").AssignAsync(_kit.TenantId, courier, [orderId], _kit.UserId, Ct);
        await WaitUntilBlockedAsync(assignment);
        await tx.CommitAsync(Ct);

        Assert.Equal(DeliveryOutcome.OrderNotReady, Assert.Single(await assignment.WaitAsync(Deadline, Ct)).Outcome);
        await using var db = await _kit.OpenAsync();
        Assert.False(await db.Deliveries.AnyAsync(d => d.OrderId == orderId, Ct));
    }

    /// <summary>Free races of the platform's cancellation with every step before and after leaving: no open delivery survives it.</summary>
    [Fact]
    public async Task ACancellationRacingTheCourier_NeverLeavesAnOpenDelivery()
    {
        var courier = await _kit.CourierAsync();
        for (var round = 0; round < Rounds * 2; round++)
        {
            var orderId = await _kit.OrderAsync();
            Guid? deliveryId = round % 2 == 0 ? null : await _kit.AssignAsync(courier, orderId);

            await RaceAsync(2, async i =>
            {
                if (i == 0)
                    await _kit.PlatformReportsAsync(orderId, OrderStatus.Cancelled);
                else if (deliveryId is { } given)
                    return await _kit.LeaveAsync(courier, given, "courier");
                else
                    return Assert.Single(await _kit.Deliveries("person").AssignAsync(_kit.TenantId, courier, [orderId], _kit.UserId, Ct)).Outcome;
                return DeliveryOutcome.Done;
            });

            Assert.Equal(OrderStatus.Cancelled, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
            await using var db = await _kit.OpenAsync();
            Assert.All(await db.Deliveries.AsNoTracking().Where(d => d.OrderId == orderId).ToListAsync(Ct), d => Assert.Equal(DeliveryStatus.Cancelled, d.Status));
        }

        Assert.All(await _kit.TripsAsync(courier), t => Assert.NotNull(t.EndedAt));
    }

    /// <summary>
    /// While the platform is asked about the departure, the restaurant cannot take the package back and the courier cannot
    /// refuse it; a second press sends nothing. The package then leaves once.
    /// </summary>
    [Fact]
    public async Task WhileAPackageIsLeaving_NobodyElseMovesIt()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync();
        var deliveryId = await _kit.AssignAsync(courier, orderId);
        var arrived = _kit.TrendyolGo.Hold();
        var leaving = _kit.LeaveAsync(courier, deliveryId, "phone");
        await arrived.WaitAsync(Deadline, Ct);

        var others = await Task.WhenAll(
            _kit.Deliveries("person").WithdrawAsync(_kit.TenantId, deliveryId, _kit.UserId, Ct),
            _kit.Deliveries("other-phone").RefuseAsync(_kit.TenantId, deliveryId, courier, DeliveryRefusalReason.NotAvailableNow, Ct),
            _kit.LeaveAsync(courier, deliveryId, "second-press")).WaitAsync(Deadline, Ct);
        var button = await _kit.Orders("button").MarkOnTheWayAsync(_kit.TenantId, orderId, Ct).WaitAsync(Deadline, Ct);
        _kit.TrendyolGo.Release();

        Assert.All(others, outcome => Assert.Equal(DeliveryOutcome.Busy, outcome));
        Assert.Equal(OrderActionResult.AnotherStepRunningKey, button.MessageKey);
        Assert.Equal(DeliveryOutcome.Done, await leaving.WaitAsync(Deadline, Ct));
        Assert.Equal(DeliveryStatus.OnTheWay, (await _kit.ReadDeliveryAsync(deliveryId)).Status);
        Assert.Equal(["left"], _kit.TrendyolGo.CallsFor(orderId));
        Assert.Equal(["Assigned by Restaurant user", "Departed by Courier courier"], await _kit.HistoryAsync(deliveryId));
    }

    /// <summary>
    /// Four packages leave in four simultaneous requests, twice each, and the restaurant presses its own button too: one
    /// platform call and one departure per package, all in one trip. Then all four are delivered at once: the trip ends
    /// exactly when the last one does, and nobody deadlocks.
    /// </summary>
    [Fact]
    public async Task PackagesLeavingAndArrivingTogether_ShareOneTrip_ThatEndsWithTheLastOne()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var courier = await _kit.CourierAsync();
            var orders = new List<Guid>();
            var deliveries = new List<Guid>();
            for (var i = 0; i < 4; i++)
            {
                orders.Add(await _kit.OrderAsync(i % 2 == 0 ? FoodPlatform.TrendyolYemek : FoodPlatform.Yemeksepeti));
                deliveries.Add(await _kit.AssignAsync(courier, orders[i]));
            }

            await RaceAsync(12, async i =>
            {
                if (i < 8)
                    return await _kit.LeaveAsync(courier, deliveries[i % 4], $"phone-{i}");
                await _kit.Orders($"button-{i}").MarkOnTheWayAsync(_kit.TenantId, orders[i % 4], Ct);
                return DeliveryOutcome.Done;
            });

            var trip = Assert.Single(await _kit.TripsAsync(courier));
            Assert.Null(trip.EndedAt);
            foreach (var (orderId, deliveryId) in orders.Zip(deliveries))
            {
                var delivery = await _kit.ReadDeliveryAsync(deliveryId);
                Assert.Equal((DeliveryStatus.OnTheWay, trip.Id), (delivery.Status, delivery.TripId!.Value));
                Assert.Single(await _kit.HistoryAsync(deliveryId), line => line.StartsWith("Departed", StringComparison.Ordinal));
                var order = await _kit.ReadOrderAsync(orderId);
                Assert.Equal(OrderStatus.OnTheWay, order.InternalStatus);
                Assert.Equal(["left"], _kit.Platform(order.Platform).CallsFor(orderId));
            }

            var ended = await RaceAsync(4, i => i == 3
                ? _kit.Deliveries("phone-3").ReportUndeliveredAsync(_kit.TenantId, deliveries[3], UndeliveredReason.CustomerDeclined, DeliveryActor.Courier(courier), Ct)
                : _kit.Deliveries($"phone-{i}").CompleteAsync(_kit.TenantId, deliveries[i], null, DeliveryActor.Courier(courier), Ct));

            Assert.All(ended, outcome => Assert.Equal(DeliveryOutcome.Done, outcome));
            Assert.NotNull(Assert.Single(await _kit.TripsAsync(courier)).EndedAt);
        }
    }

    /// <summary>
    /// WAS-428: two couriers finish their last package at the same moment. The first one's transaction is held open after all its
    /// writes, and the second one's still ends: it never waits for another courier's packages, so the two can never wait for
    /// each other.
    /// </summary>
    [Fact]
    public async Task TheEndOfOneCouriersTrip_NeverWaitsForAnotherCouriers()
    {
        var (first, second) = (await _kit.CourierAsync("Emre Örnek"), await _kit.CourierAsync("Ayşe Örnek"));
        var (firstOrder, firstDelivery) = await OnTheRoadAsync(first);
        var (_, secondDelivery) = await OnTheRoadAsync(second);

        await using var holder = Database.Open("Holder");
        await using var tx = await holder.Database.BeginTransactionAsync(Ct);
        await DeliveryRecords.LockOrderAsync(holder, firstOrder, Ct);
        await DeliveryRecords.BringBackAsync(
            holder, await _kit.ReadDeliveryAsync(firstDelivery), UndeliveredReason.CustomerUnreachable, DeliveryActor.Courier(first), DateTime.UtcNow, Ct);

        var outcome = await _kit.Deliveries("phone")
            .ReportUndeliveredAsync(_kit.TenantId, secondDelivery, UndeliveredReason.CustomerUnreachable, DeliveryActor.Courier(second), Ct)
            .WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Equal(DeliveryOutcome.Done, outcome);
        Assert.NotNull(Assert.Single(await _kit.TripsAsync(second)).EndedAt);

        await tx.CommitAsync(Ct);
        Assert.NotNull(Assert.Single(await _kit.TripsAsync(first)).EndedAt);
    }

    /// <summary>Free races of eight couriers who hand over their last package together: every trip ends and nobody deadlocks.</summary>
    [Fact]
    public async Task EightCouriersFinishingTogether_AllEndTheirTrips()
    {
        var couriers = await CouriersAsync(8);
        for (var round = 0; round < Rounds; round++)
        {
            var deliveries = new Guid[couriers.Length];
            for (var i = 0; i < couriers.Length; i++)
                (_, deliveries[i]) = await OnTheRoadAsync(couriers[i]);

            var outcomes = await RaceAsync(couriers.Length, i => i % 2 == 0
                ? _kit.Deliveries($"phone-{i}").CompleteAsync(_kit.TenantId, deliveries[i], null, DeliveryActor.Courier(couriers[i]), Ct)
                : _kit.Deliveries($"phone-{i}").ReportUndeliveredAsync(
                    _kit.TenantId, deliveries[i], UndeliveredReason.CustomerDeclined, DeliveryActor.Courier(couriers[i]), Ct));

            Assert.All(outcomes, outcome => Assert.Equal(DeliveryOutcome.Done, outcome));
            foreach (var courier in couriers)
                Assert.All(await _kit.TripsAsync(courier), trip => Assert.NotNull(trip.EndedAt));
        }
    }

    private async Task<(Guid OrderId, Guid DeliveryId)> OnTheRoadAsync(Guid courier)
    {
        var orderId = await _kit.OrderAsync();
        var deliveryId = await _kit.AssignAsync(courier, orderId);
        Assert.Equal(DeliveryOutcome.Done, await _kit.LeaveAsync(courier, deliveryId));
        return (orderId, deliveryId);
    }

    /// <summary>
    /// The courier reports the package undelivered while the Worker closes the overdue order: the Worker waits for the
    /// order, sees the report, and leaves the order open.
    /// </summary>
    [Fact]
    public async Task AnUndeliveredReport_StopsTheClosingThatIsAlreadyWaitingForTheOrder()
    {
        var courier = await _kit.CourierAsync();
        var (orderId, deliveryId) = await OverdueAsync(courier);
        await using var phone = Database.Open("Holder");
        await using var tx = await phone.Database.BeginTransactionAsync(Ct);
        await phone.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.ChangeVersion, o => o.ChangeVersion + 1), Ct);
        await DeliveryRecords.BringBackAsync(
            phone, await _kit.ReadDeliveryAsync(deliveryId), UndeliveredReason.CustomerUnreachable, DeliveryActor.Courier(courier), DateTime.UtcNow, Ct);

        var closing = _kit.CloseDueAsync("Waiter");
        await WaitUntilBlockedAsync(closing);
        await tx.CommitAsync(Ct);

        Assert.Equal(0, await closing.WaitAsync(Deadline, Ct));
        Assert.Equal(OrderStatus.OnTheWay, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(DeliveryStatus.Undelivered, (await _kit.ReadDeliveryAsync(deliveryId)).Status);
    }

    /// <summary>Free races of the same two, and of a "delivered": the order and its delivery always end the same way.</summary>
    [Fact]
    public async Task TheCourierRacingTheWorkersClosing_LeavesOneOutcome()
    {
        var courier = await _kit.CourierAsync();
        for (var round = 0; round < Rounds * 2; round++)
        {
            var (orderId, deliveryId) = await OverdueAsync(courier);
            var undelivered = round % 2 == 0;
            var phone = _kit.Deliveries("phone");

            var outcomes = await RaceAsync(3, async i =>
            {
                if (i > 0)
                    return await _kit.CloseDueAsync($"worker-{i}") > 0 ? DeliveryOutcome.Done : DeliveryOutcome.InvalidStatus;
                return undelivered
                    ? await phone.ReportUndeliveredAsync(_kit.TenantId, deliveryId, UndeliveredReason.AddressNotFound, DeliveryActor.Courier(courier), Ct)
                    : await phone.CompleteAsync(_kit.TenantId, deliveryId, null, DeliveryActor.Courier(courier), Ct);
            });

            var order = await _kit.ReadOrderAsync(orderId);
            var delivery = await _kit.ReadDeliveryAsync(deliveryId);
            if (undelivered && outcomes[0] == DeliveryOutcome.Done)
                Assert.Equal((OrderStatus.OnTheWay, DeliveryStatus.Undelivered), (order.InternalStatus, delivery.Status));
            else
                Assert.Equal((OrderStatus.Delivered, DeliveryStatus.Delivered), (order.InternalStatus, delivery.Status));
            Assert.Single(await _kit.HistoryAsync(deliveryId), line => line.StartsWith("Delivered", StringComparison.Ordinal) || line.StartsWith("Undelivered", StringComparison.Ordinal));
            await using var db = await _kit.OpenAsync();
            await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.Cancelled), Ct);
        }
    }

    /// <summary>Two people decide about one undelivered order at once: it is closed or given again, never both.</summary>
    [Fact]
    public async Task ClosingAndGivingAgainAtOnce_HaveOneWinner()
    {
        var courier = await _kit.CourierAsync();
        for (var round = 0; round < Rounds; round++)
        {
            var (orderId, _) = await _kit.CameBackAsync(courier, FoodPlatform.TrendyolYemek);

            var outcomes = await RaceAsync(4, async i => i % 2 == 0
                ? await _kit.Deliveries($"closer-{i}").CloseUndeliveredAsync(_kit.TenantId, orderId, _kit.UserId, Ct)
                : Assert.Single(await _kit.Deliveries($"giver-{i}").AssignAsync(_kit.TenantId, courier, [orderId], _kit.UserId, Ct)).Outcome);

            Assert.Single(outcomes, DeliveryOutcome.Done);
            await using var db = await _kit.OpenAsync();
            var open = await db.Deliveries.CountAsync(d => d.OrderId == orderId && d.Status == DeliveryStatus.Assigned, Ct);
            Assert.Equal(open == 0 ? OrderStatus.Failed : OrderStatus.OnTheWay, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        }
    }

    /// <summary>The indexes and checks refuse what the services never write, whoever writes it.</summary>
    [Fact]
    public async Task TheDatabaseItself_RefusesASecondOpenDeliveryAndASecondOpenTrip()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync();
        await _kit.AssignAsync(courier, orderId);
        var free = await _kit.OrderAsync();

        await AssertRefusedAsync(DeliverySchemaNames.OpenDelivery, db => db.Deliveries.Add(NewDelivery(orderId, courier, 2, DeliveryStatus.Assigned)));
        await AssertRefusedAsync(DeliverySchemaNames.Attempt, db => db.Deliveries.Add(NewDelivery(orderId, courier, 1, DeliveryStatus.Withdrawn)));
        await AssertRefusedAsync(DeliverySchemaNames.Trip, db => db.Deliveries.Add(NewDelivery(free, courier, 1, DeliveryStatus.OnTheWay)));
        await AssertRefusedAsync(DeliverySchemaNames.Reasons, db => db.Deliveries.Add(NewDelivery(orderId, courier, 2, DeliveryStatus.Undelivered)));
        await AssertRefusedAsync(DeliverySchemaNames.OpenTrip, db => db.DeliveryTrips.AddRange(
            new DeliveryTrip { CourierId = courier, StartedAt = DateTime.UtcNow }, new DeliveryTrip { CourierId = courier, StartedAt = DateTime.UtcNow }));
    }

    private static class DeliverySchemaNames
    {
        public const string OpenDelivery = "IX_Deliveries_OrderId_Open";
        public const string Attempt = "IX_Deliveries_OrderId_Attempt";
        public const string OpenTrip = "IX_DeliveryTrips_CourierId_Open";
        public const string Trip = "CK_Deliveries_Trip";
        public const string Reasons = "CK_Deliveries_Reasons";
    }

    private static Delivery NewDelivery(Guid orderId, Guid courier, int attempt, DeliveryStatus status) =>
        new() { OrderId = orderId, CourierId = courier, Attempt = attempt, Status = status, AssignedAt = DateTime.UtcNow };

    private async Task AssertRefusedAsync(string constraint, Action<TenantDbContext> write)
    {
        await using var db = await _kit.OpenAsync();
        write(db);
        var refused = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        Assert.Contains(constraint, Assert.IsType<SqlException>(refused.InnerException).Message, StringComparison.Ordinal);
    }

    /// <summary>A Yemeksepeti package that left two hours ago and that nobody completed.</summary>
    private async Task<(Guid OrderId, Guid DeliveryId)> OverdueAsync(Guid courier)
    {
        var orderId = await _kit.OrderAsync(FoodPlatform.Yemeksepeti);
        var deliveryId = await _kit.AssignAsync(courier, orderId);
        Assert.Equal(DeliveryOutcome.Done, await _kit.LeaveAsync(courier, deliveryId));
        var left = DateTime.UtcNow.AddHours(-2);
        await using var db = await _kit.OpenAsync();
        await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.UpdatedAt, left), Ct);
        await db.Deliveries.Where(d => d.Id == deliveryId).ExecuteUpdateAsync(s => s.SetProperty(d => d.DepartedAt, left), Ct);
        return (orderId, deliveryId);
    }

    private async Task<Guid[]> CouriersAsync(int count)
    {
        var couriers = new Guid[count];
        for (var i = 0; i < count; i++)
            couriers[i] = await _kit.CourierAsync($"Kurye {i + 1}");
        return couriers;
    }

    /// <summary>Starts every caller at the same moment from its own thread and waits for all of them.</summary>
    private static async Task<DeliveryOutcome[]> RaceAsync(int callers, Func<int, Task<DeliveryOutcome>> call)
    {
        using var start = new Barrier(callers);
        return await Task.WhenAll(Enumerable.Range(0, callers).Select(i => Task.Factory.StartNew(
            async () =>
            {
                start.SignalAndWait(Ct);
                return await call(i);
            }, Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap())).WaitAsync(TimeSpan.FromMinutes(1), Ct);
    }

    /// <summary>Returns when SQL Server reports the "Waiter" instance blocked by the "Holder" instance's transaction.</summary>
    private async Task WaitUntilBlockedAsync(Task waiter)
    {
        await using var inspector = Database.Open("Inspector");
        var until = DateTime.UtcNow + Deadline;
        while (DateTime.UtcNow < until)
        {
            Assert.False(waiter.IsCompleted, "The waiting caller finished while the other transaction was still open.");
            var blocked = await inspector.Database
                .SqlQuery<int>($"""
                    SELECT COUNT(*) AS [Value] FROM sys.dm_exec_requests r
                    JOIN sys.dm_exec_sessions waiter ON waiter.session_id = r.session_id
                    JOIN sys.dm_exec_sessions holder ON holder.session_id = r.blocking_session_id
                    WHERE waiter.program_name = 'Wasla.ConcurrencyTests.Waiter'
                      AND holder.program_name = 'Wasla.ConcurrencyTests.Holder'
                    """)
                .SingleAsync(Ct);
            if (blocked > 0)
                return;
            await Task.Delay(25, Ct);
        }

        Assert.Fail("The waiting caller was never blocked by the other transaction.");
    }
}
