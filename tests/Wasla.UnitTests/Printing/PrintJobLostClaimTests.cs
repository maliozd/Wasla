using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Contracts.Printing;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Setup;
using Wasla.Web.Controllers;
using Wasla.Web.PrintBridge;

namespace Wasla.UnitTests.Printing;

/// <summary>
/// WAS-342: a claim whose answer Print Bridge never received. The server answers a repeated claim "claimed" when the same
/// installation already holds the job (so the receipt prints once), and <c>mark-claim-lost</c> fails a job only while
/// that installation holds it (so it can be printed by hand). Runs <see cref="PrintBridgeJobService"/> against the
/// production tenant model on SQLite; SQLite shows the conditional logic, not SQL Server locking.
/// </summary>
public sealed class PrintJobLostClaimTests : IDisposable
{
    private static readonly Guid ThisInstallation = Guid.Parse("4d6f3a1e-2b7c-4e8a-9f10-5a6b7c8d9e01");
    private static readonly Guid OtherInstallation = Guid.Parse("8a2b3c4d-5e6f-4a1b-8c2d-3e4f5a6b7c02");

    private readonly OperationalModeTestDatabases _tenants = new();
    private readonly RecordingNotifier _notifier = new();
    private readonly Guid _tenant = Guid.NewGuid();
    private int _orderNumber;

    public void Dispose() => _tenants.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private PrintBridgeJobService Service => new(_tenants, _notifier, NullLogger<PrintBridgeJobService>.Instance);

    [Fact]
    public async Task ARepeatedClaim_ByTheInstallationThatHoldsTheJob_IsAnsweredClaimed_AndChangesNothing()
    {
        var jobId = await SeedJobAsync(PrintJobStatus.Pending);
        var first = await Service.TryMarkPrintingAsync(_tenant, jobId, "Kasa 1", ThisInstallation, Ct);
        var claimed = await JobAsync(jobId);

        // The first answer was lost; Print Bridge, still holding the job, asks again.
        var repeat = await Service.TryMarkPrintingAsync(_tenant, jobId, "Kasa 1", ThisInstallation, Ct);

        Assert.Equal(PrintJobClaimResult.Claimed, first.Result);
        Assert.Equal(PrintJobClaimResult.Claimed, repeat.Result);
        Assert.Equal("PrintBridge.JobAlreadyClaimed", repeat.MessageKey);
        var after = await JobAsync(jobId);
        Assert.Equal(PrintJobStatus.Printing, after.Status);
        Assert.Equal(
            (claimed.StatusVersion, claimed.LockedAt, claimed.AttemptCount, claimed.UpdatedAt, claimed.LockedByInstallationId),
            (after.StatusVersion, after.LockedAt, after.AttemptCount, after.UpdatedAt, after.LockedByInstallationId));
        // Only the real claim is announced; the repeat changed nothing.
        Assert.Equal([(jobId, PrintJobStatus.Printing)], _notifier.Changes);
    }

    [Fact]
    public async Task ARepeatedClaim_ByAnotherInstallation_OrWithoutOne_IsSkipped()
    {
        var jobId = await SeedJobAsync(PrintJobStatus.Pending);
        await Service.TryMarkPrintingAsync(_tenant, jobId, "Kasa 1", ThisInstallation, Ct);

        foreach (var caller in new Guid?[] { OtherInstallation, null, Guid.Empty })
        {
            var repeat = await Service.TryMarkPrintingAsync(_tenant, jobId, "Kasa 2", caller, Ct);
            Assert.Equal(PrintJobClaimResult.Skipped, repeat.Result);
        }

        var job = await JobAsync(jobId);
        Assert.Equal(PrintJobStatus.Printing, job.Status);
        Assert.Equal(ThisInstallation, job.LockedByInstallationId);
        Assert.Equal("Kasa 1", job.LockedBy);
    }

