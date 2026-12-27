using Microsoft.AspNetCore.Mvc;

namespace Wasla.Web.StatusPages;

public static class StatusPageExtensions
{
    public static IServiceCollection AddWaslaStatusPages(this IServiceCollection services)
    {
        services.AddSingleton<StatusPageScenePicker>(_ => new StatusPageScenePicker());
        services.Configure<MvcOptions>(options => options.Filters.Add<RejectedFormFilter>());
        return services;
    }

    /// <summary>
    /// After request localization, so the page has the visitor's language, and before tenant resolution, so a 404
    /// answered there gets the page too.
    /// </summary>
    public static IApplicationBuilder UseWaslaStatusPages(this IApplicationBuilder app) =>
        app.UseMiddleware<StatusPageMiddleware>();
}
