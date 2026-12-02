using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// <see cref="IPlatformTargetObservationRecorder"/> (WAS-272): stores an observation on the target's
/// <see cref="PlatformTargetState"/> row and records drift. It takes no lock: every write is one conditional update that
/// holds only while the row is still as it was read (its desired version, its reconciliation and an older or no
/// observation), and a lost race reads the row again. A new command raises the desired version, so an observation
/// never overwrites the reconciliation of a command recorded after it was read.
/// </summary>
public sealed class PlatformTargetObservationRecorder : IPlatformTargetObservationRecorder
{
    // Each lost race means another writer changed the row; deciding again on the fresh row settles it.
    private const int MaxAttempts = 3;

    private readonly ITenantDbContextFactory _dbFactory;
    private readonly TimeProvider _time;
    private readonly ILogger<PlatformTargetObservationRecorder> _logger;

    public PlatformTargetObservationRecorder(
        ITenantDbContextFactory dbFactory,
        TimeProvider time,
        ILogger<PlatformTargetObservationRecorder> logger)
    {
        _dbFactory = dbFactory;
        _time = time;
        _logger = logger;
    }

    public async Task<PlatformTargetObservationResult> RecordAsync(
        Guid tenantId,
        PlatformTargetObservationReport report,
        CancellationToken ct)
    {
        Validate(report);

        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        // Only the store the read was made under: nothing is recorded for an earlier store (WAS-241).
        var connection = await db.PlatformConnections
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == report.ConnectionId, ct)
            .ConfigureAwait(false);
        if (connection is null || !OrderStoreIdentity.SameStore(report.StoreId, report.SupplierId, connection))
        {
            _logger.LogDebug(
                "Platform observation not recorded: the connection is gone or no longer has the store it was read under. ConnectionId={ConnectionId} TargetKind={TargetKind}",
                report.ConnectionId,
                report.TargetKind);
            return PlatformTargetObservationResult.NotRecorded;
        }

