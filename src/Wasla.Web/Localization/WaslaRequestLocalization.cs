using Microsoft.AspNetCore.Localization;

namespace Wasla.Web.Localization;

/// <summary>The request localization of the Web application, shared by Program.cs and the in-process test hosts.</summary>
public static class WaslaRequestLocalization
{
    public static void Configure(RequestLocalizationOptions options)
    {
        var supported = SupportedCultures.AllCultureInfos;

        options.DefaultRequestCulture = new RequestCulture(SupportedCultures.Default);
        options.SupportedCultures = supported.ToList();
        options.SupportedUICultures = supported.ToList();

        // The language cookie (a choice made on the page, or carried to the panel by the pilot welcome link), else
        // Turkish. The browser's language is not used: every page opens in Turkish until the visitor picks another.
        options.RequestCultureProviders = new List<IRequestCultureProvider>
        {
            new CookieRequestCultureProvider()
        };
    }
}
