namespace Wasla.Application.Abstractions.Printing;

public interface IPrintBridgeJobService
{
    Task<IReadOnlyList<PendingPrintJobDto>> GetPendingJobsAsync(
        Guid tenantId,
        int max,
        CancellationToken ct);

    Task<PrintJobClaimResponse> TryMarkPrintingAsync(
        Guid tenantId,
        Guid jobId,
        string lockedBy,
        Guid? lockedByInstallationId,
        CancellationToken ct);

    Task<PrintJobClaimResponse> TryMarkPrintedAsync(
        Guid tenantId,
        Guid jobId,
        CancellationToken ct);

    Task<PrintJobClaimResponse> TryMarkFailedAsync(
        Guid tenantId,
        Guid jobId,
        string errorMessage,
        CancellationToken ct);

    /// <summary>
    /// WAS-342: Print Bridge did not receive the answer to its claim of this job and handed nothing to the printer. Only
    /// while the job is Printing for the same installation, it becomes Cancelled when its order is cancelled by the rule
    /// of WAS-341, and otherwise Failed, so it can be printed by hand. In any other case nothing changes and the answer
    /// is <see cref="PrintJobClaimResult.Skipped"/>.
    /// </summary>
    Task<PrintJobClaimResponse> TryMarkClaimLostAsync(
        Guid tenantId,
        Guid jobId,
        Guid? installationId,
        CancellationToken ct);
}
