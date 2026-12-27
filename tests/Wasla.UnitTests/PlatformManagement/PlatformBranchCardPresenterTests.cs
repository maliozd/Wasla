using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Enums;
using Wasla.Web.Models.PlatformManagement;
using Wasla.Web.PlatformManagement;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-273: what the branch card shows, from the query's view and a command's answer (<see cref="PlatformBranchCardPresenter"/>),
/// and the weekly working hours with a shift past midnight shown as one (<see cref="PlatformBranchHours"/>).
/// </summary>
public sealed class PlatformBranchCardPresenterTests
{
    private static readonly DateTime ReadAt = new(2026, 12, 2, 9, 30, 0, DateTimeKind.Utc);
    private static readonly Guid Connection = Guid.Parse("27300000-0000-4000-8000-0000000000c1");

    // ---- The main line ---------------------------------------------------------------------------------------------------

    [Fact]
    public void AFreshRead_IsTheMainLine_WithItsTime()
    {
        var status = Status(View(Read(PlatformTargetStatus.Closed), stored: Observed(PlatformTargetStatus.Open, ReadAt.AddHours(-2))));

        Assert.Equal(PlatformBranchShownState.Closed, status.State);
        Assert.Equal(ReadAt, status.ObservedAt!.Utc);
        Assert.False(status.ObservationIsEarlier);
        Assert.Null(status.ReadProblemKey);
        Assert.Equal((true, false), (status.CanOpen, status.CanClose));
    }

    [Fact]
    public void AStoredObservationNewerThanTheRead_IsTheMainLine()
    {
        // A command finished while the card was reading: its read-back is the newest thing the platform showed.
        var newer = Observed(PlatformTargetStatus.Closed, ReadAt.AddSeconds(2));
        var status = Status(View(Read(PlatformTargetStatus.Open), stored: newer));

        Assert.Equal(PlatformBranchShownState.Closed, status.State);
        Assert.Equal(newer.ObservedAt, status.ObservedAt!.Utc);
        Assert.False(status.ObservationIsEarlier);
        Assert.Equal((true, false), (status.CanOpen, status.CanClose));
    }

    [Fact]
    public void AFailedRead_ShowsWhy_AndTheLastStoredRead_MarkedAsEarlier()
    {
        var earlier = Observed(PlatformTargetStatus.Open, ReadAt.AddMinutes(-40));
        var status = Status(View(Failed(PlatformBranchReadOutcome.StoreNotFound), stored: earlier));

        Assert.Equal(PlatformBranchShownState.Open, status.State);
        Assert.Equal(earlier.ObservedAt, status.ObservedAt!.Utc);
        Assert.True(status.ObservationIsEarlier);
        Assert.Equal(PlatformBranchText.ReadFailedStoreNotFound, status.ReadProblemKey);
    }

    [Fact]
    public void NothingEverRead_IsUnknown_WithoutATime_AndOffersBothButtons()
    {
        var status = Status(View(Failed(PlatformBranchReadOutcome.Unavailable)));

        Assert.Equal(PlatformBranchShownState.Unknown, status.State);
        Assert.Null(status.ObservedAt);
        Assert.False(status.ObservationIsEarlier);
        Assert.Equal((true, true), (status.CanOpen, status.CanClose));
    }

    [Fact]
    public void AnUnrecognizedStatus_IsUnknown_NeverOpenOrClosed()
    {
        var status = Status(View(Read(PlatformTargetStatus.Unrecognized)));

        Assert.Equal(PlatformBranchShownState.Unknown, status.State);
        Assert.Equal(ReadAt, status.ObservedAt!.Utc);
        Assert.Equal((true, true), (status.CanOpen, status.CanClose));
    }

