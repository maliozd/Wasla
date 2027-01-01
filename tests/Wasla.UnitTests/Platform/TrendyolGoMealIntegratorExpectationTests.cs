using Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// What a registration must be fails closed: exactly one of the two Trendyol GO APIs, exactly one receiver URL shape, the
/// timeout, and exactly the documented events each to its own address. Every value is synthetic.
/// </summary>
public sealed class TrendyolGoMealIntegratorExpectationTests
{
    private const string Receiver = "https://app.wasla.example/webhooks/trendyol-go/meal";
    private const string Transition = "https://app.wasla.tr/api/webhooks/trendyol-go/meal";

    [Theory]
    [InlineData("https://stageapi.tgoapis.com", true)]
    [InlineData("https://stageapi.tgoapis.com/", true)]
    [InlineData("HTTPS://StageAPI.tgoapis.com", true)]
    [InlineData("https://api.tgoapis.com", false)]
    [InlineData("http://stageapi.tgoapis.com", false)]
    [InlineData("https://stageapi.tgoapis.com:443", false)]
    [InlineData("https://stageapi.tgoapis.com:8443", false)]
    [InlineData("https://stageapi.tgoapis.com/integrator", false)]
    [InlineData("https://stageapi.tgoapis.com//", false)]
    [InlineData("https://stageapi.tgoapis.com?x=1", false)]
    [InlineData("https://stageapi.tgoapis.com/#fragment", false)]
    [InlineData("https://user:pass@stageapi.tgoapis.com", false)]
    [InlineData("https://stageapi.tgoapis.com.evil.example", false)]
    [InlineData(" https://stageapi.tgoapis.com", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ProviderApi_MustBeExactlyTheStageApi(string? baseUrl, bool accepted)
    {
        Assert.Equal(accepted, TrendyolGoMealIntegratorExpectation.IsStageApiBaseUrl(baseUrl));
        // The production API follows the same rule and is never taken for the other one.
        var live = baseUrl?.Replace("stageapi.", "api.", StringComparison.OrdinalIgnoreCase);
        Assert.Equal(accepted || baseUrl == "https://api.tgoapis.com", TrendyolGoMealIntegratorExpectation.IsLiveApiBaseUrl(live));
        Assert.False(TrendyolGoMealIntegratorExpectation.IsStageApiBaseUrl(live));
    }

    [Theory]
    [InlineData("https://app.wasla.example/webhooks/trendyol-go/meal", Receiver)]
    [InlineData("https://app.wasla.example/webhooks/trendyol-go/meal/", Receiver)]
    [InlineData("https://APP.Wasla.Example/webhooks/trendyol-go/meal", Receiver)]
    [InlineData("https://hooks.app.wasla.example/webhooks/trendyol-go/meal", "https://hooks.app.wasla.example/webhooks/trendyol-go/meal")]
    [InlineData("https://api.wasla.tr/webhooks/trendyol-go/meal", "https://api.wasla.tr/webhooks/trendyol-go/meal")]
    [InlineData("https://app.wasla.tr/api/webhooks/trendyol-go/meal", Transition)]
    [InlineData("https://APP.wasla.tr/api/webhooks/trendyol-go/meal/", Transition)]
    [InlineData("https://app.wasla.tr/API/webhooks/trendyol-go/meal", null)]
    [InlineData("https://app.wasla.tr/api/api/webhooks/trendyol-go/meal", null)]
    [InlineData("https://app.wasla.tr/api/webhooks/trendyol-go/meal/created", null)]
    [InlineData("https://app.wasla.tr/api/webhooks/trendyol-go/meal?key=1", null)]
    [InlineData("https://app.wasla.tr/apiwebhooks/trendyol-go/meal", null)]
    [InlineData("http://app.wasla.example/webhooks/trendyol-go/meal", null)]
    [InlineData("https://app.wasla.example/webhooks/trendyol-go/meal#created", null)]
    [InlineData("https://app.wasla.example/webhooks/trendyol-go/meal/#", null)]
    [InlineData("https://app.wasla.example/webhooks/trendyol-go/meal?key=1", null)]
    [InlineData("https://app.wasla.example/webhooks/trendyol-go/meal/?", null)]
    [InlineData("https://user@app.wasla.example/webhooks/trendyol-go/meal", null)]
    [InlineData("https://user:pass@app.wasla.example/webhooks/trendyol-go/meal", null)]
    [InlineData("https://app.wasla.example:8443/webhooks/trendyol-go/meal", null)]
    [InlineData("https://app.wasla.example:443/webhooks/trendyol-go/meal", null)]
    [InlineData("https://203.0.113.10/webhooks/trendyol-go/meal", null)]
    [InlineData("https://localhost/webhooks/trendyol-go/meal", null)]
    [InlineData("https://app.wasla.example/webhooks/trendyol-go/Meal", null)]
    [InlineData("https://app.wasla.example/webhooks/trendyol-go/meal/created", null)]
    [InlineData("https://app.wasla.example/x/../webhooks/trendyol-go/meal", null)]
    [InlineData("https://app.wasla.example/webhooks/trendyol-go/meal//", null)]
    [InlineData("https://app.wasla.example/webhooks/trendyol-go/meal ", null)]
    [InlineData("app.wasla.example/webhooks/trendyol-go/meal", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ReceiverUrl_MustBeExactlyHttpsHostPlusTheReceiverOrTheTransitionPath(string? value, string? canonical)
    {
        Assert.Equal(canonical, TrendyolGoMealIntegratorExpectation.CanonicalReceiverBaseUrl(value));
    }

    [Fact]
    public void ReceiverUrl_MustStayUnderTheProvidersHundredCharacters()
    {
        var host = new string('a', 63) + ".wasla.example";
        var url = $"https://{host}/webhooks/trendyol-go/meal";
        Assert.True(url.Length >= 100);

        Assert.Null(TrendyolGoMealIntegratorExpectation.CanonicalReceiverBaseUrl(url));
    }

    [Fact]
    public void TheExactRegistration_HasNoDifferences_WhoeverItsSellersAre()
    {
        Assert.Empty(TrendyolGoMealIntegratorExpectation.Differences(View(), Receiver));
        Assert.Empty(TrendyolGoMealIntegratorExpectation.Differences(View() with { SellerIds = [], Enabled = true }, Receiver));
    }

    public static TheoryData<string, string> Differing => new()
    {
        { "address:https://other.wasla.example/webhooks/trendyol-go/meal", "is not the configured receiver" },
        { "address:" + Transition, "is not the configured receiver" },
        { "address:" + Receiver + "#x", "without user info, port, query or fragment" },
        { "address:" + Receiver + "?k=v", "without user info, port, query or fragment" },
        { "address:https://u:p@app.wasla.example/webhooks/trendyol-go/meal", "without user info, port, query or fragment" },
        { "address:", "(none)" },
        { "timeout:3000", "timeout is 3000" },
        { "timeout:", "timeout is missing" },
        { "drop:shipped", "Event shipped is not registered" },
        { "event:cancelled=/created", "Event cancelled goes to \"/created\"" },
        { "event:delivered=/delivered?x=1", "Event delivered goes to" },
        { "event:created=https://elsewhere.example/created", "Event created goes to" },
        { "event:storeChanged=/storeChanged", "Event \"storeChanged\" is registered but is not a documented Meal event" }
    };

    [Theory]
    [MemberData(nameof(Differing))]
    public void ARegistrationThatDiffersInAnyWay_IsReported(string change, string expected)
    {
        var (what, value) = (change[..change.IndexOf(':')], change[(change.IndexOf(':') + 1)..]);
        var events = Events();
        if (what == "drop")
            events.Remove(value);
        if (what == "event")
            events[value.Split('=', 2)[0]] = value.Split('=', 2)[1];
        var view = View() with { EventDestinations = events };
        view = what switch
        {
            "address" => view with { BaseUrl = value.Length == 0 ? null : value },
            "timeout" => view with { TimeoutMs = value.Length == 0 ? null : int.Parse(value, System.Globalization.CultureInfo.InvariantCulture) },
            _ => view
        };

        Assert.Contains(expected, Assert.Single(TrendyolGoMealIntegratorExpectation.Differences(view, Receiver)), StringComparison.Ordinal);
    }

    private static TrendyolGoMealIntegratorView View() => new(Receiver, 5000, [900001], Events(), Enabled: false, LastModifiedDate: null);

    private static Dictionary<string, string?> Events() => TrendyolGoMealWebhookEvents.Documented.ToDictionary(type => type, type => (string?)("/" + type));
}
