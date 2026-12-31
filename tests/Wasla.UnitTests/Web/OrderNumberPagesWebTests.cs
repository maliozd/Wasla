using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-358 through the populated tenant application (<see cref="TenantVisualWebHost"/>: real controllers, views, role
/// policies and Infrastructure services on fake SQLite data): every page that shows the restaurant's own order number
/// shows the platform's codes with it, an order without one reads as before, and Order settings saves the numbering for
/// an Owner or Manager only.
/// </summary>
public sealed class OrderNumberPagesWebTests
{
    private const string Codes = "10000032505 · 1E1";
    private static readonly Guid Numbered = Guid.Parse("84000000-0000-4000-8000-000000000001");
    private static readonly Guid Older = Guid.Parse("84000000-0000-4000-8000-000000000002");

    [Theory]
    [InlineData("/orders")]
    [InlineData("/dashboard")]
    [InlineData("/print-bridge/print-jobs")]
    public async Task ListsAndHistory_ShowTheNumberWithThePlatformsCodes_AndAnOlderOrderAsBefore(string path)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: Seed);
        using var client = await ClientAsync(host, null, ct);
        var html = WebUtility.HtmlDecode(await client.GetStringAsync(path == "/orders" ? TenantVisualWebHost.RecentOrdersPath : path, ct));

        var numbered = Row(html, ">999947<|>\\s*999947\\s");
        Assert.Contains($"<bdi dir=\"ltr\">{Codes}</bdi>", numbered, StringComparison.Ordinal);
        var older = Row(html, "10000030000");
        Assert.DoesNotContain("data-platform-codes", older, StringComparison.Ordinal);
        Assert.DoesNotContain("aria-label=\"10000030000", older, StringComparison.Ordinal);
        Assert.Null(host.ServerErrors);
    }

    [Theory]
    [InlineData("/orders/details/{0}")]
    [InlineData("/orders/{0}/detail-panel")]
    [InlineData("/orders/{0}/detail-panel?view=focus")]
    public async Task TheDetails_NameBothInTheirTitleAndTheirDialogs(string path)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: Seed);
        using var client = await ClientAsync(host, null, ct);
        var html = WebUtility.HtmlDecode(await client.GetStringAsync(string.Format(path, Numbered), ct));

        Assert.Contains("999947", html, StringComparison.Ordinal);
        Assert.Contains($"<bdi dir=\"ltr\">{Codes}</bdi>", html, StringComparison.Ordinal);
        var approve = Regex.Match(html, "<button[^>]*data-order-action=\"approve\"[^>]*>").Value;
        Assert.Contains("data-order-code=\"999947\"", approve, StringComparison.Ordinal);
        Assert.Contains($"data-order-platform-codes=\"{Codes}\"", approve, StringComparison.Ordinal);

        var older = WebUtility.HtmlDecode(await client.GetStringAsync(string.Format(path, Older), ct));
        Assert.Contains("data-order-code=\"10000030000\"", older, StringComparison.Ordinal);
        Assert.DoesNotContain("data-platform-codes", older, StringComparison.Ordinal);
        // The short code of an order without an own number stays where it was: only the search uses it.
        Assert.DoesNotContain("9Z9", older, StringComparison.Ordinal);
        Assert.Null(host.ServerErrors);
    }

    [Theory]
    [InlineData("999947")]
    [InlineData("10000032505")]
    [InlineData("1e1")]
    public async Task TheOrdersSearch_FindsTheOrderByEveryCode(string search)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: Seed);
        using var client = await ClientAsync(host, null, ct);
        var html = await client.GetStringAsync("/orders?search=" + search, ct);

        Assert.Equal([$"/orders/details/{Numbered}"], Regex.Matches(html, "/orders/details/[0-9a-f-]{36}").Select(m => m.Value).Distinct());
        Assert.Null(host.ServerErrors);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("manager")]
    public async Task TheNumbering_IsSavedForOwnerAndManager_AndSaysWhenItStarts(string? signInAs)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: Seed);
        using var client = await ClientAsync(host, signInAs, ct);

        var page = await client.GetStringAsync("/settings/orders", ct);
        Assert.Matches("id=\"orderNumbering-KeepCounting\"[^>]*checked=\"checked\"", page);
        Assert.DoesNotMatch("id=\"orderNumbering-RestartDaily\"[^>]*checked", page);
        Assert.Matches("id=\"orderNumberingPending\"[^>]*hidden=\"hidden\"", page);
        var token = Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;

        using (var saved = await SaveAsync(client, SettingsPath, token, OtherSettings, ct))
        {
            Assert.Equal("KeepCounting", saved.RootElement.GetProperty("orderNumbering").GetString());
            Assert.Equal(JsonValueKind.Null, saved.RootElement.GetProperty("orderNumberingPending").ValueKind);
        }

        // The numbering alone: the other settings stay as they were just saved, and the answer carries them all.
        using (var saved = await SaveAsync(client, NumberingPath, token, Numbering("RestartDaily"), ct))
        {
            Assert.Equal("RestartDaily", saved.RootElement.GetProperty("orderNumbering").GetString());
            Assert.Contains("05:00", saved.RootElement.GetProperty("orderNumberingPending").GetString(), StringComparison.Ordinal);
            Assert.True(saved.RootElement.GetProperty("autoApproveNewOrders").GetBoolean());
            Assert.True(saved.RootElement.GetProperty("autoPrintReceiptOnAutoApprove").GetBoolean());
            Assert.Equal(2, saved.RootElement.GetProperty("receiptPrintCopyCount").GetInt32());
        }

        // The other settings alone, as every page sent them before: the numbering stays.
        using (var saved = await SaveAsync(client, SettingsPath, token, OtherSettings, ct))
            Assert.Equal("RestartDaily", saved.RootElement.GetProperty("orderNumbering").GetString());

        page = await client.GetStringAsync("/settings/orders", ct);
        Assert.Matches("id=\"orderNumbering-RestartDaily\"[^>]*checked=\"checked\"", page);
        Assert.DoesNotMatch("id=\"orderNumberingPending\"[^>]*hidden", page);

        foreach (var unknown in new[] { Numbering("Weekly"), Numbering("7"), Numbering(""), [] })
        {
            using var refused = await PostAsync(client, NumberingPath, token, unknown, ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        using (var withoutToken = await PostAsync(client, NumberingPath, null, Numbering("KeepCounting"), ct))
            Assert.Equal(HttpStatusCode.BadRequest, withoutToken.StatusCode);

        await using var db = await host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        var stored = await db.Set<TenantOperationalSettings>().AsNoTracking().SingleAsync(ct);
        Assert.Equal(
            (true, true, 2, OrderNumberingMode.RestartDaily),
            (stored.AutoApproveNewOrders, stored.AutoPrintReceiptOnAutoApprove, stored.ReceiptPrintCopyCount, stored.OrderNumbering));
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task OtherRoles_CannotChangeTheNumbering()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: Seed);
        using var client = await ClientAsync(host, "kitchen", ct);
        var page = await client.GetStringAsync("/orders/live-display", ct);
        var token = Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;

        using var response = await PostAsync(client, NumberingPath, token, Numbering("RestartDaily"), ct);

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        await using var db = await host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        Assert.Equal(OrderNumberingMode.KeepCounting, (await db.Set<TenantOperationalSettings>().AsNoTracking().SingleAsync(ct)).OrderNumbering);
    }

    private static void Seed(TenantDbContext db, DateTime now)
    {
        var numbered = Order(Numbered, "10000032505", "1E1", now.AddMinutes(-1));
        numbered.WaslaOrderNumber = 999947;
        numbered.WaslaOrderNumberSequence = 0;
        db.Orders.AddRange(numbered, Order(Older, "10000030000", "9Z9", now.AddMinutes(-2)));
        db.PrintJobs.AddRange(new[] { Numbered, Older }.Select(orderId => new PrintJob
        {
            OrderId = orderId, Type = PrintJobType.Receipt, Status = PrintJobStatus.Printed, PayloadJson = "{}", AttemptCount = 1, PrintedAt = now
        }));
    }

    private static Order Order(Guid id, string code, string shortCode, DateTime at)
    {
        var order = LiveScreenBoardSeed.Order(id, FoodPlatform.TrendyolYemek, code, OrderStatus.New, at, null, 100m, LiveScreenBoardSeed.Item("Ayran", 1));
        order.ShortOrderCode = shortCode;
        return order;
    }

    private static string Row(string html, string pattern)
    {
        var rows = Regex.Matches(html, "<tr[\\s\\S]*?</tr>").Select(m => m.Value).Where(r => Regex.IsMatch(r, pattern)).ToList();
        return Assert.Single(rows);
    }

    private static async Task<HttpClient> ClientAsync(TenantVisualWebHost host, string? signInAs, CancellationToken ct)
    {
        var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true, AllowAutoRedirect = false })
        {
            BaseAddress = host.BaseAddress
        };
        (await client.GetAsync(signInAs is null ? TenantVisualWebHost.SignInPath : $"{TenantVisualWebHost.SignInPath}?as={signInAs}", ct)).EnsureSuccessStatusCode();
        return client;
    }

    /// <summary>
    /// A form that names one setting changes that one alone, whatever the page it came from showed of the others. A form
    /// that names none, or a value that cannot be read, is refused instead of being answered as saved.
    /// </summary>
    [Fact]
    public async Task OrderSettings_WriteOnlyTheSettingTheFormNames()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: Seed);
        using var client = await ClientAsync(host, null, ct);
        var page = await client.GetStringAsync("/settings/orders", ct);
        var token = Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        using (await SaveAsync(client, SettingsPath, token, OtherSettings, ct)) { }

        using (var saved = await SaveAsync(client, SettingsPath, token, new() { ["autoApproveNewOrders"] = "false" }, ct))
            Assert.Equal((false, true, 2), Values(saved));
        using (var saved = await SaveAsync(client, SettingsPath, token, new() { ["receiptPrintCopyCount"] = "3" }, ct))
            Assert.Equal((false, true, 3), Values(saved));
        using (var saved = await SaveAsync(client, SettingsPath, token, new() { ["autoPrintReceiptOnAutoApprove"] = "false" }, ct))
            Assert.Equal((false, false, 3), Values(saved));

        foreach (var refusedForm in new Dictionary<string, string>[] { [], new() { ["autoApproveNewOrders"] = "maybe" }, new() { ["receiptPrintCopyCount"] = "4" } })
        {
            using var refused = await PostAsync(client, SettingsPath, token, refusedForm, ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        using var now = JsonDocument.Parse(await client.GetStringAsync(SettingsPath, ct));
        Assert.Equal((false, false, 3), Values(now));

        static (bool, bool, int) Values(JsonDocument answer) => (
            answer.RootElement.GetProperty("autoApproveNewOrders").GetBoolean(),
            answer.RootElement.GetProperty("autoPrintReceiptOnAutoApprove").GetBoolean(),
            answer.RootElement.GetProperty("receiptPrintCopyCount").GetInt32());
    }

    private const string SettingsPath = "/orders/order-settings";
    private const string NumberingPath = "/orders/order-settings/numbering";

    private static readonly Dictionary<string, string> OtherSettings = new()
    {
        ["autoApproveNewOrders"] = "true",
        ["autoPrintReceiptOnAutoApprove"] = "true",
        ["receiptPrintCopyCount"] = "2"
    };

    private static Dictionary<string, string> Numbering(string value) => new() { ["orderNumbering"] = value };

    private static async Task<JsonDocument> SaveAsync(HttpClient client, string path, string token, Dictionary<string, string> form, CancellationToken ct)
    {
        using var response = await PostAsync(client, path, token, form, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string? token, Dictionary<string, string> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        if (token is not null)
            request.Headers.Add("RequestVerificationToken", token);
        return await client.SendAsync(request, ct);
    }
}
