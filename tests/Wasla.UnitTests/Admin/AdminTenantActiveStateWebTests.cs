using System.Net;
using System.Xml.Linq;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.Admin;

/// <summary>
/// Activating and deactivating a business in Central Admin over real HTTP: the page asks before it deactivates, says
/// what it did, and the log names the admin who did it.
/// </summary>
public sealed class AdminTenantActiveStateWebTests : IAsyncLifetime
{
    private readonly CentralTestDatabase _central = new();
    private readonly RecordingTenantDbFactory _tenants = new();
    private readonly CapturingLoggerProvider _logs = new();
    private AdminWebHost _host = null!;
    private Guid _tenant;

    public async ValueTask InitializeAsync()
    {
        _tenant = _central.AddTenant("bravo-pide", name: "Bravo & Pide").Id;
        _tenants.CreateTenantDatabase(_tenant);
        _host = await AdminWebHost.StartAsync(_central, _tenants, logs: _logs);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _tenants.Dispose();
        _central.Dispose();
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public async Task Detail_OfAnActiveBusiness_DeactivatesOnlyFromTheConfirmation(string culture)
    {
        using var browser = await _host.SignedInAdminAsync(culture);

        var page = Html(await browser.GetAsync(Details));

        // The page's own button only opens the dialog; the one form that deactivates is inside it.
        Assert.Contains("data-bs-target=\"#confirmDeactivateModal\"", page, StringComparison.Ordinal);
        var dialog = page.IndexOf("id=\"confirmDeactivateModal\"", StringComparison.Ordinal);
        var form = page.IndexOf($"action=\"{Details}/deactivate\"", StringComparison.Ordinal);
        Assert.True(dialog > 0 && form > dialog, "The deactivate form must be inside the confirmation dialog.");
        Assert.Equal(form, page.LastIndexOf($"action=\"{Details}/deactivate\"", StringComparison.Ordinal));
        Assert.Contains(string.Format(Resource(culture, "Admin.DeactivateConfirm.Title"), "Bravo & Pide"), page, StringComparison.Ordinal);
        Assert.Contains(Resource(culture, "Admin.DeactivateConfirm.Effect"), page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeactivateAndActivate_ChangeTheState_SayWhatWasDone_AndLogTheAdmin()
    {
        using var browser = await _host.SignedInAdminAsync("en-US");
        var token = AdminBrowser.AntiforgeryTokenIn((await browser.GetAsync(Details)).Body);

        var deactivated = await browser.PostAsync($"{Details}/deactivate", token);

        Assert.Equal(HttpStatusCode.Redirect, deactivated.Status);
        Assert.False(IsActive());
        var after = (await browser.GetAsync(Details)).Body;
        Assert.Contains("role=\"status\">Bravo &amp; Pide was deactivated.</div>", after, StringComparison.Ordinal);
        Assert.DoesNotContain("confirmDeactivateModal", after, StringComparison.Ordinal);
        Assert.Single(StateChanges(), entry => entry.EndsWith("active state to False", StringComparison.Ordinal));

        // The message belongs to that one change.
        Assert.DoesNotContain("was deactivated.", (await browser.GetAsync(Details)).Body, StringComparison.Ordinal);

        await browser.PostAsync($"{Details}/activate", token);

        Assert.True(IsActive());
        Assert.Contains("was activated.", (await browser.GetAsync(Details)).Body, StringComparison.Ordinal);
        Assert.Single(StateChanges(), entry => entry.EndsWith("active state to True", StringComparison.Ordinal));
        Assert.All(StateChanges(), entry =>
        {
            Assert.Contains($"Central Admin {AdminId()} set tenant {_tenant}", entry, StringComparison.Ordinal);
            Assert.DoesNotContain(AdminWebHost.AdminEmail, entry, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task ARepeatedDeactivation_ChangesNothing_AndIsNotLoggedAgain()
    {
        using var browser = await _host.SignedInAdminAsync("en-US");
        var token = AdminBrowser.AntiforgeryTokenIn((await browser.GetAsync(Details)).Body);
        await browser.PostAsync($"{Details}/deactivate", token);
        await browser.GetAsync(Details);
        var updatedAt = UpdatedAt();

        var again = await browser.PostAsync($"{Details}/deactivate", token);

        Assert.Equal(HttpStatusCode.Redirect, again.Status);
        Assert.False(IsActive());
        Assert.Equal(updatedAt, UpdatedAt());
        Assert.DoesNotContain("was deactivated.", (await browser.GetAsync(Details)).Body, StringComparison.Ordinal);
        Assert.Single(StateChanges());
    }

    [Fact]
    public async Task WithoutAnAdminSessionOrToken_NothingChanges()
    {
        using var anonymous = _host.NewBrowser();
        Assert.Equal(HttpStatusCode.Redirect, (await anonymous.PostAsync($"{Details}/deactivate", null)).Status);

        using var admin = await _host.SignedInAdminAsync("en-US");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync($"{Details}/deactivate", null)).Status);

        Assert.True(IsActive());
        Assert.Empty(StateChanges());
    }

    private string Details => $"/admin/restaurants/{_tenant}";

    private IReadOnlyList<string> StateChanges() =>
        _logs.Entries.Where(entry => entry.Contains("active state to", StringComparison.Ordinal)).Select(entry => entry.TrimEnd()).ToList();

    private bool IsActive()
    {
        using var db = _central.CreateContext();
        return db.Tenants.Single(t => t.Id == _tenant).IsActive;
    }

    private DateTime UpdatedAt()
    {
        using var db = _central.CreateContext();
        return db.Tenants.Single(t => t.Id == _tenant).UpdatedAt;
    }

    private Guid AdminId()
    {
        using var db = _central.CreateContext();
        return db.CentralAdminUsers.Single(a => a.Email == AdminWebHost.AdminEmail).Id;
    }

    private static string Html(AdminResponse response) => WebUtility.HtmlDecode(response.Body);

    private static string Resource(string culture, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .Single(e => e.Attribute("name")!.Value == key)
            .Element("value")!.Value;
}
