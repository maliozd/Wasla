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
    /// The size in percent of Normal. 58 mm paper grows less, because a line of it holds only two thirds of the letters
    /// (owner's choice from printed-size drawings, 2026-12-31).
    /// </summary>
    public static int Percent(string? size, bool isNarrowPaper) => Normalize(size) switch
    {
        ExtraSmall => 77,
        Small => 88,
        Large => isNarrowPaper ? 110 : 115,
        ExtraLarge => isNarrowPaper ? 120 : 130,
        _ => 100
    };
}
