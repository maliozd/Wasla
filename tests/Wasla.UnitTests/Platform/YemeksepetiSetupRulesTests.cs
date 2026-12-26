using Wasla.Application.PlatformConnections.Yemeksepeti;
using Wasla.Domain.Enums;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The pure rules of connecting Yemeksepeti by link or code (WAS-328): what a restaurant may enter, the Remote IDs Wasla
/// generates, and which step may follow which. The services apply these rules; their tests show the database side.
/// </summary>
public sealed class YemeksepetiSetupRulesTests
{
    [Theory]
    [InlineData("https://www.yemeksepeti.com/restaurant/ab12/ornek-lokanta", "ab12")]
    [InlineData("yemeksepeti.com/restaurant/ab12/ornek-lokanta", "ab12")]
    [InlineData("www.yemeksepeti.com/restaurant/AB12", "ab12")]
    [InlineData("http://www.yemeksepeti.com/restaurant/x7kq/hardal-burger?utm_source=share#menu", "x7kq")]
    [InlineData("https://m.yemeksepeti.com/tr/restaurant/x7kq/hardal-burger", "x7kq")]
    [InlineData("  ab12  ", "ab12")]
    [InlineData("X7KQ", "x7kq")]
    public void ALinkOrACode_GivesTheRestaurantCode_InLowerCase(string input, string code)
    {
        Assert.Equal(YemeksepetiReferenceError.None, YemeksepetiRestaurantReference.TryParse(input, out var reference, out var vendorCode));
        Assert.Equal(input.Trim(), reference);
        Assert.Equal(code, vendorCode);
    }

    [Theory]
    [InlineData(null, YemeksepetiReferenceError.Required)]
    [InlineData("   ", YemeksepetiReferenceError.Required)]
    [InlineData("https://www.trendyol.com/restaurant/ab12/x", YemeksepetiReferenceError.NotRecognised)]
    [InlineData("https://yemeksepeti.com.attacker.example/restaurant/ab12/x", YemeksepetiReferenceError.NotRecognised)]
    [InlineData("https://notyemeksepeti.com/restaurant/ab12/x", YemeksepetiReferenceError.NotRecognised)]
    [InlineData("https://user:pw@www.yemeksepeti.com/restaurant/ab12/x", YemeksepetiReferenceError.NotRecognised)]
    [InlineData("ftp://www.yemeksepeti.com/restaurant/ab12/x", YemeksepetiReferenceError.NotRecognised)]
    [InlineData("https://www.yemeksepeti.com/", YemeksepetiReferenceError.NotRecognised)]
    [InlineData("https://www.yemeksepeti.com/chain/cx1/ornek", YemeksepetiReferenceError.NotRecognised)]
    [InlineData("Örnek Lokanta", YemeksepetiReferenceError.NotRecognised)]
    [InlineData("a", YemeksepetiReferenceError.NotRecognised)]
    public void AnythingElse_IsRefused_WithItsReason(string? input, YemeksepetiReferenceError expected)
    {
        Assert.Equal(expected, YemeksepetiRestaurantReference.TryParse(input, out var reference, out var code));
        Assert.Equal(string.Empty, reference);
        Assert.Equal(string.Empty, code);
    }

    [Fact]
    public void ATooLongEntry_IsRefused()
    {
        var input = "https://www.yemeksepeti.com/restaurant/ab12/" + new string('x', 300);

        Assert.Equal(YemeksepetiReferenceError.TooLong, YemeksepetiRestaurantReference.TryParse(input, out _, out _));
    }

    [Theory]
    [InlineData("ornek-lokanta", 0, "wasla-ornek-lokanta")]
    [InlineData("ornek-lokanta", 1, "wasla-ornek-lokanta-2")]
    [InlineData("ornek-lokanta", 9, "wasla-ornek-lokanta-10")]
    [InlineData("Örnek_Lokanta 34", 0, "wasla-rnek-lokanta-34")]
    [InlineData("--a--b--", 0, "wasla-a-b")]
    [InlineData("", 0, "wasla-restaurant")]
    [InlineData("___", 2, "wasla-restaurant-3")]
    public void RemoteIdCandidates_AreTheSlugWithASuffix_WhenTaken(string slug, int attempt, string expected)
    {
        var candidate = YemeksepetiRemoteIds.Candidate(slug, attempt);

        Assert.Equal(expected, candidate);
        Assert.True(YemeksepetiRemoteIds.IsValid(candidate));
    }

