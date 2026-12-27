using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Realtime;
using Wasla.Web.Models.Orders;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-341: a receipt that was waiting (printer, computer or network down) when its order was cancelled is not printed
/// when Print Bridge comes back: its claim is answered <c>skipped</c>, which every Print Bridge version already treats as
/// "do not print", and the job becomes Cancelled. A receipt queued after the cancellation, which only an operator's own
/// print creates, prints as usual. Real print services over one file-backed SQLite database per tenant; the race between a
/// claim and a cancellation is covered on SQL Server by <see cref="CancelledOrderReceiptRaceSqlServerTests"/>.
/// </summary>
public sealed class CancelledOrderReceiptTests : IDisposable
{
    private readonly RecordingTenantDbFactory _tenants = new();
    private readonly RecordingTenantChangeNotifier _notifier = new();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly PrintServices _print;

    public CancelledOrderReceiptTests()
    {
        _tenants.CreateTenantDatabase(_tenant);
        _print = new PrintServices(_tenants, _notifier);
    }

    public void Dispose() => _tenants.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AReceiptWaitingWhenItsOrderIsCancelled_IsNotPrinted_AndBecomesCancelled()
    {
        var orderId = PrintServices.SeedOrder(_tenants, _tenant);
        Assert.True(await _print.Receipts.TryCreateAutomaticFirstReceiptJobAsync(_tenant, orderId, 1, "Test", Ct));
        var jobId = Assert.Single(await _print.ReadJobsAsync(_tenant, orderId)).Id;
        await CancelOrderAsync(orderId, cancelledAt: DateTime.UtcNow);
        var before = _notifier.Sent.Count;

        var claim = await _print.Bridge.TryMarkPrintingAsync(_tenant, jobId, "Kitchen", Guid.NewGuid(), Ct);

        Assert.Equal(new PrintJobClaimResponse(PrintJobClaimResult.Skipped, "PrintBridge.JobOrderCancelled"), claim);
        var job = await _print.ReadJobAsync(_tenant, jobId);
        Assert.Equal(PrintJobStatus.Cancelled, job.Status);
        Assert.Equal(2, job.StatusVersion);
        // Nothing records an attempt: no device took it.
        Assert.Equal(0, job.AttemptCount);
        Assert.Null(job.LockedAt);
        Assert.Null(job.LockedBy);
        Assert.Null(job.LockedByInstallationId);
        Assert.Null(job.LastAttemptAt);
        Assert.Null(job.PrintedAt);
        // Open order screens read the new state.
        Assert.Equal(new[] { new PrintJobChanged(orderId, jobId, PrintJobStatus.Cancelled, 2) }, _notifier.PrintJobChanges.Skip(before).ToArray());
    }

    [Fact]
    public async Task ACancelledReceipt_StaysCancelled_WhateverAnyDeviceReportsLater()
    {
        var orderId = PrintServices.SeedOrder(_tenants, _tenant);
        Assert.True(await _print.Receipts.TryCreateAutomaticFirstReceiptJobAsync(_tenant, orderId, 1, "Test", Ct));
        var jobId = Assert.Single(await _print.ReadJobsAsync(_tenant, orderId)).Id;
        await CancelOrderAsync(orderId, cancelledAt: DateTime.UtcNow);
        await _print.Bridge.TryMarkPrintingAsync(_tenant, jobId, "Kitchen", null, Ct);
        var before = _notifier.Sent.Count;

        Assert.Equal(
            new PrintJobClaimResponse(PrintJobClaimResult.Skipped, "PrintBridge.JobNotPending"),
            await _print.Bridge.TryMarkPrintingAsync(_tenant, jobId, "Bar", null, Ct));
        Assert.Equal(PrintJobClaimResult.Skipped, (await _print.Bridge.TryMarkPrintedAsync(_tenant, jobId, Ct)).Result);
        Assert.Equal(PrintJobClaimResult.Skipped, (await _print.Bridge.TryMarkFailedAsync(_tenant, jobId, "paper out", Ct)).Result);

        var job = await _print.ReadJobAsync(_tenant, jobId);
        Assert.Equal(PrintJobStatus.Cancelled, job.Status);
        Assert.Equal(2, job.StatusVersion);
        Assert.Null(job.ErrorMessage);
        Assert.Equal(before, _notifier.Sent.Count);
    }

