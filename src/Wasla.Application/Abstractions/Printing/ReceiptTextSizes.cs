namespace Wasla.Application.Abstractions.Printing;

/// <summary>
/// How large the letters of the receipt are that Print Bridge draws: the restaurant's choice in its receipt settings, sent
/// to Print Bridge in every payload. A text receipt has only the printer's own letters and does not follow it.
/// </summary>
public static class ReceiptTextSizes
{
    public const string ExtraSmall = "extraSmall";
    public const string Small = "small";
    public const string Normal = "normal";
    public const string Large = "large";
    public const string ExtraLarge = "extraLarge";

    public static readonly IReadOnlyList<string> All = [ExtraSmall, Small, Normal, Large, ExtraLarge];

    public static bool IsKnown(string? value) => All.Contains(value, StringComparer.Ordinal);

    /// <summary>A size this version does not know, or none, is Normal: the receipt has to come out in any case.</summary>
    public static string Normalize(string? value) => IsKnown(value) ? value! : Normal;

    /// <summary>
    /// The size in percent of the measures <c>ReceiptImageRenderer</c> names, whose normal text is 31 dots: 24, 26, 29, 32 and
    /// 36 dots on 80 mm paper. 58 mm paper grows less, because a line of it holds only two thirds of the letters: 31 and 34 at
    /// the end. The owner chose them on 2026-12-31, after larger ones had been printed. Below 24 dots strokes become one dot thin.
    /// </summary>
    public static int Percent(string? size, bool isNarrowPaper) => Normalize(size) switch
    {
        ExtraSmall => 77,
        Small => 84,
        Large => isNarrowPaper ? 100 : 103,
        ExtraLarge => isNarrowPaper ? 110 : 115,
        _ => 94
    };
}