    [Fact]
    public void RemoteIdCandidates_FitTheColumn_EvenForTheLongestSlugAndSuffix()
    {
        var slug = new string('a', 100);

        for (var attempt = 0; attempt < YemeksepetiRemoteIds.MaxCandidates; attempt++)
        {
            var candidate = YemeksepetiRemoteIds.Candidate(slug, attempt);
            Assert.True(YemeksepetiRemoteIds.IsValid(candidate), candidate);
        }

        Assert.Equal(YemeksepetiRemoteIds.MaxCandidates, Enumerable.Range(0, YemeksepetiRemoteIds.MaxCandidates).Select(a => YemeksepetiRemoteIds.Candidate(slug, a)).Distinct().Count());
    }

    [Theory]
    [InlineData("wasla-test-hb-54", true)]
    [InlineData("wasla-ornek-lokanta-2", true)]
    [InlineData("Wasla-Test", false)]
    [InlineData("wasla--x", false)]
    [InlineData("-wasla", false)]
    [InlineData("wasla x", false)]
    [InlineData("", false)]
    public void RemoteIds_HaveOnlyLowerCaseLettersDigitsAndSingleHyphens(string remoteId, bool valid) =>
        Assert.Equal(valid, YemeksepetiRemoteIds.IsValid(remoteId));

    [Theory]
    [InlineData(YemeksepetiLinkStatus.Requested, null, true)]
    [InlineData(YemeksepetiLinkStatus.SentToProvider, null, true)]
    [InlineData(YemeksepetiLinkStatus.Problem, YemeksepetiLinkProblem.RestaurantNotFound, true)]
    [InlineData(YemeksepetiLinkStatus.Problem, YemeksepetiLinkProblem.FirstOrderNotRouted, false)]
    [InlineData(YemeksepetiLinkStatus.AwaitingFirstOrder, null, false)]
    [InlineData(YemeksepetiLinkStatus.Connected, null, false)]
    public void TheRestaurant_MayCorrectItsLink_OnlyUntilYemeksepetiMapsIt_OrWhenItIsTheOneToFixIt(
        YemeksepetiLinkStatus status, YemeksepetiLinkProblem? problem, bool allowed) =>
        Assert.Equal(allowed, YemeksepetiLinkRules.RestaurantMayCorrect(status, problem));

    [Theory]
    [InlineData(YemeksepetiLinkStatus.Requested, YemeksepetiLinkProblem.RestaurantNotFound)]
    [InlineData(YemeksepetiLinkStatus.SentToProvider, YemeksepetiLinkProblem.RestaurantNotFound)]
    [InlineData(YemeksepetiLinkStatus.AwaitingFirstOrder, YemeksepetiLinkProblem.FirstOrderNotRouted)]
    public void AReportedProblem_IsTheOneOfTheCurrentStep(YemeksepetiLinkStatus status, YemeksepetiLinkProblem problem)
    {
        Assert.True(YemeksepetiLinkRules.MayReportProblem(status));
        Assert.Equal(problem, YemeksepetiLinkRules.ProblemFor(status));
    }

    [Fact]
    public void AConnectedSetup_TakesNoOperatorStep()
    {
        Assert.False(YemeksepetiLinkRules.MayMarkSent(YemeksepetiLinkStatus.Connected));
        Assert.False(YemeksepetiLinkRules.MayMarkMapped(YemeksepetiLinkStatus.Connected));
        Assert.False(YemeksepetiLinkRules.MayReportProblem(YemeksepetiLinkStatus.Connected));
        Assert.False(YemeksepetiLinkRules.MayMarkMapped(YemeksepetiLinkStatus.AwaitingFirstOrder));
        Assert.False(YemeksepetiLinkRules.MayMarkSent(YemeksepetiLinkStatus.AwaitingFirstOrder));
    }
}
