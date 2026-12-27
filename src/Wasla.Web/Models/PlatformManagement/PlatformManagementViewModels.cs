using Wasla.Domain.Enums;
using Wasla.Web.Models.Ui;
using Wasla.Web.PlatformManagement;

namespace Wasla.Web.Models.PlatformManagement;

/// <summary>The platform management entry page (WAS-273): one section per platform connection of the tenant.</summary>
public sealed class PlatformManagementIndexViewModel
{
    public required IReadOnlyList<PlatformManagementConnectionViewModel> Connections { get; init; }

    /// <summary>The user may open the platform connections page, so the page links to it.</summary>
    public bool CanManagePlatformConnections { get; init; }

    /// <summary>The connections whose branch Wasla reads and manages: each gets a branch card.</summary>
    public IEnumerable<PlatformManagementConnectionViewModel> ManagedBranches => Connections.Where(c => c.BranchReadUrl is not null);

    /// <summary>The connections without a branch card: inactive, or a platform Wasla offers no branch management for.</summary>
    public IEnumerable<PlatformManagementConnectionViewModel> OtherConnections => Connections.Where(c => c.BranchReadUrl is null);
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

    /// <summary>
    /// An active Yemeksepeti connection whose menu Wasla does not open (WAS-349, <see cref="YemeksepetiPartnerPanel"/>): its
    /// "Menu and products" text says the menu is edited in the Yemeksepeti Partner panel, with no link.
    /// </summary>
    public bool MenuInPartnerPanel { get; init; }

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

    /// <summary>Today in Turkey local time, the day the hours mark as today.</summary>
    public required DayOfWeek Today { get; init; }
}

/// <summary>
/// One option of the close's reason or duration (WAS-334): the posted value and the resource key of its label;
/// <see cref="Minutes"/> is the label's argument for a timed close.
/// </summary>
public sealed record PlatformBranchClosingChoice(string Value, string LabelKey, int? Minutes = null);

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

    /// <summary>The connection's platform, named in the sentence that says what the shown status means.</summary>
    public required FoodPlatform Platform { get; init; }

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
    /// The reason of the shown closure as a resource key (WAS-334, Yemeksepeti); null when the shown status is not a
    /// closure this response's read reported a reason for.
    /// </summary>
    public string? ClosedReasonKey { get; init; }

    /// <summary>When the shown timed closure ends, as the platform reported it; null when none.</summary>
    public ReceivedAtTimeModel? ClosedUntil { get; init; }

    /// <summary>
    /// The reasons a close may use, from this response's read (WAS-334); empty for a platform whose close takes none, and
    /// whenever Close is not offered.
    /// </summary>
    public IReadOnlyList<PlatformBranchClosingChoice> CloseReasons { get; init; } = [];

    /// <summary>The durations a close may use, from this response's read (WAS-334); empty exactly when <see cref="CloseReasons"/> is.</summary>
    public IReadOnlyList<PlatformBranchClosingChoice> CloseDurations { get; init; } = [];

    /// <summary>
    /// The address the card asks again while the branch's latest command is under way (WAS-280): it reads Wasla's
    /// database only, never the platform. Null when nothing is under way.
    /// </summary>
    public string? FollowUrl { get; init; }

    /// <summary>True while the latest command is under way: the branch's actions stay disabled (WAS-280).</summary>
    public bool ActionsDisabled { get; init; }

    /// <summary>
    /// The latest request as a trail: what was asked and when, then what the platform's verification showed. Null when
    /// the region shows no request (none, or one that was verified and needs no mention).
    /// </summary>
    public PlatformBranchRequestTrail? Trail { get; init; }

    /// <summary>The sentences under the actions, as resource keys: what pressing does, or why nothing can be pressed.</summary>
    public required IReadOnlyList<string> ActionHintKeys { get; init; }

    /// <summary>The resource key of <see cref="State"/>.</summary>
    public string StateKey => State switch
    {
        PlatformBranchShownState.Open => PlatformBranchText.Open,
        PlatformBranchShownState.Closed => PlatformBranchText.Closed,
        _ => PlatformBranchText.Unknown
    };

    /// <summary>The resource key of the sentence that says what <see cref="State"/> means; it takes the platform's name.</summary>
    public string MeaningKey => State switch
    {
        PlatformBranchShownState.Open => PlatformBranchText.OpenMeaning,
        PlatformBranchShownState.Closed => PlatformBranchText.ClosedMeaning,
        _ => PlatformBranchText.UnknownMeaning
    };
}

/// <summary>
/// The branch's latest request as the status region's trail shows it, from the latest command only: the status asked
/// for and when, then where the platform's verification stands and when Wasla last read the platform for it. It is the
/// user's request, never the provider's state.
/// </summary>
public sealed record PlatformBranchRequestTrail(
    PlatformTargetStatus Target,
    ReceivedAtTimeModel RequestedAt,
    PlatformBranchVerificationStep Verification,
    ReceivedAtTimeModel? LastCheckAt)
{
    /// <summary>The resource key of the request step ("asked to open", "asked to close").</summary>
    public string RequestKey => Target == PlatformTargetStatus.Open ? PlatformBranchText.RequestOpen : PlatformBranchText.RequestClose;

    /// <summary>The resource key of the verification step's name.</summary>
    public string VerificationKey => Verification switch
    {
        PlatformBranchVerificationStep.Verified => PlatformBranchText.TrailVerified,
        PlatformBranchVerificationStep.Uncertain => PlatformBranchText.TrailUncertain,
        PlatformBranchVerificationStep.Failed => PlatformBranchText.TrailFailed,
        PlatformBranchVerificationStep.Ended => PlatformBranchText.TrailEnded,
        _ => PlatformBranchText.TrailVerification
    };

    /// <summary>The resource key of the verification step's note, or null when it has none.</summary>
    public string? VerificationNoteKey => Verification switch
    {
        PlatformBranchVerificationStep.Sending => PlatformBranchText.TrailSending,
        PlatformBranchVerificationStep.Awaiting => PlatformBranchText.TrailAwaiting,
        PlatformBranchVerificationStep.Uncertain => PlatformBranchText.TrailUncertainNote,
        _ => null
    };
}

/// <summary>Where the platform's verification of the latest request stands, from the command's status.</summary>
public enum PlatformBranchVerificationStep
{
    /// <summary>Pending or Sending: the request is still being sent and read back.</summary>
    Sending = 0,

    /// <summary>Unknown while a verification read is still due (WAS-280).</summary>
    Awaiting,

    /// <summary>A read showed the requested status.</summary>
    Verified,

    /// <summary>Unknown after the window: no read confirmed it.</summary>
    Uncertain,

    /// <summary>The platform did not apply it.</summary>
    Failed,

    /// <summary>Cancelled or superseded: it ended without a result from the platform.</summary>
    Ended
}
