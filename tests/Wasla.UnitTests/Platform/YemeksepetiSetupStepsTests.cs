using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.PlatformConnections;
using Wasla.Application.PlatformConnections.Yemeksepeti;
using Wasla.Domain.Enums;
using Wasla.Web.Ui;
using static Wasla.Application.PlatformConnections.Yemeksepeti.YemeksepetiStepState;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The restaurant's four Yemeksepeti steps and the list state derived from a setup (WAS-328, Figma 2812:5535): one state
/// always gives the same steps and the same badge on the list and on the page, and a sync pass says nothing about a
/// platform that pushes its orders.
/// </summary>
public sealed class YemeksepetiSetupStepsTests
{
    public static TheoryData<YemeksepetiLinkStatus, YemeksepetiLinkProblem?, YemeksepetiStepState[], YemeksepetiNextActor> Steps => new()
    {
        { YemeksepetiLinkStatus.Requested, null, [Done, Current, Pending, Pending], YemeksepetiNextActor.Wasla },
        { YemeksepetiLinkStatus.SentToProvider, null, [Done, Current, Pending, Pending], YemeksepetiNextActor.Wasla },
        { YemeksepetiLinkStatus.AwaitingFirstOrder, null, [Done, Done, Current, Pending], YemeksepetiNextActor.Wasla },
        { YemeksepetiLinkStatus.Connected, null, [Done, Done, Done, Done], YemeksepetiNextActor.None },
        { YemeksepetiLinkStatus.Problem, YemeksepetiLinkProblem.RestaurantNotFound, [Done, Problem, Pending, Pending], YemeksepetiNextActor.Restaurant },
        { YemeksepetiLinkStatus.Problem, YemeksepetiLinkProblem.FirstOrderNotRouted, [Done, Done, Problem, Pending], YemeksepetiNextActor.Wasla }
    };

    [Theory]
    [MemberData(nameof(Steps))]
    public void EachSetupState_GivesItsSteps_AndWhoActsNext(
        YemeksepetiLinkStatus status, YemeksepetiLinkProblem? problem, YemeksepetiStepState[] expected, YemeksepetiNextActor next)
    {
        var progress = YemeksepetiSetupSteps.ForRestaurant(status, problem);

        Assert.Equal(Enum.GetValues<YemeksepetiRestaurantStep>(), progress.Steps.Select(s => s.Step));
        Assert.Equal(expected, progress.Steps.Select(s => s.State));
        Assert.Equal(next, progress.NextActor);
    }

    public static TheoryData<bool, YemeksepetiLinkStatus?, bool, PlatformConnectionListState, PlatformConnectionListTime> ListStates => new()
    {
        { true, YemeksepetiLinkStatus.Requested, false, PlatformConnectionListState.AwaitingApproval, PlatformConnectionListTime.None },
        { true, YemeksepetiLinkStatus.SentToProvider, false, PlatformConnectionListState.AwaitingApproval, PlatformConnectionListTime.None },
        { true, YemeksepetiLinkStatus.AwaitingFirstOrder, false, PlatformConnectionListState.AwaitingFirstOrder, PlatformConnectionListTime.None },
        { true, YemeksepetiLinkStatus.Connected, true, PlatformConnectionListState.Ready, PlatformConnectionListTime.LastOrder },
        { true, YemeksepetiLinkStatus.Problem, false, PlatformConnectionListState.Error, PlatformConnectionListTime.None },
        { false, YemeksepetiLinkStatus.Connected, true, PlatformConnectionListState.Paused, PlatformConnectionListTime.LastOrder },
        // A connection made before the setup flow: Ready once an order arrived, waiting for the first one until then.
        { true, null, true, PlatformConnectionListState.Ready, PlatformConnectionListTime.LastOrder },
        { true, null, false, PlatformConnectionListState.AwaitingFirstOrder, PlatformConnectionListTime.None }
    };

    [Theory]
    [MemberData(nameof(ListStates))]
    public void TheListState_IsTheSetups_NeverTheSyncs(
        bool isActive, YemeksepetiLinkStatus? status, bool hasOrder, PlatformConnectionListState state, PlatformConnectionListTime time)
    {
        var lastOrder = new DateTime(2026, 12, 21, 10, 58, 0, DateTimeKind.Unspecified);
        // The Worker's pass over a pushed platform succeeds without fetching anything: it must not read as Ready.
        var connection = new PlatformConnectionResult(
            Guid.NewGuid(), FoodPlatform.Yemeksepeti, "wasla-alpha", isActive,
            LastSyncAttemptUtc: DateTime.UtcNow, LastSuccessfulSyncUtc: DateTime.UtcNow, ConsecutiveFailures: 0, CircuitOpenUntilUtc: null, SyncIntervalSeconds: 30);
        var setup = new YemeksepetiSetupView(
            connection.Id,
            isActive,
            status is { } s
                ? new YemeksepetiSetupState("ab12", s, s == YemeksepetiLinkStatus.Problem ? YemeksepetiLinkProblem.RestaurantNotFound : null, DateTime.UtcNow, null, null)
                : null,
            hasOrder ? lastOrder : null);

        var item = PlatformConnectionListRules.Build([connection], DateTime.UtcNow, setup).Connected.Single();

        Assert.Equal((state, time), (item.State, item.TimeKind));
        Assert.Equal(time == PlatformConnectionListTime.LastOrder ? DateTime.SpecifyKind(lastOrder, DateTimeKind.Utc) : null, item.TimeUtc);
        Assert.Equal(DateTimeKind.Utc, item.TimeUtc?.Kind ?? DateTimeKind.Utc);
    }

    [Fact]
    public void AnErrorTheRestaurantFixes_LeadsToTheCorrection_AndOneWaslaFixes_SaysNothingIsNeeded()
    {
        var restaurant = YemeksepetiSetupPresentation.Look(PlatformConnectionListState.Error, YemeksepetiLinkProblem.RestaurantNotFound);
        var wasla = YemeksepetiSetupPresentation.Look(PlatformConnectionListState.Error, YemeksepetiLinkProblem.FirstOrderNotRouted);

        Assert.True(restaurant.PrimaryAction);
        Assert.Equal("PlatformConnections.Yemeksepeti.Fix", restaurant.ActionKey);
        Assert.Equal("PlatformConnections.Yemeksepeti.Problem.RestaurantNotFound.Action", restaurant.NextStepKey);
        Assert.False(wasla.PrimaryAction);
        Assert.Equal("PlatformConnections.Yemeksepeti.Problem.FirstOrderNotRouted.Action", wasla.NextStepKey);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public void EveryTextThePagesCanShow_ExistsInEveryCulture_AndNoneTakesTheStoreId(string culture)
    {
        var values = System.Xml.Linq.XDocument
            .Load(Wasla.UnitTests.Admin.TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!.Elements("data")
            .ToDictionary(e => e.Attribute("name")!.Value, e => e.Element("value")?.Value ?? string.Empty);

        // A Yemeksepeti row never names its store id, the Remote ID: no text the setup screens use takes a placeholder.
        Assert.All(YemeksepetiSetupPresentation.ResourceKeys(), key =>
        {
            Assert.True(values.TryGetValue(key, out var value) && value.Length > 0, $"{culture} has no {key}.");
            Assert.DoesNotContain("{0}", value, StringComparison.Ordinal);
        });
    }
}