    [Fact]
    public async Task ARepeatedClaim_AfterTheWindow_IsSkipped_SoAJobThatMayHaveReachedThePrinterIsNeverHandedOutAgain()
    {
        var lockedAt = DateTime.UtcNow - PrintBridgeJobService.RepeatedClaimWindow - TimeSpan.FromMinutes(1);
        var jobId = await SeedJobAsync(PrintJobStatus.Printing, ThisInstallation, lockedAt);

        var repeat = await Service.TryMarkPrintingAsync(_tenant, jobId, "Kasa 1", ThisInstallation, Ct);

        Assert.Equal(PrintJobClaimResult.Skipped, repeat.Result);
        Assert.Equal(PrintJobStatus.Printing, (await JobAsync(jobId)).Status);
    }

    [Theory]
    [InlineData(PrintJobStatus.Printed)]
    [InlineData(PrintJobStatus.Failed)]
    [InlineData(PrintJobStatus.Cancelled)]
    public async Task ARepeatedClaim_OfAJobThatIsNoLongerPrinting_IsSkipped(PrintJobStatus status)
    {
        var jobId = await SeedJobAsync(status, ThisInstallation, DateTime.UtcNow);

        var repeat = await Service.TryMarkPrintingAsync(_tenant, jobId, "Kasa 1", ThisInstallation, Ct);

        Assert.Equal(PrintJobClaimResult.Skipped, repeat.Result);
        Assert.Equal(status, (await JobAsync(jobId)).Status);
    }

    [Fact]
    public async Task ARepeatedClaim_AfterTheClaimCancelledAWaitingReceiptOfACancelledOrder_IsSkipped_AndTheReceiptStaysCancelled()
    {
        // WAS-341: the order was cancelled while its receipt waited, so the claim cancelled the receipt. That answer was
        // lost, and Print Bridge asks again and then reports the claim lost.
        var jobId = await SeedJobAsync(PrintJobStatus.Pending);
        await CancelOrderOfAsync(jobId, cancelledAt: DateTime.UtcNow);

        var first = await Service.TryMarkPrintingAsync(_tenant, jobId, "Kasa 1", ThisInstallation, Ct);
        var cancelled = await JobAsync(jobId);
        var repeat = await Service.TryMarkPrintingAsync(_tenant, jobId, "Kasa 1", ThisInstallation, Ct);
        var reported = await Service.TryMarkClaimLostAsync(_tenant, jobId, ThisInstallation, Ct);

        Assert.Equal((PrintJobClaimResult.Skipped, "PrintBridge.JobOrderCancelled"), (first.Result, first.MessageKey));
        Assert.Equal(PrintJobClaimResult.Skipped, repeat.Result);
        Assert.Equal(PrintJobClaimResult.Skipped, reported.Result);
        var job = await JobAsync(jobId);
        Assert.Equal(PrintJobStatus.Cancelled, job.Status);
        Assert.Equal((cancelled.StatusVersion, cancelled.UpdatedAt), (job.StatusVersion, job.UpdatedAt));
        Assert.Null(job.LockedByInstallationId);
        Assert.Null(job.ErrorMessage);
        Assert.Equal([(jobId, PrintJobStatus.Cancelled)], _notifier.Changes);
    }

