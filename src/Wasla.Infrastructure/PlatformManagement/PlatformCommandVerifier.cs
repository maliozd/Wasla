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
/// One Worker verification attempt of an <c>Unknown</c> command (WAS-272; decision record, "Unknown resolution window",
/// attempts 2 to 5): one read of the target through <see cref="PlatformTargetReader"/>, the read the request's
/// read-back uses, recorded with <see cref="PlatformCommandTargets"/>, as the request records its result. It only reads:
/// it never sends a write.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A read that shows the target makes the command <c>Verified</c> and its target <c>InSync</c>.</item>
/// <item>Any other read counts as one attempt and is not repeated: a read that shows another state, a failed read
/// (timeout, 5xx, 429, a branch lookup that does not find the store) or a read that throws. The next attempt is due
/// at <see cref="PlatformCommandWindow.NextReadAt"/>; after the fifth there is none, and the command stays <c>Unknown</c>
/// for good.</item>
/// <item>A read answered 401, 403 or plain-text 404 ends the window at once: no later read can succeed.</item>
/// <item>A connection whose store changed, or that was removed, makes the command <c>Cancelled</c> without a read.
/// An inactive connection, or a platform that no longer has the client, is not read: the attempt counts as failed.</item>
/// <item>Host shutdown during the read records nothing: the claim expires and a later round takes the attempt up.</item>
/// <item>Every record holds only while this Worker's claim and the attempt count are as it read them, so an attempt is
/// recorded once even when an expired claim let two Workers read it.</item>
/// </list>
/// </remarks>
internal sealed partial class PlatformCommandVerifier
{
    private readonly PlatformTargetReader _reader;
    private readonly ISecretManager _secretManager;
    private readonly TimeProvider _time;
    private readonly ILogger<PlatformCommandVerifier> _logger;

    public PlatformCommandVerifier(
        PlatformTargetReader reader,
        ISecretManager secretManager,
        TimeProvider time,
        ILogger<PlatformCommandVerifier> logger)
    {
        _reader = reader;
        _secretManager = secretManager;
        _time = time;
        _logger = logger;
    }

    /// <summary>One attempt of a command this Worker claimed until <paramref name="claimedUntil"/>.</summary>
    public async Task<PlatformVerificationAttempt> VerifyAsync(TenantDbContext db, Guid commandId, DateTime claimedUntil, CancellationToken ct)
    {
        var command = await db.PlatformCommands.AsNoTracking().FirstOrDefaultAsync(c => c.Id == commandId, ct).ConfigureAwait(false);
        if (command is not { Status: PlatformCommandStatus.Unknown, NextReadAt: not null } || command.LockedUntil != claimedUntil)
            return PlatformVerificationAttempt.NotClaimed;

        // Before each window read the store snapshot must still be the connection's: nothing is read from an old store.
        var connection = await db.PlatformConnections
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == command.ConnectionId, ct)
            .ConfigureAwait(false);
        if (connection is null)
            return await CancelAsync(db, command, claimedUntil, PlatformCommandOutcomes.ConnectionRemoved, ct).ConfigureAwait(false);
        if (!OrderStoreIdentity.SameStore(command.StoreIdSnapshot, command.SupplierIdSnapshot, connection))
            return await CancelAsync(db, command, claimedUntil, PlatformCommandOutcomes.StoreChanged, ct).ConfigureAwait(false);

        // A price command (WAS-295) is verified from the provider's report on its queued write and a menu read.
        if (command.TargetKind == PlatformTargetKind.ProductPrice)
            return await VerifyPriceAsync(db, command, connection, claimedUntil, ct).ConfigureAwait(false);

        PlatformTargetRead? read = null;
        string detail;
        var readTarget = _reader.ReadFor(connection.Platform.ToProviderPlatform(), command.TargetKind, command.ProviderTargetId);
        if (!connection.IsActive)
        {
            detail = "PlatformCommand.Verify.ConnectionInactive";
        }
        else if (readTarget is null)
        {
            detail = "PlatformCommand.Verify.CapabilityNotSupported";
        }
        else
        {
            try
            {
                read = await readTarget(connection.ToProviderContext(_secretManager), ct).ConfigureAwait(false);
                detail = read.Value.Status is not null
                    ? "PlatformCommand.Verify.NotInTarget"
                    : read.Value.Call.IsSuccess
                        ? "PlatformCommand.Verify.TargetMissing"
                        : PlatformCommandTargets.DetailKey("Verify", read.Value.Call);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(
                    ex,
                    "Platform command verification read failed. CommandId={CommandId} ConnectionId={ConnectionId} TargetKind={TargetKind}",
                    command.Id,
                    command.ConnectionId,
                    command.TargetKind);
                detail = "PlatformCommand.Verify.Exception";
            }
        }

