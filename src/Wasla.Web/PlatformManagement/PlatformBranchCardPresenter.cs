using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Orders;
using Wasla.Application.Time;
using Wasla.Domain.Enums;
using Wasla.Web.Models.PlatformManagement;
using Wasla.Web.Models.Reports;
using Wasla.Web.Models.Ui;

namespace Wasla.Web.PlatformManagement;

/// <summary>
/// Builds the branch card's view models from what <see cref="IPlatformBranchQuery"/> read and what
/// <see cref="IPlatformCommandService"/> answered (WAS-273). The main line is always a state the provider showed, with
/// the time it was read: the newest of the fresh read and the stored one, which is newer only when a command finished
/// while the card was reading. The user's request is shown only as a request, next to its command status.
/// </summary>
public static class PlatformBranchCardPresenter
{
    /// <param name="nowUtc">The time the card shows the state at (WAS-280: whether a command is still under way).</param>
    public static PlatformBranchCardBodyViewModel Body(PlatformBranchView branch, string commandUrl, string idempotencyKey, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(branch);
        var read = branch.ProviderRead;
        var succeeded = read is { Outcome: PlatformBranchReadOutcome.Succeeded };
        return new PlatformBranchCardBodyViewModel
        {
            Status = Status(branch, commandUrl, idempotencyKey, answer: null, nowUtc),
            BranchName = succeeded ? read!.BranchName : null,
            HoursRead = succeeded,
            Hours = succeeded && read!.WorkingHours is { Count: > 0 } hours ? PlatformBranchHours.ForWeek(hours) : null,
            Today = TurkeyLocal(nowUtc).DayOfWeek
        };
    }

