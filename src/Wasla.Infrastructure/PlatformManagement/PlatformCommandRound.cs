using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Security;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// One tenant's round of <see cref="PlatformCommandWorker"/> (WAS-272), after the Worker checked the tenant's Orders
/// assignment:
/// <list type="number">
/// <item>Takeover: each command still <c>Pending</c> or <c>Sending</c> longer than
/// <see cref="PlatformCommandWindow.StoppedRequestAge"/> goes to <see cref="IPlatformCommandTakeover"/>, which tries the
/// connection lock without waiting. That is the only time the Worker touches the lock.</item>
/// <item>Verification: each <c>Unknown</c> command whose next read is due is claimed (<c>LockedUntil</c>) and gets one
/// attempt (<see cref="PlatformCommandVerifier"/>). A claim another Worker holds is left alone; an expired one is taken
/// up again.</item>
/// <item>Branch observation, when the Worker says it is due: one branch lookup for each active connection whose
/// platform offers branch management, recorded through <see cref="IPlatformTargetObservationRecorder"/>.</item>
/// </list>
/// It only reads from the provider: the store and menu clients' reads, each through its own limiter family. It never
/// sends a write, never uses the package client or its limiter, and never changes order sync state.
/// </summary>
internal sealed class PlatformCommandRound
{
    private readonly ITenantDbContextFactory _dbFactory;
    private readonly IPlatformCommandTakeover _takeover;
    private readonly PlatformCommandVerifier _verifier;
    private readonly IPlatformTargetObservationRecorder _recorder;
    private readonly PlatformTargetReader _reader;
    private readonly ISecretManager _secretManager;
    private readonly TimeProvider _time;
    private readonly ILogger<PlatformCommandRound> _logger;

    public PlatformCommandRound(
        ITenantDbContextFactory dbFactory,
        IPlatformCommandTakeover takeover,
        PlatformCommandVerifier verifier,
        IPlatformTargetObservationRecorder recorder,
        PlatformTargetReader reader,
        ISecretManager secretManager,
        TimeProvider time,
        ILogger<PlatformCommandRound> logger)
    {
        _dbFactory = dbFactory;
        _takeover = takeover;
        _verifier = verifier;
        _recorder = recorder;
        _reader = reader;
        _secretManager = secretManager;
        _time = time;
        _logger = logger;
    }

    public async Task<PlatformCommandRoundResult> RunAsync(Guid tenantId, bool observeBranches, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        var takenOver = await TakeOverStoppedAsync(db, tenantId, ct).ConfigureAwait(false);
        var (attempts, verified) = await VerifyDueAsync(db, ct).ConfigureAwait(false);
        var observed = observeBranches ? await ObserveBranchesAsync(db, tenantId, ct).ConfigureAwait(false) : 0;

        var result = new PlatformCommandRoundResult(takenOver, attempts, verified, observed);
        _logger.LogDebug(
            "Platform command round finished. TenantId={TenantId} TakenOver={TakenOver} VerificationAttempts={Attempts} Verified={Verified} BranchesObserved={Observed}",
            tenantId,
            result.TakenOver,
            result.VerificationAttempts,
            result.Verified,
            result.BranchesObserved);
        return result;
    }

    // ---- Takeover ---------------------------------------------------------------------------------------------------

    private async Task<int> TakeOverStoppedAsync(TenantDbContext db, Guid tenantId, CancellationToken ct)
    {
        var stoppedBefore = Now() - PlatformCommandWindow.StoppedRequestAge;
        var candidates = await db.PlatformCommands
            .AsNoTracking()
            .Where(c => (c.Status == PlatformCommandStatus.Pending || c.Status == PlatformCommandStatus.Sending)
                        && c.CreatedAt < stoppedBefore)
            .OrderBy(c => c.CreatedAt)
            .Select(c => c.Id)
            .Take(PlatformCommandWorkerSchedule.CommandsPerRound)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var changed = 0;
        foreach (var commandId in candidates)
        {
            try
            {
                var result = await _takeover.TryTakeOverAsync(tenantId, commandId, ct).ConfigureAwait(false);
                if (result is PlatformCommandTakeoverResult.Cancelled or PlatformCommandTakeoverResult.MarkedUnknown)
                    changed++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "Platform command takeover failed; it is tried again in a later round. CommandId={CommandId}", commandId);
            }
        }

