using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Localization;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-374 through the real tenant application (<see cref="TenantSessionWebHost"/>): creating a branch is confirmed in the
/// panel's language, not always in Turkish.
/// </summary>
public sealed class BranchCreateWebTests
{
    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public async Task ACreatedBranch_IsConfirmedInThePanelsLanguage(string culture)
    {
        await using var host = await TenantSessionWebHost.StartAsync();
        host.SeedUser(host.AlphaId, "owner@alpha.test", UserRole.Owner);
        using var owner = host.Client(TenantSessionWebHost.AlphaHost);
        await owner.LoginAsync("owner@alpha.test");
        owner.Cookies[CookieRequestCultureProvider.DefaultCookieName] =
            Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)));

        var created = await owner.PostFormAsync("/branches/create", new Dictionary<string, string>
        {
            ["Name"] = "Merkez",
            ["Address"] = "Deneme Mah. 1. Sok. No: 1",
            ["IsActive"] = "true",
            ["__RequestVerificationToken"] = await owner.AntiforgeryTokenAsync("/branches/create")
        });
        Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);

        var list = await owner.GetAsync("/branches");
        var html = await list.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Contains("Merkez", html, StringComparison.Ordinal);
        // The toast's text is a JSON string in the page's script (_Notifications.cshtml).
        var expected = OrdersDateFilterTests.Resource(culture, "Branches.Created");
        Assert.Contains(JsonSerializer.Serialize(expected), html, StringComparison.OrdinalIgnoreCase);
    }
}
