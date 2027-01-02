using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Infrastructure.Diagnostics;
using Wasla.Integrations.Diagnostics;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The provider capture kept like a log (owner, 2026-12-24): each UTC day's folder is deleted after the retention (30
/// days by default), and provider webhook requests to Wasla.Api are written too, without any header and, for a refused
/// request, without its body. Every value is synthetic.
/// </summary>
public sealed class ProviderCaptureRetentionAndWebhookTests : IDisposable
{
    private const string MiddlewareToken = "canary-middleware-token-5e1c";
    private const string WebhookSecret = "canary-webhook-secret-a93b";
    private const string RefusedBodyCanary = "canary-refused-body-77d0";

    private static readonly DateTimeOffset Now = new(2026, 12, 24, 15, 30, 0, TimeSpan.Zero);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "wasla-capture-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void DeleteExpired_KeepsTodayAndThe29DaysBefore_AndTouchesNothingElse()
    {
        foreach (var day in new[] { "2026-12-24", "2026-11-25", "2026-11-24", "2026-10-01", "notes" })
            Directory.CreateDirectory(Path.Combine(_folder, day));
        File.WriteAllText(Path.Combine(_folder, "2026-11-24", "old.json"), "{}");
        File.WriteAllText(Path.Combine(_folder, "loose.json"), "{}");

        var deleted = Writer(_folder).DeleteExpired();

        Assert.Equal(2, deleted);
        Assert.True(Directory.Exists(Path.Combine(_folder, "2026-12-24")));
        Assert.True(Directory.Exists(Path.Combine(_folder, "2026-11-25")));
        Assert.False(Directory.Exists(Path.Combine(_folder, "2026-11-24")));
        Assert.False(Directory.Exists(Path.Combine(_folder, "2026-10-01")));
        Assert.True(Directory.Exists(Path.Combine(_folder, "notes")));
        Assert.True(File.Exists(Path.Combine(_folder, "loose.json")));
    }

