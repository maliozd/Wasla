using System.Globalization;
using Wasla.Application.Printing;

namespace Wasla.Web.Localization;

internal static class SupportedCultures
{
    public const string Turkish = "tr-TR";
    public const string English = "en-US";
    public const string Arabic = "ar-SA";
    public const string Russian = "ru-RU";

    public static readonly string Default = Turkish;

    public static readonly IReadOnlyList<string> All = new[]
    {
        Turkish,
        English,
        Arabic,
        Russian
    };

    /// <summary>
    /// The request cultures. Every language uses the Gregorian calendar: ar-SA keeps its language and right-to-left
    /// layout but not its default Umm al-Qura calendar, so dates mean the same day on every page and in every language.
    /// It also writes numbers with Latin digits and separators (<see cref="LatinNumbers"/>).
    /// </summary>
    public static readonly IReadOnlyList<CultureInfo> AllCultureInfos =
        All.Select(c => LatinNumbers.For(GregorianCulture.For(new CultureInfo(c)))).ToList();

    public static bool IsSupported(string? culture) =>
        !string.IsNullOrWhiteSpace(culture) &&
        All.Contains(culture.Trim(), StringComparer.OrdinalIgnoreCase);

    public static string NormalizeOrDefault(string? culture) =>
        IsSupported(culture) ? culture!.Trim() : Default;

    /// <summary>The supported culture's own spelling (tr-TR) for <paramref name="culture"/>, or null when it is not supported.</summary>
    public static string? NormalizeOrNull(string? culture) =>
        IsSupported(culture) ? All.First(c => string.Equals(c, culture!.Trim(), StringComparison.OrdinalIgnoreCase)) : null;
}

