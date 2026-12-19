using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Enums;

namespace Wasla.Web.PlatformManagement;

/// <summary>The command-status badges of a branch or product (WAS-273).</summary>
public enum PlatformCommandBadgeKind
{
    /// <summary>The latest command is recorded or being sent and has no result yet.</summary>
    Verifying = 1,

    /// <summary>The latest command may have been applied, but no read confirmed it ("Sonuç belirsiz").</summary>
    ResultUncertain,

    /// <summary>The provider showed a state that differs from the last request while no command was open (recorded by the Worker).</summary>
    Drifted,

    /// <summary>The latest command was not applied.</summary>
    Failed,

    /// <summary>The platform does not offer the call for this store (a plain-text 404).</summary>
    NotSupported,

    /// <summary>
    /// The latest command was sent, no read has confirmed it yet, and a verification read is still due
    /// ("Doğrulama bekleniyor", WAS-280). Once no read remains it is <see cref="ResultUncertain"/>.
    /// </summary>
    AwaitingVerification
}

/// <summary>One badge: its kind, its <c>SharedResource</c> key and its Bootstrap colour class.</summary>
public sealed record PlatformCommandBadge(PlatformCommandBadgeKind Kind, string ResourceKey, string CssClass);

/// <summary>
/// Which badges a target shows (WAS-273), from its stored request state only. The branch card and the menu screen
/// (WAS-274) both use it with the shared partial <c>_PlatformCommandBadges</c>.
/// </summary>
public static class PlatformCommandBadges
{
    /// <param name="nowUtc">The time the screen shows the state at: an Unknown command awaits verification only until then (WAS-280).</param>
    public static IReadOnlyList<PlatformCommandBadge> For(PlatformTargetRequestView? request, DateTime nowUtc)
    {
        if (request is null)
            return [];

        var badges = new List<PlatformCommandBadge>(2);
        switch (request.LatestCommand)
        {
            case { Status: PlatformCommandStatus.Pending or PlatformCommandStatus.Sending }:
                badges.Add(Badge(PlatformCommandBadgeKind.Verifying));
                break;
            case { Status: PlatformCommandStatus.Unknown } unknown when unknown.AwaitsVerification(nowUtc):
                badges.Add(Badge(PlatformCommandBadgeKind.AwaitingVerification));
                break;
            case { Status: PlatformCommandStatus.Unknown }:
                badges.Add(Badge(PlatformCommandBadgeKind.ResultUncertain));
                break;
            case { Status: PlatformCommandStatus.Failed, Outcome: PlatformCommandOutcomes.NotSupported }:
                badges.Add(Badge(PlatformCommandBadgeKind.NotSupported));
                break;
            case { Status: PlatformCommandStatus.Failed or PlatformCommandStatus.Cancelled }:
                badges.Add(Badge(PlatformCommandBadgeKind.Failed));
                break;
        }

        if (request.Reconciliation == PlatformTargetReconciliation.Drifted)
            badges.Add(Badge(PlatformCommandBadgeKind.Drifted));

        return badges;
    }

    /// <summary>
    /// The badges of a request that is still followed (Figma Ö1, "Takipteki istekler"): being sent, awaiting verification or
    /// an uncertain result. The menu screen's script keeps the same list.
    /// </summary>
    public static bool IsFollowed(PlatformCommandBadgeKind kind) =>
        kind is PlatformCommandBadgeKind.Verifying or PlatformCommandBadgeKind.AwaitingVerification or PlatformCommandBadgeKind.ResultUncertain;

    public static PlatformCommandBadge Badge(PlatformCommandBadgeKind kind) => kind switch
    {
        PlatformCommandBadgeKind.Verifying => new(kind, PlatformCommandText.BadgeVerifying, "text-bg-info"),
        PlatformCommandBadgeKind.ResultUncertain => new(kind, PlatformCommandText.BadgeResultUncertain, "text-bg-warning"),
        PlatformCommandBadgeKind.Drifted => new(kind, PlatformCommandText.BadgeDrifted, "text-bg-secondary"),
        PlatformCommandBadgeKind.Failed => new(kind, PlatformCommandText.BadgeFailed, "text-bg-danger"),
        PlatformCommandBadgeKind.NotSupported => new(kind, PlatformCommandText.BadgeNotSupported, "text-bg-dark"),
        PlatformCommandBadgeKind.AwaitingVerification => new(kind, PlatformCommandText.BadgeAwaitingVerification, "text-bg-info"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };
}
