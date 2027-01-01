using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Realtime;
using Wasla.Web.Models.Orders;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// A receipt that was still waiting when its order was delivered (or failed) is not printed when Print Bridge comes back,
/// under the rule of cancelled orders (<see cref="CancelledOrderReceiptTests"/>, WAS-341), and the screens say why without
/// calling the order cancelled. A receipt an operator asks for after the delivery prints. The races are covered on SQL
/// Server by <see cref="CancelledOrderReceiptRaceSqlServerTests"/>.
/// </summary>
public sealed class EndedOrderReceiptTests : IDisposable
{
    private const string Delivered = "PrintBridge.PrintJobStatusNotPrintedDelivered";
    private const string Cancelled = "PrintBridge.PrintJobStatusCancelled";
    private const string NotPrinted = "PrintBridge.PrintJobStatusNotPrinted";

    private readonly RecordingTenantDbFactory _tenants = new();
    private readonly RecordingTenantChangeNotifier _notifier = new();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly PrintServices _print;

    public EndedOrderReceiptTests()
    {
        _tenants.CreateTenantDatabase(_tenant);
        _print = new PrintServices(_tenants, _notifier);
    }

    public void Dispose() => _tenants.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// <c>DeliveredAt</c> is unknown for a delivery the Worker closed by itself or saw late, and a failed order has no time of
    /// its own: the order's last change counts then.
    /// </summary>
    [Theory]
    [InlineData(OrderStatus.Delivered, true, Delivered, "not-printed-delivered")]
    [InlineData(OrderStatus.Delivered, false, Delivered, "not-printed-delivered")]
    [InlineData(OrderStatus.Failed, false, NotPrinted, "not-printed")]
    public async Task AReceiptWaitingWhenItsOrderEnds_IsNotPrinted_AndEveryScreenSaysWhy(OrderStatus status, bool timeKnown, string labelKey, string outcome)
    {
        var (orderId, jobId) = await SeedWaitingReceiptAsync();
        await EndOrderAsync(orderId, status, DateTime.UtcNow, timeKnown);
        var before = _notifier.Sent.Count;

        var claim = await _print.Bridge.TryMarkPrintingAsync(_tenant, jobId, "Kitchen", Guid.NewGuid(), Ct);

        Assert.Equal(new PrintJobClaimResponse(PrintJobClaimResult.Skipped, "PrintBridge.JobOrderEnded"), claim);
        var job = await _print.ReadJobAsync(_tenant, jobId);
        Assert.Equal((PrintJobStatus.Cancelled, 2L, 0), (job.Status, job.StatusVersion, job.AttemptCount));
        Assert.Null(job.LockedBy);
        Assert.Equal([new PrintJobChanged(orderId, jobId, PrintJobStatus.Cancelled, 2)], _notifier.PrintJobChanges.Skip(before));
        Assert.Empty(await _print.Bridge.GetPendingJobsAsync(_tenant, 3, Ct));

        await AssertShownAsync(orderId, labelKey, outcome);
    }

    [Theory]
    [InlineData(OrderStatus.Delivered, true)]
    [InlineData(OrderStatus.Delivered, false)]
    [InlineData(OrderStatus.Failed, false)]
    public async Task AReceiptTheOperatorAsksForAfterTheEnd_IsPrinted(OrderStatus status, bool timeKnown)
    {
        var (orderId, waiting) = await SeedWaitingReceiptAsync();
        await EndOrderAsync(orderId, status, DateTime.UtcNow, timeKnown);
        await _print.Bridge.TryMarkPrintingAsync(_tenant, waiting, "Kitchen", null, Ct);

        Assert.Equal(ManualOrderPrintOutcome.Queued, (await _print.Manual.QueueReceiptPrintAsync(_tenant, orderId, "Test", Ct)).Outcome);
        var asked = (await _print.ReadJobsAsync(_tenant, orderId)).Single(j => j.Id != waiting).Id;

        Assert.Equal(PrintJobClaimResult.Claimed, (await _print.Bridge.TryMarkPrintingAsync(_tenant, asked, "Kitchen", null, Ct)).Result);
        Assert.Equal(PrintJobClaimResult.Claimed, (await _print.Bridge.TryMarkPrintedAsync(_tenant, asked, Ct)).Result);
        Assert.Equal(PrintJobStatus.Printed, (await _print.ReadJobAsync(_tenant, asked)).Status);

        var reprint = await _print.History.CreateReprintAsync(_tenant, asked, "Test", Ct);
        Assert.Equal(PrintJobClaimResult.Claimed, (await _print.Bridge.TryMarkPrintingAsync(_tenant, reprint.NewPrintJobId!.Value, "Kitchen", null, Ct)).Result);
    }