    /// <param name="answer">The operator's own command answer in this response, or null on a read.</param>
    /// <param name="nowUtc">The time the card shows the state at (WAS-280: whether a command is still under way).</param>
    /// <param name="followedCommandId">
    /// The command the card was following when it asked again (WAS-280). While it is the branch's latest command, its
    /// message is shown as the answer, as for the operator's own press: "awaiting verification" while it is under way, then
    /// its result.
    /// </param>
    public static PlatformBranchStatusViewModel Status(
        PlatformBranchView branch,
        string commandUrl,
        string idempotencyKey,
        PlatformCommandResult? answer,
        DateTime nowUtc,
        Guid? followedCommandId = null)
    {
        ArgumentNullException.ThrowIfNull(branch);

        PlatformTargetObservation? shown;
        string? readProblem = null;
        var earlier = false;
        // The closure details of this response's read (WAS-334). They describe the main line only while it shows that
        // read, not a newer stored observation.
        PlatformBranchAvailabilityView? availability = null;
        var showsFreshRead = false;
        if (branch.ProviderRead is { Outcome: PlatformBranchReadOutcome.Succeeded, Observed: { } fresh } freshRead)
        {
            shown = Newest(fresh, branch.LastObservation);
            availability = freshRead.Availability;
            showsFreshRead = ReferenceEquals(shown, fresh);
        }
        else
        {
            shown = Newest(branch.LastObservation, answer?.Observed);
            if (branch.ProviderRead is { } failed)
            {
                readProblem = ReadProblemKey(failed.Outcome, branch.Platform);
                earlier = shown is not null;
            }
        }

        var state = shown?.Status switch
        {
            PlatformTargetStatus.Open => PlatformBranchShownState.Open,
            PlatformTargetStatus.Closed => PlatformBranchShownState.Closed,
            _ => PlatformBranchShownState.Unknown
        };

        var request = branch.Request;
        var desired = request.DesiredStatus is { } wanted && wanted != shown?.Status ? wanted : (PlatformTargetStatus?)null;

        var latest = request.LatestCommand;
        var ownCommand = answer?.Command?.Id;
        var followed = followedCommandId is { } followId && latest is not null && latest.Id == followId ? latest : null;
        var detail = latest is { Status: not (PlatformCommandStatus.Verified or PlatformCommandStatus.Superseded) }
                     && latest.Id != ownCommand
                     && followed is null
            ? PlatformCommandFeedback.ForCommand(latest.Status, latest.Outcome, latest.TargetStatus, latest.AwaitsVerification(nowUtc))
            : null;

        // While the latest command is under way the card keeps the branch's actions disabled and asks Wasla again; the
        // address reads the database only, never the platform (WAS-280).
        var inProgress = latest is not null && latest.IsInProgress(nowUtc);
        var feedback = answer is not null
            ? PlatformCommandFeedback.ForAnswer(answer, nowUtc)
            : followed is not null
                ? PlatformCommandFeedback.ForCommand(followed.Status, followed.Outcome, followed.TargetStatus, followed.AwaitsVerification(nowUtc))
                : null;

        // The latest request is told as a trail whenever the region has something to say about it: the operator's own
        // press or the command the card follows, a result that was not verified, a request that differs from the shown
        // status, or a badge. A request that was verified and agrees with the platform needs no mention, as before.
        var badges = PlatformCommandBadges.For(request, nowUtc);
        var trail = latest is not null && (latest.Id == ownCommand || followed is not null || detail is not null || desired is not null || badges.Count > 0)
            ? new PlatformBranchRequestTrail(
                latest.TargetStatus,
                Time(latest.CreatedAt),
                Step(latest, nowUtc),
                latest.ReadBackAt is { } checkedAt ? Time(checkedAt) : null)
            : null;

        // Both while the state is unknown; otherwise the change away from the shown state. Pressing again after
        // "result uncertain" is the same button, with a new key.
        var canOpen = state != PlatformBranchShownState.Open;
        var canClose = state != PlatformBranchShownState.Closed;

        // A platform whose close takes a reason and a duration (WAS-334): nothing is offered while it does not let the
        // restaurant change the state, and Close only with the reasons and durations this response's read offered.
        string? closeHint = null;
        if (availability is { Changeable: false })
        {
            canOpen = false;
            canClose = false;
            closeHint = PlatformBranchText.HintNotChangeable;
        }
        else if (branch.ClosingTakesDetails && canClose
                 && availability is not { CloseReasons.Count: > 0, Closings.Count: > 0 })
        {
            canClose = false;
            closeHint = availability is null ? PlatformBranchText.HintCloseNeedsRead : PlatformBranchText.HintCloseNotOffered;
        }

        var closeReasons = canClose && branch.ClosingTakesDetails && availability is not null
            ? availability.CloseReasons
                .Select(r => new PlatformBranchClosingChoice(PlatformBranchClosingForm.ReasonValue(r), PlatformBranchClosingForm.ReasonKey(r)))
                .ToList()
            : [];
        var closeDurations = closeReasons.Count > 0
            ? availability!.Closings
                .Select(c => new PlatformBranchClosingChoice(PlatformBranchClosingForm.DurationValue(c), PlatformBranchClosingForm.DurationKey(c.Kind), c.Minutes))
                .ToList()
            : [];

        var closure = showsFreshRead && state == PlatformBranchShownState.Closed ? availability : null;

        return new PlatformBranchStatusViewModel
        {
            ConnectionId = branch.ConnectionId,
            Platform = branch.Platform,
            CommandUrl = commandUrl,
            IdempotencyKey = idempotencyKey,
            State = state,
            ObservedAt = shown is null ? null : Time(shown.ObservedAt),
            ObservationIsEarlier = earlier,
            ReadProblemKey = readProblem,
            DesiredStatus = desired,
            DesiredAt = desired is null || request.DesiredAt is not { } desiredAt ? null : Time(desiredAt),
            Badges = badges,
            CommandDetail = detail,
            CommandRequestedAt = detail is null ? null : Time(latest!.CreatedAt),
            Feedback = feedback,
            FollowUrl = inProgress ? $"{commandUrl}?command={latest!.Id:D}" : null,
            ActionsDisabled = inProgress,
            Trail = trail,
            ActionHintKeys = ActionHints(inProgress, latest, canOpen, canClose, closeHint),
            CanOpen = canOpen,
            CanClose = canClose,
            ClosedReasonKey = closure?.ClosedReason is { } reason ? PlatformBranchClosingForm.ReasonKey(reason) : null,
            ClosedUntil = closure?.ClosedUntilUtc is { } until ? Time(until) : null,
            CloseReasons = closeReasons,
            CloseDurations = closeDurations
        };
    }