        return changed;
    }

    // ---- Verification -----------------------------------------------------------------------------------------------

    private async Task<(int Attempts, int Verified)> VerifyDueAsync(TenantDbContext db, CancellationToken ct)
    {
        // A command the takeover just made Unknown is due at once, so it is read in this round.
        var now = Now();
        var due = await db.PlatformCommands
            .AsNoTracking()
            .Where(c => c.Status == PlatformCommandStatus.Unknown
                        && c.NextReadAt != null
                        && c.NextReadAt <= now
                        && (c.LockedUntil == null || c.LockedUntil <= now))
            .OrderBy(c => c.NextReadAt)
            .Select(c => c.Id)
            .Take(PlatformCommandWorkerSchedule.CommandsPerRound)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var attempts = 0;
        var verified = 0;
        foreach (var commandId in due)
        {
            try
            {
                var claimedUntil = await TryClaimAsync(db, commandId, ct).ConfigureAwait(false);
                if (claimedUntil is null)
                    continue;

                var result = await _verifier.VerifyAsync(db, commandId, claimedUntil.Value, ct).ConfigureAwait(false);
                if (result is PlatformVerificationAttempt.Verified or PlatformVerificationAttempt.NotVerified or PlatformVerificationAttempt.WindowEnded or PlatformVerificationAttempt.Rejected)
                    attempts++;
                if (result == PlatformVerificationAttempt.Verified)
                    verified++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Nothing was recorded: the claim expires and a later round takes the attempt up again.
                _logger.LogError(ex, "Platform command verification attempt failed; it is taken up again once its claim expires. CommandId={CommandId}", commandId);
            }
        }

        return (attempts, verified);
    }

    /// <summary>
    /// Claims a due command for <see cref="PlatformCommandWorkerSchedule.ClaimDuration"/> in one conditional update, so
    /// two Worker processes never read the same command at once. Null when another Worker holds it, or it is no longer
    /// due or Unknown.
    /// </summary>
    internal async Task<DateTime?> TryClaimAsync(TenantDbContext db, Guid commandId, CancellationToken ct)
    {
        var now = Now();
        var claimedUntil = now + PlatformCommandWorkerSchedule.ClaimDuration;
        var rows = await db.PlatformCommands
            .Where(c => c.Id == commandId
                        && c.Status == PlatformCommandStatus.Unknown
                        && c.NextReadAt != null
                        && c.NextReadAt <= now
                        && (c.LockedUntil == null || c.LockedUntil <= now))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.LockedUntil, claimedUntil), ct)
            .ConfigureAwait(false);
        return rows > 0 ? claimedUntil : null;
    }

    // ---- Branch observation -----------------------------------------------------------------------------------------

    private async Task<int> ObserveBranchesAsync(TenantDbContext db, Guid tenantId, CancellationToken ct)
    {
        var connections = await db.PlatformConnections
            .AsNoTracking()
            .Where(c => c.IsActive)
            .OrderBy(c => c.Platform)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var observed = 0;
        foreach (var connection in connections)
        {
            var store = _reader.StoreClient(connection.Platform.ToProviderPlatform());
            if (store is null || string.IsNullOrWhiteSpace(connection.StoreId))
                continue;

            try
            {
                if (await ObserveBranchAsync(tenantId, connection, store, ct).ConfigureAwait(false))
                    observed++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(
                    ex,
                    "Branch observation failed; the next one is due in {IntervalMinutes} minutes. ConnectionId={ConnectionId} Platform={Platform}",
                    PlatformCommandWorkerSchedule.BranchObservationInterval.TotalMinutes,
                    connection.Id,
                    connection.Platform);
            }
        }

        return observed;
    }

    private async Task<bool> ObserveBranchAsync(
        Guid tenantId,
        PlatformConnection connection,
        IPlatformStoreClient store,
        CancellationToken ct)
    {
        // The time the read starts, as the branch screen's read does: a command verified while a slow read was under way is
        // then newer than the read, which cannot undo it or look like drift.
        var readAt = Now();
        var read = await PlatformTargetReader
            .ReadBranchAsync(store, connection.ToProviderContext(_secretManager), ct)
            .ConfigureAwait(false);
        if (read.Status is not { } status)
        {
            _logger.LogWarning(
                "Branch observation read failed: {Outcome} ({Failure}). The next one is due in {IntervalMinutes} minutes. ConnectionId={ConnectionId} Platform={Platform} ProviderStatusCode={ProviderStatusCode}",
                read.Call.Outcome,
                read.Call.Failure,
                PlatformCommandWorkerSchedule.BranchObservationInterval.TotalMinutes,
                connection.Id,
                connection.Platform,
                read.Call.StatusCode);
            return false;
        }

        var result = await _recorder.RecordAsync(
                tenantId,
                new PlatformTargetObservationReport(
                    connection.Id,
                    PlatformTargetKind.Store,
                    connection.StoreId,
                    connection.StoreId,
                    connection.SupplierId,
                    status,
                    readAt,
                    read.WorkingHours),
                ct)
            .ConfigureAwait(false);
        return result != PlatformTargetObservationResult.NotRecorded;
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;
}

/// <summary>What one tenant's round did, for the Worker's diagnostics and the tests.</summary>
internal sealed record PlatformCommandRoundResult(int TakenOver, int VerificationAttempts, int Verified, int BranchesObserved);