    [Fact]
    public void DeleteExpired_FollowsAShorterRetention_AndDoesNothingWhileOff()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "2026-12-24"));
        Directory.CreateDirectory(Path.Combine(_folder, "2026-12-23"));

        Assert.Equal(0, Writer(folder: string.Empty).DeleteExpired());
        Assert.True(Directory.Exists(Path.Combine(_folder, "2026-12-23")));

        Assert.Equal(1, Writer(_folder, retentionDays: 1).DeleteExpired());
        Assert.True(Directory.Exists(Path.Combine(_folder, "2026-12-24")));
        Assert.False(Directory.Exists(Path.Combine(_folder, "2026-12-23")));
    }

    [Fact]
    public async Task Writing_PutsTheFileInTodaysFolder_AndAlsoDeletesExpiredDays()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "2026-10-01"));

        await Writer(_folder).WriteAsync(Now, "Yemeksepeti", "POST", "200", new System.Text.Json.Nodes.JsonObject { ["direction"] = "outgoing" });

        var file = Assert.Single(Directory.GetFiles(Path.Combine(_folder, "2026-12-24")));
        Assert.StartsWith("20261224-153000-000-Yemeksepeti-POST-200-", Path.GetFileName(file));
        Assert.EndsWith(".json", file);
        Assert.Equal("outgoing", System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken))!["direction"]!.GetValue<string>());
        Assert.False(Directory.Exists(Path.Combine(_folder, "2026-10-01")));
    }

    [Fact]
    public async Task TheCleanupService_DeletesExpiredDaysAtStart()
    {
        var expired = Path.Combine(_folder, "2026-10-01");
        Directory.CreateDirectory(expired);
        var service = new ProviderCaptureCleanupService(Writer(_folder), new FixedTime(Now));

        await service.StartAsync(CancellationToken.None);
        // Since .NET 10 all of a background service runs in the background, its first step too.
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (Directory.Exists(expired) && DateTime.UtcNow < deadline)
            await Task.Delay(20, TestContext.Current.CancellationToken);
        await service.StopAsync(CancellationToken.None);

        Assert.False(Directory.Exists(expired));
    }

    [Theory]
    [InlineData("/webhooks/yemeksepeti/order/remote-1", "webhook-yemeksepeti")]
    [InlineData("/webhooks/Yemeksepeti/remoteId/r/remoteOrder/o/posOrderStatus", "webhook-yemeksepeti")]
    [InlineData("/webhooks/trendyol-go/meal/order-created", "webhook-trendyol-go")]
    [InlineData("/api/webhooks/trendyol-go/meal/order-created", "webhook-trendyol-go")]
    // Wasla's own check of the public address, once a minute (WAS-344): never an exchange with the provider.
    [InlineData("/webhooks/yemeksepeti/ready", null)]
    [InlineData("/webhooks", null)]
    [InlineData("/webhooks/", null)]
    [InlineData("/webhooksx/yemeksepeti", null)]
    [InlineData("/api/orders", null)]
    [InlineData("/", null)]
    public void OnlyWebhookPaths_AreCaptured_UnderTheProvidersSegment(string path, string? source) =>
        Assert.Equal(source, ProviderWebhookCaptureMiddleware.Source(new PathString(path)));

    [Fact]
    public async Task AnAcceptedWebhook_BecomesOneFile_WithBothBodies_AndNoHeader()
    {
        await using var host = await WebhookHost.StartAsync(_folder);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/yemeksepeti/order/remote-1")
        {
            Content = new StringContent("""{"token":"order-1","comments":{"customerComment":"zil çalmayın"}}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", MiddlewareToken);
        request.Headers.Add("X-Webhook-Secret", WebhookSecret);

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // The answer reaches the provider unchanged.
        Assert.Equal("""{"remoteResponse":{"remoteOrderId":"order-1"}}""", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("""{"token":"order-1","comments":{"customerComment":"zil çalmayın"}}""", host.ReceivedBody);

        var text = await SingleFileAsync();
        var json = JsonDocument.Parse(text).RootElement;
        Assert.Equal("incoming", json.GetProperty("direction").GetString());
        Assert.Equal("webhook-yemeksepeti", json.GetProperty("client").GetString());
        Assert.Equal("POST", json.GetProperty("method").GetString());
        Assert.EndsWith("/webhooks/yemeksepeti/order/remote-1", json.GetProperty("url").GetString());
        Assert.Equal("zil çalmayın", json.GetProperty("requestBody").GetProperty("comments").GetProperty("customerComment").GetString());
        Assert.Equal(200, json.GetProperty("status").GetInt32());
        Assert.Equal("order-1", json.GetProperty("responseBody").GetProperty("remoteResponse").GetProperty("remoteOrderId").GetString());

        foreach (var canary in new[] { MiddlewareToken, WebhookSecret, "Authorization", "X-Webhook-Secret" })
            Assert.DoesNotContain(canary, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ARefusedWebhook_IsWrittenWithoutItsBody()
    {
        await using var host = await WebhookHost.StartAsync(_folder);

        using var response = await host.Client.PostAsync(
            "/webhooks/yemeksepeti/order/remote-1",
            new StringContent($$"""{"secret":"{{RefusedBodyCanary}}"}""", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var text = await SingleFileAsync();
        var json = JsonDocument.Parse(text).RootElement;
        Assert.Equal(401, json.GetProperty("status").GetInt32());
        Assert.Equal("[not captured: not read by the endpoint]", json.GetProperty("requestBody").GetString());
        Assert.DoesNotContain(RefusedBodyCanary, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OtherPaths_AndAnOffCapture_WriteNothing_AndChangeNothing()
    {
        await using (var host = await WebhookHost.StartAsync(_folder))
        {
            using var other = await host.Client.PostAsync("/api/orders", new StringContent("{}", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.NoContent, other.StatusCode);
        }

        await using (var off = await WebhookHost.StartAsync(folder: string.Empty))
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/yemeksepeti/order/remote-1")
            {
                Content = new StringContent("""{"token":"order-2"}""", Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", MiddlewareToken);
            using var response = await off.Client.SendAsync(request, TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("""{"token":"order-2"}""", off.ReceivedBody);
        }

        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(Directory.Exists(_folder) && Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories).Any());
    }

    /// <summary>The single capture file; it is written after the answer has been sent, so it may appear a moment later.</summary>
    private async Task<string> SingleFileAsync()
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (Directory.Exists(_folder) && Directory.GetFiles(_folder, "*.json", SearchOption.AllDirectories) is [var file])
                return await File.ReadAllTextAsync(file);
            await Task.Delay(100);
        }

        throw new Xunit.Sdk.XunitException("No single capture file was written.");
    }

    private static ProviderCaptureFileWriter Writer(string folder, int retentionDays = ProviderExchangeCaptureOptions.DefaultRetentionDays) =>
        new(Options.Create(new ProviderExchangeCaptureOptions { Directory = folder, RetentionDays = retentionDays }),
            new FixedTime(Now),
            NullLogger<ProviderCaptureFileWriter>.Instance);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>
    /// A Kestrel host on 127.0.0.1 with the webhook capture in front of a stand-in endpoint that, like the real
    /// receivers, reads the body only after its token check passes.
    /// </summary>
    private sealed class WebhookHost : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private WebhookHost(WebApplication app, HttpClient client)
        {
            _app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public string? ReceivedBody { get; private set; }

        public static async Task<WebhookHost> StartAsync(string folder)
        {
            var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
            builder.WebHost.UseKestrelCore().UseUrls("http://127.0.0.1:0");
            builder.Services.AddLogging();
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton(new ProviderCaptureFileWriter(
                Options.Create(new ProviderExchangeCaptureOptions { Directory = folder }),
                TimeProvider.System,
                NullLogger<ProviderCaptureFileWriter>.Instance));
            var app = builder.Build();
            WebhookHost? host = null;
            app.UseMiddleware<ProviderWebhookCaptureMiddleware>();
            app.Run(async context =>
            {
                if (!context.Request.Path.StartsWithSegments("/webhooks"))
                {
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                }

                if (context.Request.Headers.Authorization.ToString() != $"Bearer {MiddlewareToken}")
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true);
                var body = await reader.ReadToEndAsync(context.RequestAborted);
                host!.ReceivedBody = body;
                var token = JsonDocument.Parse(body).RootElement.GetProperty("token").GetString();
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync($$$"""{"remoteResponse":{"remoteOrderId":"{{{token}}}"}}""");
            });
            await app.StartAsync();
            host = new WebhookHost(app, new HttpClient { BaseAddress = new Uri(app.Urls.Single()) });
            return host;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
        }
    }
}