    /// <summary>
    /// The claim went through, its answer was lost and the order was delivered meanwhile (WAS-342): nothing was printed, the
    /// repeated claim is refused, and the lost-claim report cancels the receipt instead of failing it.
    /// </summary>
    [Fact]
    public async Task ALostClaimOfAReceiptWhoseOrderWasDeliveredMeanwhile_EndsNotPrinted_NotFailed()
    {
        var installation = Guid.NewGuid();
        var (orderId, jobId) = await SeedWaitingReceiptAsync();
        await _print.Bridge.TryMarkPrintingAsync(_tenant, jobId, "Kitchen", installation, Ct);
        await EndOrderAsync(orderId, OrderStatus.Delivered, DateTime.UtcNow, timeKnown: true);

        Assert.Equal(PrintJobClaimResult.Skipped, (await _print.Bridge.TryMarkPrintingAsync(_tenant, jobId, "Kitchen", installation, Ct)).Result);
        Assert.Equal(PrintJobStatus.Printing, (await _print.ReadJobAsync(_tenant, jobId)).Status);
        var reported = await _print.Bridge.TryMarkClaimLostAsync(_tenant, jobId, installation, Ct);

        Assert.Equal(new PrintJobClaimResponse(PrintJobClaimResult.Claimed, "PrintBridge.JobOrderEnded"), reported);
        var job = await _print.ReadJobAsync(_tenant, jobId);
        Assert.Equal(PrintJobStatus.Cancelled, job.Status);
        Assert.Null(job.ErrorMessage);
        await AssertShownAsync(orderId, Delivered, "not-printed-delivered");
    }

    /// <summary>Only an operator makes a receipt after the end, so the automatic one that is still owed is dropped.</summary>
    [Theory]
    [InlineData(OrderStatus.Delivered)]
    [InlineData(OrderStatus.Failed)]
    public async Task NoAutomaticReceiptIsCreatedForAnOrderThatHasEnded(OrderStatus status)
    {
        var orderId = PrintServices.SeedOrder(_tenants, _tenant);
        await EndOrderAsync(orderId, status, DateTime.UtcNow.AddSeconds(-1), timeKnown: false, firstReceiptDue: true);

        Assert.False(await _print.Receipts.TryCreateAutomaticFirstReceiptJobAsync(_tenant, orderId, 1, "Test", Ct));

        Assert.Empty(await _print.ReadJobsAsync(_tenant, orderId));
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        Assert.False(await db.Orders.Where(o => o.Id == orderId).Select(o => o.FirstReceiptDue).SingleAsync(Ct));
    }

