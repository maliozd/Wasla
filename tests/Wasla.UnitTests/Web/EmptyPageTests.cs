using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-291: an empty page says why it is empty and gives the next step the signed-in role may take. "No platform is
/// connected" is said only when the connections were read and there is none.
/// </summary>
public sealed class EmptyPageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The pages of each role that can be empty; Dashboard and reports are not open to Kitchen and Cashier, the platform
    // pages only to Owner and Manager.
    public static TheoryData<string, string[]> Roles => new()
    {
        { "owner", ["/orders", "/orders/table", "/dashboard", "/reports", "/reports/content", "/platform-management", "/platform-management/menu"] },
        { "manager", ["/orders", "/orders/table", "/dashboard", "/reports", "/reports/content", "/platform-management", "/platform-management/menu"] },
        { "kitchen", ["/orders", "/orders/table"] },
        { "cashier", ["/orders", "/orders/table"] },
        { "viewer", ["/orders", "/orders/table", "/dashboard", "/reports", "/reports/content"] }
    };

    [Theory]
    [MemberData(nameof(Roles))]
    public async Task WithoutAPlatform_EachPageSaysSo_AndOnlyTheOwnerGetsTheLink(string role, string[] paths)
    {
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) => Empty(db, connections: false));
        using var client = await SignInAsync(host, role);
        var texts = Texts("tr-TR");

        foreach (var path in paths)
        {
            var html = await PageAsync(client, path);
            Assert.Contains(texts["NoPlatform.Title"], html, StringComparison.Ordinal);
            Assert.Contains(texts[role == "owner" ? "NoPlatform.Owner" : "NoPlatform.Other"], html, StringComparison.Ordinal);
            Assert.DoesNotContain(texts[role == "owner" ? "NoPlatform.Other" : "NoPlatform.Owner"], html, StringComparison.Ordinal);
            Assert.Equal(role == "owner", Regex.IsMatch(html, $"href=\"/platform-connections\"[^>]*>\\s*{Regex.Escape(texts["Setup.Platform.Action"])}\\s*</a>"));
        }

        var live = await LiveScreenAsync(client, texts);
        Assert.Equal(role == "owner" ? "\"/platform-connections\"" : "null", live.ConnectUrl);
        Assert.Contains(texts[role == "owner" ? "NoPlatform.Owner" : "NoPlatform.Other"], live.Html, StringComparison.Ordinal);
        Assert.Equal("NotConnected", live.SyncState);
        Assert.Null(host.ServerErrors);
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public async Task WithAPlatformAndNoOrders_NoPageSpeaksOfAMissingConnection(string role, string[] paths)
    {
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) => Empty(db, connections: true));
        using var client = await SignInAsync(host, role);
        var texts = Texts("tr-TR");

        foreach (var path in paths)
            Assert.DoesNotContain(texts["NoPlatform.Title"], await PageAsync(client, path), StringComparison.Ordinal);

        var orders = await PageAsync(client, "/orders");
        Assert.Contains(texts["Orders.Empty.Today"], orders, StringComparison.Ordinal);
        Assert.Contains(texts["Orders.Empty.TodayHint"], orders, StringComparison.Ordinal);
        Assert.NotEqual("NotConnected", (await LiveScreenAsync(client, texts)).SyncState);
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task WhenTheConnectionsCannotBeRead_ThePagesClaimNothingAboutThem()
    {
        await using var host = await TenantVisualWebHost.StartAsync(
            seed: (db, _) => Empty(db, connections: false),
            configureServices: services =>
            {
                services.RemoveAll<IPlatformConnectionService>();
                services.AddScoped<IPlatformConnectionService, UnreadableConnections>();
            });
        using var owner = await SignInAsync(host, "owner");
        var texts = Texts("tr-TR");

        foreach (var path in new[] { "/orders", "/orders/table", "/dashboard", "/reports" })
            Assert.DoesNotContain(texts["NoPlatform.Title"], await PageAsync(owner, path), StringComparison.Ordinal);
        using var live = JsonDocument.Parse(await owner.GetStringAsync("/orders/live-data", Ct));
        Assert.Equal(JsonValueKind.Null, live.RootElement.GetProperty("sync").ValueKind);
        Assert.Null(host.ServerErrors);
    }

    /// <summary>A filter that finds nothing, and a date that cannot be used, are other reasons than a missing platform.</summary>
    [Fact]
    public async Task AFilteredList_OffersToResetTheFilters_AndAnUnusableDateAsksForACorrection()
    {
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) => Empty(db, connections: false));
        using var viewer = await SignInAsync(host, "viewer");
        var texts = Texts("tr-TR");

        foreach (var path in new[] { "/orders", "/orders/table" })
        {
            var filtered = await PageAsync(viewer, path + "?status=Delivered");
            Assert.Contains(texts["Orders.NoFilteredOrdersFound"], filtered, StringComparison.Ordinal);
            Assert.Matches("href=\"/orders\" data-orders-reset", filtered);
            Assert.DoesNotContain(texts["NoPlatform.Title"], filtered, StringComparison.Ordinal);

            var unusable = await PageAsync(viewer, path + "?startDate=2026-12-20&endDate=2026-12-10");
            Assert.Contains(texts["Orders.Empty.InvalidDates"], unusable, StringComparison.Ordinal);
            Assert.DoesNotContain(texts["Orders.NoFilteredOrdersFound"], unusable, StringComparison.Ordinal);
        }
    }

    /// <summary>The start card already offers "connect a platform", so the Dashboard does not show the same button twice.</summary>
    [Fact]
    public async Task ANewOwnersDashboard_HasOneButtonToConnectAPlatform()
    {
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) =>
        {
            Empty(db, connections: false);
            db.TenantOperationalSettings.Single().SetupGuidanceCompletedAtUtc = null;
        });
        using var owner = await SignInAsync(host, "owner");

        var html = await PageAsync(owner, "/dashboard");

        Assert.Contains("data-start-step=\"ConnectPlatform\"", html, StringComparison.Ordinal);
        Assert.Contains("data-no-platform", html, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(html, $">\\s*{Regex.Escape(Texts("tr-TR")["Setup.Platform.Action"])}\\s*</a>"));
    }

    private static void Empty(TenantDbContext db, bool connections)
    {
        db.PrintJobs.RemoveRange(db.PrintJobs);
        db.Orders.RemoveRange(db.Orders);
        if (!connections) db.PlatformConnections.RemoveRange(db.PlatformConnections);
    }

    private static async Task<HttpClient> SignInAsync(TenantVisualWebHost host, string role)
    {
        var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false }) { BaseAddress = host.BaseAddress };
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("tr-TR");
        (await client.GetAsync($"{TenantVisualWebHost.SignInPath}?as={role}", Ct)).EnsureSuccessStatusCode();
        return client;
    }

    private static async Task<string> PageAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, Ct);
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode}");
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<(string Html, string ConnectUrl, string? SyncState)> LiveScreenAsync(HttpClient client, IReadOnlyDictionary<string, string> texts)
    {
        // The page's messages are JSON with \u escapes for every letter outside ASCII.
        var html = Regex.Unescape(Regex.Replace(await PageAsync(client, "/orders/live-display"), @"\\(?!u[0-9A-Fa-f]{4})", @"\\"));
        using var data = JsonDocument.Parse(await client.GetStringAsync("/orders/live-data", Ct));
        return (html, Regex.Match(html, @"connectPlatformUrl: ([^,]+),").Groups[1].Value, data.RootElement.GetProperty("sync").GetProperty("state").GetString());
    }

    private static Dictionary<string, string> Texts(string culture) =>
        XDocument.Load(Admin.TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!.Elements("data").ToDictionary(e => e.Attribute("name")!.Value, e => e.Element("value")!.Value);

    private sealed class UnreadableConnections : IPlatformConnectionService
    {
        public Task<IReadOnlyList<PlatformConnectionResult>> GetListAsync(Guid tenantId, CancellationToken ct) => throw new InvalidOperationException("database unavailable");
        public Task<PlatformConnectionDetailResult?> GetByIdAsync(Guid tenantId, Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<CreatePlatformConnectionResult> CreateAsync(Guid tenantId, CreatePlatformConnectionCommand command, CancellationToken ct) => throw new NotSupportedException();
        public Task<CreatePlatformConnectionResult> UpdateAsync(Guid tenantId, Guid id, UpdatePlatformConnectionCommand command, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RemoveAsync(Guid tenantId, Guid id, CancellationToken ct) => throw new NotSupportedException();
    }
}
