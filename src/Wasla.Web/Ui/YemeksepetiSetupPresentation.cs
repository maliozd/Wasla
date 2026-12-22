using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.PlatformConnections;
using Wasla.Application.PlatformConnections.Yemeksepeti;
using Wasla.Domain.Enums;

namespace Wasla.Web.Ui;

/// <summary>
/// How the restaurant's Yemeksepeti screens (WAS-328, Figma 2812:5535) word a setup. The steps and states are derived in
/// Application (<see cref="YemeksepetiSetupSteps"/>, <see cref="PlatformConnectionListRules.DescribeYemeksepeti"/>); this
/// maps them to resource keys, a colour family and an icon only.
/// </summary>
public static class YemeksepetiSetupPresentation
{
    private const string Prefix = "PlatformConnections.Yemeksepeti.";

    /// <summary>A step's title, description and the tag of who carries it.</summary>
    public sealed record StepText(string TitleKey, string BodyKey, string TagKey);

    public static StepText Step(YemeksepetiRestaurantStep step, YemeksepetiStepState state)
    {
        var done = state == YemeksepetiStepState.Done;
        return step switch
        {
            YemeksepetiRestaurantStep.Requested => new(Prefix + "Step.Requested.Title", Prefix + "Step.Requested.Body", Prefix + "Tag.WaslaTeam"),
            YemeksepetiRestaurantStep.Mapping => new(
                Prefix + (done ? "Step.Mapping.Title.Done" : "Step.Mapping.Title.Open"),
                Prefix + (done ? "Step.Mapping.Body.Done" : "Step.Mapping.Body.Open"),
                Prefix + "Tag.Yemeksepeti"),
            YemeksepetiRestaurantStep.FirstOrder => new(
                Prefix + (done ? "Step.FirstOrder.Title.Done" : "Step.FirstOrder.Title.Open"),
                Prefix + (done ? "Step.FirstOrder.Body.Done" : "Step.FirstOrder.Body.Open"),
                Prefix + "Tag.Wasla"),
            _ => new(Prefix + "Step.Connected.Title", Prefix + "Step.Connected.Body", Prefix + "Tag.Wasla")
        };
    }

    /// <summary>The reason a problem stopped a step, and what to do next.</summary>
    public static (string ReasonKey, string ActionKey) Problem(YemeksepetiLinkProblem problem) => problem switch
    {
        YemeksepetiLinkProblem.FirstOrderNotRouted => (Prefix + "Problem.FirstOrderNotRouted", Prefix + "Problem.FirstOrderNotRouted.Action"),
        _ => (Prefix + "Problem.RestaurantNotFound", Prefix + "Problem.RestaurantNotFound.Action")
    };

    /// <summary>The sentence under the page title for the connection's state.</summary>
    public static string SubtitleKey(PlatformConnectionListState state) => state switch
    {
        PlatformConnectionListState.AwaitingApproval => Prefix + "Subtitle.AwaitingApproval",
        PlatformConnectionListState.AwaitingFirstOrder => Prefix + "Subtitle.AwaitingFirstOrder",
        PlatformConnectionListState.Error => Prefix + "Subtitle.Problem",
        PlatformConnectionListState.Paused => Prefix + "Subtitle.Paused",
        _ => Prefix + "Subtitle.Connected"
    };

    /// <summary>
    /// A Yemeksepeti connection's look in the list and on its page. Its sentences never name the Remote ID: the restaurant
    /// does not see it. An error the restaurant fixes (Yemeksepeti found no restaurant) leads to the correction form;
    /// one Wasla fixes says so.
    /// </summary>
    public static PlatformConnectionStateLook Look(PlatformConnectionListState state, YemeksepetiLinkProblem? problem) => state switch
    {
        PlatformConnectionListState.AwaitingApproval => new(
            "warning", "bi-clock", "PlatformConnections.Status.AwaitingApproval", Prefix + "Step.Mapping.Body.Open",
            null, null, "PlatformConnections.Edit", PrimaryAction: false),
        PlatformConnectionListState.AwaitingFirstOrder => new(
            "warning", "bi-clock", "PlatformConnections.Status.AwaitingFirstOrder", Prefix + "Step.FirstOrder.Body.Open",
            null, null, "PlatformConnections.Edit", PrimaryAction: false),
        PlatformConnectionListState.Error when problem == YemeksepetiLinkProblem.FirstOrderNotRouted => new(
            "danger", "bi-x-circle", "PlatformConnections.Status.Error", Prefix + "Problem.FirstOrderNotRouted",
            Prefix + "Problem.FirstOrderNotRouted.Action", "bi-info-circle", "PlatformConnections.Edit", PrimaryAction: false),
        PlatformConnectionListState.Error => new(
            "danger", "bi-x-circle", "PlatformConnections.Status.Error", Prefix + "Problem.RestaurantNotFound",
            Prefix + "Problem.RestaurantNotFound.Action", "bi-exclamation-triangle", Prefix + "Fix", PrimaryAction: true),
        PlatformConnectionListState.Paused => new(
            "neutral", "bi-pause-circle", "PlatformConnections.Status.Paused", Prefix + "Sentence.Paused",
            null, null, "PlatformConnections.Edit", PrimaryAction: false),
        _ => new(
            "success", "bi-check2", "PlatformConnections.Status.Ready", Prefix + "Subtitle.Connected",
            null, null, "PlatformConnections.Edit", PrimaryAction: false)
    };

    /// <summary>The message for a refused request: the link or code's own reason, or why the setup did not change.</summary>
    public static string ErrorKey(YemeksepetiRequestResult result) => result.Error switch
    {
        YemeksepetiRequestError.InvalidReference => result.ReferenceError switch
        {
            YemeksepetiReferenceError.TooLong => Prefix + "Error.TooLong",
            YemeksepetiReferenceError.NotRecognised => Prefix + "Error.NotRecognised",
            _ => Prefix + "Error.Required"
        },
        YemeksepetiRequestError.NotCorrectable => Prefix + "Error.NotCorrectable",
        YemeksepetiRequestError.Duplicate => "PlatformConnections.DuplicateError",
        _ => "PlatformConnections.CreateFailed"
    };

    /// <summary>Every resource key these screens can render, for the culture parity tests.</summary>
    public static IEnumerable<string> ResourceKeys()
    {
        var steps = Enum.GetValues<YemeksepetiRestaurantStep>()
            .SelectMany(step => Enum.GetValues<YemeksepetiStepState>().Select(state => Step(step, state)))
            .SelectMany(t => new[] { t.TitleKey, t.BodyKey, t.TagKey });
        var problems = Enum.GetValues<YemeksepetiLinkProblem>().Select(Problem).SelectMany(p => new[] { p.ReasonKey, p.ActionKey });
        var states = Enum.GetValues<PlatformConnectionListState>()
            .SelectMany(state => new YemeksepetiLinkProblem?[] { null, YemeksepetiLinkProblem.RestaurantNotFound, YemeksepetiLinkProblem.FirstOrderNotRouted }
                .Select(problem => Look(state, problem)))
            .SelectMany(l => new[] { l.LabelKey, l.SentenceKey, l.NextStepKey, l.ActionKey });
        var subtitles = Enum.GetValues<PlatformConnectionListState>().Select(SubtitleKey);
        var errors = Enum.GetValues<YemeksepetiRequestError>()
            .SelectMany(error => Enum.GetValues<YemeksepetiReferenceError>().Select(reason => ErrorKey(new YemeksepetiRequestResult(error, reason))));
        return steps.Concat(problems).Concat(states).Concat(subtitles).Concat(errors).OfType<string>().Distinct();
    }
}
