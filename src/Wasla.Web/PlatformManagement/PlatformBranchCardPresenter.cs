using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Orders;
using Wasla.Application.Time;
using Wasla.Domain.Enums;
using Wasla.Web.Models.PlatformManagement;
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
            Hours = succeeded && read!.WorkingHours is { Count: > 0 } hours ? PlatformBranchHours.ForWeek(hours) : null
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
        if (branch.ProviderRead is { Outcome: PlatformBranchReadOutcome.Succeeded, Observed: { } fresh })
        {
            shown = Newest(fresh, branch.LastObservation);
        }
        else
        {
            shown = Newest(branch.LastObservation, answer?.Observed);
            if (branch.ProviderRead is { } failed)
            {
                readProblem = ReadProblemKey(failed.Outcome);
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

        return new PlatformBranchStatusViewModel
        {
            ConnectionId = branch.ConnectionId,
            CommandUrl = commandUrl,
            IdempotencyKey = idempotencyKey,
            State = state,
            ObservedAt = shown is null ? null : Time(shown.ObservedAt),
            ObservationIsEarlier = earlier,
            ReadProblemKey = readProblem,
            DesiredStatus = desired,
            DesiredAt = desired is null || request.DesiredAt is not { } desiredAt ? null : Time(desiredAt),
            Badges = PlatformCommandBadges.For(request, nowUtc),
            CommandDetail = detail,
            CommandRequestedAt = detail is null ? null : Time(latest!.CreatedAt),
            Feedback = feedback,
            FollowUrl = inProgress ? $"{commandUrl}?command={latest!.Id:D}" : null,
            ActionsDisabled = inProgress,
            // Both while the state is unknown; otherwise the change away from the shown state. Pressing again after
            // "result uncertain" is the same button, with a new key.
            CanOpen = state != PlatformBranchShownState.Open,
            CanClose = state != PlatformBranchShownState.Closed
        };
    }

    public static string ReadProblemKey(PlatformBranchReadOutcome outcome) => outcome switch
    {
        PlatformBranchReadOutcome.StoreNotFound => PlatformBranchText.ReadFailedStoreNotFound,
        PlatformBranchReadOutcome.AuthFailed => PlatformBranchText.ReadFailedAuthFailed,
        PlatformBranchReadOutcome.NotSupported => PlatformBranchText.ReadFailedNotSupported,
        PlatformBranchReadOutcome.Throttled => PlatformBranchText.ReadFailedThrottled,
        PlatformBranchReadOutcome.Rejected => PlatformBranchText.ReadFailedRejected,
        PlatformBranchReadOutcome.NotConfigured => PlatformBranchText.ReadFailedNotConfigured,
        _ => PlatformBranchText.ReadFailedUnavailable
    };

    /// <summary>The platform's localized name, as the order screens name it.</summary>
    public static string PlatformNameKey(FoodPlatform platform) => platform switch
    {
        FoodPlatform.Yemeksepeti => "Orders.PlatformYemeksepeti",
        FoodPlatform.GetirYemek => "Orders.PlatformGetirYemek",
        _ => "Orders.PlatformTrendyolYemek"
    };

    /// <summary>A stored UTC time as the tenant pages show it: Turkey local time, the date only when it is not today.</summary>
    public static ReceivedAtTimeModel Time(DateTime utc)
    {
        var value = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return new ReceivedAtTimeModel(
            value,
            TimeZoneInfo.ConvertTimeFromUtc(value, TimeZoneHelper.ResolveTurkeyTimeZone()),
            OrdersReceivedAtQueryRange.GetTurkeyLocalToday());
    }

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

    public const string ReadFailedUnavailable = "PlatformManagement.Branch.ReadFailed.Unavailable";
    public const string ReadFailedStoreNotFound = "PlatformManagement.Branch.ReadFailed.StoreNotFound";
    public const string ReadFailedAuthFailed = "PlatformManagement.Branch.ReadFailed.AuthFailed";
    public const string ReadFailedNotSupported = "PlatformManagement.Branch.ReadFailed.NotSupported";
    public const string ReadFailedThrottled = "PlatformManagement.Branch.ReadFailed.Throttled";
    public const string ReadFailedRejected = "PlatformManagement.Branch.ReadFailed.Rejected";
    public const string ReadFailedNotConfigured = "PlatformManagement.Branch.ReadFailed.NotConfigured";

    public const string ConnectionInactive = "PlatformManagement.Branch.ConnectionInactive";
    public const string NotOffered = "PlatformManagement.Branch.NotOffered";
}
