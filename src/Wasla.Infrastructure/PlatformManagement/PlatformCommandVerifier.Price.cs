using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// One Worker verification attempt of an <c>Unknown</c> price command (WAS-295). It only reads, and never sends a write:
/// <list type="number">
/// <item>The provider's report on the queued write, under the command's <c>ProviderRequestId</c>.</item>
/// <item>Only when that report says the request is <c>COMPLETED</c> and the product's item succeeded: one menu read of
/// the branch, after the report.</item>
/// </list>
/// The command is <c>Verified</c> only when all agree: the request completed, the item succeeded and the menu shows the asked
/// price. An item of a completed request the provider reports failed makes the command <c>Failed</c> (<see cref="PlatformCommandOutcomes.ItemRejected"/>): its write
/// was refused, not applied. Anything else counts as one attempt of <see cref="PlatformCommandWindow.MaxPriceVerificationAttempts"/>:
/// a request still in progress, an item not listed yet, a status the client does not recognize, a failed read, or a menu
/// that does not show the price yet. A command without a request id cannot be verified: its first attempt reads nothing
/// and ends its window. Every record holds only while this Worker's claim and the attempt count are as it read them.
/// </summary>
internal sealed partial class PlatformCommandVerifier
{
    private async Task<PlatformVerificationAttempt> VerifyPriceAsync(
        TenantDbContext db,
        PlatformCommand command,
        PlatformConnection connection,
        DateTime claimedUntil,
        CancellationToken ct)
    {
        var platform = connection.Platform.ToProviderPlatform();
        var priceClient = _reader.PriceClient(platform);
        var menuClient = _reader.MenuClient(platform);

        PriceAttempt attempt;
        if (command.ProviderRequestId is not { } requestId)
            attempt = PriceAttempt.EndWindow("PlatformCommand.Verify.NoRequestId");
        else if (!connection.IsActive)
            attempt = PriceAttempt.NotVerified("PlatformCommand.Verify.ConnectionInactive");
        else if (priceClient is null || menuClient is null)
            attempt = PriceAttempt.NotVerified("PlatformCommand.Verify.CapabilityNotSupported");
        else
        {
            try
            {
                attempt = await ReadPriceAttemptAsync(priceClient, menuClient, connection, command, requestId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(
                    ex,
                    "Platform price command verification read failed. CommandId={CommandId} ConnectionId={ConnectionId}",
                    command.Id,
                    command.ConnectionId);
                attempt = PriceAttempt.NotVerified("PlatformCommand.Verify.Exception");
            }
        }

        return await RecordPriceAttemptAsync(db, command, claimedUntil, attempt, ct).ConfigureAwait(false);
    }

    private async Task<PriceAttempt> ReadPriceAttemptAsync(
        IPlatformProductPriceClient priceClient,
        IPlatformMenuClient menuClient,
        PlatformConnection connection,
        PlatformCommand command,
        string requestId,
        CancellationToken ct)
    {
        var context = connection.ToProviderContext(_secretManager);
        var report = await priceClient.ReadPriceRequestAsync(context, requestId, command.ProviderTargetId, ct).ConfigureAwait(false);
        if (!report.IsSuccess)
        {
            var detail = PlatformCommandTargets.DetailKey("Verify.Request", report.Call);
            // 401, 403 or plain-text 404: no later read can succeed, so the window ends now.
            return report.Outcome is PlatformCallOutcome.AuthFailed or PlatformCallOutcome.NotSupported
                ? PriceAttempt.EndWindow(detail)
                : PriceAttempt.NotVerified(detail);
        }

        // A result counts only once the provider reports the whole request COMPLETED; until then an item's status is not
        // final, and a final command would let the product's next price be written while this request is still queued.
        if (report.Value.Progress != PlatformPriceRequestProgress.Completed)
            return PriceAttempt.NotVerified($"PlatformCommand.Verify.Request.{report.Value.Progress}");

        switch (report.Value.Item)
        {
            case PlatformPriceItemOutcome.Failed:
                return PriceAttempt.Rejected();
            case PlatformPriceItemOutcome.Missing:
                return PriceAttempt.NotVerified("PlatformCommand.Verify.Request.ItemMissing");
            case PlatformPriceItemOutcome.Unknown:
                return PriceAttempt.NotVerified("PlatformCommand.Verify.Request.ItemUnrecognized");
        }

        // The item succeeded: a fresh menu read, started after that report, must show the price.
        var menu = await PlatformTargetReader.ReadProductPriceAsync(menuClient, context, command.ProviderTargetId, ct).ConfigureAwait(false);
        if (!menu.Call.IsSuccess)
            return PriceAttempt.NotVerified(PlatformCommandTargets.DetailKey("Verify.Menu", menu.Call));
        if (!menu.Listed)
            return PriceAttempt.NotVerified("PlatformCommand.Verify.TargetMissing");

        return menu.Price == command.TargetPrice
            ? PriceAttempt.Verified(menu.Price!.Value)
            : PriceAttempt.NotVerified("PlatformCommand.Verify.NotInTarget", menu.Price);
    }

    private async Task<PlatformVerificationAttempt> RecordPriceAttemptAsync(
        TenantDbContext db,
        PlatformCommand command,
        DateTime claimedUntil,
        PriceAttempt attempt,
        CancellationToken ct)
    {
        var attemptsBefore = command.VerificationAttempts;
        var number = attemptsBefore + 1;
        // The time the read ended, as for status commands: an overlapping slower read must not count as newer.
        var readAt = Now();
        var seenPrice = attempt.SeenPrice;
        DateTime? readBackAt = seenPrice is null ? command.ReadBackAt : readAt;
        var readBackPrice = seenPrice ?? command.ReadBackPrice;

        PlatformCommandStatus status;
        string? outcome;
        DateTime? nextReadAt;
        PlatformVerificationAttempt result;
        switch (attempt.Kind)
        {
            case PriceAttemptKind.Verified:
                (status, outcome, nextReadAt, result) = (PlatformCommandStatus.Verified, PlatformCommandOutcomes.Verified, null, PlatformVerificationAttempt.Verified);
                break;
            case PriceAttemptKind.Rejected:
                (status, outcome, nextReadAt, result) = (PlatformCommandStatus.Failed, PlatformCommandOutcomes.ItemRejected, null, PlatformVerificationAttempt.Rejected);
                break;
            default:
                nextReadAt = attempt.Kind == PriceAttemptKind.EndWindow
                    ? null
                    : PlatformCommandWindow.NextReadAt(PlatformTargetKind.ProductPrice, command.UnknownAt ?? command.CreatedAt, number);
                (status, outcome, result) = (
                    PlatformCommandStatus.Unknown,
                    command.Outcome,
                    nextReadAt is null ? PlatformVerificationAttempt.WindowEnded : PlatformVerificationAttempt.NotVerified);
                break;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var rows = await db.PlatformCommands
            .Where(c => c.Id == command.Id
                        && c.Status == PlatformCommandStatus.Unknown
                        && c.VerificationAttempts == attemptsBefore
                        && c.LockedUntil == claimedUntil)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.Status, status)
                .SetProperty(c => c.Outcome, outcome)
                .SetProperty(c => c.LastError, attempt.Kind == PriceAttemptKind.Rejected ? attempt.Detail : command.LastError)
                .SetProperty(c => c.ReadBackPrice, readBackPrice)
                .SetProperty(c => c.ReadBackAt, readBackAt)
                .SetProperty(c => c.VerificationAttempts, number)
                .SetProperty(c => c.NextReadAt, nextReadAt)
                .SetProperty(c => c.LockedUntil, (DateTime?)null)
                .SetProperty(c => c.UpdatedAt, readAt), ct)
            .ConfigureAwait(false);
        if (rows <= 0)
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            _logger.LogDebug(
                "Platform price command verification result dropped: the command changed or another Worker took the attempt. CommandId={CommandId} Attempt={Attempt}",
                command.Id,
                number);
            return PlatformVerificationAttempt.Dropped;
        }

