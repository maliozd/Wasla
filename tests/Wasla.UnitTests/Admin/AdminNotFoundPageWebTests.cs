using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wasla.Web.Areas.Admin;
using Wasla.Web.Areas.Admin.Controllers;

namespace Wasla.UnitTests.Admin;

/// <summary>A Central Admin 404 is a page inside the Admin layout with the way back, for a signed-in admin only.</summary>
public sealed class AdminNotFoundPageWebTests : IAsyncLifetime
{
    private const string Sidebar = "id=\"app-sidebar-tenant\"";

    private readonly CentralTestDatabase _central = new();
    private readonly RecordingTenantDbFactory _tenants = new();
    private AdminWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await AdminWebHost.StartAsync(_central, _tenants);

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _tenants.Dispose();
        _central.Dispose();
    }

    [Theory]
    [InlineData("/admin/no-such-page", null)]
    [InlineData("/admin/no/such/page", null)]
    [InlineData("/admin/restaurants/not-a-guid", null)]
    [InlineData("/admin/restaurants/11111111-1111-1111-1111-111111111111", "Business not found.")]
    [InlineData("/admin/pending-registrations/11111111-1111-1111-1111-111111111111", "Pending registration not found.")]
    [InlineData("/admin/contact-messages/11111111-1111-1111-1111-111111111111", "Message not found.")]
    [InlineData("/admin/yemeksepeti/11111111-1111-1111-1111-111111111111", null)]
    [InlineData("/admin/store-change-requests/11111111-1111-1111-1111-111111111111", null)]
    public async Task ASignedInAdmin_GetsThePageWithTheNavigation(string path, string? message)
    {
        using var browser = await _host.SignedInAdminAsync("en-US");

        var response = await browser.GetAsync(path);

        Assert.Equal(HttpStatusCode.NotFound, response.Status);
        var page = WebUtility.HtmlDecode(response.Body);
        Assert.Contains("<h1 class=\"h4 mb-2\">Page not found</h1>", page, StringComparison.Ordinal);
        Assert.Contains(Sidebar, page, StringComparison.Ordinal);
        Assert.Contains("<a class=\"btn btn-outline-secondary\" href=\"/admin\">", page, StringComparison.Ordinal);
        if (message is not null)
            Assert.Contains($"<p class=\"mb-1\">{message}</p>", page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tr-TR", "Sayfa bulunamadı")]
    [InlineData("ar-SA", "الصفحة غير موجودة")]
    [InlineData("ru-RU", "Страница не найдена")]
    public async Task ThePage_IsInTheAdminsLanguage(string culture, string title)
    {
        using var browser = await _host.SignedInAdminAsync(culture);

        Assert.Contains(title, WebUtility.HtmlDecode((await browser.GetAsync("/admin/no-such-page")).Body), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutAnAdminSession_AnUnknownAddressStaysAnEmpty404()
    {
        using var anonymous = _host.NewBrowser();
        using var tenantUser = _host.NewBrowser();
        await tenantUser.SignInTenantUserAsync(Guid.NewGuid());

        foreach (var browser in new[] { anonymous, tenantUser })
        {
            var response = await browser.GetAsync("/admin/no-such-page");

            Assert.Equal(HttpStatusCode.NotFound, response.Status);
            Assert.Empty(response.Body);
        }
    }

    /// <summary>A new Admin controller must not bring the browser's own error page back.</summary>
    [Fact]
    public void EveryControllerBehindTheAdminSignIn_HasThePage()
    {
        var controllers = typeof(DashboardController).Assembly.GetTypes()
            .Where(type => type.Namespace == typeof(DashboardController).Namespace
                && typeof(Controller).IsAssignableFrom(type)
                && type.GetCustomAttribute<AuthorizeAttribute>() is not null)
            .ToList();

        Assert.True(controllers.Count >= 7, $"Found only {controllers.Count} Admin controllers.");
        Assert.All(controllers, type => Assert.NotNull(type.GetCustomAttribute<AdminNotFoundPageAttribute>()));
    }
}