    [Fact]
    public async Task ARepeatedClaim_OfAJobWhoseOrderWasCancelledAfterTheClaim_IsSkipped_AndTheLostClaimReportCancelsIt()
    {
        // The claim went through, its answer was lost, and the order was cancelled before Print Bridge asked again.
        // Print Bridge has printed nothing, so the receipt is not handed out after the cancellation, and the report
        // ends it like a receipt that was still waiting (WAS-341).
        var jobId = await SeedJobAsync(PrintJobStatus.Pending);
        await Service.TryMarkPrintingAsync(_tenant, jobId, "Kasa 1", ThisInstallation, Ct);
        var claimed = await JobAsync(jobId);
        await CancelOrderOfAsync(jobId, cancelledAt: DateTime.UtcNow);

        var repeat = await Service.TryMarkPrintingAsync(_tenant, jobId, "Kasa 1", ThisInstallation, Ct);

        Assert.Equal(PrintJobClaimResult.Skipped, repeat.Result);
        var held = await JobAsync(jobId);
        Assert.Equal(PrintJobStatus.Printing, held.Status);
        Assert.Equal(
            (claimed.StatusVersion, claimed.LockedAt, claimed.AttemptCount, claimed.LockedByInstallationId),
            (held.StatusVersion, held.LockedAt, held.AttemptCount, held.LockedByInstallationId));

        var reported = await Service.TryMarkClaimLostAsync(_tenant, jobId, ThisInstallation, Ct);

        Assert.Equal((PrintJobClaimResult.Claimed, "PrintBridge.JobOrderCancelled"), (reported.Result, reported.MessageKey));
        var job = await JobAsync(jobId);
        Assert.Equal(PrintJobStatus.Cancelled, job.Status);
        Assert.Equal(claimed.StatusVersion + 1, job.StatusVersion);
        Assert.Null(job.ErrorMessage);
        Assert.Null(job.PrintedAt);
        Assert.Equal([(jobId, PrintJobStatus.Printing), (jobId, PrintJobStatus.Cancelled)], _notifier.Changes);

        // Reported once: a repeat finds nothing Printing and changes nothing.
        var again = await Service.TryMarkClaimLostAsync(_tenant, jobId, ThisInstallation, Ct);
        Assert.Equal(PrintJobClaimResult.Skipped, again.Result);
        var after = await JobAsync(jobId);
        Assert.Equal((PrintJobStatus.Cancelled, job.StatusVersion), (after.Status, after.StatusVersion));
    }

    [Fact]
    public async Task ALostClaim_OfAJobWhoseOrderWasCancelledAtAnUnknownTime_CancelsIt()
    {
        // A cancellation observed late leaves CancelledAt unknown; the order's last change counts, as in WAS-341.
        var jobId = await SeedJobAsync(PrintJobStatus.Pending);
        await Service.TryMarkPrintingAsync(_tenant, jobId, "Kasa 1", ThisInstallation, Ct);
        await CancelOrderOfAsync(jobId, cancelledAt: null, updatedAt: DateTime.UtcNow);

        var reported = await Service.TryMarkClaimLostAsync(_tenant, jobId, ThisInstallation, Ct);

        Assert.Equal(PrintJobClaimResult.Claimed, reported.Result);
        Assert.Equal(PrintJobStatus.Cancelled, (await JobAsync(jobId)).Status);
    }

    [Fact]
    public async Task ALostClaim_OfAReceiptQueuedAfterTheCancellation_FailsIt_SoItCanBePrintedByHand()
    {
        // A receipt created after the cancellation (an operator's own print of the cancelled order) is not cancelled by
        // WAS-341, so its lost claim fails it like any other.
        var jobId = await SeedJobAsync(PrintJobStatus.Pending);
        await CancelOrderOfAsync(jobId, cancelledAt: DateTime.UtcNow.AddMinutes(-10));
        await Service.TryMarkPrintingAsync(_tenant, jobId, "Kasa 1", ThisInstallation, Ct);

        var reported = await Service.TryMarkClaimLostAsync(_tenant, jobId, ThisInstallation, Ct);

        Assert.Equal((PrintJobClaimResult.Claimed, "PrintBridge.JobClaimLost"), (reported.Result, reported.MessageKey));
        var job = await JobAsync(jobId);
        Assert.Equal(PrintJobStatus.Failed, job.Status);
        Assert.Equal(PrintBridgeJobService.ClaimLostErrorMessage, job.ErrorMessage);
    }