    /// <summary>
    /// A provider cancellation observed late (the Worker was down) leaves <c>CancelledAt</c> unknown. The order's last
    /// change, never earlier than the cancellation, decides instead.
    /// </summary>
    [Fact]
    public async Task AnOrderCancelledAtAnUnknownTime_StillStopsAReceiptQueuedBeforeIt()
    {
        var orderId = PrintServices.SeedOrder(_tenants, _tenant);
        Assert.True(await _print.Receipts.TryCreateAutomaticFirstReceiptJobAsync(_tenant, orderId, 1, "Test", Ct));
        var jobId = Assert.Single(await _print.ReadJobsAsync(_tenant, orderId)).Id;
        await CancelOrderAsync(orderId, cancelledAt: null);

        var claim = await _print.Bridge.TryMarkPrintingAsync(_tenant, jobId, "Kitchen", null, Ct);

        Assert.Equal(new PrintJobClaimResponse(PrintJobClaimResult.Skipped, "PrintBridge.JobOrderCancelled"), claim);
        Assert.Equal(PrintJobStatus.Cancelled, (await _print.ReadJobAsync(_tenant, jobId)).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReceiptTheOperatorPrintsAfterTheCancellation_IsPrinted(bool cancellationTimeKnown)
    {
        var orderId = PrintServices.SeedOrder(_tenants, _tenant);
        var cancelledAt = DateTime.UtcNow.AddMinutes(-10);
        await CancelOrderAsync(orderId, cancellationTimeKnown ? cancelledAt : null, updatedAt: cancelledAt);

        var queued = await _print.Manual.QueueReceiptPrintAsync(_tenant, orderId, "Test", Ct);
        Assert.Equal(ManualOrderPrintOutcome.Queued, queued.Outcome);
        var jobId = Assert.Single(await _print.ReadJobsAsync(_tenant, orderId)).Id;

        Assert.Equal(PrintJobClaimResult.Claimed, (await _print.Bridge.TryMarkPrintingAsync(_tenant, jobId, "Kitchen", null, Ct)).Result);
        Assert.Equal(PrintJobClaimResult.Claimed, (await _print.Bridge.TryMarkPrintedAsync(_tenant, jobId, Ct)).Result);
        Assert.Equal(PrintJobStatus.Printed, (await _print.ReadJobAsync(_tenant, jobId)).Status);
    }

    [Fact]
    public async Task AReprintFromThePrintHistoryAfterTheCancellation_IsPrinted()
    {
        var orderId = PrintServices.SeedOrder(_tenants, _tenant);
        Assert.True(await _print.Receipts.TryCreateAutomaticFirstReceiptJobAsync(_tenant, orderId, 1, "Test", Ct));
        var first = Assert.Single(await _print.ReadJobsAsync(_tenant, orderId)).Id;
        await _print.Bridge.TryMarkPrintingAsync(_tenant, first, "Kitchen", null, Ct);
        await _print.Bridge.TryMarkPrintedAsync(_tenant, first, Ct);
        await CancelOrderAsync(orderId, cancelledAt: DateTime.UtcNow);

        var reprint = await _print.History.CreateReprintAsync(_tenant, first, "Test", Ct);

        Assert.True(reprint.Success);
        Assert.Equal(PrintJobClaimResult.Claimed, (await _print.Bridge.TryMarkPrintingAsync(_tenant, reprint.NewPrintJobId!.Value, "Kitchen", null, Ct)).Result);
    }

    /// <summary>
    /// The order detail says why the receipt did not print, and the operator may still print the cancelled order on
    /// purpose: a stopped receipt is not an active one and was never printed, so no reprint confirmation is asked.
    /// </summary>
    [Fact]
    public async Task AfterAStoppedReceipt_TheOrderDetailShowsWhy_AndTheOperatorCanStillPrintIt()
    {
        var orderId = PrintServices.SeedOrder(_tenants, _tenant);
        Assert.True(await _print.Receipts.TryCreateAutomaticFirstReceiptJobAsync(_tenant, orderId, 1, "Test", Ct));
        var stopped = Assert.Single(await _print.ReadJobsAsync(_tenant, orderId)).Id;
        await CancelOrderAsync(orderId, cancelledAt: DateTime.UtcNow);
        await _print.Bridge.TryMarkPrintingAsync(_tenant, stopped, "Kitchen", null, Ct);

        var state = await _print.Manual.GetReceiptPrintStateAsync(_tenant, orderId, Ct);
        Assert.Equal(new OrderReceiptPrintState(PrintJobStatus.Cancelled, false, false, 2), state);
        var action = OrderPrintActionModel.From(orderId, state);
        Assert.Equal("print", action.Mode);
        Assert.Equal("cancelled", action.Outcome);

        var queued = await _print.Manual.QueueReceiptPrintAsync(_tenant, orderId, "Test", Ct);
        Assert.Equal(ManualOrderPrintOutcome.Queued, queued.Outcome);
        var printed = (await _print.ReadJobsAsync(_tenant, orderId)).Single(j => j.Id != stopped);
        Assert.Equal(PrintJobClaimResult.Claimed, (await _print.Bridge.TryMarkPrintingAsync(_tenant, printed.Id, "Kitchen", null, Ct)).Result);
        Assert.Equal("none", OrderPrintActionModel.From(orderId, await _print.Manual.GetReceiptPrintStateAsync(_tenant, orderId, Ct)).Outcome);
    }

    [Theory]
    [InlineData(OrderStatus.New)]
    [InlineData(OrderStatus.Preparing)]
    [InlineData(OrderStatus.ReadyForPickup)]
    [InlineData(OrderStatus.OnTheWay)]
    [InlineData(OrderStatus.Delivered)]
    [InlineData(OrderStatus.Failed)]
    public async Task OnlyACancellation_StopsAWaitingReceipt(OrderStatus status)
    {
        var orderId = PrintServices.SeedOrder(_tenants, _tenant);
        Assert.True(await _print.Receipts.TryCreateReceiptJobAsync(_tenant, orderId, 1, "Test", Ct));
        var jobId = Assert.Single(await _print.ReadJobsAsync(_tenant, orderId)).Id;
        await using (var db = await _tenants.CreateAsync(_tenant, Ct))
        {
            await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s
                .SetProperty(o => o.InternalStatus, status)
                .SetProperty(o => o.UpdatedAt, DateTime.UtcNow), Ct);
        }

        Assert.Equal(PrintJobClaimResult.Claimed, (await _print.Bridge.TryMarkPrintingAsync(_tenant, jobId, "Kitchen", null, Ct)).Result);
        Assert.Equal(PrintJobStatus.Printing, (await _print.ReadJobAsync(_tenant, jobId)).Status);
    }

    /// <summary>
    /// The poll still offers the waiting receipt of a cancelled order once: leaving it out would keep it Pending, so the
    /// order would show a receipt in the queue forever and refuse a manual print. The claim settles it, and later polls
    /// no longer offer it.
    /// </summary>
    [Fact]
    public async Task ThePollOffersAStoppedReceiptOnlyUntilItsClaimCancelsIt()
    {
        var orderId = PrintServices.SeedOrder(_tenants, _tenant);
        Assert.True(await _print.Receipts.TryCreateAutomaticFirstReceiptJobAsync(_tenant, orderId, 1, "Test", Ct));
        var jobId = Assert.Single(await _print.ReadJobsAsync(_tenant, orderId)).Id;
        await CancelOrderAsync(orderId, cancelledAt: DateTime.UtcNow);

        Assert.Equal(new[] { jobId }, (await _print.Bridge.GetPendingJobsAsync(_tenant, 3, Ct)).Select(j => j.Id).ToArray());
        await _print.Bridge.TryMarkPrintingAsync(_tenant, jobId, "Kitchen", null, Ct);

        Assert.Empty(await _print.Bridge.GetPendingJobsAsync(_tenant, 3, Ct));
    }

    [Fact]
    public async Task NoAutomaticReceiptIsCreatedForAnOrderAlreadyCancelled_AndItsPendingReceiptIsSettled()
    {
        var orderId = PrintServices.SeedOrder(_tenants, _tenant);
        await CancelOrderAsync(orderId, cancelledAt: DateTime.UtcNow.AddSeconds(-1), firstReceiptDue: true);

        Assert.False(await _print.Receipts.TryCreateAutomaticFirstReceiptJobAsync(_tenant, orderId, 1, "Test", Ct));

        Assert.Empty(await _print.ReadJobsAsync(_tenant, orderId));
        Assert.Empty(_notifier.Sent);
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        Assert.False(await db.Orders.Where(o => o.Id == orderId).Select(o => o.FirstReceiptDue).SingleAsync(Ct));
    }

    /// <summary>The write every cancellation path makes to the order: the status, its time when known, and the change time.</summary>
    private async Task CancelOrderAsync(Guid orderId, DateTime? cancelledAt, DateTime? updatedAt = null, bool firstReceiptDue = false)
    {
        var changedAt = updatedAt ?? cancelledAt ?? DateTime.UtcNow;
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.InternalStatus, OrderStatus.Cancelled)
            .SetProperty(o => o.CancelledAt, cancelledAt)
            .SetProperty(o => o.FirstReceiptDue, firstReceiptDue)
            .SetProperty(o => o.UpdatedAt, changedAt), Ct);
    }
}
