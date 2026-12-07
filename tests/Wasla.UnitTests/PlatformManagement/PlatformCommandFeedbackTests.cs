using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;
using Wasla.Web.PlatformManagement;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-273: the shared Web command pieces that the branch card and the menu screen (WAS-274) use: the mapping from
/// command answers and stored commands to localized messages, the command-status badges and the server-generated
/// idempotency key. Success is shown only for what a provider read showed.
/// </summary>
public sealed class PlatformCommandFeedbackTests
{
    private static readonly string[] Cultures = ["", ".tr-TR", ".en-US", ".ar-SA", ".ru-RU"];

    private static readonly string?[] Outcomes =
    [
        null,
        PlatformCommandOutcomes.Verified, PlatformCommandOutcomes.Unconfirmed, PlatformCommandOutcomes.Throttled,
        PlatformCommandOutcomes.Conflict, PlatformCommandOutcomes.NotSupported, PlatformCommandOutcomes.Rejected,
        PlatformCommandOutcomes.AuthFailed, PlatformCommandOutcomes.Superseded, PlatformCommandOutcomes.StoreChanged,
        PlatformCommandOutcomes.ConnectionRemoved, PlatformCommandOutcomes.ConnectionInactive, PlatformCommandOutcomes.NotSent,
        PlatformCommandOutcomes.RequestStopped, "PlatformCommand.SomethingNew"
    ];

    [Fact]
    public void EverySharedKey_HasAValue_InEveryResourceFile()
    {
        foreach (var culture in Cultures)
        {
            var values = Values(culture);
            var missing = PlatformCommandText.All.Where(k => !values.TryGetValue(k, out var v) || string.IsNullOrWhiteSpace(v)).ToList();
            Assert.True(missing.Count == 0, $"SharedResource{culture}.resx lacks: {string.Join(", ", missing)}");
        }
    }

    [Fact]
    public void EveryMessageAndBadge_UsesASharedKey()
    {
        var keys = PlatformCommandText.All.ToHashSet(StringComparer.Ordinal);
        foreach (var status in Enum.GetValues<PlatformCommandStatus>())
            foreach (var outcome in Outcomes)
                foreach (var target in Enum.GetValues<PlatformTargetStatus>())
                    Assert.Contains(PlatformCommandFeedback.ForCommand(status, outcome, target).ResourceKey, keys);

        foreach (var kind in Enum.GetValues<PlatformCommandBadgeKind>())
            Assert.Contains(PlatformCommandBadges.Badge(kind).ResourceKey, keys);
    }

    [Fact]
    public void OnlyAVerifiedCommand_ReadsAsSuccess()
    {
        foreach (var status in Enum.GetValues<PlatformCommandStatus>())
            foreach (var outcome in Outcomes)
                foreach (var target in Enum.GetValues<PlatformTargetStatus>())
                {
                    var message = PlatformCommandFeedback.ForCommand(status, outcome, target);
                    var expectSuccess = status == PlatformCommandStatus.Verified && target != PlatformTargetStatus.Unrecognized;
                    Assert.True(
                        (message.Tone == PlatformCommandTone.Success) == expectSuccess,
                        $"{status}/{outcome}/{target} reads as {message.Tone} ({message.ResourceKey})");
                }
    }

    [Theory]
    [InlineData(PlatformTargetStatus.Open, PlatformCommandText.VerifiedOpen)]
    [InlineData(PlatformTargetStatus.Closed, PlatformCommandText.VerifiedClosed)]
    [InlineData(PlatformTargetStatus.Active, PlatformCommandText.VerifiedActive)]
    [InlineData(PlatformTargetStatus.Passive, PlatformCommandText.VerifiedPassive)]
    public void AVerifiedCommand_NamesTheStateThePlatformShowed(PlatformTargetStatus target, string key) =>
        Assert.Equal(key, PlatformCommandFeedback.ForCommand(PlatformCommandStatus.Verified, PlatformCommandOutcomes.Verified, target).ResourceKey);