    [Fact]
    public async Task ARepeatedClaim_OfAReceiptQueuedAfterTheCancellation_IsStillAnsweredClaimed()
    {
        // WAS-341 prints a receipt created after the cancellation (an operator's own print of the cancelled order), so its
        // repeated claim is answered like any other.
        var jobId = await SeedJobAsync(PrintJobStatus.Pending);
        await CancelOrderOfAsync(jobId, cancelledAt: DateTime.UtcNow.AddMinutes(-10));

        var first = await Service.TryMarkPrintingAsync(_tenant, jobId, "Kasa 1", ThisInstallation, Ct);
        var repeat = await Service.TryMarkPrintingAsync(_tenant, jobId, "Kasa 1", ThisInstallation, Ct);

        Assert.Equal(PrintJobClaimResult.Claimed, first.Result);
        Assert.Equal((PrintJobClaimResult.Claimed, "PrintBridge.JobAlreadyClaimed"), (repeat.Result, repeat.MessageKey));
        Assert.Equal(PrintJobStatus.Printing, (await JobAsync(jobId)).Status);
    }

    [Fact]
    public async Task ALostClaim_OfAJobThisInstallationHolds_FailsIt_SoItCanBePrintedByHand()
    {
        var jobId = await SeedJobAsync(PrintJobStatus.Pending);
        await Service.TryMarkPrintingAsync(_tenant, jobId, "Kasa 1", ThisInstallation, Ct);
        var claimed = await JobAsync(jobId);

        var reported = await Service.TryMarkClaimLostAsync(_tenant, jobId, ThisInstallation, Ct);

        Assert.Equal(PrintJobClaimResult.Claimed, reported.Result);
        var job = await JobAsync(jobId);
        Assert.Equal(PrintJobStatus.Failed, job.Status);
        Assert.Equal(PrintBridgeJobService.ClaimLostErrorMessage, job.ErrorMessage);
        Assert.Equal(claimed.StatusVersion + 1, job.StatusVersion);
        Assert.Null(job.PrintedAt);
        Assert.Equal([(jobId, PrintJobStatus.Printing), (jobId, PrintJobStatus.Failed)], _notifier.Changes);

        // Reported once: a repeat finds nothing Printing and changes nothing.
        var repeat = await Service.TryMarkClaimLostAsync(_tenant, jobId, ThisInstallation, Ct);
        Assert.Equal(PrintJobClaimResult.Skipped, repeat.Result);
        Assert.Equal(job.StatusVersion, (await JobAsync(jobId)).StatusVersion);
    }

    [Fact]
    public async Task ALostClaim_LeavesAJobAnotherDeviceHolds_SoThatDevicesReceiptIsNotPrintedTwice()
    {
        // The lost answer was "skipped": another device had claimed the job first and is printing it.
        var jobId = await SeedJobAsync(PrintJobStatus.Pending);
        await Service.TryMarkPrintingAsync(_tenant, jobId, "Kasa 2", OtherInstallation, Ct);

        var reported = await Service.TryMarkClaimLostAsync(_tenant, jobId, ThisInstallation, Ct);

        Assert.Equal(PrintJobClaimResult.Skipped, reported.Result);
        var job = await JobAsync(jobId);
        Assert.Equal(PrintJobStatus.Printing, job.Status);
        Assert.Null(job.ErrorMessage);
        Assert.Equal(
            PrintJobClaimResult.Claimed,
            (await Service.TryMarkPrintedAsync(_tenant, jobId, Ct)).Result);
    }

    [Fact]
    public async Task ALostClaimThatNeverReachedTheServer_LeavesTheJobPending_ForTheNextPoll()
    {
        var jobId = await SeedJobAsync(PrintJobStatus.Pending);

        var reported = await Service.TryMarkClaimLostAsync(_tenant, jobId, ThisInstallation, Ct);

        Assert.Equal(PrintJobClaimResult.Skipped, reported.Result);
        Assert.Equal(PrintJobStatus.Pending, (await JobAsync(jobId)).Status);
        Assert.Contains(await Service.GetPendingJobsAsync(_tenant, 10, Ct), j => j.Id == jobId);
        Assert.Empty(_notifier.Changes);
    }

