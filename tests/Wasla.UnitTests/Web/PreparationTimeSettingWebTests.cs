using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-356: the average preparation time on Order settings through the populated tenant application
/// (<see cref="TenantVisualWebHost"/>, fake data): who sees and changes it, that the page shows the value that is sent, the
/// default included, that the server refuses a value out of range, and that a save changes nothing else.
/// </summary>
public sealed class PreparationTimeSettingWebTests
{
    private const string SettingsPath = "/orders/order-settings";

    [Theory]
    [InlineData(null)]
    [InlineData("manager")]
    public async Task OwnerAndManager_SeeTheDefault_AndSaveAnotherTime_WithoutChangingTheRest(string? signInAs)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) => db.Set<TenantOperationalSettings>().Single().ReceiptPrintCopyCount = 2);
        using var client = await ClientAsync(host, signInAs, ct);
        var page = await client.GetStringAsync("/settings/orders", ct);
        Assert.Equal("20", Selected(page));
        Assert.Contains("Trendyol Go by Uber Eats", Regex.Match(page, "id=\"preparationMinutesDescription\">([^<]*)<").Groups[1].Value, StringComparison.Ordinal);
        var token = Token(page);

        using (var saved = await PostAsync(client, token, "35", ct))
        {
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            using var answer = JsonDocument.Parse(await saved.Content.ReadAsStringAsync(ct));
            Assert.Equal(35, answer.RootElement.GetProperty("trendyolGoPreparationMinutes").GetInt32());
            Assert.Equal(2, answer.RootElement.GetProperty("receiptPrintCopyCount").GetInt32());
        }

        Assert.Equal("35", Selected(await client.GetStringAsync("/settings/orders", ct)));
        // A whole minute between two steps of the list is valid, and is then one of the choices.
        using (var saved = await PostAsync(client, token, "17", ct))
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal("17", Selected(await client.GetStringAsync("/settings/orders", ct)));

        var stored = await StoredAsync(host, ct);
        Assert.Equal((false, true, 2, 17), (stored.AutoApproveNewOrders, stored.AutoPrintReceiptOnAutoApprove, stored.ReceiptPrintCopyCount, stored.TrendyolGoPreparationMinutes));
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task ATimeOutOfRange_OrNoWholeNumber_IsRefused_AndNothingIsSaved()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        using var client = await ClientAsync(host, null, ct);
        var token = Token(await client.GetStringAsync("/settings/orders", ct));

        foreach (var (value, key) in new[]
                 {
                     ("0", "Orders.PreparationMinutesOutOfRange"), ("4", "Orders.PreparationMinutesOutOfRange"), ("121", "Orders.PreparationMinutesOutOfRange"),
                     ("-20", "Orders.PreparationMinutesOutOfRange"), ("12.5", "Orders.OrderSettingsUpdateFailed"), ("", "Orders.OrderSettingsUpdateFailed")
                 })
        {
            using var refused = await PostAsync(client, token, value, ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            using var answer = JsonDocument.Parse(await refused.Content.ReadAsStringAsync(ct));
            Assert.Equal(Resource("tr-TR", key), answer.RootElement.GetProperty("message").GetString());
        }

        Assert.Null((await StoredAsync(host, ct)).TrendyolGoPreparationMinutes);
        foreach (var edge in new[] { "5", "120" })
        {
            using var saved = await PostAsync(client, token, edge, ct);
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        }
    }

    [Fact]
    public async Task AKitchenUser_CannotChangeIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        using var client = await ClientAsync(host, "kitchen", ct);
        var token = Token(await client.GetStringAsync("/orders/live-display", ct));

        using var refused = await PostAsync(client, token, "35", ct);

        Assert.NotEqual(HttpStatusCode.OK, refused.StatusCode);
        Assert.Null((await StoredAsync(host, ct)).TrendyolGoPreparationMinutes);
    }

    [Fact]
    public async Task WithoutATrendyolGoConnection_ThePageHasNoRowForIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) =>
            db.PlatformConnections.Remove(db.PlatformConnections.Single(c => c.Platform == FoodPlatform.TrendyolYemek)));
        using var client = await ClientAsync(host, null, ct);

        var page = await client.GetStringAsync("/settings/orders", ct);

        Assert.DoesNotContain("preparationMinutesSelect", page, StringComparison.Ordinal);
        Assert.Contains("id=\"orderNumberingTitle\"", page, StringComparison.Ordinal);
        Assert.Null(host.ServerErrors);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public void EveryCulture_NamesThePlatform_AndTheRangeTheServerKeeps(string culture)
    {
        Assert.DoesNotContain("[missing", Resource(culture, "Settings.PreparationTime.Title"), StringComparison.Ordinal);
        Assert.Contains("{0}", Resource(culture, "Settings.PreparationTime.Description"), StringComparison.Ordinal);
        Assert.Contains("{0}", Resource(culture, "Settings.PreparationTime.Minutes"), StringComparison.Ordinal);
        Assert.Equal(
            [$"{TrendyolGoPreparationTime.MinMinutes}", $"{TrendyolGoPreparationTime.MaxMinutes}"],
            Regex.Matches(Resource(culture, "Orders.PreparationMinutesOutOfRange"), "[0-9]+").Select(m => m.Value));
    }

    private static string Selected(string page)
    {
        var select = Regex.Match(page, "<select id=\"preparationMinutesSelect\"[\\s\\S]*?</select>").Value;
        return Assert.Single(Regex.Matches(select, "<option[^>]*>").Select(m => m.Value), o => o.Contains("selected", StringComparison.Ordinal)) is { } option
            ? Regex.Match(option, "value=\"([^\"]*)\"").Groups[1].Value
            : "";
    }

    private static string Token(string page) => Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;

    private static async Task<TenantOperationalSettings> StoredAsync(TenantVisualWebHost host, CancellationToken ct)
    {
        await using var db = await host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        return await db.Set<TenantOperationalSettings>().AsNoTracking().SingleAsync(ct);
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

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string token, string minutes, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, SettingsPath)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["trendyolGoPreparationMinutes"] = minutes })
        };
        request.Headers.Add("RequestVerificationToken", token);
        return await client.SendAsync(request, ct);
    }

    private static string Resource(string culture, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .Where(element => element.Attribute("name")?.Value == key)
            .Select(element => element.Element("value")?.Value)
            .SingleOrDefault() ?? $"[missing {key} in {culture}]";
}
