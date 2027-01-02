using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Deliveries;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Deliveries;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Couriers;

/// <summary>
/// WAS-428 under real simultaneous calls on SQL Server: one operation number sent several times at once, an undo against the
/// Worker, two Workers, and processes that stop in the middle. Every caller has its own services, contexts and connection
/// pool, as separate processes would. They run in both read modes a tenant database can have. The phone's list is read here
/// too, because SQLite does not show what SQL Server makes of it.
/// </summary>
public sealed class CourierStepConcurrencySqlServerTests(SqlServerTenantDatabase database) : CourierStepConcurrencyTests(database, rowVersioning: false);

/// <inheritdoc cref="CourierStepConcurrencySqlServerTests"/>
public sealed class CourierStepConcurrencyRowVersioningSqlServerTests(SqlServerTenantDatabase database) : CourierStepConcurrencyTests(database, rowVersioning: true);

/// <inheritdoc cref="CourierStepConcurrencySqlServerTests"/>
public abstract class CourierStepConcurrencyTests(SqlServerTenantDatabase database, bool rowVersioning) : IClassFixture<SqlServerTenantDatabase>, IAsyncLifetime
{
    private const int Callers = 6;
    private const int Rounds = 4;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    /// <summary>The Worker's clock is ahead of the phone's server, so an undo and the end of the wait really meet.</summary>
    private static readonly TimeSpan Ahead = CourierLimits.UndoTime + TimeSpan.FromSeconds(1);

