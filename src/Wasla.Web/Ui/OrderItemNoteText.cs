using System.Text.RegularExpressions;

namespace Wasla.Web.Ui;

/// <summary>
/// What a customer wrote about one product, as the screens write it behind the product's name: "Tavuk Dürüm – Soğan
/// olmasın" (<c>_OrderItemTitle.cshtml</c>). orders-item-note.js has the same rules for the cards of the Live Screen.
/// </summary>
public static partial class OrderItemNoteText
{
    /// <summary>
    /// The note, or null when it says nothing. Several line breaks count as one, and a dash the customer began with is left
    /// out, because one already stands before the note. "-1" keeps its sign.
    /// </summary>
    public static string? Shown(string? note) =>
        string.IsNullOrWhiteSpace(note) ? null : FirstDashes().Replace(LineBreaks().Replace(note.Trim(), "\n"), "");

    [GeneratedRegex(@"\s*[\r\n]\s*")]
    private static partial Regex LineBreaks();

    [GeneratedRegex(@"^(?:[-\u2010-\u2015\u2212]\s*)+(?=[^\s\d])")]
    private static partial Regex FirstDashes();
}
