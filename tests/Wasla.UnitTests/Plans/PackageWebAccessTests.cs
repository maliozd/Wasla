using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.Reports;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.OwnChannel;
using Wasla.UnitTests.PlatformManagement;
using Wasla.UnitTests.Reports;
using Wasla.Web.Reports.Export;

namespace Wasla.UnitTests.Plans;

/// <summary>
/// WAS-430 over HTTP, through the real tenant pipeline (<see cref="TenantSessionWebHost"/>): what a business with Starter is
/// answered at every entry of reports, of menu and store management and of automatic approval, that another business with Pro
/// is not touched by it, and that everything works again after the change back.
/// </summary>
public sealed class PackageWebAccessTests : IAsyncLifetime
{
    private const string AccessDenied = "/auth/access-denied";
    private const string OrderSettings = "/settings/orders";

    private static readonly PlatformManagementEntryPoint[] Reports =
    [
        new("GET reports", "/reports", HttpStatusCode.OK),
        new("GET reports/export", "/reports/export?format=csv", HttpStatusCode.OK),
        new("GET reports/schedule", "/reports/schedule", HttpStatusCode.OK),
        new("POST reports/schedule", "/reports/schedule", HttpStatusCode.Redirect, Form: [new("enabled", "true"), new("frequency", "Daily"), new("format", "Pdf")])
    ];

