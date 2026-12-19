using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// How a command's result reaches its target row, shared by the request (<see cref="PlatformCommandService"/>, WAS-269)
/// and the Worker's verification attempts (<see cref="PlatformCommandVerifier"/>, WAS-272): the target follows a command
/// only while the command is its latest request (<c>DesiredVersion</c> equal).
/// </summary>
internal static class PlatformCommandTargets
{
    /// <summary>
    /// The target's reconciliation for a command result: <c>Verified</c> gives <c>InSync</c>, <c>Unknown</c> gives
    /// <c>Unknown</c>, <c>Failed</c> and <c>Cancelled</c> give <c>Failed</c>.
    /// </summary>
    public static PlatformTargetReconciliation ReconciliationFor(PlatformCommandStatus status) => status switch
    {
        PlatformCommandStatus.Verified => PlatformTargetReconciliation.InSync,
        PlatformCommandStatus.Unknown => PlatformTargetReconciliation.Unknown,
        _ => PlatformTargetReconciliation.Failed
    };

    /// <summary>
    /// The target's reconciliation, and a fresh observation when <paramref name="observedStatus"/> is set, only while
    /// <paramref name="command"/> is the target's latest request.
    /// </summary>
    public static Task<int> MarkLatestAsync(
        TenantDbContext db,
        PlatformCommand command,
        PlatformTargetReconciliation reconciliation,
        PlatformTargetStatus? observedStatus,
        DateTime observedAt,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var rows = db.PlatformTargetStates.Where(s =>
            s.ConnectionId == command.ConnectionId
            && s.TargetKind == command.TargetKind
            && s.ProviderTargetId == command.ProviderTargetId
            && s.DesiredVersion == command.DesiredVersion);

        if (observedStatus is { } seen)
        {
            return rows.ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Reconciliation, reconciliation)
                .SetProperty(x => x.ObservedStatus, seen)
                .SetProperty(x => x.ObservedAt, observedAt)
                .SetProperty(x => x.UpdatedAt, nowUtc), ct);
        }

        return rows.ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Reconciliation, reconciliation)
            .SetProperty(x => x.UpdatedAt, nowUtc), ct);
    }

    /// <summary>
    /// <see cref="MarkLatestAsync"/> for a price command (WAS-295): the reconciliation and, when
    /// <paramref name="observedPrice"/> is set, a fresh observed price, only while the command is the latest request.
    /// </summary>
    public static Task<int> MarkLatestPriceAsync(
        TenantDbContext db,
        PlatformCommand command,
        PlatformTargetReconciliation reconciliation,
        decimal? observedPrice,
        DateTime observedAt,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var rows = db.PlatformTargetStates.Where(s =>
            s.ConnectionId == command.ConnectionId
            && s.TargetKind == command.TargetKind
            && s.ProviderTargetId == command.ProviderTargetId
            && s.DesiredVersion == command.DesiredVersion);

        if (observedPrice is { } seen)
        {
            return rows.ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Reconciliation, reconciliation)
                .SetProperty(x => x.ObservedPrice, seen)
                .SetProperty(x => x.ObservedAt, observedAt)
                .SetProperty(x => x.UpdatedAt, nowUtc), ct);
        }

        return rows.ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Reconciliation, reconciliation)
            .SetProperty(x => x.UpdatedAt, nowUtc), ct);
    }

    /// <summary>A dotted key for a call that did not succeed, from the library's classification only.</summary>
    public static string DetailKey(string stage, PlatformCallResult result) =>
        $"PlatformCommand.{stage}.{result.Outcome}.{result.Failure}";
}