    [Theory]
    [InlineData(PlatformBranchReadOutcome.Unavailable, PlatformBranchText.ReadFailedUnavailable)]
    [InlineData(PlatformBranchReadOutcome.StoreNotFound, PlatformBranchText.ReadFailedStoreNotFound)]
    [InlineData(PlatformBranchReadOutcome.AuthFailed, PlatformBranchText.ReadFailedAuthFailed)]
    [InlineData(PlatformBranchReadOutcome.NotSupported, PlatformBranchText.ReadFailedNotSupported)]
    [InlineData(PlatformBranchReadOutcome.Throttled, PlatformBranchText.ReadFailedThrottled)]
    [InlineData(PlatformBranchReadOutcome.Rejected, PlatformBranchText.ReadFailedRejected)]
    [InlineData(PlatformBranchReadOutcome.NotConfigured, PlatformBranchText.ReadFailedNotConfigured)]
    public void EveryFailedRead_HasItsOwnReason(PlatformBranchReadOutcome outcome, string key) =>
        Assert.Equal(key, PlatformBranchCardPresenter.ReadProblemKey(outcome));

    // ---- The request and the command -------------------------------------------------------------------------------------

    [Fact]
    public void TheLastRequest_IsShownOnlyWhenItDiffersFromWhatThePlatformShowed()
    {
        var asked = new PlatformTargetRequestView(PlatformTargetReconciliation.InSync, PlatformTargetStatus.Closed, ReadAt.AddMinutes(-5), null);

        Assert.Null(Status(View(Read(PlatformTargetStatus.Closed), request: asked)).DesiredStatus);

        var differs = Status(View(Read(PlatformTargetStatus.Open), request: asked));
        Assert.Equal(PlatformTargetStatus.Closed, differs.DesiredStatus);
        Assert.Equal(ReadAt.AddMinutes(-5), differs.DesiredAt!.Utc);
    }

    [Fact]
    public void AnUncertainCommand_ShowsTheObservedState_ItsBadge_AndWhy_AndOffersThePressAgain()
    {
        var uncertain = Command(PlatformCommandStatus.Unknown, PlatformCommandOutcomes.Unconfirmed);
        var request = new PlatformTargetRequestView(PlatformTargetReconciliation.Unknown, PlatformTargetStatus.Closed, ReadAt.AddMinutes(-1), uncertain);

        var status = Status(View(Read(PlatformTargetStatus.Open), request: request));

        Assert.Equal(PlatformBranchShownState.Open, status.State);
        Assert.Equal(ReadAt, status.ObservedAt!.Utc);
        Assert.Equal([PlatformCommandBadgeKind.ResultUncertain], status.Badges.Select(b => b.Kind));
        Assert.Equal(PlatformCommandText.ResultUncertain, status.CommandDetail!.ResourceKey);
        Assert.Equal(uncertain.CreatedAt, status.CommandRequestedAt!.Utc);
        Assert.True(status.CanClose);
        Assert.Equal(PlatformTargetStatus.Closed, status.DesiredStatus);
    }

    [Fact]
    public void TheOwnAnswer_IsTheFeedback_AndTheSameCommandIsNotRepeatedAsDetail()
    {
        var uncertain = Command(PlatformCommandStatus.Unknown, PlatformCommandOutcomes.Unconfirmed);
        var view = View(read: null, stored: Observed(PlatformTargetStatus.Open, ReadAt),
            request: new PlatformTargetRequestView(PlatformTargetReconciliation.Unknown, PlatformTargetStatus.Closed, ReadAt, uncertain));
        var answer = new PlatformCommandResult(
            PlatformCommandAnswer.CommandRecorded,
            new PlatformCommandSummary(uncertain.Id, Connection, PlatformTargetKind.Store, "STORE-1", PlatformTargetStatus.Closed,
                PlatformCommandStatus.Unknown, PlatformCommandOutcomes.Unconfirmed, PlatformTargetStatus.Open, ReadAt, ReadAt),
            new PlatformTargetObservation(PlatformTargetStatus.Open, ReadAt));

        var status = PlatformBranchCardPresenter.Status(view, "/status", "key", answer, DateTime.UtcNow);

        Assert.Equal(PlatformCommandText.ResultUncertain, status.Feedback!.ResourceKey);
        Assert.Null(status.CommandDetail);
        Assert.Equal(PlatformBranchShownState.Open, status.State);
        Assert.False(status.ObservationIsEarlier);
    }

