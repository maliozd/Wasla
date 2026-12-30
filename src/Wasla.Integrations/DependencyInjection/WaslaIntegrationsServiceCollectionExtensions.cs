using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Wasla.Integrations.Diagnostics;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Mock;
using Wasla.Integrations.Platform.Refunds;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.Integrations.Platform.TrendyolGo;
using Wasla.Integrations.Platform.Yemeksepeti;

namespace Wasla.Integrations.DependencyInjection;

public static class WaslaIntegrationsServiceCollectionExtensions
{
    /// <summary>
    /// Registers one <see cref="IFoodPlatformClient"/> per food platform for the provider mode in
    /// <c>Platforms:ProviderMode</c>, read by <see cref="ProviderModeResolver"/>: a missing or invalid value throws.
    /// <list type="bullet">
    /// <item>Mock: the two mock clients, the Yemeksepeti and Trendyol GO mock branch clients
    /// (<see cref="IPlatformStoreClient"/>), the Trendyol GO mock menu client (<see cref="IPlatformMenuClient"/>) and the
    /// Trendyol GO mock refund client (<see cref="IPlatformRefundClient"/>, WAS-379). No real client, provider HTTP client or Trendyol GO rate limiter is registered, so no provider host is called.</item>
    /// <item>Real: the Yemeksepeti and Trendyol GO clients, each with its own named <see cref="HttpClient"/>
    /// (<see cref="ProviderHttpClientRegistration"/>), one Trendyol GO package rate limiter for the process, the
    /// Trendyol GO store and menu request path with its own limiter per endpoint family, and the Trendyol GO branch and
    /// menu clients (<see cref="IPlatformStoreClient"/>, WAS-270; <see cref="IPlatformMenuClient"/>, WAS-271) and refund
    /// client (<see cref="IPlatformRefundClient"/>, WAS-379: reads only), which send through that path. The Yemeksepeti branch client (WAS-334) is not registered: Delivery Hero has not yet allowed
    /// availability calls (WAS-333), so Real mode offers no Yemeksepeti branch capability and sends it no store request.</item>
    /// </list>
    /// The options bind <c>Platform:TrendyolGo</c> and <c>Platform:Yemeksepeti</c>. <see cref="TimeProvider.System"/> and
    /// the Trendyol GO API router (<see cref="TrendyolGoDeploymentApiRouter"/>) are added only when the host has not
    /// registered its own. The host supplies each connection's credentials with every call
    /// (<see cref="ProviderConnectionContext"/>); the library stores none.
    /// </summary>
    public static IServiceCollection AddWaslaIntegrations(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(TimeProvider.System);
        services.Configure<TrendyolGoOptions>(configuration.GetSection(TrendyolGoOptions.SectionName));
        services.Configure<YemeksepetiOptions>(configuration.GetSection(YemeksepetiOptions.SectionName));
        services.TryAddSingleton<ITrendyolGoApiRouter, TrendyolGoDeploymentApiRouter>();
        // The provider capture's writer exists in both modes, so its users (the provider clients and the Api's webhook
        // capture) need no mode check. Its options are bound only in Real mode below: in Mock mode the folder stays empty
        // and nothing is written.
        services.TryAddSingleton<ProviderCaptureFileWriter>();

        var providerMode = ProviderModeResolver.Resolve(configuration);

        if (providerMode.IsMock)
        {
            // Mock mode: both platforms use mock clients. No real provider HTTP calls.
            services.AddSingleton<IFoodPlatformClient, MockYemeksepetiFoodPlatformClient>();
            services.AddSingleton<IFoodPlatformClient, MockTrendyolYemekFoodPlatformClient>();

            // Branch management (WAS-266, WAS-334) covers Yemeksepeti and Trendyol GO, menu management Trendyol GO only.
            // Singletons: each keeps its state in memory for the process.
            services.AddSingleton<IPlatformStoreClient, MockYemeksepetiStoreClient>();
            services.AddSingleton<IPlatformStoreClient, MockTrendyolYemekStoreClient>();
            // One instance is the menu client and the price client (WAS-295), so a menu read shows a written price.
            services.AddSingleton<MockTrendyolYemekMenuClient>();
            services.AddSingleton<IPlatformMenuClient>(sp => sp.GetRequiredService<MockTrendyolYemekMenuClient>());
            services.AddSingleton<IPlatformProductPriceClient>(sp => sp.GetRequiredService<MockTrendyolYemekMenuClient>());
            services.AddSingleton<IPlatformRefundClient, MockTrendyolYemekRefundClient>();
        }
        else
        {
            // Real mode:
            //   Yemeksepeti → real YemeksepetiFoodPlatformClient (Delivery Hero POS Integration Middleware, Direct flow:
            //                 middleware login + status updates; orders arrive at the plugin endpoints in Wasla.Api)
            //   TrendyolYemek → real TrendyolGoFoodPlatformClient (Basic auth + Trendyol GO API)
            // Each real provider has its own named HttpClient (see ProviderHttpClientRegistration). The provider capture
            // is bound only here, so Mock mode never writes a file.
            services.AddOptions<ProviderExchangeCaptureOptions>()
                .Bind(configuration.GetSection(ProviderExchangeCaptureOptions.SectionName))
                .Validate(
                    static options => ProviderExchangeCaptureOptions.Problem(options) is null,
                    $"ProviderCapture:RetentionDays must be from 1 to {ProviderExchangeCaptureOptions.MaximumRetentionDays}, and ProviderCapture:Directory a valid path.")
                .ValidateOnStart();
            services.AddOptions<YemeksepetiOptions>()
                .Validate(
                    static options => YemeksepetiOptions.IsValidCallbackBaseUrl(options.CallbackBaseUrl),
                    "Platform:Yemeksepeti:CallbackBaseUrl must be empty or an https origin without a path, query or user info.")
                .ValidateOnStart();
            services.AddProviderHttpClient(YemeksepetiFoodPlatformClient.YemeksepetiHttpClientName, (sp, client) =>
            {
                var opts = sp.GetRequiredService<IOptions<YemeksepetiOptions>>().Value;
                client.BaseAddress = new Uri(opts.BaseUrl);
                client.Timeout = opts.RequestTimeout;
            });
            // One instance is the order client and the source of the middleware token for the branch client (WAS-334), so
            // both use the same credentials path and token cache.
            services.AddSingleton<YemeksepetiFoodPlatformClient>();
            services.AddSingleton<IFoodPlatformClient>(sp => sp.GetRequiredService<YemeksepetiFoodPlatformClient>());
            // The Yemeksepeti branch client (YemeksepetiStoreClient, WAS-334) stays unregistered until Delivery Hero allows
            // availability calls and the owner approves the first real read, close and reopen (WAS-333). Registering it
            // here as an IPlatformStoreClient singleton is all it takes; until then no Yemeksepeti store request is sent.

            // One limiter per process: every Trendyol GO client instance (typed clients are transient) and every
            // tenant share its request budget.
            services.AddSingleton<TrendyolRequestRateLimiter>();
            services.AddProviderHttpClient(TrendyolGoFoodPlatformClient.TrendyolGoHttpClientName, (sp, client) =>
            {
                var opts = sp.GetRequiredService<IOptions<TrendyolGoOptions>>().Value;
                client.BaseAddress = new Uri(opts.BaseUrl);
                client.Timeout = opts.RequestTimeout;
            }).AddTypedClient<IFoodPlatformClient, TrendyolGoFoodPlatformClient>();

            // Store and menu requests (WAS-266) go through the same named client and API router, with their own limiter
            // per endpoint family inside this singleton, apart from the package limiter above. A platform offers branch
            // or menu management in Real mode only when its client is registered here: the Trendyol GO branch client
            // (WAS-270) and menu client (WAS-271).
            services.AddSingleton<TrendyolGoStoreMenuTransport>();
            services.AddSingleton<IPlatformStoreClient, TrendyolGoStoreClient>();
            services.AddSingleton<IPlatformMenuClient, TrendyolGoMenuClient>();
            // One product's price on the connection's own branch (WAS-295), on the same /product/meal limiter.
            services.AddSingleton<IPlatformProductPriceClient, TrendyolGoPriceClient>();
            // Refund requests (WAS-379), on a limiter of their own. Only reading is written.
            services.AddSingleton<IPlatformRefundClient, TrendyolGoRefundClient>();
        }

        return services;
    }
}