    private static PlatformBranchVerificationStep Step(PlatformLatestCommandView command, DateTime nowUtc) => command.Status switch
    {
        PlatformCommandStatus.Pending or PlatformCommandStatus.Sending => PlatformBranchVerificationStep.Sending,
        PlatformCommandStatus.Unknown when command.AwaitsVerification(nowUtc) => PlatformBranchVerificationStep.Awaiting,
        PlatformCommandStatus.Unknown => PlatformBranchVerificationStep.Uncertain,
        PlatformCommandStatus.Verified => PlatformBranchVerificationStep.Verified,
        PlatformCommandStatus.Failed => PlatformBranchVerificationStep.Failed,
        _ => PlatformBranchVerificationStep.Ended
    };

    /// <summary>
    /// What the actions do: while a command is under way, why nothing can be pressed; otherwise that a press after an
    /// uncertain result is a new request, and what the offered button does (Close asks first, Open does not).
    /// <paramref name="closeHint"/> says why Close, or every action, is not offered (WAS-334).
    /// </summary>
    private static IReadOnlyList<string> ActionHints(bool inProgress, PlatformLatestCommandView? latest, bool canOpen, bool canClose, string? closeHint)
    {
        if (inProgress)
            return [PlatformBranchText.HintUnderWay];

        var hints = new List<string>();
        if (latest is { Status: PlatformCommandStatus.Unknown } && (canOpen || canClose))
            hints.Add(PlatformBranchText.HintPressAgain);
        if (canOpen || canClose)
        {
            hints.Add(canOpen && canClose ? PlatformBranchText.HintBoth
                : canClose ? PlatformBranchText.HintClose
                : PlatformBranchText.HintOpen);
        }

        if (closeHint is not null)
            hints.Add(closeHint);
        return hints;
    }

    /// <summary>
    /// Why a read failed, as a resource key. A Yemeksepeti connection without its chain code gets its own sentence: the
    /// restaurant cannot set it on the Platform Connections page (WAS-334).
    /// </summary>
    public static string ReadProblemKey(PlatformBranchReadOutcome outcome, FoodPlatform platform = default) => outcome switch
    {
        PlatformBranchReadOutcome.NotConfigured when platform == FoodPlatform.Yemeksepeti => PlatformBranchText.ReadFailedNotConfiguredChainCode,
        PlatformBranchReadOutcome.StoreNotFound => PlatformBranchText.ReadFailedStoreNotFound,
        PlatformBranchReadOutcome.AuthFailed => PlatformBranchText.ReadFailedAuthFailed,
        PlatformBranchReadOutcome.NotSupported => PlatformBranchText.ReadFailedNotSupported,
        PlatformBranchReadOutcome.Throttled => PlatformBranchText.ReadFailedThrottled,
        PlatformBranchReadOutcome.Rejected => PlatformBranchText.ReadFailedRejected,
        PlatformBranchReadOutcome.NotConfigured => PlatformBranchText.ReadFailedNotConfigured,
        _ => PlatformBranchText.ReadFailedUnavailable
    };

    /// <summary>
    /// The resource key of the platform's name on the branch screen: the name the platform menu and the reports use, so
    /// the Trendyol platform reads Trendyol GO.
    /// </summary>
    public static string PlatformNameKey(FoodPlatform platform) => ReportFormat.PlatformKey(platform);

    /// <summary>A stored UTC time as the tenant pages show it: Turkey local time, the date only when it is not today.</summary>
    public static ReceivedAtTimeModel Time(DateTime utc)
    {
        var value = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return new ReceivedAtTimeModel(
            value,
            TurkeyLocal(value),
            OrdersReceivedAtQueryRange.GetTurkeyLocalToday());
    }