    /// <summary>
    /// A cancelled receipt is not always the order's doing: a changed order's old one gave way to a new one (WAS-375). It says
    /// only that it was not printed, while the order goes on and also after it was delivered or cancelled.
    /// </summary>
    [Theory]
    [InlineData(OrderStatus.Preparing)]
    [InlineData(OrderStatus.Delivered)]
    [InlineData(OrderStatus.Cancelled)]
    public async Task AReceiptThatWasReplacedBeforeTheEnd_IsNotExplainedByIt(OrderStatus status)
    {
        var (orderId, jobId) = await SeedWaitingReceiptAsync();
        await using (var db = await _tenants.CreateAsync(_tenant, Ct))
        {
            await db.PrintJobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, PrintJobStatus.Cancelled)
                .SetProperty(j => j.UpdatedAt, DateTime.UtcNow), Ct);
        }

        if (status != OrderStatus.Preparing)
            await EndOrderAsync(orderId, status, DateTime.UtcNow.AddSeconds(1), timeKnown: true);

        await AssertShownAsync(orderId, NotPrinted, "not-printed");
    }

    /// <summary>A delivery only Wasla knew of gives way to the platform's cancellation (WAS-319); the receipt had stopped before it.</summary>
    [Fact]
    public async Task ACancellationAfterTheDelivery_DoesNotBecomeTheReceiptsReason()
    {
        var (orderId, jobId) = await SeedWaitingReceiptAsync();
        await EndOrderAsync(orderId, OrderStatus.Delivered, DateTime.UtcNow, timeKnown: false);
        await _print.Bridge.TryMarkPrintingAsync(_tenant, jobId, "Kitchen", null, Ct);
        await EndOrderAsync(orderId, OrderStatus.Cancelled, DateTime.UtcNow.AddSeconds(1), timeKnown: true);

        await AssertShownAsync(orderId, NotPrinted, "not-printed");
    }

    [Fact]
    public async Task AReceiptStoppedByACancellation_StillSaysThatTheOrderWasCancelled()
    {
        var (orderId, jobId) = await SeedWaitingReceiptAsync();
        await EndOrderAsync(orderId, OrderStatus.Cancelled, DateTime.UtcNow, timeKnown: true);
        await _print.Bridge.TryMarkPrintingAsync(_tenant, jobId, "Kitchen", null, Ct);

        await AssertShownAsync(orderId, Cancelled, "cancelled");
    }

    /// <summary>The print history, the order's history and the order's print action give one reason for its newest receipt.</summary>
    private async Task AssertShownAsync(Guid orderId, string labelKey, string outcome)
    {
        Assert.Equal(labelKey, Assert.Single(await _print.History.GetRecentReceiptJobsAsync(_tenant, 10, Ct)).StatusLabelKey);
        var receipt = Assert.Single(await _print.History.GetOrderReceiptJobsAsync(_tenant, orderId, 10, Ct));
        Assert.Equal(labelKey, PrintJobStatusLabelKeys.Get(receipt.Status, Assert.Single(OrderDetailTimeline.History([], [receipt])).OrderEndedAs));
        var action = OrderPrintActionModel.From(orderId, await _print.Manual.GetReceiptPrintStateAsync(_tenant, orderId, Ct));
        Assert.Equal(("print", outcome), (action.Mode, action.Outcome));
    }

    private async Task<(Guid OrderId, Guid JobId)> SeedWaitingReceiptAsync()
    {
        var orderId = PrintServices.SeedOrder(_tenants, _tenant);
        Assert.True(await _print.Receipts.TryCreateAutomaticFirstReceiptJobAsync(_tenant, orderId, 1, "Test", Ct));
        return (orderId, Assert.Single(await _print.ReadJobsAsync(_tenant, orderId)).Id);
    }

    /// <summary>The write that ends an order: the status, its time when one is recorded, and the change time.</summary>
    private async Task EndOrderAsync(Guid orderId, OrderStatus status, DateTime at, bool timeKnown, bool firstReceiptDue = false)
    {
        DateTime? deliveredAt = timeKnown && status == OrderStatus.Delivered ? at : null;
        DateTime? cancelledAt = timeKnown && status == OrderStatus.Cancelled ? at : null;
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.InternalStatus, status)
            .SetProperty(o => o.DeliveredAt, deliveredAt)
            .SetProperty(o => o.CancelledAt, cancelledAt)
            .SetProperty(o => o.FirstReceiptDue, firstReceiptDue)
            .SetProperty(o => o.UpdatedAt, at), Ct);
    }
}
