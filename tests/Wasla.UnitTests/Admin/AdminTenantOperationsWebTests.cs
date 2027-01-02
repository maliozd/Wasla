using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Domain.Enums;
using Wasla.Web.Routing;

namespace Wasla.UnitTests.Admin;

/// <summary>
/// Behavioral tests of the Tenant Operations Center over real HTTP: authorization, tenant isolation, no tenant-database
/// fan-out, sanitized failures, list state in links, and the rendered output never carrying a secret.
/// </summary>
public sealed partial class AdminTenantOperationsWebTests : IAsyncLifetime
{
    private readonly CentralTestDatabase _central = new();
    private readonly RecordingTenantDbFactory _tenants = new();
    private AdminWebHost _host = null!;

    private Guid _tenantA;
    private Guid _tenantB;

    public async ValueTask InitializeAsync()
    {
        var now = DateTime.UtcNow;
        var a = _central.AddTenant("alpha-kebap", name: "Alpha Kebap", planCode: "Pro");
        var b = _central.AddTenant("bravo-sushi", name: "Bravo Sushi", planCode: "Pro");
        _tenantA = a.Id;
        _tenantB = b.Id;
        _central.AddRegistration("alpha-kebap", PendingRegistrationStatus.Provisioned, a.Id);
        _central.AddDevice(a.Id, "Alpha kitchen PC", true, now.AddSeconds(-5));
        _central.AddDevice(b.Id, "Bravo kitchen PC", true, now.AddHours(-3));

        _tenants.CreateTenantDatabase(a.Id);
        _tenants.Seed(a.Id, db => TenantSeed.HealthyTenant(db, now));
        _tenants.CreateTenantDatabase(b.Id);
        _tenants.Seed(b.Id, db =>
        {
            TenantSeed.HealthyTenant(db, now, TenantOperationalMode.Setup);
            // Unlike the first business: its page must show its own switches.
            db.TenantOperationalSettings.Local.Single().AutoPrintReceiptOnAutoApprove = false;
            db.PlatformConnections.Local.Single().StoreId = "BRAVO-STORE-777";
            db.Orders.Add(TenantSeed.Order(now, OrderStatus.New, "BRAVO-ORDER-1"));
        });

        _host = await AdminWebHost.StartAsync(_central, _tenants);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _tenants.Dispose();
        _central.Dispose();
    }

    // Authorization ---------------------------------------------------------------------------------