    private readonly DeliveryTestKit _kit = new(database.Instance("inspector"), database.Instance);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var db = database.Open("Setup");
        await db.Database.ExecuteSqlRawAsync(
            $"IF (SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID()) <> {(rowVersioning ? 1 : 0)} " +
            $"ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT {(rowVersioning ? "ON" : "OFF")} WITH ROLLBACK IMMEDIATE;", Ct);
        // The tests of a class share the database; a report one of them left waiting is not the next one's.
        await db.CourierOperations.ExecuteDeleteAsync(Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// One number, six requests at once, for every step: one effect, and everybody gets the same answer. Each request of a
    /// report says another time since the press, as the repeats of a phone do.
    /// </summary>
    [Fact]
    public async Task OneNumberSentSixTimesAtOnce_CountsOnce()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var courier = await _kit.CourierAsync();
            var refused = await _kit.AssignAsync(courier, await _kit.OrderAsync());
            var orderId = await _kit.OrderAsync();
            var package = await _kit.AssignAsync(courier, orderId);
            var (refuse, leave, report, undo, last) = (_kit.Step(courier), _kit.Step(courier), _kit.Step(courier), _kit.Step(courier), _kit.Step(courier));

            await AcceptedOnceAsync(i => _kit.Steps($"phone-{i}").RefuseAsync(refuse, refused, DeliveryRefusalReason.VehicleProblem, Ct));
            var trips = await AcceptedOnceAsync(i => _kit.Steps($"phone-{i}").StartTripAsync(leave, [package], Ct));
            Assert.All(trips, t => Assert.Equal([new PackageDeparture(package, DeliveryOutcome.Done)], t.Packages));
            var reports = await AcceptedOnceAsync(i => _kit.Steps($"phone-{i}").ReportUndeliveredAsync(report with { PressedAgo = TimeSpan.FromMilliseconds(i) }, package, UndeliveredReason.CustomerUnreachable, Ct));
            Assert.Single(reports.Select(r => r.UndoUntilUtc).Distinct());
            await AcceptedOnceAsync(i => _kit.Steps($"phone-{i}").UndoAsync(undo, package, report.OperationId, Ct));
            await AcceptedOnceAsync(i => _kit.Steps($"phone-{i}").DeliverAsync(last with { PressedAgo = TimeSpan.FromMilliseconds(i) }, package, DeliveryRecipient.Customer, Ct));

            Assert.Equal(5, (await _kit.OperationsAsync(courier)).Count);
            Assert.Equal(["Assigned by Restaurant user", "Refused by Courier courier"], await _kit.HistoryAsync(refused));
            Assert.Equal(["Assigned by Restaurant user", "Departed by Courier courier"], await _kit.HistoryAsync(package));
            Assert.Equal(["left"], _kit.TrendyolGo.CallsFor(orderId));
        }
    }

    /// <summary>The phone gave up waiting for the platform and sends the trip again: the second request waits for the first one's answer.</summary>
    [Fact]
    public async Task ATripSentAgainWhileItRuns_WaitsForTheFirstAnswer()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync();
        var package = await _kit.AssignAsync(courier, orderId);
        var step = _kit.Step(courier);
        var arrived = _kit.TrendyolGo.Hold();

        // The first request is gone by the time the platform answers.
        using var hungUp = new CancellationTokenSource();
        var first = _kit.Steps("phone-1").StartTripAsync(step, [package], hungUp.Token);
        await arrived.WaitAsync(Deadline, Ct);
        await hungUp.CancelAsync();
        var second = _kit.Steps("phone-2").StartTripAsync(step, [package], Ct);
        await WaitUntilItWaitsForTheLockAsync(second);
        _kit.TrendyolGo.Release();

        var answers = await Task.WhenAll(first, second).WaitAsync(Deadline, Ct);
        Assert.All(answers, a => Assert.Equal([new PackageDeparture(package, DeliveryOutcome.Done)], a.Packages));
        Assert.Equal(["left"], _kit.TrendyolGo.CallsFor(orderId));
        Assert.Single(await _kit.OperationsAsync(courier));
    }

    /// <summary>
    /// The undo and two Workers meet at the end of the ten seconds. Either the courier took it back and nobody was told, or
    /// it was too late and the platform was told once. Never both, never neither.
    /// </summary>
    [Fact]
    public async Task AnUndoAgainstTwoWorkers_HasOneWinner()
    {
        var courier = await _kit.CourierAsync();
        for (var round = 0; round < Rounds * 4; round++)
        {
            var (orderId, package) = await _kit.OnTheRoadAsync(courier);
            var report = _kit.Step(courier);
            await _kit.Steps().DeliverAsync(report, package, DeliveryRecipient.Customer, Ct);

            var undo = CourierStepOutcome.Busy;
            await RaceAsync(3, async i =>
            {
                if (i == 0)
                    undo = (await _kit.Steps("phone").UndoAsync(_kit.Step(courier), package, report.OperationId, Ct)).Outcome;
                else
                    await _kit.FinishReportsAsync($"worker-{i}", Ahead);
                return true;
            });
            // A Worker that met the other one looks again two seconds later.
            await _kit.FinishReportsAsync("worker-1", Ahead);

            var delivery = await _kit.ReadDeliveryAsync(package);
            if (undo == CourierStepOutcome.Accepted)
            {
                Assert.Equal(DeliveryStatus.OnTheWay, delivery.Status);
                Assert.Equal(["left"], _kit.TrendyolGo.CallsFor(orderId));
                await _kit.Steps().DeliverAsync(_kit.Step(courier), package, null, Ct);
                await _kit.FinishReportsAsync("worker-1", Ahead);
            }
            else
            {
                Assert.Equal((CourierStepOutcome.TooLate, DeliveryStatus.Delivered), (undo, delivery.Status));
            }

            Assert.Equal(["left", "delivered"], _kit.TrendyolGo.CallsFor(orderId));
            Assert.Single(await _kit.HistoryAsync(package), line => line.StartsWith("Delivered", StringComparison.Ordinal));
        }
    }

    /// <summary>Four Workers, and the restaurant's own button, find the same handover that is due: one record and one call.</summary>
    [Fact]
    public async Task FourWorkersAndTheRestaurant_TellThePlatformOnce()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var couriers = new List<Guid>();
            var packages = new List<(Guid OrderId, Guid DeliveryId)>();
            for (var i = 0; i < 4; i++)
            {
                couriers.Add(await _kit.CourierAsync());
                packages.Add(await _kit.OnTheRoadAsync(couriers[i]));
                await _kit.Steps().DeliverAsync(_kit.Step(couriers[i]), packages[i].DeliveryId, DeliveryRecipient.Customer, Ct);
            }

            await RaceAsync(5, async i =>
            {
                if (i == 4)
                    await _kit.Orders("button").MarkDeliveredAsync(_kit.TenantId, packages[0].OrderId, Ct);
                else
                    await _kit.FinishReportsAsync($"worker-{i}", Ahead);
                return true;
            });
            await _kit.FinishReportsAsync("worker-1", Ahead);

            for (var i = 0; i < 4; i++)
            {
                Assert.Equal(["left", "delivered"], _kit.TrendyolGo.CallsFor(packages[i].OrderId));
                Assert.Equal(OrderStatus.Delivered, (await _kit.ReadOrderAsync(packages[i].OrderId)).InternalStatus);
                Assert.Single(await _kit.HistoryAsync(packages[i].DeliveryId), line => line.StartsWith("Delivered", StringComparison.Ordinal));
                Assert.NotNull(Assert.Single(await _kit.TripsAsync(couriers[i])).EndedAt);
                Assert.Null(Assert.Single(await _kit.OperationsAsync(couriers[i])).DueAt);
            }
        }
    }

    /// <summary>
    /// A process looks which reports are due at the moment another one takes one of them. It waits for that one and holds
    /// nothing it needs; otherwise SQL Server would end one of the two.
    /// </summary>
    [Fact]
    public async Task LookingForDueReports_WhileAnotherProcessTakesOne_NeverDeadlocks()
    {
        var courier = await _kit.CourierAsync();
        var (orderId, package) = await _kit.OnTheRoadAsync(courier);
        await _kit.Steps().DeliverAsync(_kit.Step(courier), package, DeliveryRecipient.Customer, Ct);
        await using var other = database.Open("Holder");
        await using var tx = await other.Database.BeginTransactionAsync(Ct);
        var report = other.CourierOperations.Where(o => o.CourierId == courier);
        await report.ExecuteUpdateAsync(s => s.SetProperty(o => o.UpdatedAt, DateTime.UtcNow), Ct);

        var looking = _kit.FinishReportsAsync("worker-1", Ahead);
        await WaitUntilItWaitsForTheLockAsync(looking, "KEY");
        await report.ExecuteUpdateAsync(
            s => s.SetProperty(o => o.State, CourierOperationState.Undone).SetProperty(o => o.DueAt, (DateTime?)null), Ct);
        await tx.CommitAsync(Ct);

        Assert.Equal(0, await looking.WaitAsync(Deadline, Ct));
        Assert.Equal(DeliveryStatus.OnTheWay, (await _kit.ReadDeliveryAsync(package)).Status);
        Assert.Equal(["left"], _kit.TrendyolGo.CallsFor(orderId));
    }

    /// <summary>
    /// One phone sends several steps at once. One runs, one waits for it, and the third is told at once that the courier is
    /// busy, without a connection to the restaurant's database. A colleague's phone is not held up.
    /// </summary>
    [Fact]
    public async Task AThirdStepOfOneCourier_IsBusyAtOnce()
    {
        var (courier, colleague) = (await _kit.CourierAsync("Emre Örnek"), await _kit.CourierAsync("Okan Örnek"));
        var package = await _kit.AssignAsync(courier, await _kit.OrderAsync());
        var refused = await _kit.AssignAsync(courier, await _kit.OrderAsync());
        var colleagues = await _kit.AssignAsync(colleague, await _kit.OrderAsync());
        var turns = new CourierStepTurns();
        var arrived = _kit.TrendyolGo.Hold();

        var leaving = _kit.Steps(turns: turns).StartTripAsync(_kit.Step(courier), [package], Ct);
        await arrived.WaitAsync(Deadline, Ct);
        var waiting = _kit.Steps(turns: turns).RefuseAsync(_kit.Step(courier), refused, DeliveryRefusalReason.VehicleProblem, Ct);
        await WaitUntilItWaitsForTheLockAsync(waiting);

        var noDatabase = new StopsAfter(database.Instance("phone"), 0);
        var third = _kit.Step(courier);
        Assert.Equal(CourierStepOutcome.Busy, (await _kit.Steps(over: noDatabase, turns: turns).RefuseAsync(third, refused, DeliveryRefusalReason.VehicleProblem, Ct)).Outcome);
        Assert.Equal(CourierStepOutcome.Accepted, (await _kit.Steps(turns: turns).RefuseAsync(_kit.Step(colleague), colleagues, DeliveryRefusalReason.VehicleProblem, Ct)).Outcome);

        _kit.TrendyolGo.Release();
        Assert.All(await Task.WhenAll(leaving, waiting).WaitAsync(Deadline, Ct), answer => Assert.Equal(CourierStepOutcome.Accepted, answer.Outcome));
        // The places are free again, and "busy" was not kept as the number's answer.
        Assert.Equal(CourierStepOutcome.StateChanged, (await _kit.Steps(turns: turns).RefuseAsync(third, refused, DeliveryRefusalReason.VehicleProblem, Ct)).Outcome);
    }

    /// <summary>
    /// The Worker stops during the wait, and another one after it recorded the handover and before it told the platform. The
    /// next one goes on where it stopped: nothing is lost and nothing is told twice.
    /// </summary>
    [Fact]
    public async Task AWorkerThatStopsBeforeItTellsThePlatform_IsFollowedByOneThatTellsIt()
    {
        var courier = await _kit.CourierAsync();
        var (orderId, package) = await _kit.OnTheRoadAsync(courier);
        var reportedAt = _kit.Clock.UtcNow;
        await _kit.Steps().DeliverAsync(_kit.Step(courier), package, DeliveryRecipient.Customer, Ct);
        await _kit.FinishReportsAsync("worker-1", ahead: TimeSpan.FromSeconds(5));
        Assert.Equal(DeliveryStatus.OnTheWay, (await _kit.ReadDeliveryAsync(package)).Status);

        // It opens the database to look what is due and to record the handover, and is gone before the order's step.
        await Assert.ThrowsAsync<StoppedException>(() => _kit.FinishReportsAsync("worker-2", Ahead, new StopsAfter(database.Instance("worker-2"), 2)));
        Assert.Equal(DeliveryStatus.Delivered, (await _kit.ReadDeliveryAsync(package)).Status);
        Assert.Equal(OrderStatus.OnTheWay, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(["left"], _kit.TrendyolGo.CallsFor(orderId));
        // Nobody was asked yet, so the restaurant does not read that the platform refused it.
        Assert.Empty((await _kit.Screen().GetBoardAsync(_kit.TenantId, Ct))!.WaitingForPlatform);

        Assert.Equal(1, await _kit.FinishReportsAsync("worker-3", Ahead));
        Assert.Equal(OrderStatus.Delivered, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(["left", "delivered"], _kit.TrendyolGo.CallsFor(orderId));
        Assert.Equal(reportedAt, (await _kit.ReadDeliveryAsync(package)).DeliveredAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(0, await _kit.FinishReportsAsync("worker-3", Ahead));
    }

    /// <summary>
    /// The harder moment: the platform took the handover, and the Worker is gone before it saved that. The next one cannot
    /// know what the platform said and does not ask it again; the platform's own status then ends the order.
    /// </summary>
    [Fact]
    public async Task AWorkerThatStopsAfterThePlatformSaidYes_IsFollowedByNoSecondReport()
    {
        var courier = await _kit.CourierAsync();
        var (orderId, package) = await _kit.OnTheRoadAsync(courier);
        await _kit.Steps().DeliverAsync(_kit.Step(courier), package, DeliveryRecipient.Customer, Ct);
        var process = new StoppableProcess(database.Instance("worker-1"));
        var asked = _kit.TrendyolGo.Hold();

        var worker = _kit.FinishReportsAsync("worker-1", Ahead, process);
        await asked.WaitAsync(Deadline, Ct);
        process.Stop();
        _kit.TrendyolGo.Release();
        await Assert.ThrowsAsync<StoppedException>(() => worker.WaitAsync(Deadline, Ct));
        Assert.Equal(CourierOperationState.Recorded, Assert.Single(await _kit.OperationsAsync(courier)).State);

        // SQL Server gives up the stopped process's claim on the order a moment later.
        var until = DateTime.UtcNow + Deadline;
        while (await _kit.FinishReportsAsync("worker-2", Ahead) == 0)
        {
            Assert.True(DateTime.UtcNow < until, "The report was never finished.");
            await Task.Delay(25, Ct);
        }

        Assert.Equal(["left", "delivered"], _kit.TrendyolGo.CallsFor(orderId));
        Assert.Equal(DeliveryStatus.Delivered, (await _kit.ReadDeliveryAsync(package)).Status);
        Assert.Equal((OrderStatus.OnTheWay, OrderStatus.Delivered), ((await _kit.ReadOrderAsync(orderId)).InternalStatus, (await _kit.ReadOrderAsync(orderId)).ProviderCallTarget));
        await _kit.PlatformReportsAsync(orderId, OrderStatus.Delivered);
        Assert.Equal(OrderStatus.Delivered, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(0, await _kit.FinishReportsAsync("worker-2", Ahead));
        Assert.Equal(["left", "delivered"], _kit.TrendyolGo.CallsFor(orderId));
    }

    /// <summary>The process is gone after the package left and before it kept the answer. The same number gets it now, and the platform hears nothing new.</summary>
    [Fact]
    public async Task ATripWhoseAnswerWasNeverKept_IsAnsweredWithoutASecondCall()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync();
        var package = await _kit.AssignAsync(courier, orderId);
        var step = _kit.Step(courier);
        var process = new StoppableProcess(database.Instance("phone-1"));
        _kit.Notifier.OnNext(process.Stop);

        var stopped = await Record.ExceptionAsync(() => _kit.Steps("phone-1", process).StartTripAsync(step, [package], Ct));
        Assert.True(stopped is StoppedException or InvalidOperationException, $"The process did not stop: {stopped}");
        Assert.Equal(DeliveryStatus.OnTheWay, (await _kit.ReadDeliveryAsync(package)).Status);
        Assert.Empty(await _kit.OperationsAsync(courier));

        var answer = await _kit.Steps("after-the-restart").StartTripAsync(step, [package], Ct);

        Assert.Equal([new PackageDeparture(package, DeliveryOutcome.Done)], answer.Packages);
        Assert.Equal(step.OperationId, Assert.Single(await _kit.OperationsAsync(courier)).OperationId);
        Assert.Equal(["left"], _kit.TrendyolGo.CallsFor(orderId));
    }

    /// <summary>The phone's list as SQL Server reads it: every group of it, and for what has ended who ended it and when.</summary>
    [Fact]
    public async Task ThePhonesList_IsReadOnSqlServer()
    {
        var courier = await _kit.CourierAsync();
        var (_, delivered) = await _kit.OnTheRoadAsync(courier);
        var (undeliveredOrder, undelivered) = await _kit.OnTheRoadAsync(courier);
        var (_, reported) = await _kit.OnTheRoadAsync(courier);
        var given = await _kit.AssignAsync(courier, await _kit.OrderAsync());
        var refused = await _kit.AssignAsync(courier, await _kit.OrderAsync());
        await _kit.Steps().RefuseAsync(_kit.Step(courier), refused, DeliveryRefusalReason.VehicleProblem, Ct);
        await _kit.Steps().DeliverAsync(_kit.Step(courier), delivered, DeliveryRecipient.SecurityOrDoorman, Ct);
        await _kit.Steps().ReportUndeliveredAsync(_kit.Step(courier), undelivered, UndeliveredReason.AddressNotFound, Ct);
        await _kit.FinishReportsAsync(ahead: Ahead);
        // The restaurant closes the order that came back. That is not how the courier's delivery ended.
        Assert.Equal(DeliveryOutcome.Done, await _kit.Deliveries().CloseUndeliveredAsync(_kit.TenantId, undeliveredOrder, _kit.UserId, Ct));
        var report = _kit.Step(courier);
        await _kit.Steps().DeliverAsync(report, reported, null, Ct);

        var round = await _kit.PhoneReader().GetRoundAsync(_kit.Phone(courier), Ct);

        Assert.Equal([given, reported], round.Packages.Take(2).Select(p => p.Id));
        Assert.All(round.Packages.Take(2), p => Assert.Equal((null, "Deneme Sokağı 1"), (p.End, p.Customer!.Address.Text)));
        Assert.Equal(report.OperationId, round.Packages[1].Report!.OperationId);
        var ended = round.Packages.Skip(2).ToDictionary(p => p.Id);
        Assert.Equal(new[] { delivered, undelivered }.Order(), ended.Keys.Order());
        Assert.All(ended.Values, p => Assert.Equal((DeliveryActorKind.Courier, null), (p.End!.By, p.Customer)));
        Assert.Equal((await _kit.ReadDeliveryAsync(delivered)).DeliveredAt, ended[delivered].End!.AtUtc);
        Assert.Equal((DeliveryRecipient.SecurityOrDoorman, UndeliveredReason.AddressNotFound), (ended[delivered].End!.Recipient, ended[undelivered].End!.UndeliveredReason));

        var earlier = (await _kit.PhoneReader().FindPackageAsync(_kit.Phone(courier), refused, Ct))!;
        Assert.Equal((DeliveryStatus.Refused, DeliveryActorKind.Courier, DeliveryRefusalReason.VehicleProblem), (earlier.Status, earlier.End!.By, earlier.End.RefusalReason));
    }

    /// <summary>The indexes and the check refuse what the service never writes, whoever writes it.</summary>
    [Fact]
    public async Task TheDatabaseItself_RefusesANumberTwice_AndASecondWaitingReport()
    {
        var courier = await _kit.CourierAsync();
        var (_, package) = await _kit.OnTheRoadAsync(courier);
        await _kit.Steps().DeliverAsync(_kit.Step(courier), package, null, Ct);
        var stored = Assert.Single(await _kit.OperationsAsync(courier));

        await RefusedAsync("IX_CourierOperations_CourierId_OperationId", CourierOperationState.Finished, stored.OperationId, null);
        await RefusedAsync("IX_CourierOperations_DeliveryId_Waiting", CourierOperationState.Waiting, Guid.NewGuid(), DateTime.UtcNow);
        await RefusedAsync("CK_CourierOperations_Due", CourierOperationState.Finished, Guid.NewGuid(), DateTime.UtcNow);

        async Task RefusedAsync(string constraint, CourierOperationState state, Guid number, DateTime? dueAt)
        {
            await using var db = await _kit.OpenAsync();
            db.CourierOperations.Add(new() { CourierId = courier, OperationId = number, DeliveryId = package, State = state, DueAt = dueAt });
            var refused = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
            Assert.Contains(constraint, refused.InnerException!.Message, StringComparison.Ordinal);
        }
    }

    private static async Task<CourierStepResult[]> AcceptedOnceAsync(Func<int, Task<CourierStepResult>> step)
    {
        var answers = await RaceAsync(Callers, step);
        Assert.All(answers, a => Assert.Equal(CourierStepOutcome.Accepted, a.Outcome));
        return answers;
    }

    private static async Task<T[]> RaceAsync<T>(int callers, Func<int, Task<T>> call)
    {
        using var start = new Barrier(callers);
        return await Task.WhenAll(Enumerable.Range(0, callers).Select(i => Task.Factory.StartNew(
            async () =>
            {
                start.SignalAndWait(Ct);
                return await call(i);
            }, Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap())).WaitAsync(TimeSpan.FromMinutes(1), Ct);
    }

    private async Task WaitUntilItWaitsForTheLockAsync(Task waiter, string kind = "APPLICATION")
    {
        await using var inspector = database.Open("Inspector");
        var until = DateTime.UtcNow + Deadline;
        while (DateTime.UtcNow < until)
        {
            Assert.False(waiter.IsCompleted, "The second request was answered while the first one was still running.");
            if (await inspector.Database.SqlQuery<int>(
                    $"SELECT COUNT(*) AS [Value] FROM sys.dm_tran_locks WHERE resource_type = {kind} AND request_status = 'WAIT' AND resource_database_id = DB_ID()")
                .SingleAsync(Ct) > 0)
                return;
            await Task.Delay(25, Ct);
        }

        Assert.Fail("The second request never waited.");
    }

    private sealed class StoppedException : Exception;

    /// <summary>The databases of a process that is killed at a chosen moment: its sessions end, and it opens no more.</summary>
    private sealed class StoppableProcess(ITenantDbContextFactory inner) : ITenantDbContextFactory
    {
        private readonly ConcurrentQueue<SqlConnection> _sessions = new();
        private volatile bool _stopped;

        public async Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct)
        {
            if (_stopped)
                throw new StoppedException();
            var db = await inner.CreateAsync(tenantId, ct);
            _sessions.Enqueue((SqlConnection)db.Database.GetDbConnection());
            return db;
        }

        public void Stop()
        {
            _stopped = true;
            foreach (var session in _sessions)
            {
                SqlConnection.ClearPool(session);
                session.Dispose();
            }
        }
    }

    /// <summary>The databases of a process that is gone after it opened some of them.</summary>
    private sealed class StopsAfter(ITenantDbContextFactory inner, int opens) : ITenantDbContextFactory
    {
        private int _opened;

        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct) =>
            ++_opened > opens ? throw new StoppedException() : inner.CreateAsync(tenantId, ct);
    }
}