    [Fact]
    public void AnAlreadyThereAnswer_UsesItsFreshReadWhenItIsNewer()
    {
        var view = View(read: null, stored: Observed(PlatformTargetStatus.Open, ReadAt.AddHours(-1)));
        var answer = new PlatformCommandResult(PlatformCommandAnswer.AlreadyInTarget, Observed: Observed(PlatformTargetStatus.Closed, ReadAt));

        var status = PlatformBranchCardPresenter.Status(view, "/status", "key", answer, DateTime.UtcNow);

        Assert.Equal(PlatformBranchShownState.Closed, status.State);
        Assert.Equal(ReadAt, status.ObservedAt!.Utc);
        Assert.Equal(PlatformCommandText.AlreadyClosed, status.Feedback!.ResourceKey);
    }

    [Fact]
    public void AVerifiedOrSupersededLatestCommand_HasNoDetailOrBadge()
    {
        foreach (var settled in new[] { PlatformCommandStatus.Verified, PlatformCommandStatus.Superseded })
        {
            var request = new PlatformTargetRequestView(PlatformTargetReconciliation.InSync, PlatformTargetStatus.Closed, ReadAt, Command(settled, null));
            var status = Status(View(Read(PlatformTargetStatus.Closed), request: request));
            Assert.Null(status.CommandDetail);
            Assert.Empty(status.Badges);
        }
    }

    [Fact]
    public void ACommandAwaitingVerification_DisablesTheActions_AndGivesTheAddressToFollowIt()
    {
        var awaiting = Command(PlatformCommandStatus.Unknown, PlatformCommandOutcomes.Unconfirmed) with { NextReadAt = ReadAt.AddSeconds(15) };
        var request = new PlatformTargetRequestView(PlatformTargetReconciliation.Unknown, PlatformTargetStatus.Closed, ReadAt.AddMinutes(-1), awaiting);

        var status = PlatformBranchCardPresenter.Status(View(Read(PlatformTargetStatus.Open), request: request), "/status", "key", answer: null, ReadAt);

        Assert.Equal([PlatformCommandBadgeKind.AwaitingVerification], status.Badges.Select(b => b.Kind));
        Assert.Equal(PlatformCommandText.AwaitingVerification, status.CommandDetail!.ResourceKey);
        Assert.Equal(PlatformCommandTone.Info, status.CommandDetail.Tone);
        Assert.True(status.ActionsDisabled);
        Assert.Equal($"/status?command={awaiting.Id:D}", status.FollowUrl);
        // The state shown is still the platform's, never the request's.
        Assert.Equal(PlatformBranchShownState.Open, status.State);
    }

    [Fact]
    public void OnceTheNextReadIsOverdue_TheCommandIsResultUncertain_AndNothingIsFollowed()
    {
        var awaiting = Command(PlatformCommandStatus.Unknown, PlatformCommandOutcomes.Unconfirmed) with { NextReadAt = ReadAt.AddSeconds(15) };
        var request = new PlatformTargetRequestView(PlatformTargetReconciliation.Unknown, PlatformTargetStatus.Closed, ReadAt.AddMinutes(-1), awaiting);
        var view = View(Read(PlatformTargetStatus.Open), request: request);

        var lastMoment = PlatformBranchCardPresenter.Status(view, "/status", "key", null, awaiting.NextReadAt!.Value + PlatformCommandWindow.ScreenWaitGrace);
        var overdue = PlatformBranchCardPresenter.Status(view, "/status", "key", null, awaiting.NextReadAt!.Value + PlatformCommandWindow.ScreenWaitGrace + TimeSpan.FromSeconds(1));

        Assert.True(lastMoment.ActionsDisabled);
        Assert.Equal([PlatformCommandBadgeKind.ResultUncertain], overdue.Badges.Select(b => b.Kind));
        Assert.Equal(PlatformCommandText.ResultUncertain, overdue.CommandDetail!.ResourceKey);
        Assert.False(overdue.ActionsDisabled);
        Assert.Null(overdue.FollowUrl);
        Assert.True(overdue.CanClose);
    }

