using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Wasla.Web.Localization;

namespace Wasla.UnitTests.Web;

/// <summary>The culture a Wasla Web page is written in: the application's own, not the one .NET has under that name.</summary>
internal static class PageCulture
{
    private static readonly IReadOnlyList<CultureInfo> All = Configured();

    public static CultureInfo Of(string name) => All.Single(c => c.Name == name);

    private static IReadOnlyList<CultureInfo> Configured()
    {
        var options = new RequestLocalizationOptions();
        WaslaRequestLocalization.Configure(options);
        return options.SupportedCultures!.ToList();
    }
}