        // The target follows while the command is its latest request: its reconciliation, and a price a read showed.
        if (status != PlatformCommandStatus.Unknown || seenPrice is not null)
        {
            await PlatformCommandTargets
                .MarkLatestPriceAsync(db, command, PlatformCommandTargets.ReconciliationFor(status), seenPrice, readAt, readAt, ct)
                .ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);

        var level = result switch
        {
            PlatformVerificationAttempt.Verified => LogLevel.Information,
            PlatformVerificationAttempt.NotVerified when attempt.Detail is "PlatformCommand.Verify.Request.ItemMissing" or "PlatformCommand.Verify.NotInTarget" => LogLevel.Information,
            _ => LogLevel.Warning
        };
        _logger.Log(
            level,
            "Platform price command verification read {Attempt} of {MaxAttempts}: {Result} ({Detail}). Next read at {NextReadAt}. CommandId={CommandId} ConnectionId={ConnectionId}",
            number,
            PlatformCommandWindow.MaxPriceVerificationAttempts,
            result,
            attempt.Detail,
            nextReadAt,
            command.Id,
            command.ConnectionId);
        return result;
    }

    private enum PriceAttemptKind
    {
        Verified,
        Rejected,
        NotVerified,
        EndWindow
    }

    /// <summary>What one price attempt found: its kind, a dotted detail key and the price a menu read showed, if any.</summary>
    private sealed record PriceAttempt(PriceAttemptKind Kind, string Detail, decimal? SeenPrice)
    {
        public static PriceAttempt Verified(decimal price) => new(PriceAttemptKind.Verified, "PlatformCommand.Verified", price);

        public static PriceAttempt Rejected() => new(PriceAttemptKind.Rejected, "PlatformCommand.Verify.Request.ItemFailed", null);

        public static PriceAttempt NotVerified(string detail, decimal? seen = null) => new(PriceAttemptKind.NotVerified, detail, seen);

        public static PriceAttempt EndWindow(string detail) => new(PriceAttemptKind.EndWindow, detail, null);
    }
}