    [Fact]
    public void TheFollowedCommand_IsShownAsTheAnswer_WhileUnderWayAndOnceVerified()
    {
        var awaiting = Command(PlatformCommandStatus.Unknown, PlatformCommandOutcomes.Unconfirmed) with { NextReadAt = ReadAt.AddSeconds(15) };
        var request = new PlatformTargetRequestView(PlatformTargetReconciliation.Unknown, PlatformTargetStatus.Closed, ReadAt.AddMinutes(-1), awaiting);
        var under = PlatformBranchCardPresenter.Status(
            View(read: null, stored: Observed(PlatformTargetStatus.Open, ReadAt), request: request), "/status", "key", null, ReadAt, awaiting.Id);

        Assert.Equal(PlatformCommandText.AwaitingVerification, under.Feedback!.ResourceKey);
        Assert.Null(under.CommandDetail);
        Assert.True(under.ActionsDisabled);

        // The Worker's read showed the branch closed: the command is Verified and the stored observation is newer.
        var verified = awaiting with { Status = PlatformCommandStatus.Verified, Outcome = PlatformCommandOutcomes.Verified, NextReadAt = null };
        var done = PlatformBranchCardPresenter.Status(
            View(read: null, stored: Observed(PlatformTargetStatus.Closed, ReadAt.AddSeconds(16)),
                request: request with { Reconciliation = PlatformTargetReconciliation.InSync, LatestCommand = verified }),
            "/status", "key", null, ReadAt.AddSeconds(20), awaiting.Id);

        Assert.Equal(PlatformCommandText.VerifiedClosed, done.Feedback!.ResourceKey);
        Assert.Equal(PlatformCommandTone.Success, done.Feedback.Tone);
        Assert.Equal(PlatformBranchShownState.Closed, done.State);
        Assert.Empty(done.Badges);
        Assert.False(done.ActionsDisabled);
        Assert.Null(done.FollowUrl);
        Assert.True(done.CanOpen);

        // A newer command replaced the followed one: the card shows the latest as it would on a plain read.
        var replaced = PlatformBranchCardPresenter.Status(
            View(read: null, stored: Observed(PlatformTargetStatus.Open, ReadAt), request: request), "/status", "key", null, ReadAt, Guid.NewGuid());
        Assert.Null(replaced.Feedback);
        Assert.Equal(PlatformCommandText.AwaitingVerification, replaced.CommandDetail!.ResourceKey);
    }

    [Fact]
    public void ARequestStillBeingSent_IsFollowedUntilTheWorkerMayTakeItOver()
    {
        var sending = Command(PlatformCommandStatus.Sending, null);
        var request = new PlatformTargetRequestView(PlatformTargetReconciliation.Pending, PlatformTargetStatus.Closed, sending.CreatedAt, sending);
        var view = View(Read(PlatformTargetStatus.Open), request: request);
        var limit = sending.CreatedAt + PlatformCommandWindow.StoppedRequestAge + PlatformCommandWindow.ScreenWaitGrace;

        var under = PlatformBranchCardPresenter.Status(view, "/status", "key", null, limit);
        var after = PlatformBranchCardPresenter.Status(view, "/status", "key", null, limit.AddSeconds(1));

        Assert.Equal([PlatformCommandBadgeKind.Verifying], under.Badges.Select(b => b.Kind));
        Assert.True(under.ActionsDisabled);
        Assert.NotNull(under.FollowUrl);
        Assert.False(after.ActionsDisabled);
        Assert.Null(after.FollowUrl);
    }

