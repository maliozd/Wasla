using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The test shop's stage API routing fails closed: a provider API override that is anything but exactly the stage API for
/// one fully identified connection stops the host. Settings the webhook pilot's own receiver left in a server's file
/// (WAS-175) are not read any more, so they neither stop a host nor switch anything on.
/// </summary>
public sealed class TrendyolGoMealWebhookPilotOptionsTests
{
    private static Dictionary<string, string?> Complete() => new()
    {
        ["TrendyolGoMealWebhookPilot:PlatformConnectionId"] = Guid.NewGuid().ToString(),
        ["TrendyolGoMealWebhookPilot:SellerId"] = "107385",
        ["TrendyolGoMealWebhookPilot:StoreId"] = "1331",
        ["TrendyolGoMealWebhookPilot:ProviderApiBaseUrl"] = "https://stageapi.tgoapis.com",
        ["Platform:TrendyolGo:BaseUrl"] = "https://api.tgoapis.com"
    };

    private static Dictionary<string, string?> WithTheOldLines()
    {
        var values = Complete();
        values["TrendyolGoMealWebhookPilot:Enabled"] = "true";
        values["TrendyolGoMealWebhookPilot:TenantId"] = Guid.NewGuid().ToString();
        values["TrendyolGoMealWebhookPilot:HeaderName"] = "X-Wasla-Webhook-Key";
        values["TrendyolGoMealWebhookPilot:SecretSha256"] = new string('a', 64);
        values["TrendyolGoMealWebhookPilot:MaxBodyBytes"] = "262144";
        values["TrendyolGoMealWebhookPilot:ReceiverBaseUrl"] = "https://api.wasla.example/webhooks/trendyol-go/meal";
        return values;
    }

    /// <summary>As every host resolves them: Web registers only AddWaslaInfrastructure and calls Trendyol GO too.</summary>
    private static ServiceProvider Host(Dictionary<string, string?> values)
    {
        values["Platforms:ProviderMode"] = "Real";
        values["ConnectionStrings:CentralDb"] = "Server=unused;Database=unused";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWaslaInfrastructure(configuration);
        services.AddTrendyolGoMealWebhook(configuration);
        services.AddTrendyolGoMealWebhookWorker(configuration);
        return services.BuildServiceProvider();
    }

    private static TrendyolGoMealWebhookPilotOptions Resolve(Dictionary<string, string?> values) =>
        Host(values).GetRequiredService<IOptions<TrendyolGoMealWebhookPilotOptions>>().Value;

    [Fact]
    public void NotConfigured_RoutesNothing()
    {
        Assert.Null(Resolve([]).ProviderApiBaseUrl);
    }

    [Fact]
    public void CompleteStageConfiguration_IsAccepted_BesideTheProductionApi()
    {
        Assert.Equal("https://stageapi.tgoapis.com", Resolve(Complete()).ProviderApiBaseUrl);
    }

    /// <summary>
    /// The settings file of a server that ran the pilot, as it is when the release arrives: every host starts, the routing
    /// holds, and no webhook is received or processed until the new setting is there.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheOldPilotsLines_StopNoHost_AndSwitchNothingOn(bool newSettingToo)
    {
        var values = WithTheOldLines();
        if (newSettingToo)
        {
            values["TrendyolGoMealWebhook:Enabled"] = "true";
            values["TrendyolGoMealWebhook:SecretSha256:0"] = new string('a', 64);
        }

        using var host = Host(values);

        // What a host checks at its start (ValidateOnStart).
        host.GetRequiredService<IStartupValidator>().Validate();
        Assert.Equal("https://stageapi.tgoapis.com", host.GetRequiredService<IOptions<TrendyolGoMealWebhookPilotOptions>>().Value.ProviderApiBaseUrl);
        Assert.Equal(newSettingToo, host.GetRequiredService<IOptions<TrendyolGoMealWebhookOptions>>().Value.Enabled);
    }

    [Theory]
    [InlineData("TrendyolGoMealWebhookPilot:PlatformConnectionId", null, "PlatformConnectionId")]
    [InlineData("TrendyolGoMealWebhookPilot:SellerId", null, "SellerId")]
    [InlineData("TrendyolGoMealWebhookPilot:SellerId", "107385,107386", "SellerId")]
    [InlineData("TrendyolGoMealWebhookPilot:StoreId", "13a1", "StoreId")]
    [InlineData("TrendyolGoMealWebhookPilot:StoreId", "", "StoreId")]
    [InlineData("TrendyolGoMealWebhookPilot:ProviderApiBaseUrl", " ", "ProviderApiBaseUrl")]
    [InlineData("TrendyolGoMealWebhookPilot:ProviderApiBaseUrl", "https://api.tgoapis.com", "stageapi.tgoapis.com")]
    [InlineData("TrendyolGoMealWebhookPilot:ProviderApiBaseUrl", "https://stageapi.tgoapis.com.evil.example", "ProviderApiBaseUrl")]
    [InlineData("TrendyolGoMealWebhookPilot:ProviderApiBaseUrl", "http://stageapi.tgoapis.com", "stageapi.tgoapis.com")]
    [InlineData("TrendyolGoMealWebhookPilot:ProviderApiBaseUrl", "https://stageapi.tgoapis.com/other", "stageapi.tgoapis.com")]
    [InlineData("TrendyolGoMealWebhookPilot:ProviderApiBaseUrl", "https://stageapi.tgoapis.com?x=1", "stageapi.tgoapis.com")]
    [InlineData("TrendyolGoMealWebhookPilot:ProviderApiBaseUrl", "https://stageapi.tgoapis.com#x", "stageapi.tgoapis.com")]
    [InlineData("TrendyolGoMealWebhookPilot:ProviderApiBaseUrl", "https://u:p@stageapi.tgoapis.com", "stageapi.tgoapis.com")]
    [InlineData("TrendyolGoMealWebhookPilot:ProviderApiBaseUrl", "https://stageapi.tgoapis.com:8443", "stageapi.tgoapis.com")]
    public void AnOverrideThatIsNotExactlyStageForOneConnection_IsRefused(string key, string? value, string named)
    {
        var values = Complete();
        if (value is null)
            values.Remove(key);
        else
            values[key] = value;

        var error = Assert.Throws<OptionsValidationException>(() => Resolve(values));

        Assert.Contains(named, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NoCommittedSettingsFile_SwitchesTheWebhookOn_OrRoutesAConnection()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Wasla.sln")))
            root = root.Parent;
        Assert.NotNull(root);

        var files = Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "appsettings*.json", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            var configuration = new ConfigurationBuilder().AddJsonFile(file).Build();
            Assert.False(configuration.GetSection(TrendyolGoMealWebhookOptions.SectionName).Exists(), $"{file} configures the webhook.");
            Assert.False(configuration.GetSection(TrendyolGoMealWebhookPilotOptions.SectionName).Exists(), $"{file} configures the stage routing.");
        }
    }
}
