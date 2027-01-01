using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Realtime;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-341 on a real SQL Server: a Print Bridge claim and the order's end (a cancellation, a delivery with or without a
/// recorded time, a failure) crossing each other. Whichever way they cross, a waiting receipt ends either claimed (it
/// prints) or cancelled (it does not), never both, and no two devices claim it. The end here is the write every path that
/// ends an order makes, in its own transaction on its own connection pool: the status, its time and the change time. Each device has its own pool, as separate Print Bridge
/// requests reaching Wasla.Web or Wasla.Api would.
/// </summary>
public sealed class CancelledOrderReceiptRaceSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string OrderEndedKey = "PrintBridge.JobOrderEnded";
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The ways an order ends: its status, and whether the write records the time.</summary>
    public static TheoryData<OrderStatus, bool> Ends => new()
    {
        { OrderStatus.Cancelled, true },
        { OrderStatus.Delivered, true },
        { OrderStatus.Delivered, false },
        { OrderStatus.Failed, false }
    };

    /// <summary>
    /// The end has written the order but not committed yet. The claim has to wait for it, so it cannot print a
    /// receipt whose order is about to be over, and once the end commits the receipt is cancelled.
    /// </summary>
    [Theory]
    [MemberData(nameof(Ends))]
    public async Task AClaimDuringAnUncommittedEnd_WaitsForIt_AndDoesNotPrint(OrderStatus status, bool timeKnown)
    {
        var (orderId, jobId) = await SeedWaitingReceiptAsync();
        await using var ending = database.Open("Ending");
        await using var tx = await ending.Database.BeginTransactionAsync(Ct);
        await EndAsync(ending, orderId, status, timeKnown);

        var claim = Bridge("PrintBridge").TryMarkPrintingAsync(Tenant, jobId, "Kitchen", null, Ct);
        await WaitUntilBlockedAsync(claim, waiter: "PrintBridge", holder: "Ending");

        await tx.CommitAsync(Ct);
        var result = await claim.WaitAsync(Deadline, Ct);

        Assert.Equal(new PrintJobClaimResponse(PrintJobClaimResult.Skipped, OrderEndedKey), result);
        var job = await ReadJobAsync(jobId);
        Assert.Equal(PrintJobStatus.Cancelled, job.Status);
        Assert.Null(job.LockedBy);
    }

    [Theory]
    [MemberData(nameof(Ends))]
    public async Task AClaimDuringAnEndThatIsRolledBack_Prints(OrderStatus status, bool timeKnown)
    {
        var (orderId, jobId) = await SeedWaitingReceiptAsync();
        await using var ending = database.Open("Ending");
        await using var tx = await ending.Database.BeginTransactionAsync(Ct);
        await EndAsync(ending, orderId, status, timeKnown);

        var claim = Bridge("PrintBridge").TryMarkPrintingAsync(Tenant, jobId, "Kitchen", null, Ct);
        await WaitUntilBlockedAsync(claim, waiter: "PrintBridge", holder: "Ending");

        await tx.RollbackAsync(Ct);
        var result = await claim.WaitAsync(Deadline, Ct);

        Assert.Equal(PrintJobClaimResult.Claimed, result.Result);
        Assert.Equal(PrintJobStatus.Printing, (await ReadJobAsync(jobId)).Status);
    }

    /// <summary>
    /// A claim that committed before the end stands: the receipt is already on its way to the printer, and the device's
    /// report finishes it. The end never turns a claimed receipt into a cancelled one.
    /// </summary>
    [Theory]
    [MemberData(nameof(Ends))]
    public async Task AClaimThatCommittedFirst_IsPrinted_AndTheLaterEndLeavesItAlone(OrderStatus status, bool timeKnown)
    {
        var (orderId, jobId) = await SeedWaitingReceiptAsync();

        Assert.Equal(PrintJobClaimResult.Claimed, (await Bridge("PrintBridge").TryMarkPrintingAsync(Tenant, jobId, "Kitchen", null, Ct)).Result);
        await using (var ending = database.Open("Ending"))
        {
            await using var tx = await ending.Database.BeginTransactionAsync(Ct);
            await EndAsync(ending, orderId, status, timeKnown);
            await tx.CommitAsync(Ct);
        }

        Assert.Equal(
            new PrintJobClaimResponse(PrintJobClaimResult.Skipped, "PrintBridge.JobNotPending"),
            await Bridge("OtherDevice").TryMarkPrintingAsync(Tenant, jobId, "Bar", null, Ct));
        Assert.Equal(PrintJobClaimResult.Claimed, (await Bridge("PrintBridge").TryMarkPrintedAsync(Tenant, jobId, Ct)).Result);
        Assert.Equal(PrintJobStatus.Printed, (await ReadJobAsync(jobId)).Status);
    }

    /// <summary>
    /// For many receipts at once, the order's end and claims from two devices start together. The interleaving is
    /// up to the server; every receipt must still end in exactly one of the two outcomes.
    /// </summary>
    [Theory]
    [MemberData(nameof(Ends))]
    public async Task EndsAndClaimsFromTwoDevicesAtOnce_EachReceiptIsPrintedOrCancelled_NeverBoth(OrderStatus status, bool timeKnown)
    {
        const int receipts = 24;
        var seeded = new List<(Guid OrderId, Guid JobId)>();
        for (var i = 0; i < receipts; i++)
            seeded.Add(await SeedWaitingReceiptAsync());

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var races = seeded.Select(receipt => RaceAsync(receipt.OrderId, receipt.JobId, status, timeKnown, start.Task)).ToList();
        start.SetResult();
        var outcomes = await Task.WhenAll(races).WaitAsync(Deadline, Ct);

        foreach (var (orderId, jobId, claims) in outcomes)
        {
            var job = await ReadJobAsync(jobId);
            var claimed = claims.Count(c => c.Result == PrintJobClaimResult.Claimed);
            var stopped = claims.Count(c => c.MessageKey == OrderEndedKey);
            Assert.Equal(status, await OrderStatusAsync(orderId));

            if (job.Status == PrintJobStatus.Printing)
            {
                Assert.Equal((1, 0), (claimed, stopped));
                // The device that claimed it finishes it; it stays printed.
                Assert.Equal(PrintJobClaimResult.Claimed, (await Bridge("DeviceA").TryMarkPrintedAsync(Tenant, jobId, Ct)).Result);
                Assert.Equal(PrintJobStatus.Printed, (await ReadJobAsync(jobId)).Status);
            }
            else
            {
                Assert.Equal(PrintJobStatus.Cancelled, job.Status);
                Assert.Equal((0, 1), (claimed, stopped));
                Assert.Null(job.LockedBy);
                // A late report from any device changes nothing.
                Assert.Equal(PrintJobClaimResult.Skipped, (await Bridge("DeviceA").TryMarkPrintedAsync(Tenant, jobId, Ct)).Result);
                Assert.Equal(PrintJobStatus.Cancelled, (await ReadJobAsync(jobId)).Status);
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"WAS-341 race ({status}): {outcomes.Count(o => o.Claims.Any(c => c.Result == PrintJobClaimResult.Claimed))} printed, " +
            $"{outcomes.Count(o => o.Claims.Any(c => c.MessageKey == OrderEndedKey))} cancelled of {receipts}.");
    }

    private async Task<(Guid OrderId, Guid JobId, PrintJobClaimResponse[] Claims)> RaceAsync(Guid orderId, Guid jobId, OrderStatus status, bool timeKnown, Task start)
    {
        await start;
        var end = Task.Run(async () =>
        {
            await using var db = database.Open("Ending");
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            await EndAsync(db, orderId, status, timeKnown);
            await tx.CommitAsync(Ct);
        }, Ct);
        var deviceA = Task.Run(() => Bridge("DeviceA").TryMarkPrintingAsync(Tenant, jobId, "Kitchen", Guid.NewGuid(), Ct), Ct);
        var deviceB = Task.Run(() => Bridge("DeviceB").TryMarkPrintingAsync(Tenant, jobId, "Bar", Guid.NewGuid(), Ct), Ct);
        await Task.WhenAll(end, deviceA, deviceB);
        return (orderId, jobId, [await deviceA, await deviceB]);
    }

    private PrintBridgeJobService Bridge(string instance) =>
        new(database.Instance(instance), NullTenantChangeNotifier.Instance, NullLogger<PrintBridgeJobService>.Instance);

    /// <summary>The order's write when it ends: status, the time when it is recorded, change time and change version.</summary>
    private static Task<int> EndAsync(TenantDbContext db, Guid orderId, OrderStatus status, bool timeKnown)
    {
        var nowUtc = DateTime.UtcNow;
        DateTime? deliveredAt = timeKnown && status == OrderStatus.Delivered ? nowUtc : null;
        DateTime? cancelledAt = timeKnown && status == OrderStatus.Cancelled ? nowUtc : null;
        return db.Orders
            .Where(o => o.Id == orderId && o.InternalStatus != status)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.InternalStatus, status)
                .SetProperty(o => o.DeliveredAt, deliveredAt)
                .SetProperty(o => o.CancelledAt, cancelledAt)
                .SetProperty(o => o.UpdatedAt, nowUtc)
                .SetProperty(o => o.ChangeVersion, o => o.ChangeVersion + 1), Ct);
    }

    /// <summary>An accepted order whose automatic receipt is waiting for Print Bridge.</summary>
    private async Task<(Guid OrderId, Guid JobId)> SeedWaitingReceiptAsync()
    {
        var orderId = Guid.NewGuid();
        await using (var db = database.Open("Setup"))
        {
            db.Orders.Add(PrintServices.Order(orderId, Tenant, $"WAS341-{orderId:N}"));
            await db.SaveChangesAsync(Ct);
        }

        var receipts = new ReceiptPrintJobService(
            database.Instance("Web"),
            new DefaultReceiptTemplates(),
            NullTenantChangeNotifier.Instance,
            NullLogger<ReceiptPrintJobService>.Instance);
        Assert.True(await receipts.TryCreateAutomaticFirstReceiptJobAsync(Tenant, orderId, 1, "Race Restaurant", Ct));

        await using var read = database.Open();
        var jobId = await read.PrintJobs.Where(j => j.OrderId == orderId).Select(j => j.Id).SingleAsync(Ct);
        return (orderId, jobId);
    }

    private async Task<PrintJob> ReadJobAsync(Guid jobId)
    {
        await using var db = database.Open();
        return await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == jobId, Ct);
    }

    private async Task<OrderStatus> OrderStatusAsync(Guid orderId)
    {
        await using var db = database.Open();
        return await db.Orders.Where(o => o.Id == orderId).Select(o => o.InternalStatus).SingleAsync(Ct);
    }

    /// <summary>Waits until the server reports a request of <paramref name="waiter"/> blocked by <paramref name="holder"/>.</summary>
    private async Task WaitUntilBlockedAsync(Task request, string waiter, string holder)
    {
        await using var inspector = database.Open("Inspector");
        var waiterName = "Wasla.ConcurrencyTests." + waiter;
        var holderName = "Wasla.ConcurrencyTests." + holder;
        var until = DateTime.UtcNow + Deadline;
        while (DateTime.UtcNow < until)
        {
            Assert.False(request.IsCompleted, "The claim finished while the order's end was still uncommitted.");
            var blocked = await inspector.Database
                .SqlQuery<int>($"""
                    SELECT COUNT(*) AS [Value] FROM sys.dm_exec_requests r
                    JOIN sys.dm_exec_sessions w ON w.session_id = r.session_id
                    JOIN sys.dm_exec_sessions h ON h.session_id = r.blocking_session_id
                    WHERE w.program_name = {waiterName} AND h.program_name = {holderName}
                    """)
                .SingleAsync(Ct);
            if (blocked > 0)
                return;
            await Task.Delay(25, Ct);
        }

        Assert.Fail("The claim was never blocked by the uncommitted end of the order.");
    }
}