    private static DateTime TurkeyLocal(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZoneHelper.ResolveTurkeyTimeZone());

    private static PlatformTargetObservation? Newest(PlatformTargetObservation? first, PlatformTargetObservation? second) =>
        first is null ? second
        : second is null ? first
        : second.ObservedAt > first.ObservedAt ? second : first;
}

/// <summary>The branch card's own resource keys (WAS-273); the shared command keys are in <see cref="PlatformCommandText"/>.</summary>
public static class PlatformBranchText
{
    public const string Open = "PlatformManagement.Branch.Open";
    public const string Closed = "PlatformManagement.Branch.Closed";
    public const string Unknown = "PlatformManagement.Branch.Unknown";

    public const string OpenMeaning = "PlatformManagement.Branch.OpenMeaning";
    public const string ClosedMeaning = "PlatformManagement.Branch.ClosedMeaning";
    public const string UnknownMeaning = "PlatformManagement.Branch.UnknownMeaning";

    public const string HintOpen = "PlatformManagement.Branch.HintOpen";
    public const string HintClose = "PlatformManagement.Branch.HintClose";
    public const string HintBoth = "PlatformManagement.Branch.HintBoth";
    public const string HintUnderWay = "PlatformManagement.Branch.HintUnderWay";
    public const string HintPressAgain = "PlatformManagement.Branch.HintPressAgain";

    public const string RequestOpen = "PlatformManagement.Branch.RequestOpen";
    public const string RequestClose = "PlatformManagement.Branch.RequestClose";
    public const string TrailVerification = "PlatformManagement.Branch.Trail.Verification";
    public const string TrailSending = "PlatformManagement.Branch.Trail.Sending";
    public const string TrailAwaiting = "PlatformManagement.Branch.Trail.Awaiting";
    public const string TrailVerified = "PlatformManagement.Branch.Trail.Verified";
    public const string TrailUncertain = "PlatformManagement.Branch.Trail.Uncertain";
    public const string TrailUncertainNote = "PlatformManagement.Branch.Trail.UncertainNote";
    public const string TrailFailed = "PlatformManagement.Branch.Trail.Failed";
    public const string TrailEnded = "PlatformManagement.Branch.Trail.Ended";

    public const string ReadFailedUnavailable = "PlatformManagement.Branch.ReadFailed.Unavailable";
    public const string ReadFailedStoreNotFound = "PlatformManagement.Branch.ReadFailed.StoreNotFound";
    public const string ReadFailedAuthFailed = "PlatformManagement.Branch.ReadFailed.AuthFailed";
    public const string ReadFailedNotSupported = "PlatformManagement.Branch.ReadFailed.NotSupported";
    public const string ReadFailedThrottled = "PlatformManagement.Branch.ReadFailed.Throttled";
    public const string ReadFailedRejected = "PlatformManagement.Branch.ReadFailed.Rejected";
    public const string ReadFailedNotConfigured = "PlatformManagement.Branch.ReadFailed.NotConfigured";
    public const string ReadFailedNotConfiguredChainCode = "PlatformManagement.Branch.ReadFailed.NotConfiguredChainCode";

    public const string HintNotChangeable = "PlatformManagement.Branch.HintNotChangeable";
    public const string HintCloseNeedsRead = "PlatformManagement.Branch.HintCloseNeedsRead";
    public const string HintCloseNotOffered = "PlatformManagement.Branch.HintCloseNotOffered";
    public const string CloseReasonLabel = "PlatformManagement.Branch.CloseReasonLabel";
    public const string CloseDurationLabel = "PlatformManagement.Branch.CloseDurationLabel";
    public const string ClosedReason = "PlatformManagement.Branch.ClosedReason";
    public const string ClosedUntil = "PlatformManagement.Branch.ClosedUntil";

    public const string ConnectionInactive = "PlatformManagement.Branch.ConnectionInactive";
    public const string NotOffered = "PlatformManagement.Branch.NotOffered";
}
