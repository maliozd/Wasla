using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Platform;
using Wasla.Application.Abstractions.Security;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Infrastructure.Diagnostics;
using Wasla.Integrations.Diagnostics;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Platform.TrendyolGo;
using Wasla.Integrations.Platform.Yemeksepeti;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The temporary provider exchange capture: from the production Real-mode registration against a fake provider on
/// 127.0.0.1, each exchange becomes one JSON file with its bodies, and no credential, header value or token reaches a
/// file. Every value is synthetic.
/// </summary>
public sealed class ProviderExchangeCaptureTests : IDisposable
{
    private const string TrendyolApiKey = "canary-tgo-api-key-91d2";
    private const string TrendyolApiSecret = "canary-tgo-api-secret-3f7a";
    private const string ExecutorUser = "canary-executor-c41e@wasla.test";
    private const string YemeksepetiUsername = "canary-ys-username-6b20";
    private const string YemeksepetiPassword = "canary-ys-password-e8d5";
    private const string YemeksepetiAccessToken = "canary-ys-access-token-27aa";

    private static readonly OrderFetchWindow Window = new(DateTime.UtcNow.AddMinutes(-30), DateTime.UtcNow);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "wasla-capture-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task EachExchange_BecomesOneFile_WithItsBodies_AndNoCredentialHeaderOrToken()
    {
        await using var origin = await LoopbackProviderOrigin.StartAsync();
        origin.AccessToken = YemeksepetiAccessToken;
        origin.AnswerAsMiddleware();
        await using var services = Services(origin.BaseAddress, _folder, DateTimeOffset.UtcNow.AddHours(1));

        await using (var scope = services.CreateAsyncScope())
        {
            var clients = scope.ServiceProvider.GetServices<IFoodPlatformClient>().ToArray();
            await clients.OfType<TrendyolGoFoodPlatformClient>().Single()
                .FetchOrdersAsync(Trendyol().AsProviderContext(), Window, CancellationToken.None);
            await clients.OfType<YemeksepetiFoodPlatformClient>().Single()
                .AcceptOrderAsync(Yemeksepeti().AsProviderContext(), YemeksepetiTestOrders.Order(origin.BaseAddress), 0, CancellationToken.None);
        }

        // The requests really carried the credentials, so their absence from the files means something.
        Assert.Contains(origin.Requests, r => r.Path == YemeksepetiTestOrders.LoginPath && r.Body.Contains(YemeksepetiPassword, StringComparison.Ordinal));
        Assert.Contains(origin.Requests, r => r.Header("Authorization") == $"Bearer {YemeksepetiAccessToken}");

        var files = Directory.GetFiles(_folder, "*.json");
        Assert.Equal(origin.Requests.Count, files.Length);
        var records = files.Select(f => (Text: File.ReadAllText(f), Json: JsonDocument.Parse(File.ReadAllText(f)).RootElement)).ToArray();

        var login = records.Single(r => r.Json.GetProperty("url").GetString()!.EndsWith(YemeksepetiTestOrders.LoginPath, StringComparison.Ordinal));
        Assert.Equal("[not captured: form request]", login.Json.GetProperty("requestBody").GetString());
        Assert.Equal("[redacted]", login.Json.GetProperty("responseBody").GetProperty("access_token").GetString());
        Assert.Equal(200, login.Json.GetProperty("status").GetInt32());

        var accept = records.Single(r => r.Json.GetProperty("url").GetString()!.Contains("/v2/order/status/", StringComparison.Ordinal));
        Assert.Equal("Yemeksepeti", accept.Json.GetProperty("client").GetString());
        Assert.Equal("POST", accept.Json.GetProperty("method").GetString());
        Assert.StartsWith("https://", accept.Json.GetProperty("url").GetString());
        Assert.Equal("order_accepted", accept.Json.GetProperty("requestBody").GetProperty("status").GetString());
        Assert.Equal("Order status successfully changed.", accept.Json.GetProperty("responseBody").GetProperty("message").GetString());

        Assert.Contains(records, r => r.Json.GetProperty("client").GetString() == TrendyolGoFoodPlatformClient.TrendyolGoHttpClientName
                                      && r.Json.GetProperty("method").GetString() == "GET");

        var canaries = new[]
        {
            TrendyolApiKey, TrendyolApiSecret, Convert.ToBase64String(Encoding.UTF8.GetBytes($"{TrendyolApiKey}:{TrendyolApiSecret}")),
            ExecutorUser, YemeksepetiUsername, YemeksepetiPassword, YemeksepetiAccessToken, "Authorization", "Set-Cookie"
        };
        var leaks = records.SelectMany(r => canaries.Where(c => r.Text.Contains(c, StringComparison.OrdinalIgnoreCase))).ToArray();
        Assert.True(leaks.Length == 0, "Capture files contain: " + string.Join(", ", leaks));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, -1)]
    public async Task WithoutAFolder_OrAfterUntil_NothingIsWritten(bool withFolder, int hours)
    {
        await using var origin = await LoopbackProviderOrigin.StartAsync();
        origin.AnswerAsMiddleware();
        // A past Until is valid: the capture has simply ended.
        await using var services = Services(origin.BaseAddress, withFolder ? _folder : null, DateTimeOffset.UtcNow.AddHours(hours));

        await using (var scope = services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetServices<IFoodPlatformClient>().OfType<YemeksepetiFoodPlatformClient>().Single()
                .AcceptOrderAsync(Yemeksepeti().AsProviderContext(), YemeksepetiTestOrders.Order(origin.BaseAddress), 0, CancellationToken.None);
        }

        Assert.Equal(2, origin.Requests.Count);
        Assert.False(Directory.Exists(_folder));
    }

    [Fact]
    public async Task AFileThatCannotBeWritten_ChangesNothingForTheExchange()
    {
        await using var origin = await LoopbackProviderOrigin.StartAsync();
        origin.AnswerAsMiddleware();
        Directory.CreateDirectory(_folder);
        var blocker = Path.Combine(_folder, "not-a-folder");
        await File.WriteAllTextAsync(blocker, "x");
        await using var services = Services(origin.BaseAddress, blocker, DateTimeOffset.UtcNow.AddHours(1));

        await using (var scope = services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetServices<IFoodPlatformClient>().OfType<YemeksepetiFoodPlatformClient>().Single()
                .AcceptOrderAsync(Yemeksepeti().AsProviderContext(), YemeksepetiTestOrders.Order(origin.BaseAddress), 0, CancellationToken.None);
        }

        Assert.Equal(2, origin.Requests.Count);
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Theory]
    [InlineData("Real", "capture", null, false)]
    [InlineData("Real", "capture", 32 * 24, false)]
    [InlineData("Real", "capture", 24, true)]
    [InlineData("Real", null, null, true)]
    [InlineData("Mock", "capture", null, true)]
    public void TheSettings_AreCheckedAtStartup_InRealModeOnly(string mode, string? folder, int? hoursAhead, bool valid)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWaslaInfrastructure(Configuration(mode, new Uri("https://provider.example/"), folder, hoursAhead is { } h ? DateTimeOffset.UtcNow.AddHours(h) : null));
        using var provider = services.BuildServiceProvider();

        var failure = Record.Exception(() => provider.GetService<IStartupValidator>()?.Validate());

        if (valid)
            Assert.Null(failure);
        else
            Assert.Contains("ProviderCapture", Assert.IsType<OptionsValidationException>(failure).Message, StringComparison.Ordinal);
    }

    private static ServiceProvider Services(Uri baseAddress, string? folder, DateTimeOffset until)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.ClearProviders());
        services.AddWaslaInfrastructure(Configuration("Real", baseAddress, folder, until));
        services.AddSingleton<ISecretManager, PassthroughSecrets>();
        services.AddYemeksepetiLoopbackCallbacks();
        return services.BuildServiceProvider();
    }

    private static IConfiguration Configuration(string mode, Uri baseAddress, string? folder, DateTimeOffset? until) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Platforms:ProviderMode"] = mode,
                ["ConnectionStrings:CentralDb"] = "Server=unused;Database=unused",
                ["Platform:TrendyolGo:BaseUrl"] = baseAddress.AbsoluteUri,
                ["Platform:Yemeksepeti:BaseUrl"] = baseAddress.AbsoluteUri,
                ["Platform:Yemeksepeti:TokenPath"] = YemeksepetiTestOrders.LoginPath,
                ["ProviderCapture:Directory"] = folder,
                ["ProviderCapture:Until"] = until?.ToString("O")
            })
            .Build();

    // PassthroughSecrets returns the stored value as the decrypted one, so these fields hold the canaries.
    private static PlatformConnection Trendyol() => new()
    {
        Id = Guid.NewGuid(),
        Platform = FoodPlatform.TrendyolYemek,
        SupplierId = "supplier-capture",
        EncryptedApiKey = TrendyolApiKey,
        EncryptedApiSecret = TrendyolApiSecret,
        ExecutorEmail = ExecutorUser,
        IsActive = true,
        SyncIntervalSeconds = 0
    };

    private static PlatformConnection Yemeksepeti() => new()
    {
        Id = Guid.NewGuid(),
        Platform = FoodPlatform.Yemeksepeti,
        StoreId = "remote-capture",
        EncryptedApiKey = YemeksepetiUsername,
        EncryptedApiSecret = YemeksepetiPassword,
        IsActive = true,
        SyncIntervalSeconds = 0
    };
}