    [Fact]
    public void TheBody_ShowsHoursOnlyFromASuccessfulRead()
    {
        var hours = new List<PlatformWorkingPeriodView> { new(DayOfWeek.Monday, new TimeOnly(10, 0), new TimeOnly(22, 0)) };

        var read = PlatformBranchCardPresenter.Body(View(Read(PlatformTargetStatus.Open, hours, "Moda")), "/status", "key", DateTime.UtcNow);
        Assert.True(read.HoursRead);
        Assert.Equal("Moda", read.BranchName);
        Assert.Equal(7, read.Hours!.Count);

        var none = PlatformBranchCardPresenter.Body(View(Read(PlatformTargetStatus.Open, [])), "/status", "key", DateTime.UtcNow);
        Assert.True(none.HoursRead);
        Assert.Null(none.Hours);

        var failed = PlatformBranchCardPresenter.Body(View(Failed(PlatformBranchReadOutcome.Unavailable)), "/status", "key", DateTime.UtcNow);
        Assert.False(failed.HoursRead);
        Assert.Null(failed.Hours);
        Assert.Null(failed.BranchName);
    }

    // ---- Working hours ----------------------------------------------------------------------------------------------------

    [Fact]
    public void AShiftSplitAtMidnight_IsOneShift_EndingTheNextDay()
    {
        var week = PlatformBranchHours.ForWeek(
        [
            new(DayOfWeek.Monday, new TimeOnly(18, 0), new TimeOnly(0, 0)),
            new(DayOfWeek.Tuesday, new TimeOnly(0, 0), new TimeOnly(2, 0)),
            new(DayOfWeek.Friday, new TimeOnly(18, 0), new TimeOnly(23, 59, 59)),
            new(DayOfWeek.Saturday, new TimeOnly(0, 0), new TimeOnly(1, 30)),
            new(DayOfWeek.Saturday, new TimeOnly(11, 0), new TimeOnly(23, 0))
        ]);

        Assert.Equal(PlatformBranchHours.WeekOrder, week.Select(d => d.Day));
        Assert.Equal([new PlatformBranchShift(new TimeOnly(18, 0), new TimeOnly(2, 0), true)], Day(week, DayOfWeek.Monday));
        Assert.Empty(Day(week, DayOfWeek.Tuesday));
        Assert.Equal([new PlatformBranchShift(new TimeOnly(18, 0), new TimeOnly(1, 30), true)], Day(week, DayOfWeek.Friday));
        Assert.Equal([new PlatformBranchShift(new TimeOnly(11, 0), new TimeOnly(23, 0), false)], Day(week, DayOfWeek.Saturday));
    }

    [Fact]
    public void SundayIntoMonday_IsJoinedToo()
    {
        var week = PlatformBranchHours.ForWeek(
        [
            new(DayOfWeek.Monday, new TimeOnly(0, 0), new TimeOnly(1, 0)),
            new(DayOfWeek.Monday, new TimeOnly(12, 0), new TimeOnly(22, 0)),
            new(DayOfWeek.Sunday, new TimeOnly(20, 0), new TimeOnly(23, 59))
        ]);

        Assert.Equal([new PlatformBranchShift(new TimeOnly(12, 0), new TimeOnly(22, 0), false)], Day(week, DayOfWeek.Monday));
        Assert.Equal([new PlatformBranchShift(new TimeOnly(20, 0), new TimeOnly(1, 0), true)], Day(week, DayOfWeek.Sunday));
    }

    [Fact]
    public void WholeDays_AreNeverJoined()
    {
        var week = PlatformBranchHours.ForWeek(
        [
            new(DayOfWeek.Sunday, new TimeOnly(18, 0), new TimeOnly(23, 59)),
            new(DayOfWeek.Monday, new TimeOnly(0, 0), new TimeOnly(0, 0)),
            new(DayOfWeek.Tuesday, new TimeOnly(0, 0), new TimeOnly(23, 59)),
            new(DayOfWeek.Wednesday, new TimeOnly(0, 0), new TimeOnly(23, 59))
        ]);

        Assert.Equal([new PlatformBranchShift(new TimeOnly(18, 0), new TimeOnly(23, 59), false)], Day(week, DayOfWeek.Sunday));
        Assert.Equal([new PlatformBranchShift(new TimeOnly(0, 0), new TimeOnly(0, 0), true)], Day(week, DayOfWeek.Monday));
        Assert.Equal([new PlatformBranchShift(new TimeOnly(0, 0), new TimeOnly(23, 59), false)], Day(week, DayOfWeek.Tuesday));
        Assert.Equal([new PlatformBranchShift(new TimeOnly(0, 0), new TimeOnly(23, 59), false)], Day(week, DayOfWeek.Wednesday));
    }

