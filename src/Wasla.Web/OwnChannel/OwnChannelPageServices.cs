using Wasla.Web.Ui;

namespace Wasla.Web.OwnChannel;

public static class OwnChannelPageServices
{
    /// <summary>What the setup page, its preview and the "your page is closed" notices read with (WAS-410).</summary>
    public static IServiceCollection AddWaslaOwnChannelPages(this IServiceCollection services)
    {
        services.AddScoped<OwnChannelSetupPage>();
        services.AddScoped<OwnChannelPreviewPage>();
        services.AddScoped<OwnChannelStoppedReader>();
        return services;
    }
}
