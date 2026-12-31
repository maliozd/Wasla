using Wasla.PrintBridge.Printing.Imaging;

namespace Wasla.PrintBridge.Options;

/// <summary>
/// How receipts go to a printer (WAS-332): as a picture for its paper, or as plain text for a printer that cannot print
/// pictures. The values are what the settings file, the pipe and the app's page carry.
/// </summary>
public static class ReceiptForms
{
    public const string Mm80 = "80mm";
    public const string Mm58 = "58mm";
    public const string Text = "text";

    public static readonly IReadOnlyList<string> All = [Mm80, Mm58, Text];

    public static bool IsKnown(string? form) => form is not null && All.Contains(form, StringComparer.Ordinal);

    /// <summary>The paper a picture is drawn for; null when the receipt is printed as text.</summary>
    public static ReceiptPaper? PaperOf(string? form) => form switch
    {
        Mm80 => ReceiptPaper.Mm80,
        Mm58 => ReceiptPaper.Mm58,
        _ => null
    };
}

/// <summary>How receipts go to one Windows printer queue.</summary>
/// <param name="Form">One of <see cref="ReceiptForms"/>.</param>
public sealed record PrinterReceiptForm(string PrinterName, string Form);