    private readonly ScriptedMenuClient _menu = new();
    private TenantSessionWebHost _web = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _web = await TenantSessionWebHost.StartAsync(
            configuration: new Dictionary<string, string?>(OwnChannelTestKit.Released)
            {
                ["AuthenticationRateLimiting:TenantLogin:PermitLimit"] = "10000",
                ["Wasla:OwnChannel:MenuImport:TrendyolGoCopyEnabled"] = "true"
            },
            configureServices: services =>
            {
                services.RemoveAll<IPlatformMenuClient>();
                services.AddSingleton<IPlatformMenuClient>(_menu);
                services.AddWaslaReportExports();
                // The report's sums need SQL Server; whether one may be read at all is asked before it.
                services.RemoveAll<IOrderReportService>();
                services.AddSingleton<IOrderReportService>(new ReportsPageWebTests.FixedReports());
            });
        _menu.AddProduct("STORE-1", "101", PlatformSaleStatus.Active);
        foreach (var tenant in new[] { _web.AlphaId, _web.BetaId })
        {
            _web.Tenants.Seed(tenant, db =>
            {
                var connection = PlatformCommandTestKit.Connection();
                connection.Id = PlatformManagementWebAccessTests.ConnectionId;
                db.PlatformConnections.Add(connection);
            });
        }
    }

    public async ValueTask DisposeAsync() => await _web.DisposeAsync();

    [Fact]
    public async Task Starter_IsRefusedAtEveryEntry_BeforeAnythingRuns_AndProIsNot()
    {
        SetPackage(_web.AlphaId, TenantPackage.Starter);
        using var starter = await SignInAsync(_web.AlphaId, UserRole.Owner);
        var token = await starter.AntiforgeryTokenAsync(AccessDenied);

        foreach (var entry in Reports.Concat(PlatformManagementWebAccessTests.RealEntries))
        {
            using var answer = await SendAsync(starter, entry, token);
            var body = await answer.Content.ReadAsStringAsync(Ct);

            Assert.True(HttpStatusCode.Forbidden == answer.StatusCode, $"{entry}: {answer.StatusCode}");
            if (entry.IsWrite)
                Assert.Equal(string.Empty, body);
            else
            {
                Assert.Contains("data-package-page=", body, StringComparison.Ordinal);
                Assert.True(answer.Headers.CacheControl!.NoStore);
            }
        }

        Assert.Equal((0, 0), (_menu.Reads, _menu.Writes));
        _web.Tenants.Seed(_web.AlphaId, db =>
        {
            Assert.Empty(db.UserReportMailSettings);
            Assert.Empty(db.PlatformCommands);
        });

        // The other business keeps Pro, and the first one gets everything back with Pro and with Enterprise.
        using (var other = await SignInAsync(_web.BetaId, UserRole.Owner))
            await AssertAdmittedAsync(other);
        foreach (var package in new[] { TenantPackage.Pro, TenantPackage.Enterprise })
        {
            SetPackage(_web.AlphaId, package);
            await AssertAdmittedAsync(starter);
        }
    }

    /// <summary>The package is asked after the sign-in, the role and the antiforgery check, so it opens nothing to anybody.</summary>
    [Fact]
    public async Task TheOtherChecks_StillComeFirst()
    {
        SetPackage(_web.AlphaId, TenantPackage.Starter);
        using var kitchen = await SignInAsync(_web.AlphaId, UserRole.Kitchen);
        using var visitor = _web.Client(TenantSessionWebHost.AlphaHost);
        using var owner = await SignInAsync(_web.AlphaId, UserRole.Owner);

        foreach (var entry in Reports.Concat(PlatformManagementWebAccessTests.RealEntries))
        {
            AssertRedirect(AccessDenied, await SendAsync(kitchen, entry, await kitchen.AntiforgeryTokenAsync(AccessDenied)));
            AssertRedirect("/auth/login", await SendAsync(visitor, entry, null));
            if (entry.IsWrite)
                Assert.NotEqual(HttpStatusCode.Forbidden, (await SendAsync(owner, entry, "forged")).StatusCode);
        }
    }

    [Fact]
    public async Task ThePage_SaysWhatItDoes_ThePrice_AndWhomToAsk()
    {
        SetPackage(_web.AlphaId, TenantPackage.Starter);
        using var owner = await SignInAsync(_web.AlphaId, UserRole.Owner);

        // Without a price set by a Central Admin the page names none.
        var unpriced = await PageAsync(owner, "/reports", HttpStatusCode.Forbidden);
        Assert.DoesNotContain("data-package-price", unpriced, StringComparison.Ordinal);
        using (var db = _web.Central.CreateContext())
        {
            db.BillingPlanPrices.Add(BillingPlanPrice.Create(
                "Pro", "Monthly", new Wasla.Domain.Billing.BillingPrice(999m, "TRY"), vatIncluded: true, DateTime.UtcNow.AddDays(-1), Guid.NewGuid(), DateTime.UtcNow.AddDays(-2)));
            db.SaveChanges();
        }

        foreach (var (path, page, text) in new[]
                 {
                     ("/reports", "Reports", "Shows your sales"),
                     ("/reports/schedule", "Reports", "Shows your sales"),
                     ("/platform-management", "StoreStatus", "open and close your store in the platform"),
                     ("/platform-management/menu", "Menu", "change your menu in the platform")
                 })
        {
            var html = await PageAsync(owner, path, HttpStatusCode.Forbidden);
            Assert.Contains($"data-package-page=\"{page}\"", html, StringComparison.Ordinal);
            Assert.Contains(text, html, StringComparison.Ordinal);
            Assert.Contains("999", html[html.IndexOf("data-package-price", StringComparison.Ordinal)..], StringComparison.Ordinal);
            Assert.Contains("data-package-contact", html, StringComparison.Ordinal);
            Assert.DoesNotContain("data-package-ask-owner", html, StringComparison.Ordinal);
        }

        using var manager = await SignInAsync(_web.AlphaId, UserRole.Manager);
        var managers = await PageAsync(manager, "/reports", HttpStatusCode.Forbidden);
        Assert.Contains("data-package-ask-owner", managers, StringComparison.Ordinal);
        Assert.DoesNotContain("data-package-contact", managers, StringComparison.Ordinal);
    }

    /// <summary>The entries stay where they are, with the mark, so nobody looks for a page that has gone; the Live Screen has none.</summary>
    [Fact]
    public async Task TheMenu_KeepsTheEntries_WithTheMark_OnlyForStarter()
    {
        using var owner = await SignInAsync(_web.AlphaId, UserRole.Owner);
        Assert.DoesNotContain("wasla-package-mark", await PageAsync(owner, "/orders"), StringComparison.Ordinal);

        SetPackage(_web.AlphaId, TenantPackage.Starter);

        var orders = await PageAsync(owner, "/orders");
        Assert.Contains("href=\"/reports\"", orders, StringComparison.Ordinal);
        Assert.Contains("href=\"/platform-management/menu\"", orders, StringComparison.Ordinal);
        Assert.Equal(3, Count(orders, "wasla-package-mark"));
        var board = await PageAsync(owner, "/orders/live-screen");
        Assert.DoesNotContain("wasla-package", board, StringComparison.Ordinal);
        Assert.DoesNotContain("data-package", board, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AutomaticApproval_IsNotOffered_CannotBeSaved_AndTheSavedChoiceComesBack()
    {
        _web.Tenants.Seed(_web.AlphaId, db =>
        {
            db.TenantOperationalSettings.RemoveRange(db.TenantOperationalSettings);
            db.SaveChanges();
            var settings = TenantOperationalModes.NewTenantSettings(DateTime.UtcNow);
            settings.AutoApproveNewOrders = true;
            db.TenantOperationalSettings.Add(settings);
        });
        using var owner = await SignInAsync(_web.AlphaId, UserRole.Owner);
        Assert.Contains("id=\"autoApproveTitle\"", await PageAsync(owner, OrderSettings), StringComparison.Ordinal);

        SetPackage(_web.AlphaId, TenantPackage.Starter);

        var page = await PageAsync(owner, OrderSettings);
        Assert.DoesNotContain("id=\"autoApproveTitle\"", page, StringComparison.Ordinal);
        Assert.Contains("data-package-row=\"AutoApproval\"", page, StringComparison.Ordinal);
        Assert.Contains("data-package-stopped", page, StringComparison.Ordinal);
        var token = await owner.AntiforgeryTokenAsync(OrderSettings);
        foreach (var value in new[] { "true", "false" })
            Assert.Equal(HttpStatusCode.Forbidden, (await SaveSettingsAsync(owner, token, ("autoApproveNewOrders", value), ("autoPrintReceiptOnAutoApprove", "true"))).StatusCode);
        // The other settings of the same page are Starter's too.
        Assert.Equal(HttpStatusCode.OK, (await SaveSettingsAsync(owner, token, ("autoPrintReceiptOnAutoApprove", "true"))).StatusCode);
        _web.Tenants.Seed(_web.AlphaId, db =>
        {
            var saved = db.TenantOperationalSettings.AsNoTracking().Single();
            Assert.Equal((true, true), (saved.AutoApproveNewOrders, saved.AutoPrintReceiptOnAutoApprove));
        });

        SetPackage(_web.AlphaId, TenantPackage.Pro);
        Assert.Contains("id=\"autoApproveTitle\"", await PageAsync(owner, OrderSettings), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await SaveSettingsAsync(owner, token, ("autoApproveNewOrders", "false"))).StatusCode);

        // A business that never had it on is not told that something stopped.
        SetPackage(_web.AlphaId, TenantPackage.Starter);
        Assert.DoesNotContain("data-package-stopped", await PageAsync(owner, OrderSettings), StringComparison.Ordinal);
    }

    /// <summary>Copying the Trendyol Go menu into the own order page only reads it, and stays open for Starter.</summary>
    [Fact]
    public async Task TheOwnOrderPage_StillCopiesTheTrendyolMenu_ForStarter()
    {
        await OwnChannelTestKit.OpenAsync(_web, _web.AlphaId);
        SetPackage(_web.AlphaId, TenantPackage.Starter);
        using var owner = await SignInAsync(_web.AlphaId, UserRole.Owner);

        using var answer = await owner.GetAsync("/own-channel/menu/import/trendyol-go");

        Assert.NotEqual(HttpStatusCode.Forbidden, answer.StatusCode);
        Assert.Equal((1, 0), (_menu.Reads, _menu.Writes));
    }

    private async Task AssertAdmittedAsync(TenantSessionClient client)
    {
        var token = await client.AntiforgeryTokenAsync(AccessDenied);
        foreach (var entry in Reports.Concat(PlatformManagementWebAccessTests.RealEntries))
        {
            using var answer = await SendAsync(client, entry, token);
            Assert.True(entry.Admitted == answer.StatusCode, $"{entry}: {answer.StatusCode}");
        }
    }

    private void SetPackage(Guid tenantId, TenantPackage package)
    {
        using var db = _web.Central.CreateContext();
        db.Tenants.Single(t => t.Id == tenantId).Package = package;
        db.SaveChanges();
    }

    private async Task<TenantSessionClient> SignInAsync(Guid tenantId, UserRole role)
    {
        var email = $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@example.test";
        _web.SeedUser(tenantId, email, role);
        var client = _web.Client(tenantId == _web.AlphaId ? TenantSessionWebHost.AlphaHost : TenantSessionWebHost.BetaHost);
        await client.LoginAsync(email);
        return client;
    }

    private static Task<HttpResponseMessage> SendAsync(TenantSessionClient client, PlatformManagementEntryPoint entry, string? token) =>
        entry.IsWrite
            ? client.PostFormAsync(entry.Path, [new("__RequestVerificationToken", token ?? ""), .. entry.Form ?? []])
            : client.GetAsync(entry.Path);

    private static Task<HttpResponseMessage> SaveSettingsAsync(TenantSessionClient client, string token, params (string Name, string Value)[] fields) =>
        client.PostFormAsync("/orders/order-settings", fields.Append(("__RequestVerificationToken", token)).Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2)));

    private static async Task<string> PageAsync(TenantSessionClient client, string path, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(expected, response.StatusCode);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
    }

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    private static void AssertRedirect(string path, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.StartsWith(path, location.IsAbsoluteUri ? location.PathAndQuery : location.OriginalString, StringComparison.Ordinal);
    }
}