    [Theory]
    [InlineData(PrintJobStatus.Printed)]
    [InlineData(PrintJobStatus.Failed)]
    [InlineData(PrintJobStatus.Cancelled)]
    public async Task ALostClaim_OfAFinishedJob_ChangesNothing(PrintJobStatus status)
    {
        var jobId = await SeedJobAsync(status, ThisInstallation, DateTime.UtcNow);

        var reported = await Service.TryMarkClaimLostAsync(_tenant, jobId, ThisInstallation, Ct);

        Assert.Equal(PrintJobClaimResult.Skipped, reported.Result);
        Assert.Equal(status, (await JobAsync(jobId)).Status);
    }

    [Fact]
    public async Task ALostClaim_WithoutAnInstallation_ChangesNothing_EvenForAJobWithoutOne()
    {
        var jobId = await SeedJobAsync(PrintJobStatus.Printing, installation: null, DateTime.UtcNow);

        foreach (var caller in new Guid?[] { null, Guid.Empty })
            Assert.Equal(PrintJobClaimResult.Skipped, (await Service.TryMarkClaimLostAsync(_tenant, jobId, caller, Ct)).Result);

        Assert.Equal(PrintJobStatus.Printing, (await JobAsync(jobId)).Status);
    }

    [Fact]
    public async Task ALostClaim_OfAnUnknownJob_IsNotFound()
    {
        await SeedJobAsync(PrintJobStatus.Printing, ThisInstallation, DateTime.UtcNow);

        var reported = await Service.TryMarkClaimLostAsync(_tenant, Guid.NewGuid(), ThisInstallation, Ct);

        Assert.Equal(PrintJobClaimResult.NotFound, reported.Result);
    }

    [Fact]
    public async Task ALostClaim_ReadsOnlyTheCallingTenantsDatabase()
    {
        var jobId = await SeedJobAsync(PrintJobStatus.Pending);
        await Service.TryMarkPrintingAsync(_tenant, jobId, "Kasa 1", ThisInstallation, Ct);
        var otherTenant = Guid.NewGuid();
        await SeedJobAsync(PrintJobStatus.Pending, tenantId: otherTenant);

        // Knowing the job id does not reach it from another restaurant's device.
        Assert.Equal(PrintJobClaimResult.NotFound, (await Service.TryMarkClaimLostAsync(otherTenant, jobId, ThisInstallation, Ct)).Result);
        Assert.Equal(PrintJobClaimResult.NotFound, (await Service.TryMarkPrintingAsync(otherTenant, jobId, "Kasa 1", ThisInstallation, Ct)).Result);
        Assert.Equal(PrintJobStatus.Printing, (await JobAsync(jobId)).Status);
    }

    [Fact]
    public async Task TheDeviceEndpoints_UseTheInstallationOfTheAuthenticatedDevice()
    {
        var jobId = await SeedJobAsync(PrintJobStatus.Pending);
        var thisDevice = Controller(ThisInstallation);
        var otherDevice = Controller(OtherInstallation);

        Assert.True(Answer(await thisDevice.MarkPrinting(jobId, Ct)).Success);
        Assert.True(Answer(await thisDevice.MarkPrinting(jobId, Ct)).Success);
        Assert.True(Answer(await otherDevice.MarkPrinting(jobId, Ct)).Skipped);
        Assert.True(Answer(await otherDevice.MarkClaimLost(jobId, Ct)).Skipped);
        Assert.Equal(PrintJobStatus.Printing, (await JobAsync(jobId)).Status);

        var reported = Answer(await thisDevice.MarkClaimLost(jobId, Ct));

        Assert.Equal((true, false, "claimed"), (reported.Success, reported.Skipped, reported.Result));
        Assert.Equal(PrintJobStatus.Failed, (await JobAsync(jobId)).Status);
        Assert.IsType<UnauthorizedResult>((await Controller(installation: null, authenticated: false).MarkClaimLost(jobId, Ct)).Result);
    }

    // Helpers --------------------------------------------------------------------------------------------------------