    [Fact]
    public void AnOvernightPeriodReportedWhole_EndsTheNextDay_AndDuplicatesAndClosedDaysAreKeptApart()
    {
        var week = PlatformBranchHours.ForWeek(
        [
            new(DayOfWeek.Thursday, new TimeOnly(19, 0), new TimeOnly(3, 0)),
            new(DayOfWeek.Thursday, new TimeOnly(19, 0), new TimeOnly(3, 0)),
            new(DayOfWeek.Thursday, new TimeOnly(9, 0), new TimeOnly(14, 0))
        ]);

        Assert.Equal(
            [new PlatformBranchShift(new TimeOnly(9, 0), new TimeOnly(14, 0), false), new PlatformBranchShift(new TimeOnly(19, 0), new TimeOnly(3, 0), true)],
            Day(week, DayOfWeek.Thursday));
        Assert.All(week.Where(d => d.Day != DayOfWeek.Thursday), d => Assert.Empty(d.Shifts));
        Assert.Equal("09:05", PlatformBranchHours.Format(new TimeOnly(9, 5)));
    }

    // ---- A close that takes a reason and a duration (WAS-334, Yemeksepeti) ------------------------------------------------

    [Fact]
    public void AClosureTheReadReported_ShowsItsReasonAndEnd_AndOpenOnly()
    {
        var until = ReadAt.AddMinutes(45);
        var status = Status(YemeksepetiView(Read(PlatformTargetStatus.Closed, availability: Availability(
            closedReason: PlatformBranchCloseReason.BusyKitchen,
            closedUntil: until))));

        Assert.Equal(PlatformBranchShownState.Closed, status.State);
        Assert.Equal("PlatformManagement.Branch.CloseReason.BusyKitchen", status.ClosedReasonKey);
        Assert.Equal(until, status.ClosedUntil!.Utc);
        Assert.Equal((true, false), (status.CanOpen, status.CanClose));
        Assert.Empty(status.CloseReasons);
    }

    [Fact]
    public void AnOpenStore_OffersExactlyTheReasonsAndDurationsTheReadOffered()
    {
        var status = Status(YemeksepetiView(Read(PlatformTargetStatus.Open, availability: Availability())));

        Assert.Equal((false, true), (status.CanOpen, status.CanClose));
        Assert.Null(status.ClosedReasonKey);
        Assert.Equal(["BusyKitchen", "Other"], status.CloseReasons.Select(r => r.Value));
        Assert.Equal(
            ["PlatformManagement.Branch.CloseReason.BusyKitchen", "PlatformManagement.Branch.CloseReason.Other"],
            status.CloseReasons.Select(r => r.LabelKey));
        Assert.Equal(["until-reopened", "minutes-30"], status.CloseDurations.Select(d => d.Value));
        Assert.Equal([null, 30], status.CloseDurations.Select(d => d.Minutes));
        Assert.Equal([PlatformBranchText.HintClose], status.ActionHintKeys);
    }

    [Fact]
    public void AStateThePlatformDoesNotLetTheRestaurantChange_OffersNothing_AndSaysWhy()
    {
        var status = Status(YemeksepetiView(Read(PlatformTargetStatus.Closed, availability: Availability(
            changeable: false,
            closedReason: PlatformBranchCloseReason.Unreachable))));

        Assert.Equal((false, false), (status.CanOpen, status.CanClose));
        Assert.Equal("PlatformManagement.Branch.CloseReason.Unreachable", status.ClosedReasonKey);
        Assert.Equal([PlatformBranchText.HintNotChangeable], status.ActionHintKeys);
    }

