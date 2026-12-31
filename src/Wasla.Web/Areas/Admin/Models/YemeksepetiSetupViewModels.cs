using Wasla.Application.Abstractions.Admin;
using Wasla.Application.PlatformConnections.Yemeksepeti;
using Wasla.Domain.Enums;

namespace Wasla.Web.Areas.Admin.Models;

/// <summary>The operator's Yemeksepeti list (WAS-328): open setups, then orders for an unknown Remote ID.</summary>
public sealed record AdminYemeksepetiListViewModel(
    IReadOnlyList<AdminYemeksepetiSetupRow> Setups,
    IReadOnlyList<AdminYemeksepetiUnroutedOrderRow> UnroutedOrders,
    DateTime NowUtc);

/// <summary>One setup as the operator handles it: what to send to Yemeksepeti, the three steps and the actions allowed now.</summary>
public sealed record AdminYemeksepetiDetailViewModel(AdminYemeksepetiSetupRow Setup, DateTime NowUtc)
{
    public bool IsRetired => Setup.RetiredAtUtc is not null;

    public bool MaySend => !IsRetired && YemeksepetiLinkRules.MayMarkSent(Setup.Status);

    public bool MayMarkMapped => !IsRetired && YemeksepetiLinkRules.MayMarkMapped(Setup.Status);

    public bool MayReportProblem => !IsRetired && YemeksepetiLinkRules.MayReportProblem(Setup.Status);

    /// <summary>Whether the details have been sent at least once: "Gönderilecek" before, "gönderilen" after.</summary>
    public bool WasSent => Setup.SentAtUtc is not null;

    public IReadOnlyList<AdminYemeksepetiStep> Steps => AdminYemeksepetiPresentation.Steps(Setup);
}

/// <summary>An operator step: its state, title and body keys, the time it happened and, for a problem, what to do.</summary>
public sealed record AdminYemeksepetiStep(
    string Key,
    YemeksepetiStepState State,
    string TitleKey,
    string TagKey,
    string BodyKey,
    DateTime? AtUtc,
    string? ActionKey);

/// <summary>
/// How Central Admin words a Yemeksepeti setup (WAS-328): the badge of each state, and the three steps the operator
/// follows (details sent, restaurant mapped, first order) with what each one waits for.
/// </summary>
public static class AdminYemeksepetiPresentation
{
    private const string Prefix = "Admin.Yemeksepeti.";

    public static (string LabelKey, string BadgeCss, string Icon) Status(YemeksepetiLinkStatus status) => status switch
    {
        YemeksepetiLinkStatus.Requested => (Prefix + "Status.Requested", "text-bg-warning", "bi-send"),
        YemeksepetiLinkStatus.SentToProvider => (Prefix + "Status.SentToProvider", "text-bg-warning", "bi-clock"),
        YemeksepetiLinkStatus.AwaitingFirstOrder => (Prefix + "Status.AwaitingFirstOrder", "text-bg-info", "bi-clock"),
        YemeksepetiLinkStatus.Connected => (Prefix + "Status.Connected", "text-bg-success", "bi-check2"),
        _ => (Prefix + "Status.Problem", "text-bg-danger", "bi-x-circle")
    };

    public static IReadOnlyList<AdminYemeksepetiStep> Steps(AdminYemeksepetiSetupRow setup)
    {
        var status = setup.Status;
        var problem = status == YemeksepetiLinkStatus.Problem ? setup.Problem : null;
        var mapped = status is YemeksepetiLinkStatus.AwaitingFirstOrder or YemeksepetiLinkStatus.Connected
                     || problem == YemeksepetiLinkProblem.FirstOrderNotRouted;

        var sent = new AdminYemeksepetiStep(
            "Sent",
            status == YemeksepetiLinkStatus.Requested ? YemeksepetiStepState.Current : YemeksepetiStepState.Done,
            Prefix + (status == YemeksepetiLinkStatus.Requested ? "Step.Sent.Title.Open" : "Step.Sent.Title.Done"),
            Prefix + "Tag.Operator",
            Prefix + (status == YemeksepetiLinkStatus.Requested ? "Step.Sent.Body.Open" : "Step.Sent.Body.Done"),
            setup.SentAtUtc,
            null);

        var mapping = problem == YemeksepetiLinkProblem.RestaurantNotFound
            ? new AdminYemeksepetiStep(
                "Mapped", YemeksepetiStepState.Problem, Prefix + "Step.Mapped.Title", Prefix + "Tag.Yemeksepeti",
                Prefix + "Problem.RestaurantNotFound", setup.ProblemAtUtc, Prefix + "Problem.RestaurantNotFound.Action")
            : new AdminYemeksepetiStep(
                "Mapped",
                mapped ? YemeksepetiStepState.Done
                : status == YemeksepetiLinkStatus.SentToProvider ? YemeksepetiStepState.Current
                : YemeksepetiStepState.Pending,
                Prefix + "Step.Mapped.Title",
                Prefix + "Tag.Yemeksepeti",
                Prefix + (mapped ? "Step.Mapped.Body.Done" : "Step.Mapped.Body.Open"),
                mapped ? setup.MappedAtUtc : null,
                null);

        var firstOrder = status switch
        {
            YemeksepetiLinkStatus.Connected => new AdminYemeksepetiStep(
                "FirstOrder", YemeksepetiStepState.Done, Prefix + "Step.FirstOrder.Title.Done", Prefix + "Tag.OperatorWatches",
                Prefix + "Step.FirstOrder.Body.Done", setup.FirstOrderAtUtc, null),
            YemeksepetiLinkStatus.AwaitingFirstOrder => new AdminYemeksepetiStep(
                "FirstOrder", YemeksepetiStepState.Current, Prefix + "Step.FirstOrder.Title.Awaiting", Prefix + "Tag.OperatorWatches",
                Prefix + "Step.FirstOrder.Body.Awaiting", null, null),
            _ when problem == YemeksepetiLinkProblem.FirstOrderNotRouted => new AdminYemeksepetiStep(
                "FirstOrder", YemeksepetiStepState.Problem, Prefix + "Step.FirstOrder.Title.Problem", Prefix + "Tag.OperatorWatches",
                Prefix + "Problem.FirstOrderNotRouted", setup.ProblemAtUtc, Prefix + "Problem.FirstOrderNotRouted.Action"),
            _ => new AdminYemeksepetiStep(
                "FirstOrder", YemeksepetiStepState.Pending, Prefix + "Step.FirstOrder.Title.Pending", Prefix + "Tag.OperatorWatches",
                Prefix + "Step.FirstOrder.Body.Pending", null, null)
        };

        return [sent, mapping, firstOrder];
    }

    /// <summary>Every resource key the operator's screens can render for a setup, for the culture parity tests.</summary>
    public static IEnumerable<string> ResourceKeys()
    {
        var setups = Enum.GetValues<YemeksepetiLinkStatus>()
            .SelectMany(status => new YemeksepetiLinkProblem?[] { null, YemeksepetiLinkProblem.RestaurantNotFound, YemeksepetiLinkProblem.FirstOrderNotRouted }
                .Select(problem => new AdminYemeksepetiSetupRow(
                    Guid.Empty, Guid.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "TR", string.Empty,
                    status, problem, DateTime.UtcNow, null, null, null, null, null)));
        return setups
            .SelectMany(s => Steps(s).SelectMany(step => new[] { step.TitleKey, step.TagKey, step.BodyKey, step.ActionKey })
                .Append(Status(s.Status).LabelKey))
            .OfType<string>()
            .Distinct();
    }
}
