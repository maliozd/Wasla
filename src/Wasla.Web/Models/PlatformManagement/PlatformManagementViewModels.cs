using Wasla.Domain.Enums;
using Wasla.Web.Models.Ui;
using Wasla.Web.PlatformManagement;

namespace Wasla.Web.Models.PlatformManagement;

/// <summary>The platform management entry page (WAS-273): one section per platform connection of the tenant.</summary>
public sealed class PlatformManagementIndexViewModel
{
    public required IReadOnlyList<PlatformManagementConnectionViewModel> Connections { get; init; }
}

/// <summary>One platform connection on the entry page.</summary>
public sealed class PlatformManagementConnectionViewModel
{
    public required Guid ConnectionId { get; init; }

    public required FoodPlatform Platform { get; init; }

    public required bool IsActive { get; init; }

    /// <summary>Wasla offers branch management for the platform.</summary>
    public required bool SupportsBranch { get; init; }

    /// <summary>Wasla offers menu management for the platform.</summary>
    public required bool SupportsMenu { get; init; }

    /// <summary>The menu screen of the connection (WAS-274); null when it opens no menu (inactive, or not offered).</summary>
    public string? MenuUrl { get; init; }

    /// <summary>Where the card reads the branch; null when it does not read (inactive, or not offered).</summary>
    public string? BranchReadUrl { get; init; }
}

/// <summary>A card's message instead of the branch: an inactive connection or a platform without branch management.</summary>
public sealed record PlatformBranchNoticeViewModel(string ResourceKey, bool NotSupported);

/// <summary>The branch card's body after a read: its status region and the working hours.</summary>
public sealed class PlatformBranchCardBodyViewModel
{
    public required PlatformBranchStatusViewModel Status { get; init; }

    /// <summary>The branch name the platform shows, or null.</summary>
    public string? BranchName { get; init; }

    /// <summary>The provider read succeeded, so <see cref="Hours"/> is what the platform reported.</summary>
    public required bool HoursRead { get; init; }

    /// <summary>The week, Monday first; null when the platform reported no hours or the read failed.</summary>
    public IReadOnlyList<PlatformBranchHoursDay>? Hours { get; init; }
}

/// <summary>What the main line shows as the branch's status.</summary>
public enum PlatformBranchShownState
{
    Unknown = 0,
    Open,
    Closed
}

/// <summary>
/// The branch card's status region (WAS-273): the observed status and when it was read, the last request when it differs,
/// the command badges, the latest command's result, the answer to the operator's own request, and the Open and Close
/// buttons with a server-generated idempotency key. Nothing here is the desired state presented as the provider's.
/// </summary>
public sealed class PlatformBranchStatusViewModel
{
    public required Guid ConnectionId { get; init; }

    /// <summary>The form action of the Open and Close buttons.</summary>
    public required string CommandUrl { get; init; }

    /// <summary>The idempotency key of the next press, new for every render.</summary>
    public required string IdempotencyKey { get; init; }

    /// <summary>The status the platform showed in <see cref="ObservedAt"/>'s read; Unknown when none or unrecognized.</summary>
    public required PlatformBranchShownState State { get; init; }

    /// <summary>When the shown status was read; null when nothing has been read from the platform.</summary>
    public ReceivedAtTimeModel? ObservedAt { get; init; }

    /// <summary>The read of this request failed and the main line shows an earlier stored read.</summary>
    public bool ObservationIsEarlier { get; init; }

    /// <summary>Why the read of this request failed, as a resource key; null when it succeeded or none was made.</summary>
    public string? ReadProblemKey { get; init; }

    /// <summary>The user's last request, shown only when it differs from the shown status.</summary>
    public PlatformTargetStatus? DesiredStatus { get; init; }

    public ReceivedAtTimeModel? DesiredAt { get; init; }

    public required IReadOnlyList<PlatformCommandBadge> Badges { get; init; }

    /// <summary>The latest command's result when it was not verified and is not this response's own answer.</summary>
    public PlatformCommandMessage? CommandDetail { get; init; }

    public ReceivedAtTimeModel? CommandRequestedAt { get; init; }

    /// <summary>
    /// The answer to the operator's request in this response, or the result of the command the card was following
    /// (WAS-280); null on a plain read.
    /// </summary>
    public PlatformCommandMessage? Feedback { get; init; }

    public required bool CanOpen { get; init; }

    public required bool CanClose { get; init; }

    /// <summary>
    /// The address the card asks again while the branch's latest command is under way (WAS-280): it reads Wasla's
    /// database only, never the platform. Null when nothing is under way.
    /// </summary>
    public string? FollowUrl { get; init; }

    /// <summary>True while the latest command is under way: the branch's actions stay disabled (WAS-280).</summary>
    public bool ActionsDisabled { get; init; }

    /// <summary>The resource key of <see cref="State"/>.</summary>
    public string StateKey => State switch
    {
        PlatformBranchShownState.Open => PlatformBranchText.Open,
        PlatformBranchShownState.Closed => PlatformBranchText.Closed,
        _ => PlatformBranchText.Unknown
    };
}
