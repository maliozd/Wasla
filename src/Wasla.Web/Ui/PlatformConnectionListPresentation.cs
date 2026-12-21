using Wasla.Application.PlatformConnections;
using Wasla.Domain.Enums;
using Wasla.Web.Models.Reports;

namespace Wasla.Web.Ui;

/// <summary>
/// How the Platform Connections screens show a connection's state (WAS-321). The state itself is derived in
/// <see cref="PlatformConnectionListRules"/>; this maps it to resource keys, a colour family and an icon only.
/// </summary>
public static class PlatformConnectionListPresentation
{
    /// <summary>The resource key of a platform's name (Trendyol GO for the Trendyol platform), never the enum name.</summary>
    public static string NameKey(FoodPlatform platform) => ReportFormat.PlatformKey(platform);

    public static PlatformConnectionStateLook Look(PlatformConnectionListState state) => state switch
    {
        PlatformConnectionListState.Error => new(
            "danger", "bi-x-circle", "PlatformConnections.Status.Error", "PlatformConnections.Sentence.Error",
            "PlatformConnections.NextStep.Error", "bi-exclamation-triangle", "PlatformConnections.FixDetails", PrimaryAction: true),
        PlatformConnectionListState.Paused => new(
            "neutral", "bi-pause-circle", "PlatformConnections.Status.Paused", "PlatformConnections.Sentence.Paused",
            null, null, "PlatformConnections.Edit", PrimaryAction: false),
        PlatformConnectionListState.AwaitingFirstSync => new(
            "info", "bi-hourglass-split", "PlatformConnections.Status.AwaitingFirstSync", "PlatformConnections.Sentence.AwaitingFirstSync",
            null, null, "PlatformConnections.Edit", PrimaryAction: false),
        _ => new(
            "success", "bi-check2", "PlatformConnections.Status.Ready", "PlatformConnections.Sentence.Ready",
            null, null, "PlatformConnections.Edit", PrimaryAction: false)
    };

    /// <summary>The words before the time under the state; null when no time is shown.</summary>
    public static string? TimeLabelKey(PlatformConnectionListTime kind) => kind switch
    {
        PlatformConnectionListTime.LastSuccessfulSync => "PlatformConnections.Time.LastSync",
        PlatformConnectionListTime.LastAttempt => "PlatformConnections.Time.LastAttempt",
        _ => null
    };

    /// <summary>Every resource key these screens can render for a state, for the culture parity tests.</summary>
    public static IEnumerable<string> StateResourceKeys() =>
        Enum.GetValues<PlatformConnectionListState>()
            .Select(Look)
            .SelectMany(l => new[] { l.LabelKey, l.SentenceKey, l.NextStepKey, l.ActionKey })
            .Concat(Enum.GetValues<PlatformConnectionListTime>().Select(TimeLabelKey))
            .OfType<string>()
            .Distinct();
}

/// <summary>
/// A state's look: <paramref name="Tone"/> is the colour family (success, danger, info or neutral), the icons are
/// Bootstrap Icons classes, and the action is Edit or, for an error, the primary "Fix details".
/// </summary>
public sealed record PlatformConnectionStateLook(
    string Tone,
    string Icon,
    string LabelKey,
    string SentenceKey,
    string? NextStepKey,
    string? NextStepIcon,
    string ActionKey,
    bool PrimaryAction);