    [Fact]
    public async Task AnonymousRequests_AreChallengedToTheAdminLogin()
    {
        using var browser = _host.NewBrowser();

        foreach (var path in new[] { "/admin", "/admin/restaurants", $"/admin/restaurants/{_tenantA}", "/admin/restaurants?sort=name" })
        {
            var response = await browser.GetAsync(path);
            Assert.Equal(HttpStatusCode.Redirect, response.Status);
            Assert.Contains("/admin/login", response.Location!.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("Alpha Kebap", response.Body, StringComparison.Ordinal);
        }

        Assert.Empty(_tenants.Opened);
    }

    [Fact]
    public async Task TenantUser_EvenWithAForgedRoleClaim_CannotReachAdminPages()
    {
        using var browser = _host.NewBrowser();
        await browser.SignInTenantUserAsync(_tenantA);

        foreach (var path in new[] { "/admin", "/admin/restaurants", $"/admin/restaurants/{_tenantA}", $"/admin/restaurants/{_tenantB}" })
        {
            var response = await browser.GetAsync(path);
            Assert.Equal(HttpStatusCode.Redirect, response.Status);
            Assert.Contains("/admin/login", response.Location!.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("Kebap", response.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("Sushi", response.Body, StringComparison.Ordinal);
        }

        Assert.Empty(_tenants.Opened);
    }

    // Overview and list: CentralDb only -------------------------------------------------------------

    [Fact]
    public async Task OverviewAndList_NeverOpenATenantDatabase_AndUseAFixedQueryBudget()
    {
        for (var i = 0; i < 30; i++)
            _central.AddTenant($"extra-{i:00}");
        using var browser = await _host.SignedInAdminAsync();

        _central.Counter.Reset();
        var overview = await browser.GetAsync("/admin");
        var overviewCommands = _central.Counter.Commands;
        _central.Counter.Reset();
        var list = await browser.GetAsync("/admin/restaurants?size=50");
        var listCommands = _central.Counter.Commands;

        Assert.Equal(HttpStatusCode.OK, overview.Status);
        Assert.Equal(HttpStatusCode.OK, list.Status);
        Assert.Empty(_tenants.Opened);
        // Overview: 4 aggregate queries + the existing attention list. List: count + page + the page's device ids and their
        // rows by key (WAS-205).
        Assert.Equal(5, overviewCommands.Count(sql => !IsSessionValidation(sql) && !AdminWebHost.IsMenuCount(sql)));
        Assert.Equal(4, listCommands.Count(sql => !IsSessionValidation(sql) && !AdminWebHost.IsMenuCount(sql)));
        // Plus the menu's five waiting counts, read once even on the overview, which also lists them.
        Assert.Equal(5, overviewCommands.Count(AdminWebHost.IsMenuCount));
        Assert.Equal(5, listCommands.Count(AdminWebHost.IsMenuCount));
        // Plus the per-request Central Admin session revalidation.
        Assert.Equal(1, overviewCommands.Count(IsSessionValidation));
        Assert.Equal(1, listCommands.Count(IsSessionValidation));
        Assert.Contains("Alpha Kebap", Html(list), StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_StaysUsable_WhenATenantDatabaseIsDown()
    {
        _tenants.Override(_tenantA, _ => throw new InvalidOperationException("down"));
        using var browser = await _host.SignedInAdminAsync();

        var list = await browser.GetAsync("/admin/restaurants");

        Assert.Equal(HttpStatusCode.OK, list.Status);
        Assert.Contains("Alpha Kebap", Html(list), StringComparison.Ordinal);
        Assert.Contains("Bravo Sushi", Html(list), StringComparison.Ordinal);
    }

    // Sorting, filters and pagination in links --------------------------------------------------------

    [Fact]
    public async Task SortHeaders_KeepSearchFiltersAndPageSize_AndResetThePage()
    {
        using var browser = await _host.SignedInAdminAsync();

        var page = await browser.GetAsync("/admin/restaurants?q=a&status=active&plan=pro&migration=succeeded&size=50&sort=name&dir=asc&page=1");
        var html = page.Body;

        Assert.Equal(HttpStatusCode.OK, page.Status);
        var headers = SortHeaders().Matches(html).Select(m => (AriaSort: m.Groups[1].Value, Href: WebUtility.HtmlDecode(m.Groups[2].Value))).ToList();
        Assert.Equal(5, headers.Count);
        foreach (var (_, href) in headers)
        {
            Assert.Contains("q=a", href, StringComparison.Ordinal);
            Assert.Contains("status=active", href, StringComparison.Ordinal);
            Assert.Contains("plan=Pro", href, StringComparison.Ordinal);
            Assert.Contains("migration=succeeded", href, StringComparison.Ordinal);
            Assert.Contains("size=50", href, StringComparison.Ordinal);
            Assert.DoesNotContain("page=", href, StringComparison.Ordinal);
        }

        var name = headers.Single(h => h.Href.Contains("sort=name", StringComparison.Ordinal));
        Assert.Equal("ascending", name.AriaSort);
        Assert.Contains("dir=desc", name.Href, StringComparison.Ordinal);
        Assert.All(headers.Where(h => h != name), h => Assert.Equal(string.Empty, h.AriaSort));
        Assert.Equal(1, Regex.Count(html, "aria-sort=\""));

        // The filter form keeps the sort, and each control has a label.
        Assert.Contains("name=\"sort\" value=\"name\"", html, StringComparison.Ordinal);
        Assert.Contains("name=\"dir\" value=\"asc\"", html, StringComparison.Ordinal);
        foreach (var id in new[] { "tenantSearch", "tenantStatus", "tenantMigration", "tenantPlan", "tenantPageSize" })
            Assert.Contains($"<label for=\"{id}\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pagination_KeepsSortAndFilters()
    {
        for (var i = 0; i < 25; i++)
            _central.AddTenant($"zz-{i:00}", name: $"Zulu {i:00}");
        using var browser = await _host.SignedInAdminAsync();

        var page = await browser.GetAsync("/admin/restaurants?q=zulu&sort=name&dir=desc&size=10&page=2");
        var html = Html(page);
        var links = PageLinks().Matches(page.Body).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).ToList();

        Assert.Contains("Zulu 14", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Zulu 24", html, StringComparison.Ordinal);
        Assert.Contains("aria-current=\"page\"", page.Body, StringComparison.Ordinal);
        Assert.NotEmpty(links);
        Assert.All(links, href =>
        {
            Assert.Contains("q=zulu", href, StringComparison.Ordinal);
            Assert.Contains("sort=name", href, StringComparison.Ordinal);
            Assert.Contains("dir=desc", href, StringComparison.Ordinal);
            Assert.Contains("size=10", href, StringComparison.Ordinal);
        });
        Assert.Contains(links, href => href.Contains("page=3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HostileListParameters_FallBackToDefaults()
    {
        using var browser = await _host.SignedInAdminAsync();

        var page = await browser.GetAsync("/admin/restaurants?sort=EncryptedConnectionString&dir=sideways&size=100000&page=-5&status=1&plan=%27%3B--");

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("name=\"sort\" value=\"created\"", page.Body, StringComparison.Ordinal);
        Assert.Contains("Alpha Kebap", Html(page), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyStates_DistinguishNoMatchesFromNoTenants()
    {
        using var browser = await _host.SignedInAdminAsync();

        var page = await browser.GetAsync("/admin/restaurants?q=does-not-exist");

        Assert.Contains(Resource("", "Admin.Ops.List.NoMatches"), Html(page), StringComparison.Ordinal);
        Assert.Contains(Resource("", "Admin.Ops.List.ClearFilters"), Html(page), StringComparison.Ordinal);
    }

    // Detail: one tenant, isolated --------------------------------------------------------------------

    [Fact]
    public async Task Detail_ReadsOnlyTheSelectedTenant_AndShowsOnlyItsData()
    {
        using var browser = await _host.SignedInAdminAsync("en-US");

        var page = await browser.GetAsync($"/admin/restaurants/{_tenantA}");
        var html = Html(page);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Equal([_tenantA], _tenants.Opened);
        Assert.Contains("Alpha Kebap", html, StringComparison.Ordinal);
        Assert.Contains("STORE-1001", html, StringComparison.Ordinal);
        Assert.Contains("Alpha kitchen PC", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Bravo", html, StringComparison.Ordinal);
        Assert.DoesNotContain("BRAVO-STORE-777", html, StringComparison.Ordinal);
        Assert.Contains(Resource(".en-US", "Admin.Ops.Database.Reachable"), html, StringComparison.Ordinal);
        Assert.Contains(Resource(".en-US", "Admin.Ops.Migrations.Current"), html, StringComparison.Ordinal);
        Assert.Equal((AutomationOn, AutomationOn), Automations(html));
        Assert.Contains(Resource(".en-US", "Admin.Ops.PrintBridge.Online"), html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Detail_ShowsTheAutomationsAsTheyAreSwitched_AlsoForATenantStoredInSetup()
    {
        using var browser = await _host.SignedInAdminAsync("en-US");

        var html = Html(await browser.GetAsync($"/admin/restaurants/{_tenantB}"));

        Assert.Equal((AutomationOn, AutomationOff), Automations(html));
        Assert.Contains(Resource(".en-US", "Admin.Ops.PrintBridge.Offline"), html, StringComparison.Ordinal);
        Assert.Contains("BRAVO-STORE-777", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Alpha", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Detail_ShowsMigrationsBehind()
    {
        var behind = _central.AddTenant("behind", name: "Behind Grill");
        _tenants.CreateTenantDatabase(behind.Id, expected => expected.Take(expected.Count - 1));
        using var browser = await _host.SignedInAdminAsync("en-US");

        var html = Html(await browser.GetAsync($"/admin/restaurants/{behind.Id}"));

        Assert.Contains(Resource(".en-US", "Admin.Ops.Migrations.Pending"), html, StringComparison.Ordinal);
        Assert.Contains(Resource(".en-US", "Admin.Ops.Guidance.MigrationsPending"), html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownIds_AndRegistrationIds_AreNotFound()
    {
        var registration = _central.AddRegistration("orphan", PendingRegistrationStatus.PaymentSucceeded);
        using var browser = await _host.SignedInAdminAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"/admin/restaurants/{Guid.NewGuid()}")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"/admin/restaurants/{registration.Id}")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/admin/restaurants/not-a-guid")).Status);
        Assert.Empty(_tenants.Opened);
    }

    [Fact]
    public async Task UnavailableTenantDatabase_RendersASanitizedPanel()
    {
        var down = _central.AddTenant("down", name: "Down Diner");
        var missing = Path.Combine(Path.GetTempPath(), $"wasla-missing-{Guid.NewGuid():N}", "x.db");
        _tenants.Override(down.Id, _ => Task.FromResult(new TenantDbContext(
            new DbContextOptionsBuilder<TenantDbContext>()
                .UseSqlite($"Data Source={missing};Mode=ReadOnly;Pooling=False").Options)));
        using var browser = await _host.SignedInAdminAsync("en-US");

        var page = await browser.GetAsync($"/admin/restaurants/{down.Id}");
        var html = Html(page);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("Down Diner", html, StringComparison.Ordinal);
        Assert.True(html.Contains(Resource(".en-US", "Admin.Ops.Database.Unreachable"), StringComparison.Ordinal), Regex.Match(html, @"opsDatabaseHeading[\s\S]{0,1500}").Value);
        Assert.Contains(Resource(".en-US", "Admin.Ops.Database.UnavailablePanelTitle"), html, StringComparison.Ordinal);
        Assert.Contains(Resource(".en-US", "Admin.Ops.Guidance.DatabaseUnreachable"), html, StringComparison.Ordinal);
        Assert.DoesNotContain("SqliteException", html, StringComparison.Ordinal);
        Assert.DoesNotContain("wasla-missing", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TenantWithoutConnectionDetails_IsNotConfigured_AndItsDatabaseIsNotOpened()
    {
        var half = _central.AddTenant("half", name: "Half Provisioned", encryptedConnectionString: string.Empty);
        using var browser = await _host.SignedInAdminAsync("en-US");

        var html = Html(await browser.GetAsync($"/admin/restaurants/{half.Id}"));

        Assert.Contains(Resource(".en-US", "Admin.Ops.Database.NotConfigured"), html, StringComparison.Ordinal);
        Assert.Empty(_tenants.Opened);
    }

    [Fact]
    public async Task SlowTenantDatabase_DoesNotHoldThePage()
    {
        await using var host = await AdminWebHost.StartAsync(_central, _tenants, healthTimeout: TimeSpan.FromMilliseconds(400));
        _tenants.Override(_tenantA, async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        });
        using var browser = await host.SignedInAdminAsync("en-US");
        var started = System.Diagnostics.Stopwatch.StartNew();

        var page = await browser.GetAsync($"/admin/restaurants/{_tenantA}");

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains(Resource(".en-US", "Admin.Ops.Database.TimedOut"), Html(page), StringComparison.Ordinal);
        Assert.InRange(started.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task CentralDatabaseFailure_RendersTheLocalizedErrorPanel()
    {
        using var browser = await _host.SignedInAdminAsync("en-US");
        // The pages' own CentralDb reads fail while the session can still be validated. A CentralDb that cannot be read
        // at all fails the request during authentication (CentralAdminSessionRevalidationTests).
        using (var db = _central.CreateContext())
            db.Database.ExecuteSqlRaw("ALTER TABLE \"Tenants\" RENAME TO \"Tenants_Unavailable\";");

        foreach (var path in new[] { "/admin", "/admin/restaurants", $"/admin/restaurants/{_tenantA}" })
        {
            var page = await browser.GetAsync(path);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, page.Status);
            Assert.Contains(Resource(".en-US", "Admin.Ops.LoadError.Title"), Html(page), StringComparison.Ordinal);
            Assert.DoesNotContain("no such table", page.Body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Exception", page.Body, StringComparison.Ordinal);
        }

        Assert.Empty(_tenants.Opened);
    }

    // Secrets ------------------------------------------------------------------------------------------

    [Fact]
    public async Task RenderedAdminPages_NeverContainCredentialsTokensOrConnectionStrings()
    {
        var failed = _central.AddTenant("failed-migration", name: "Failed Migration", lastMigrationResult: SecretMarkers.MigrationFailureText);
        _central.AddDevice(failed.Id, "Failed PC", true, null);
        _tenants.Override(failed.Id, _ => throw new InvalidOperationException(SecretMarkers.ConnectionString));
        // A paid registration without a tenant is rendered in the overview's attention list.
        _central.AddRegistration("attention-pizza", PendingRegistrationStatus.PaymentSucceeded, paymentSucceededAt: DateTime.UtcNow.AddHours(-1));
        using var browser = await _host.SignedInAdminAsync();

        // CentralDb SQL behind the overview and list never touches secret or contact columns.
        _central.Counter.Reset();
        var overview = await browser.GetAsync("/admin");
        await browser.GetAsync("/admin/restaurants");
        Assert.Contains("Registration attention-pizza", Html(overview), StringComparison.Ordinal);
        Assert.All(_central.Counter.Commands, sql =>
        {
            foreach (var column in new[] { "PasswordHash", "EncryptedConnectionString", "TokenHash", "OwnerEmail", "OwnerPhone", "LastIpAddress", "SimulatedPaymentReference" })
                Assert.DoesNotContain($"\"{column}\"", sql, StringComparison.Ordinal);
        });

        var pages = new List<string>();
        foreach (var path in new[]
                 {
                     "/admin",
                     "/admin/restaurants",
                     "/admin/restaurants?migration=failed",
                     $"/admin/restaurants/{_tenantA}",
                     $"/admin/restaurants/{_tenantB}",
                     $"/admin/restaurants/{failed.Id}"
                 })
        {
            var page = await browser.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, page.Status);
            pages.Add(page.Body);
            pages.Add(WebUtility.HtmlDecode(page.Body));
        }

        foreach (var body in pages)
        {
            foreach (var secret in SecretMarkers.All)
                Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
            Assert.DoesNotContain("owner-pii@example.test", body, StringComparison.Ordinal);
            Assert.DoesNotContain("attention-pizza@example.test", body, StringComparison.Ordinal);
            Assert.DoesNotContain("KITCHEN-PC", body, StringComparison.Ordinal);
            Assert.DoesNotContain("InstallationId", body, StringComparison.Ordinal);
        }
    }

    // Localization and RTL -----------------------------------------------------------------------------

    [Theory]
    [InlineData("ar-SA", ".ar-SA", "rtl")]
    [InlineData("ru-RU", ".ru-RU", "ltr")]
    [InlineData("tr-TR", ".tr-TR", "ltr")]
    public async Task Pages_AreLocalized_AndArabicIsRightToLeft(string culture, string suffix, string direction)
    {
        using var browser = await _host.SignedInAdminAsync(culture);

        foreach (var (path, key) in new[]
                 {
                     ("/admin", "Admin.Ops.OverviewTitle"),
                     ("/admin/restaurants", "Admin.Ops.List.Subtitle"),
                     ($"/admin/restaurants/{_tenantA}", "Admin.Ops.Section.Guidance")
                 })
        {
            var page = await browser.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, page.Status);
            Assert.Contains($"dir=\"{direction}\"", page.Body, StringComparison.Ordinal);
            Assert.Contains(Resource(suffix, key), Html(page), StringComparison.Ordinal);
        }
    }

    // What waits for the team --------------------------------------------------------------------------

    [Fact]
    public async Task TheOverviewAndTheMenu_ShowWhatWaits_WithTheLateWorkFirst()
    {
        var now = DateTime.UtcNow;
        _central.AddTenant("failed", name: "Failed Update", createdAt: now.AddDays(-2), lastMigrationResult: SecretMarkers.MigrationFailureText);
        _central.AddRegistration("fresh-pizza", PendingRegistrationStatus.PaymentSucceeded, paymentSucceededAt: now.AddHours(-3));
        using var browser = await _host.SignedInAdminAsync("tr-TR");

        var html = Html(await browser.GetAsync("/admin"));

        // The failed update is two days old, so it stands before the registration paid three hours ago.
        Assert.Equal(["Migrations", "Registrations"], TodoKinds().Matches(html).Select(m => m.Groups[1].Value));
        Assert.Contains("2 gündür", html, StringComparison.Ordinal);
        Assert.Contains("3 saattir", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/admin/pending-registrations?filter=PaymentReceivedSetupPending\">Aç", html, StringComparison.Ordinal);
        // The menu counts the registration on every page; a list without waiting work has no count.
        var list = Html(await browser.GetAsync("/admin/restaurants"));
        Assert.Equal(["1"], MenuCounts().Matches(list).Select(m => m.Groups[1].Value));
        Assert.Contains("1 bekliyor", list, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhenNothingWaits_TheOverviewSaysSo_AndTheMenuShowsNoCount()
    {
        using var browser = await _host.SignedInAdminAsync("tr-TR");

        var html = Html(await browser.GetAsync("/admin"));

        Assert.Contains(Resource(".tr-TR", "Admin.Ops.Todo.Empty"), html, StringComparison.Ordinal);
        Assert.Empty(TodoKinds().Matches(html));
        Assert.Empty(MenuCounts().Matches(html));
    }

    [Fact]
    public async Task WaitingCountsThatCannotBeRead_AreLeftOutOfTheMenu_AndThePageStillOpens()
    {
        _central.AddRegistration("paid", PendingRegistrationStatus.PaymentSucceeded, paymentSucceededAt: DateTime.UtcNow);
        using var browser = await _host.SignedInAdminAsync();
        using (var db = _central.CreateContext())
            db.Database.ExecuteSqlRaw("ALTER TABLE \"StoreChangeRequests\" RENAME TO \"StoreChangeRequests_Unavailable\";");

        var page = await browser.GetAsync("/admin/restaurants");

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("Alpha Kebap", Html(page), StringComparison.Ordinal);
        Assert.Empty(MenuCounts().Matches(page.Body));
    }

    [Fact]
    public async Task TheTwoPages_ShowTurkeyTime_ThePlansPublicName_AndCloseTheTechnicalDetailsOfAHealthyBusiness()
    {
        // 22:30 UTC on 31 December is 01:30 on 1 January in Turkey.
        var tenant = _central.AddTenant("new-year", name: "Çiğdem Ev Yemekleri", createdAt: new DateTime(2025, 12, 31, 22, 30, 0, DateTimeKind.Utc), planCode: "Starter");
        _tenants.CreateTenantDatabase(tenant.Id);
        _tenants.Seed(tenant.Id, db => TenantSeed.HealthyTenant(db, DateTime.UtcNow));
        var behind = _central.AddTenant("behind", name: "Behind Grill");
        _tenants.CreateTenantDatabase(behind.Id, expected => expected.Take(expected.Count - 1));
        using var browser = await _host.SignedInAdminAsync("tr-TR");

        var html = Html(await browser.GetAsync($"/admin/restaurants/{tenant.Id}"));

        Assert.Contains("<time datetime=\"2025-12-31T22:30:00Z\">1.01.2026</time>", html.Replace("01.01.2026", "1.01.2026", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("Starter, Aylık", html, StringComparison.Ordinal);
        Assert.Contains(">ÇE</span>", html, StringComparison.Ordinal);
        Assert.DoesNotContain(" UTC", html, StringComparison.Ordinal);
        Assert.Matches("<details[^>]*data-admin-technical>", html);
        Assert.Matches("<details[^>]*data-admin-technical open=\"open\">", Html(await browser.GetAsync($"/admin/restaurants/{behind.Id}")));
    }

    // Links -----------------------------------------------------------------------------------------

    [Fact]
    public void CentralAdmin_ServesItsRestaurantPagesOnlyUnderAdminRestaurants()
    {
        // Every endpoint of the host under /admin or in the Admin area: the restaurant (tenant) pages have one home.
        var templates = _host.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText!.TrimStart('/').StartsWith("admin", StringComparison.OrdinalIgnoreCase)
                || (endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()?.RouteValues.TryGetValue("area", out var area) == true
                    && area == AreaNames.Admin))
            .Select(endpoint => endpoint.RoutePattern.RawText!.TrimStart('/'))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(
            [
                "admin",
                "admin/billing/plan-prices",
                "admin/billing/plan-prices/{id:guid}/correct",
                "admin/billing/plan-prices/{id:guid}/supersede",
                "admin/billing/plan-prices/{id:guid}/withdraw",
                "admin/contact-messages",
                "admin/contact-messages/find",
                "admin/contact-messages/{id:guid}",
                "admin/contact-messages/{id:guid}/correct",
                "admin/contact-messages/{id:guid}/delete",
                "admin/contact-messages/{id:guid}/export",
                "admin/contact-messages/{id:guid}/record-contact",
                "admin/contact-messages/{id:guid}/resend-notification",
                "admin/contact-messages/{id:guid}/status",
                "admin/login",
                "admin/logout",
                "admin/own-channel-requests",
                "admin/own-channel-requests/{id:guid}",
                "admin/own-channel-requests/{id:guid}/approve",
                "admin/own-channel-requests/{id:guid}/decline",
                "admin/pending-registrations",
                "admin/pending-registrations/{id:guid}",
                "admin/pending-registrations/{id:guid}/provision",
                "admin/restaurants",
                "admin/restaurants/{id:guid}",
                "admin/restaurants/{id:guid}/activate",
                "admin/restaurants/{id:guid}/courier-package",
                "admin/restaurants/{id:guid}/deactivate",
                "admin/restaurants/{id:guid}/own-channel",
                "admin/restaurants/{id:guid}/package",
                // Store change requests (WAS-347): the Wasla team's decisions, not a second home for restaurant pages.
                "admin/store-change-requests",
                "admin/store-change-requests/{id:guid}",
                "admin/store-change-requests/{id:guid}/apply",
                "admin/store-change-requests/{id:guid}/decline",
                // Yemeksepeti setups (WAS-328): the operator's own pages, not a second home for restaurant pages.
                "admin/yemeksepeti",
                "admin/yemeksepeti/{id:guid}",
                "admin/yemeksepeti/{id:guid}/mapped",
                "admin/yemeksepeti/{id:guid}/problem",
                "admin/yemeksepeti/{id:guid}/sent",
                // Any other address: the Admin 404 page.
                "admin/{**path}",
            ],
            templates);
    }

    [Fact]
    public async Task TheOverview_TheList_TheDetail_AndTheNavigation_LinkTheRestaurantPagesUnderAdminRestaurants()
    {
        // A failed migration, so the overview's waiting list links the businesses with one.
        var closed = _central.AddTenant("charlie-pide", name: "Charlie Pide", isActive: false, lastMigrationResult: SecretMarkers.MigrationFailureText);
        _tenants.CreateTenantDatabase(closed.Id);
        _tenants.Seed(closed.Id, db => TenantSeed.HealthyTenant(db, DateTime.UtcNow));
        using var browser = await _host.SignedInAdminAsync();

        var overview = Html(await browser.GetAsync("/admin"));
        foreach (var link in new[]
                 {
                     "<a class=\"wasla-admin-more\" href=\"/admin/restaurants\">",
                     "<a href=\"/admin/restaurants?status=active\">",
                     "<a href=\"/admin/restaurants?status=inactive\">",
                     "href=\"/admin/restaurants?migration=failed\">",
                     $"<a class=\"wasla-admin-name\" href=\"/admin/restaurants/{_tenantA}\">",
                 })
            Assert.Contains(link, overview, StringComparison.Ordinal);

        var list = Html(await browser.GetAsync("/admin/restaurants"));
        Assert.Contains("<form method=\"get\" action=\"/admin/restaurants\"", list, StringComparison.Ordinal);
        Assert.Contains($"<a class=\"btn btn-sm btn-outline-primary text-nowrap\" href=\"/admin/restaurants/{_tenantA}\">", list, StringComparison.Ordinal);
        Assert.Matches(ActiveRestaurantsNavigation(), list);

        var noMatch = Html(await browser.GetAsync("/admin/restaurants?q=does-not-exist"));
        Assert.Contains("<a class=\"small d-inline-block mt-2\" href=\"/admin/restaurants\">", noMatch, StringComparison.Ordinal);
        Assert.Contains("<a class=\"small\" href=\"/admin/restaurants\">", noMatch, StringComparison.Ordinal);

        var detail = Html(await browser.GetAsync($"/admin/restaurants/{_tenantA}"));
        Assert.Contains("<a class=\"wasla-admin-crumb\" href=\"/admin/restaurants\">", detail, StringComparison.Ordinal);
        Assert.Contains($"<form method=\"post\" action=\"/admin/restaurants/{_tenantA}/deactivate\" class=\"d-inline\">", detail, StringComparison.Ordinal);
        Assert.Matches(ActiveRestaurantsNavigation(), detail);

        var inactive = Html(await browser.GetAsync($"/admin/restaurants/{closed.Id}"));
        Assert.Contains($"<form method=\"post\" action=\"/admin/restaurants/{closed.Id}/activate\" class=\"d-grid\">", inactive, StringComparison.Ordinal);
    }

    // Helpers ------------------------------------------------------------------------------------------

    private static string AutomationOn => Resource(".en-US", "Admin.Ops.Automation.Active");

    private static string AutomationOff => Resource(".en-US", "Admin.Ops.Automation.Off");

    /// <summary>The two states in the page's Automation section, in English.</summary>
    private static (string AutoApprove, string AutoReceipt) Automations(string html)
    {
        var section = Regex.Match(html, "aria-labelledby=\"opsModeHeading\">.*?</section>", RegexOptions.Singleline).Value;
        return (State("Admin.Ops.Automation.AutoApprove"), State("Admin.Ops.Automation.AutoReceipt"));

        string State(string key) =>
            Regex.Match(section, $"<dt>{Regex.Escape(Resource(".en-US", key))}</dt><dd>([^<]*)</dd>").Groups[1].Value;
    }

    private static string Html(AdminResponse response) => WebUtility.HtmlDecode(response.Body);

    private static bool IsSessionValidation(string sql) => sql.Contains("FROM \"CentralAdminUsers\"", StringComparison.Ordinal);

    private static string Resource(string suffix, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource{suffix}.resx"))
            .Root!
            .Elements("data")
            .Single(e => e.Attribute("name")!.Value == key)
            .Element("value")!.Value;

    [GeneratedRegex("<th scope=\"col\"[^>]*?(?:aria-sort=\"([a-z]+)\")?>\\s*<a class=\"wasla-admin-sort\" href=\"([^\"]+)\"")]
    private static partial Regex SortHeaders();

    [GeneratedRegex("<a class=\"page-link\" href=\"([^\"]+)\"")]
    private static partial Regex PageLinks();

    [GeneratedRegex("data-admin-todo=\"([A-Za-z]+)\"")]
    private static partial Regex TodoKinds();

    [GeneratedRegex("data-admin-waiting=\"([0-9]+)\"")]
    private static partial Regex MenuCounts();

    [GeneratedRegex("<a class=\"nav-link active\"[^>]*href=\"/admin/restaurants\"")]
    private static partial Regex ActiveRestaurantsNavigation();
}