    [Theory]
    [InlineData(PlatformCommandStatus.Unknown, PlatformCommandOutcomes.Unconfirmed, PlatformCommandText.ResultUncertain, PlatformCommandTone.Warning)]
    [InlineData(PlatformCommandStatus.Pending, null, PlatformCommandText.Verifying, PlatformCommandTone.Info)]
    [InlineData(PlatformCommandStatus.Sending, null, PlatformCommandText.Verifying, PlatformCommandTone.Info)]
    [InlineData(PlatformCommandStatus.Superseded, PlatformCommandOutcomes.Superseded, PlatformCommandText.OutcomeSuperseded, PlatformCommandTone.Info)]
    [InlineData(PlatformCommandStatus.Failed, PlatformCommandOutcomes.Throttled, PlatformCommandText.OutcomeThrottled, PlatformCommandTone.Danger)]
    [InlineData(PlatformCommandStatus.Failed, PlatformCommandOutcomes.Conflict, PlatformCommandText.OutcomeConflict, PlatformCommandTone.Danger)]
    [InlineData(PlatformCommandStatus.Failed, PlatformCommandOutcomes.NotSupported, PlatformCommandText.OutcomeNotSupported, PlatformCommandTone.Danger)]
    [InlineData(PlatformCommandStatus.Failed, PlatformCommandOutcomes.Rejected, PlatformCommandText.OutcomeRejected, PlatformCommandTone.Danger)]
    [InlineData(PlatformCommandStatus.Failed, PlatformCommandOutcomes.AuthFailed, PlatformCommandText.OutcomeAuthFailed, PlatformCommandTone.Danger)]
    [InlineData(PlatformCommandStatus.Cancelled, PlatformCommandOutcomes.StoreChanged, PlatformCommandText.OutcomeStoreChanged, PlatformCommandTone.Danger)]
    [InlineData(PlatformCommandStatus.Cancelled, PlatformCommandOutcomes.NotSent, PlatformCommandText.OutcomeNotSent, PlatformCommandTone.Danger)]
    [InlineData(PlatformCommandStatus.Cancelled, PlatformCommandOutcomes.ConnectionRemoved, PlatformCommandText.OutcomeNotSent, PlatformCommandTone.Danger)]
    [InlineData(PlatformCommandStatus.Cancelled, PlatformCommandOutcomes.ConnectionInactive, PlatformCommandText.OutcomeNotSent, PlatformCommandTone.Danger)]
    [InlineData(PlatformCommandStatus.Cancelled, PlatformCommandOutcomes.RequestStopped, PlatformCommandText.OutcomeNotSent, PlatformCommandTone.Danger)]
    public void ACommandThatWasNotVerified_SaysWhy(PlatformCommandStatus status, string? outcome, string key, PlatformCommandTone tone)
    {
        var message = PlatformCommandFeedback.ForCommand(status, outcome, PlatformTargetStatus.Closed);
        Assert.Equal(key, message.ResourceKey);
        Assert.Equal(tone, message.Tone);
    }

    [Fact]
    public void Answers_MapToTheirMessage_AndStatusCode()
    {
        var observedClosed = new PlatformTargetObservation(PlatformTargetStatus.Closed, DateTime.UtcNow);

        Assert.Equal(PlatformCommandText.Busy, PlatformCommandFeedback.ForAnswer(new(PlatformCommandAnswer.Busy), DateTime.UtcNow)!.ResourceKey);
        Assert.Equal(PlatformCommandText.ConnectionInactive, PlatformCommandFeedback.ForAnswer(new(PlatformCommandAnswer.ConnectionInactive), DateTime.UtcNow)!.ResourceKey);
        Assert.Equal(PlatformCommandText.CapabilityNotSupported, PlatformCommandFeedback.ForAnswer(new(PlatformCommandAnswer.CapabilityNotSupported), DateTime.UtcNow)!.ResourceKey);

        var already = PlatformCommandFeedback.ForAnswer(new(PlatformCommandAnswer.AlreadyInTarget, Observed: observedClosed), DateTime.UtcNow)!;
        Assert.Equal(PlatformCommandText.AlreadyClosed, already.ResourceKey);
        Assert.Equal(PlatformCommandTone.Success, already.Tone);

        // An "already there" answer without the read that showed it is never shown as success.
        Assert.Null(PlatformCommandFeedback.ForAnswer(new(PlatformCommandAnswer.AlreadyInTarget), DateTime.UtcNow));
        Assert.Null(PlatformCommandFeedback.ForAnswer(new(PlatformCommandAnswer.CommandRecorded), DateTime.UtcNow));
        Assert.Null(PlatformCommandFeedback.ForAnswer(new(PlatformCommandAnswer.NotAvailable), DateTime.UtcNow));
        Assert.Null(PlatformCommandFeedback.ForAnswer(new(PlatformCommandAnswer.ConnectionNotFound), DateTime.UtcNow));
        Assert.Null(PlatformCommandFeedback.ForAnswer(new(PlatformCommandAnswer.InvalidRequest), DateTime.UtcNow));

        var unknown = new PlatformCommandSummary(
            Guid.NewGuid(), Guid.NewGuid(), PlatformTargetKind.Store, "store", PlatformTargetStatus.Closed,
            PlatformCommandStatus.Unknown, PlatformCommandOutcomes.Unconfirmed, PlatformTargetStatus.Open, DateTime.UtcNow, DateTime.UtcNow);
        Assert.Equal(PlatformCommandText.ResultUncertain, PlatformCommandFeedback.ForAnswer(new(PlatformCommandAnswer.CommandRecorded, unknown), DateTime.UtcNow)!.ResourceKey);

        Assert.Equal(StatusCodes.Status404NotFound, PlatformCommandFeedback.StatusCodeFor(PlatformCommandAnswer.NotAvailable));
        Assert.Equal(StatusCodes.Status404NotFound, PlatformCommandFeedback.StatusCodeFor(PlatformCommandAnswer.ConnectionNotFound));
        Assert.Equal(StatusCodes.Status400BadRequest, PlatformCommandFeedback.StatusCodeFor(PlatformCommandAnswer.InvalidRequest));
        foreach (var shown in new[]
                 {
                     PlatformCommandAnswer.Busy, PlatformCommandAnswer.AlreadyInTarget, PlatformCommandAnswer.CommandRecorded,
                     PlatformCommandAnswer.ConnectionInactive, PlatformCommandAnswer.CapabilityNotSupported
                 })
            Assert.Equal(StatusCodes.Status200OK, PlatformCommandFeedback.StatusCodeFor(shown));
    }

