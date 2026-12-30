using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Web;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// The guided setup and the order training are gone (WAS-47). An Owner who was in the middle of the training when the new
/// version arrived sees every real order, on a new page and on one that is still open, and the guide's addresses answer
/// like any unknown one.
/// </summary>
public sealed class LiveScreenAfterTheTrainingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnOwnerWhoWasInTheMiddleOfTheTraining_SeesTheSameOrdersAsEverybodyElse()
    {
        await using var host = await InTrainingAsync();
        using var owner = await SignInAsync(host, null);
        using var manager = await SignInAsync(host, "manager");

        using var seen = JsonDocument.Parse(await owner.GetStringAsync("/orders/live-data", Ct));
        using var expected = JsonDocument.Parse(await manager.GetStringAsync("/orders/live-data", Ct));

        Assert.NotEmpty(OrderIds(expected));
        Assert.Equal(OrderIds(expected), OrderIds(seen));
        // A page the browser still has open hides real orders only when the answer has this section.
        Assert.False(seen.RootElement.TryGetProperty("training", out _));

        var page = await owner.GetStringAsync("/orders/live-display", Ct);
        Assert.DoesNotContain("wasla-guided", page, StringComparison.Ordinal);
        Assert.Null(host.ServerErrors);
    }

    [Theory]
    [InlineData("GET", "/onboarding")]
    [InlineData("GET", "/guided-setup/section-status?section=print-bridge")]
    [InlineData("GET", "/guided-setup/print-bridge/device")]
    [InlineData("POST", "/guided-setup/start")]
    [InlineData("POST", "/guided-setup/skip")]
    [InlineData("POST", "/guided-setup/end")]
    [InlineData("POST", "/guided-setup/training/practice")]
    [InlineData("POST", "/guided-setup/training/complete")]
    [InlineData("POST", "/orders/demo")]
    [InlineData("POST", "/orders/demo/81000000-0000-4000-8000-0000000000a1/approve")]
    public async Task TheGuidesAddresses_AnswerLikeAnUnknownOne(string method, string path)
    {
        await using var host = await InTrainingAsync();
        using var owner = await SignInAsync(host, null);

        using var gone = await owner.SendAsync(new HttpRequestMessage(new HttpMethod(method), path), Ct);
        using var unknown = await owner.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/no-such-page"), Ct);

        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.Equal(unknown.StatusCode, gone.StatusCode);
    }

    /// <summary>The Owner as an earlier release left them: in the order training, with a practice order open.</summary>
    private static Task<TenantVisualWebHost> InTrainingAsync() => TenantVisualWebHost.StartAsync(tenantInSetup: true, seed: (db, now) =>
    {
        Assert.Equal(GuidedSetupStatus.InProgress, db.UserGuidedSetupStates.AsNoTracking().Single(s => s.UserId == TenantVisualWebHost.OwnerId).Status);
        db.GuidedDemoSessions.Add(new GuidedDemoSession
        {
            UserId = TenantVisualWebHost.OwnerId, ScenarioCode = "lokanta", Status = OrderStatus.New, CustomerNameKey = "Demo.CustomerName",
            NoteKey = "Demo.Lokanta.Note", ItemsJson = "[]", ReceivedAtUtc = now, CreatedAt = now, UpdatedAt = now, ExpiresAtUtc = now.AddHours(2)
        });
    });

    private static async Task<HttpClient> SignInAsync(TenantVisualWebHost host, string? role)
    {
        var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false }) { BaseAddress = host.BaseAddress };
        (await client.GetAsync(TenantVisualWebHost.SignInPath + (role is null ? "" : "?as=" + role), Ct)).EnsureSuccessStatusCode();
        return client;
    }

    private static string[] OrderIds(JsonDocument snapshot) =>
        snapshot.RootElement.GetProperty("orders").EnumerateArray().Select(order => order.GetProperty("id").GetString()!).Order().ToArray();
}