    [Fact]
    public void WithoutAFreshRead_CloseWaitsForOne_SinceOnlyAReadOffersTheReasons()
    {
        // The status region after a command shows what was stored, without a provider read.
        var status = Status(YemeksepetiView(read: null, stored: Observed(PlatformTargetStatus.Open, ReadAt)));

        Assert.Equal((false, false), (status.CanOpen, status.CanClose));
        Assert.Equal([PlatformBranchText.HintCloseNeedsRead], status.ActionHintKeys);
        Assert.Empty(status.CloseReasons);
    }

    [Fact]
    public void AReadThatOffersNoReason_DoesNotOfferClose()
    {
        var status = Status(YemeksepetiView(Read(PlatformTargetStatus.Unrecognized, availability: Availability(reasons: []))));

        Assert.Equal((true, false), (status.CanOpen, status.CanClose));
        Assert.Equal([PlatformBranchText.HintOpen, PlatformBranchText.HintCloseNotOffered], status.ActionHintKeys);
    }

    [Fact]
    public void AYemeksepetiConnectionWithoutItsChainCode_GetsItsOwnSentence()
    {
        var status = Status(YemeksepetiView(Failed(PlatformBranchReadOutcome.NotConfigured)));

        Assert.Equal(PlatformBranchText.ReadFailedNotConfiguredChainCode, status.ReadProblemKey);
        Assert.Equal(PlatformBranchText.ReadFailedNotConfigured, Status(View(Failed(PlatformBranchReadOutcome.NotConfigured))).ReadProblemKey);
    }

    // ---- Helpers ----------------------------------------------------------------------------------------------------------

    private static PlatformBranchView YemeksepetiView(PlatformBranchProviderRead? read, PlatformTargetObservation? stored = null) =>
        new(Connection, FoodPlatform.Yemeksepeti, read, stored, PlatformTargetRequestView.None, ClosingTakesDetails: true);

    private static PlatformBranchAvailabilityView Availability(
        bool changeable = true,
        PlatformBranchCloseReason? closedReason = null,
        DateTime? closedUntil = null,
        IReadOnlyList<PlatformBranchCloseReason>? reasons = null) =>
        new(
            changeable,
            closedReason,
            closedUntil,
            reasons ?? [PlatformBranchCloseReason.BusyKitchen, PlatformBranchCloseReason.Other],
            [new PlatformBranchClosingOption(PlatformBranchClosingKind.UntilReopened), new PlatformBranchClosingOption(PlatformBranchClosingKind.ForMinutes, 30)]);

    private static IReadOnlyList<PlatformBranchShift> Day(IReadOnlyList<PlatformBranchHoursDay> week, DayOfWeek day) =>
        week.Single(d => d.Day == day).Shifts;

    private static PlatformBranchStatusViewModel Status(PlatformBranchView view) =>
        PlatformBranchCardPresenter.Status(view, "/status", "key", answer: null, DateTime.UtcNow);

    private static PlatformBranchView View(
        PlatformBranchProviderRead? read,
        PlatformTargetObservation? stored = null,
        PlatformTargetRequestView? request = null) =>
        new(Connection, FoodPlatform.TrendyolYemek, read, stored, request ?? PlatformTargetRequestView.None);

    private static PlatformBranchProviderRead Read(
        PlatformTargetStatus status,
        IReadOnlyList<PlatformWorkingPeriodView>? hours = null,
        string? name = null,
        PlatformBranchAvailabilityView? availability = null) =>
        new(PlatformBranchReadOutcome.Succeeded, Observed(status, ReadAt), name, hours, availability);

    private static PlatformBranchProviderRead Failed(PlatformBranchReadOutcome outcome) => new(outcome, null, null, null);

    private static PlatformTargetObservation Observed(PlatformTargetStatus status, DateTime at) => new(status, at);

    private static PlatformLatestCommandView Command(PlatformCommandStatus status, string? outcome) =>
        new(Guid.NewGuid(), PlatformTargetStatus.Closed, status, outcome, ReadAt.AddMinutes(-1), null);
}
