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
/// The provider capture, outgoing half: from the production Real-mode registration against a fake provider on
/// 127.0.0.1, each exchange becomes one JSON file with its bodies in today's UTC folder, and no credential, header value
/// or token reaches a file. Every value is synthetic.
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
        await using var services = Services(origin.BaseAddress, _folder);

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

        var files = Directory.GetFiles(_folder, "*.json", SearchOption.AllDirectories);
        Assert.Equal(origin.Requests.Count, files.Length);
        // One folder per UTC day; a test that runs across midnight may also use the next day's folder.
        Assert.All(files, f => Assert.Matches(@"^\d{4}-\d{2}-\d{2}$", Path.GetFileName(Path.GetDirectoryName(f))));
        var records = files.Select(f => (Text: File.ReadAllText(f), Json: JsonDocument.Parse(File.ReadAllText(f)).RootElement)).ToArray();

        var login = records.Single(r => r.Json.GetProperty("url").GetString()!.EndsWith(YemeksepetiTestOrders.LoginPath, StringComparison.Ordinal));
        Assert.Equal("[not captured: form request]", login.Json.GetProperty("requestBody").GetString());
        Assert.Equal("[redacted]", login.Json.GetProperty("responseBody").GetProperty("access_token").GetString());
        Assert.Equal(200, login.Json.GetProperty("status").GetInt32());

        var accept = records.Single(r => r.Json.GetProperty("url").GetString()!.Contains("/v2/order/status/", StringComparison.Ordinal));
        Assert.Equal("Yemeksepeti", accept.Json.GetProperty("client").GetString());
        Assert.Equal("outgoing", accept.Json.GetProperty("direction").GetString());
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

    [Fact]
    public async Task WithoutAFolder_NothingIsWritten()
    {
        await using var origin = await LoopbackProviderOrigin.StartAsync();
        origin.AnswerAsMiddleware();
        await using var services = Services(origin.BaseAddress, folder: null);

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
        await using var services = Services(origin.BaseAddress, blocker);

        await using (var scope = services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetServices<IFoodPlatformClient>().OfType<YemeksepetiFoodPlatformClient>().Single()
                .AcceptOrderAsync(Yemeksepeti().AsProviderContext(), YemeksepetiTestOrders.Order(origin.BaseAddress), 0, CancellationToken.None);
        }

        Assert.Equal(2, origin.Requests.Count);
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Theory]
    [InlineData("Real", "capture", null, true)]
    [InlineData("Real", "capture", 30, true)]
    [InlineData("Real", "capture", 1, true)]
    [InlineData("Real", "capture", 0, false)]
    [InlineData("Real", "capture", 31, false)]
    [InlineData("Real", null, null, true)]
    [InlineData("Mock", "capture", 31, true)]
    public void TheSettings_AreCheckedAtStartup_InRealModeOnly(string mode, string? folder, int? retentionDays, bool valid)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWaslaInfrastructure(Configuration(mode, new Uri("https://provider.example/"), folder, retentionDays));
        using var provider = services.BuildServiceProvider();

        var failure = Record.Exception(() => provider.GetService<IStartupValidator>()?.Validate());

        if (valid)
            Assert.Null(failure);
        else
            Assert.Contains("ProviderCapture", Assert.IsType<OptionsValidationException>(failure).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutRetentionDays_FilesAreKeptForThirtyDays()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWaslaInfrastructure(Configuration("Real", new Uri("https://provider.example/"), "capture", retentionDays: null));
        using var provider = services.BuildServiceProvider();

        Assert.Equal(30, provider.GetRequiredService<IOptions<ProviderExchangeCaptureOptions>>().Value.RetentionDays);
    }

    private static ServiceProvider Services(Uri baseAddress, string? folder)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.ClearProviders());
        services.AddWaslaInfrastructure(Configuration("Real", baseAddress, folder, retentionDays: null));
        services.AddSingleton<ISecretManager, PassthroughSecrets>();
        services.AddYemeksepetiLoopbackCallbacks();
        return services.BuildServiceProvider();
    }

    // A null argument leaves the setting out. A null value is not the same: since .NET 10 it replaces the default.
    private static IConfiguration Configuration(string mode, Uri baseAddress, string? folder, int? retentionDays)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Platforms:ProviderMode"] = mode,
            ["ConnectionStrings:CentralDb"] = "Server=unused;Database=unused",
            ["Platform:TrendyolGo:BaseUrl"] = baseAddress.AbsoluteUri,
            ["Platform:Yemeksepeti:BaseUrl"] = baseAddress.AbsoluteUri,
            ["Platform:Yemeksepeti:TokenPath"] = YemeksepetiTestOrders.LoginPath
        };
        if (folder is not null)
            settings["ProviderCapture:Directory"] = folder;
        if (retentionDays is { } days)
            settings["ProviderCapture:RetentionDays"] = days.ToString(System.Globalization.CultureInfo.InvariantCulture);

        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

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