        // The branch row is keyed by the connection's own store id, as the request records it.
        var targetId = report.TargetKind == PlatformTargetKind.Store ? connection.StoreId : report.ProviderTargetId;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            db.ChangeTracker.Clear();
            var state = await db.PlatformTargetStates
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.ConnectionId == connection.Id && s.TargetKind == report.TargetKind && s.ProviderTargetId == targetId, ct)
                .ConfigureAwait(false);

            if (state is null)
            {
                // No catalog copy: a product gets a row only once Wasla changes it.
                if (report.TargetKind != PlatformTargetKind.Store)
                    return NotRecorded("the product has no state row", report);

                if (await TryInsertBranchRowAsync(db, connection, report, ct).ConfigureAwait(false))
                    return PlatformTargetObservationResult.Recorded;

                // A request recorded the row meanwhile: decide on that row.
                continue;
            }

            if (!ProviderIdentifier.Same(state.StoreIdSnapshot, report.StoreId))
                return NotRecorded("the row belongs to an earlier store", report);
            if (state.ObservedAt is { } storedAt && storedAt >= report.ObservedAt)
                return NotRecorded("a newer observation is stored", report);

            var commandOpen = await HasOpenCommandAsync(db, state, ct).ConfigureAwait(false);
            var reconciliation = Reconcile(state, report.ObservedStatus, commandOpen);

            var nowUtc = _time.GetUtcNow().UtcDateTime;
            var observedStatus = report.ObservedStatus;
            var observedAt = report.ObservedAt;
            var rows = await db.PlatformTargetStates
                .Where(s => s.Id == state.Id
                            && s.DesiredVersion == state.DesiredVersion
                            && s.Reconciliation == state.Reconciliation
                            && (s.ObservedAt == null || s.ObservedAt < observedAt))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.ObservedStatus, observedStatus)
                    .SetProperty(x => x.ObservedAt, observedAt)
                    .SetProperty(x => x.Reconciliation, reconciliation)
                    .SetProperty(x => x.UpdatedAt, nowUtc), ct)
                .ConfigureAwait(false);
            if (rows == 0)
                continue;

            if (reconciliation != PlatformTargetReconciliation.Drifted)
                return PlatformTargetObservationResult.Recorded;

            // Recorded and shown, never re-applied. Logged when the drift starts or its observed state changes.
            if (state.Reconciliation != PlatformTargetReconciliation.Drifted || state.ObservedStatus != observedStatus)
            {
                _logger.LogInformation(
                    "Platform target drifted: the provider shows a state other than the desired one and no command is open. Wasla does not re-apply its request. ConnectionId={ConnectionId} TargetKind={TargetKind} TargetId={TargetId} DesiredStatus={DesiredStatus} ObservedStatus={ObservedStatus}",
                    connection.Id,
                    state.TargetKind,
                    state.ProviderTargetId,
                    state.DesiredStatus,
                    observedStatus);
            }

            return PlatformTargetObservationResult.Drifted;
        }

        return NotRecorded("the row kept changing while it was recorded", report);
    }

    /// <summary>
    /// The reconciliation an observation leaves: an open command's own path decides; otherwise no desired state or an
    /// equal observation is in sync, and a different one is drift only for a target whose latest request was
    /// confirmed (<c>InSync</c>) or that had drifted already.
    /// </summary>
    internal static PlatformTargetReconciliation Reconcile(PlatformTargetState state, PlatformTargetStatus observed, bool commandOpen)
    {
        if (commandOpen)
            return state.Reconciliation;
        if (state.DesiredStatus is not { } desired || desired == observed)
            return PlatformTargetReconciliation.InSync;

        return state.Reconciliation is PlatformTargetReconciliation.InSync or PlatformTargetReconciliation.Drifted
            ? PlatformTargetReconciliation.Drifted
            : state.Reconciliation;
    }

    /// <summary>A command whose work is not over: Pending, Sending, or Unknown with its window still open.</summary>
    private static Task<bool> HasOpenCommandAsync(TenantDbContext db, PlatformTargetState state, CancellationToken ct) =>
        db.PlatformCommands.AnyAsync(
            c => c.ConnectionId == state.ConnectionId
                 && c.TargetKind == state.TargetKind
                 && c.ProviderTargetId == state.ProviderTargetId
                 && (c.Status == PlatformCommandStatus.Pending
                     || c.Status == PlatformCommandStatus.Sending
                     || (c.Status == PlatformCommandStatus.Unknown && c.NextReadAt != null)),
            ct);

    /// <summary>A branch row that holds only the observation: no desired state, so nothing to compare.</summary>
    private async Task<bool> TryInsertBranchRowAsync(
        TenantDbContext db,
        PlatformConnection connection,
        PlatformTargetObservationReport report,
        CancellationToken ct)
    {
        var nowUtc = _time.GetUtcNow().UtcDateTime;
        db.PlatformTargetStates.Add(new PlatformTargetState
        {
            ConnectionId = connection.Id,
            TargetKind = PlatformTargetKind.Store,
            ProviderTargetId = connection.StoreId,
            StoreIdSnapshot = connection.StoreId,
            ObservedStatus = report.ObservedStatus,
            ObservedAt = report.ObservedAt,
            Reconciliation = PlatformTargetReconciliation.InSync,
            CreatedAt = nowUtc,
            UpdatedAt = nowUtc
        });

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException ex) when (BillingSubscriptionStore.IsUniqueViolation(ex))
        {
            db.ChangeTracker.Clear();
            return false;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    private PlatformTargetObservationResult NotRecorded(string reason, PlatformTargetObservationReport report)
    {
        _logger.LogDebug(
            "Platform observation not recorded: {Reason}. ConnectionId={ConnectionId} TargetKind={TargetKind}",
            reason,
            report.ConnectionId,
            report.TargetKind);
        return PlatformTargetObservationResult.NotRecorded;
    }

    private static void Validate(PlatformTargetObservationReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(report.ProviderTargetId, nameof(report));
        ArgumentException.ThrowIfNullOrWhiteSpace(report.StoreId, nameof(report));

        var valid = report.TargetKind switch
        {
            PlatformTargetKind.Store => report.ObservedStatus is PlatformTargetStatus.Open or PlatformTargetStatus.Closed or PlatformTargetStatus.Unrecognized
                                        && ProviderIdentifier.Same(report.ProviderTargetId, report.StoreId),
            PlatformTargetKind.Product => report.ObservedStatus is PlatformTargetStatus.Active or PlatformTargetStatus.Passive or PlatformTargetStatus.Unrecognized,
            _ => false
        };
        if (!valid)
            throw new ArgumentException("The observed status does not belong to the target kind, or a branch is not the connection's store.", nameof(report));
    }
}