    private PrintBridgeApiController Controller(Guid? installation, bool authenticated = true)
    {
        var http = new DefaultHttpContext();
        if (authenticated)
        {
            PrintBridgeContext.Set(http, new PrintBridgeAuthContext
            {
                DeviceId = Guid.NewGuid(),
                TenantId = _tenant,
                TenantName = "QA",
                DeviceName = "Kasa",
                InstallationId = installation
            });
        }

        return new PrintBridgeApiController(Service, history: null!, devices: null!, releases: null!)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    private static PrintJobActionResponse Answer(ActionResult<PrintJobActionResponse> result) =>
        Assert.IsType<PrintJobActionResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);

    private async Task<PrintJob> JobAsync(Guid id)
    {
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        return await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == id, Ct);
    }

    /// <summary>Cancels the job's order the way every cancellation path writes it: the status, its time when known and the change time.</summary>
    private async Task CancelOrderOfAsync(Guid jobId, DateTime? cancelledAt, DateTime? updatedAt = null)
    {
        var changedAt = updatedAt ?? cancelledAt ?? DateTime.UtcNow;
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        var orderId = await db.PrintJobs.Where(j => j.Id == jobId).Select(j => j.OrderId).SingleAsync(Ct);
        await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.InternalStatus, OrderStatus.Cancelled)
            .SetProperty(o => o.CancelledAt, cancelledAt)
            .SetProperty(o => o.UpdatedAt, changedAt), Ct);
    }

    private async Task<Guid> SeedJobAsync(
        PrintJobStatus status,
        Guid? installation = null,
        DateTime? lockedAt = null,
        Guid? tenantId = null)
    {
        var tenant = tenantId ?? _tenant;
        var code = "lost-claim-" + ++_orderNumber;
        var now = DateTime.UtcNow;
        await using var db = await _tenants.CreateAsync(tenant, Ct);
        var order = new Order
        {
            Id = Guid.NewGuid(),
            Platform = FoodPlatform.Yemeksepeti,
            ExternalOrderId = code,
            ExternalOrderCode = code,
            IdempotencyKey = code,
            InternalStatus = OrderStatus.Preparing,
            PlatformStatus = "Accepted",
            CustomerName = "Test Customer",
            CustomerPhone = "+905550000000",
            CustomerAddress = "Test Address",
            TotalAmount = 100m,
            PaymentMethod = PaymentMethod.CreditCard,
            PaymentStatus = PaymentStatus.Paid,
            CreatedAtPlatform = now.AddMinutes(-5),
            ReceivedAt = now.AddMinutes(-5)
        };
        db.Orders.Add(order);
        var job = new PrintJob
        {
            OrderId = order.Id,
            Type = PrintJobType.Receipt,
            Status = status,
            PayloadJson = "{}",
            CreatedAt = now.AddMinutes(-4),
            UpdatedAt = lockedAt ?? now.AddMinutes(-4),
            LockedAt = status == PrintJobStatus.Pending ? null : lockedAt,
            LockedBy = status == PrintJobStatus.Pending ? null : "Kasa 1",
            LockedByInstallationId = status == PrintJobStatus.Pending ? null : installation,
            StatusVersion = 1
        };
        db.PrintJobs.Add(job);
        await db.SaveChangesAsync(Ct);
        return job.Id;
    }

    private sealed class RecordingNotifier : ITenantChangeNotifier
    {
        private readonly List<(Guid JobId, PrintJobStatus Status)> _changes = [];

        public IReadOnlyList<(Guid JobId, PrintJobStatus Status)> Changes
        {
            get
            {
                lock (_changes)
                    return [.. _changes];
            }
        }

        public Task NotifyAsync(Guid tenantId, TenantChange change, CancellationToken ct)
        {
            if (change is PrintJobChanged changed)
            {
                lock (_changes)
                    _changes.Add((changed.PrintJobId, changed.Status));
            }

            return Task.CompletedTask;
        }
    }
}