    [Theory]
    [InlineData(PlatformCommandStatus.Pending, null, new[] { PlatformCommandBadgeKind.Verifying })]
    [InlineData(PlatformCommandStatus.Sending, null, new[] { PlatformCommandBadgeKind.Verifying })]
    [InlineData(PlatformCommandStatus.Unknown, PlatformCommandOutcomes.Unconfirmed, new[] { PlatformCommandBadgeKind.ResultUncertain })]
    [InlineData(PlatformCommandStatus.Failed, PlatformCommandOutcomes.NotSupported, new[] { PlatformCommandBadgeKind.NotSupported })]
    [InlineData(PlatformCommandStatus.Failed, PlatformCommandOutcomes.Throttled, new[] { PlatformCommandBadgeKind.Failed })]
    [InlineData(PlatformCommandStatus.Cancelled, PlatformCommandOutcomes.StoreChanged, new[] { PlatformCommandBadgeKind.Failed })]
    [InlineData(PlatformCommandStatus.Verified, PlatformCommandOutcomes.Verified, new PlatformCommandBadgeKind[0])]
    [InlineData(PlatformCommandStatus.Superseded, PlatformCommandOutcomes.Superseded, new PlatformCommandBadgeKind[0])]
    public void Badges_FollowTheLatestCommand(PlatformCommandStatus status, string? outcome, PlatformCommandBadgeKind[] expected)
    {
        var request = new PlatformTargetRequestView(
            PlatformTargetReconciliation.Pending,
            PlatformTargetStatus.Closed,
            DateTime.UtcNow,
            new PlatformLatestCommandView(Guid.NewGuid(), PlatformTargetStatus.Closed, status, outcome, DateTime.UtcNow, null));

        Assert.Equal(expected, PlatformCommandBadges.For(request, DateTime.UtcNow).Select(b => b.Kind));
    }

    [Fact]
    public void AnUnknownCommand_AwaitsVerification_OnlyWhileAReadIsDue_AndNotOverdueBeyondTheGrace()
    {
        var unknownAt = new DateTime(2026, 12, 6, 19, 5, 2, DateTimeKind.Utc);
        var next = PlatformCommandWindow.NextReadAt(unknownAt, attemptsMade: 1);
        var grace = PlatformCommandWindow.ScreenWaitGrace;

        Assert.Equal(TimeSpan.FromMinutes(1), grace);
        Assert.True(PlatformCommandWindow.AwaitsVerification(PlatformCommandStatus.Unknown, next, unknownAt));
        Assert.True(PlatformCommandWindow.AwaitsVerification(PlatformCommandStatus.Unknown, next, next!.Value + grace));
        Assert.False(PlatformCommandWindow.AwaitsVerification(PlatformCommandStatus.Unknown, next, next.Value + grace + TimeSpan.FromTicks(1)));
        // The window ended (no read remains), or the command is not Unknown.
        Assert.False(PlatformCommandWindow.AwaitsVerification(PlatformCommandStatus.Unknown, null, unknownAt));
        Assert.False(PlatformCommandWindow.AwaitsVerification(PlatformCommandStatus.Verified, next, unknownAt));
        Assert.False(PlatformCommandWindow.AwaitsVerification(PlatformCommandStatus.Failed, next, unknownAt));

        // A request still being sent is under way until the Worker may take it over, plus the grace.
        var created = unknownAt;
        var limit = created + PlatformCommandWindow.StoppedRequestAge + grace;
        Assert.True(PlatformCommandWindow.IsInProgress(PlatformCommandStatus.Pending, created, null, limit));
        Assert.False(PlatformCommandWindow.IsInProgress(PlatformCommandStatus.Sending, created, null, limit + TimeSpan.FromTicks(1)));
        Assert.True(PlatformCommandWindow.IsInProgress(PlatformCommandStatus.Unknown, created, next, unknownAt));
        Assert.False(PlatformCommandWindow.IsInProgress(PlatformCommandStatus.Verified, created, null, unknownAt));
    }

