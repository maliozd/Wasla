using Wasla.Infrastructure.Options;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>Where a restaurant's order page is (WAS-410): the one place that builds the address.</summary>
public sealed class OwnChannelOrderPageTests
{
    [Theory]
    [InlineData("burger.app.wasla.tr", "wasla.tr", "burger.wasla.tr")]
    [InlineData(" Burger.App.Wasla.TR ", " .Wasla.TR. ", "burger.wasla.tr")]
    // Without the domain the page stays where it is today.
    [InlineData("burger.app.wasla.tr", null, "burger.app.wasla.tr/order")]
    [InlineData("burger.app.wasla.tr", "  ", "burger.app.wasla.tr/order")]
    // A restaurant that had a name before it became a reserved one keeps its panel's address, and nothing of it changes.
    [InlineData("mail.app.wasla.tr", "wasla.tr", "mail.app.wasla.tr/order")]
    [InlineData("odeme.app.wasla.tr", "wasla.tr", "odeme.app.wasla.tr/order")]
    // A stored address that is no tenant address of this installation.
    [InlineData("burger.example.com", "wasla.tr", "burger.example.com/order")]
    public void TheAddress_IsTheShortOne_WhereItMayBe(string primaryDomain, string? orderPages, string expected)
    {
        var page = Options("wasla.tr", "app.wasla.tr", orderPages).OrderPageOf(primaryDomain);

        Assert.Equal(expected, page.Text);
        Assert.Equal(!expected.EndsWith("/order", StringComparison.Ordinal), page.HasOwnHost);
    }

    /// <summary>A name that is one of the installation's own hosts is never given away, whatever that host is called.</summary>
    [Theory]
    [InlineData("www2.wasla.tr", "orders.wasla.tr", "www2")]
    [InlineData("wasla.tr", "orders.wasla.tr", "orders")]
    public void ANameThatIsAWaslaHost_KeepsThePanelsAddress(string marketing, string application, string slug) =>
        Assert.Equal($"{slug}.{application}/order", Options(marketing, application, "wasla.tr").OrderPageOf($"{slug}.{application}").Text);

    private static TenantOnboardingOptions Options(string marketing, string application, string? orderPages) => new()
    {
        MarketingBaseDomain = marketing, ApplicationBaseDomain = application, OrderPageBaseDomain = orderPages
    };
}