        return await RecordAttemptAsync(db, command, claimedUntil, read, detail, ct).ConfigureAwait(false);
    }

    private async Task<PlatformVerificationAttempt> RecordAttemptAsync(
        TenantDbContext db,
        PlatformCommand command,
        DateTime claimedUntil,
        PlatformTargetRead? read,
        string detail,
        CancellationToken ct)
    {
        var attemptsBefore = command.VerificationAttempts;
        var attempt = attemptsBefore + 1;
        // The time the read ended, unlike an observation's start: a slow read that overlapped this one may carry the state
        // from before the write, and must not count as newer than the confirmation.
        var readAt = Now();
        var readStatus = read?.Status;

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var claimed = db.PlatformCommands.Where(c => c.Id == command.Id
                                                     && c.Status == PlatformCommandStatus.Unknown
                                                     && c.VerificationAttempts == attemptsBefore
                                                     && c.LockedUntil == claimedUntil);
        int rows;
        PlatformVerificationAttempt result;
        DateTime? nextReadAt = null;
        if (readStatus == command.TargetStatus)
        {
            rows = await claimed
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Status, PlatformCommandStatus.Verified)
                    .SetProperty(c => c.Outcome, PlatformCommandOutcomes.Verified)
                    .SetProperty(c => c.ReadBackStatus, readStatus)
                    .SetProperty(c => c.ReadBackAt, readAt)
                    .SetProperty(c => c.VerificationAttempts, attempt)
                    .SetProperty(c => c.NextReadAt, (DateTime?)null)
                    .SetProperty(c => c.LockedUntil, (DateTime?)null)
                    .SetProperty(c => c.UpdatedAt, readAt), ct)
                .ConfigureAwait(false);
            result = PlatformVerificationAttempt.Verified;
        }
        else
        {
            // 401, 403 or plain-text 404: no later read can succeed, so the window ends now.
            var windowEnded = read?.Call.Outcome is PlatformCallOutcome.AuthFailed or PlatformCallOutcome.NotSupported;
            nextReadAt = windowEnded ? null : PlatformCommandWindow.NextReadAt(command.UnknownAt ?? command.CreatedAt, attempt);
            rows = readStatus is { } seen
                ? await claimed
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(c => c.ReadBackStatus, seen)
                        .SetProperty(c => c.ReadBackAt, readAt)
                        .SetProperty(c => c.VerificationAttempts, attempt)
                        .SetProperty(c => c.NextReadAt, nextReadAt)
                        .SetProperty(c => c.LockedUntil, (DateTime?)null)
                        .SetProperty(c => c.UpdatedAt, readAt), ct)
                    .ConfigureAwait(false)
                : await claimed
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(c => c.VerificationAttempts, attempt)
                        .SetProperty(c => c.NextReadAt, nextReadAt)
                        .SetProperty(c => c.LockedUntil, (DateTime?)null)
                        .SetProperty(c => c.UpdatedAt, readAt), ct)
                    .ConfigureAwait(false);
            result = nextReadAt is null ? PlatformVerificationAttempt.WindowEnded : PlatformVerificationAttempt.NotVerified;
        }

        if (rows <= 0)
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            _logger.LogDebug(
                "Platform command verification result dropped: the command changed or another Worker took the attempt. CommandId={CommandId} Attempt={Attempt}",
                command.Id,
                attempt);
            return PlatformVerificationAttempt.Dropped;
        }

        // The target follows while the command is its latest request, with the read as a fresh observation.
        if (readStatus is { } observed)
        {
            var reconciliation = PlatformCommandTargets.ReconciliationFor(
                result == PlatformVerificationAttempt.Verified ? PlatformCommandStatus.Verified : PlatformCommandStatus.Unknown);
            await PlatformCommandTargets.MarkLatestAsync(db, command, reconciliation, observed, readAt, readAt, ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        LogAttempt(command, result, attempt, detail, nextReadAt, read);
        return result;
    }

    /// <summary>The connection's store changed or the connection was removed: Unknown → Cancelled, nothing read.</summary>
    private async Task<PlatformVerificationAttempt> CancelAsync(
        TenantDbContext db,
        PlatformCommand command,
        DateTime claimedUntil,
        string outcome,
        CancellationToken ct)
    {
        var nowUtc = Now();
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var rows = await db.PlatformCommands
            .Where(c => c.Id == command.Id && c.Status == PlatformCommandStatus.Unknown && c.LockedUntil == claimedUntil)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.Status, PlatformCommandStatus.Cancelled)
                .SetProperty(c => c.Outcome, outcome)
                .SetProperty(c => c.NextReadAt, (DateTime?)null)
                .SetProperty(c => c.LockedUntil, (DateTime?)null)
                .SetProperty(c => c.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false);
        if (rows <= 0)
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return PlatformVerificationAttempt.Dropped;
        }

        await PlatformCommandTargets
            .MarkLatestAsync(db, command, PlatformCommandTargets.ReconciliationFor(PlatformCommandStatus.Cancelled), null, default, nowUtc, ct)
            .ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);

        _logger.LogWarning(
            "Platform command cancelled in its verification window: {Outcome}. Nothing is read from the old store. CommandId={CommandId} ConnectionId={ConnectionId} TargetKind={TargetKind}",
            outcome,
            command.Id,
            command.ConnectionId,
            command.TargetKind);
        return PlatformVerificationAttempt.Cancelled;
    }

    private void LogAttempt(
        PlatformCommand command,
        PlatformVerificationAttempt result,
        int attempt,
        string detail,
        DateTime? nextReadAt,
        PlatformTargetRead? read)
    {
        switch (result)
        {
            case PlatformVerificationAttempt.Verified:
                _logger.LogInformation(
                    "Platform command verified by verification read {Attempt} of {MaxAttempts}. CommandId={CommandId} ConnectionId={ConnectionId} TargetKind={TargetKind} TargetStatus={TargetStatus}",
                    attempt,
                    PlatformCommandWindow.MaxVerificationAttempts,
                    command.Id,
                    command.ConnectionId,
                    command.TargetKind,
                    command.TargetStatus);
                break;
            case PlatformVerificationAttempt.WindowEnded:
                _logger.LogWarning(
                    "Platform command stays Unknown: its verification window ended after read {Attempt} of {MaxAttempts} ({Detail}). It is not read again. CommandId={CommandId} ConnectionId={ConnectionId} TargetKind={TargetKind} TargetStatus={TargetStatus} ReadBackStatus={ReadBackStatus}",
                    attempt,
                    PlatformCommandWindow.MaxVerificationAttempts,
                    detail,
                    command.Id,
                    command.ConnectionId,
                    command.TargetKind,
                    command.TargetStatus,
                    read?.Status);
                break;
            default:
                _logger.Log(
                    read is { Call.IsSuccess: true } ? LogLevel.Information : LogLevel.Warning,
                    "Platform command verification read {Attempt} of {MaxAttempts} did not confirm the target ({Detail}). Next read at {NextReadAt}. CommandId={CommandId} ConnectionId={ConnectionId} TargetKind={TargetKind} TargetStatus={TargetStatus} ReadBackStatus={ReadBackStatus}",
                    attempt,
                    PlatformCommandWindow.MaxVerificationAttempts,
                    detail,
                    nextReadAt,
                    command.Id,
                    command.ConnectionId,
                    command.TargetKind,
                    command.TargetStatus,
                    read?.Status);
                break;
        }
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;
}

/// <summary>What one verification attempt did.</summary>
internal enum PlatformVerificationAttempt
{
    /// <summary>The command was not this Worker's to read: it left Unknown, its window ended, or another claim holds it.</summary>
    NotClaimed,

    /// <summary>The read showed the target: the command is Verified.</summary>
    Verified,

    /// <summary>The attempt counted without confirming the target; the next one is due later.</summary>
    NotVerified,

    /// <summary>The attempt counted, and the window ended: the command stays Unknown and is not read again.</summary>
    WindowEnded,

    /// <summary>The connection's store changed or the connection was removed: the command is Cancelled, nothing was read.</summary>
    Cancelled,

    /// <summary>The command changed or another Worker took the attempt before this result was recorded: nothing recorded.</summary>
    Dropped,

    /// <summary>A price command (WAS-295) whose item the provider reported failed: the command is Failed, nothing was applied.</summary>
    Rejected
}