    [Fact]
    public void AnUnknownCommand_ReadsAwaitingVerification_ThenResultUncertain()
    {
        var now = new DateTime(2026, 12, 6, 19, 5, 3, DateTimeKind.Utc);
        var awaiting = new PlatformTargetRequestView(
            PlatformTargetReconciliation.Unknown,
            PlatformTargetStatus.Closed,
            now,
            new PlatformLatestCommandView(Guid.NewGuid(), PlatformTargetStatus.Closed, PlatformCommandStatus.Unknown, PlatformCommandOutcomes.Unconfirmed, now, now, now.AddSeconds(14)));

        var badge = Assert.Single(PlatformCommandBadges.For(awaiting, now));
        Assert.Equal(PlatformCommandBadgeKind.AwaitingVerification, badge.Kind);
        Assert.Equal(PlatformCommandText.BadgeAwaitingVerification, badge.ResourceKey);
        Assert.Equal("text-bg-info", badge.CssClass);
        Assert.Equal(
            [PlatformCommandBadgeKind.ResultUncertain],
            PlatformCommandBadges.For(awaiting, now.AddSeconds(14) + PlatformCommandWindow.ScreenWaitGrace + TimeSpan.FromSeconds(1)).Select(b => b.Kind));

        var pending = PlatformCommandFeedback.ForCommand(PlatformCommandStatus.Unknown, PlatformCommandOutcomes.Unconfirmed, PlatformTargetStatus.Closed, awaitsVerification: true);
        Assert.Equal(new PlatformCommandMessage(PlatformCommandTone.Info, PlatformCommandText.AwaitingVerification), pending);
        // Awaiting never applies to a command that is not Unknown.
        Assert.Equal(
            PlatformCommandText.VerifiedClosed,
            PlatformCommandFeedback.ForCommand(PlatformCommandStatus.Verified, PlatformCommandOutcomes.Verified, PlatformTargetStatus.Closed, awaitsVerification: true).ResourceKey);

        var answer = new PlatformCommandResult(
            PlatformCommandAnswer.CommandRecorded,
            new PlatformCommandSummary(
                Guid.NewGuid(), Guid.NewGuid(), PlatformTargetKind.Store, "store", PlatformTargetStatus.Closed, PlatformCommandStatus.Unknown,
                PlatformCommandOutcomes.Unconfirmed, PlatformTargetStatus.Open, now, now, now.AddSeconds(14)));
        Assert.Equal(PlatformCommandText.AwaitingVerification, PlatformCommandFeedback.ForAnswer(answer, now)!.ResourceKey);
        Assert.Equal(PlatformCommandText.ResultUncertain, PlatformCommandFeedback.ForAnswer(answer, now.AddMinutes(2))!.ResourceKey);
    }

    [Fact]
    public void Drift_IsShownFromTheStoredReconciliation_NextToTheCommandBadge()
    {
        var drifted = new PlatformTargetRequestView(PlatformTargetReconciliation.Drifted, PlatformTargetStatus.Closed, DateTime.UtcNow, null);
        Assert.Equal([PlatformCommandBadgeKind.Drifted], PlatformCommandBadges.For(drifted, DateTime.UtcNow).Select(b => b.Kind));

        var failedAndDrifted = drifted with
        {
            LatestCommand = new PlatformLatestCommandView(Guid.NewGuid(), PlatformTargetStatus.Closed, PlatformCommandStatus.Failed, PlatformCommandOutcomes.Rejected, DateTime.UtcNow, null)
        };
        Assert.Equal([PlatformCommandBadgeKind.Failed, PlatformCommandBadgeKind.Drifted], PlatformCommandBadges.For(failedAndDrifted, DateTime.UtcNow).Select(b => b.Kind));

        Assert.Empty(PlatformCommandBadges.For(PlatformTargetRequestView.None, DateTime.UtcNow));
        Assert.Empty(PlatformCommandBadges.For(null, DateTime.UtcNow));
    }

    [Fact]
    public void TheIdempotencyKey_IsNewForEveryForm_AndFitsTheServiceLimit()
    {
        var keys = Enumerable.Range(0, 200).Select(_ => PlatformCommandIdempotencyKey.New()).ToList();

        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.All(keys, key =>
        {
            Assert.Matches("^[0-9a-f]{32}$", key);
            Assert.True(key.Length <= PlatformCommandRequestLimits.IdempotencyKeyMaxLength);
        });
    }

    private static Dictionary<string, string> Values(string culture)
    {
        var document = XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource{culture}.resx"));
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var element in document.Root!.Elements("data"))
            values.TryAdd(element.Attribute("name")!.Value, element.Element("value")?.Value ?? string.Empty);
        return values;
    }
}
