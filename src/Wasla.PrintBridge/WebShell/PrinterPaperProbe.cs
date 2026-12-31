using System.Drawing.Printing;
using Wasla.PrintBridge.Options;

namespace Wasla.PrintBridge.WebShell;

/// <summary>
/// What a printer's driver says about its paper (WAS-332), so a restaurant does not have to choose between 80 and 58 mm.
/// Asking loads the driver into the asking process, so this app does it and never the service: a driver that crashes must
/// not take printing down with it.
/// </summary>
internal static class PrinterPaperProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>One of <see cref="ReceiptForms"/> for a receipt printer of a known paper; null for every other printer, and when the driver does not answer.</summary>
    public static async Task<string?> FindFormAsync(string printerName, CancellationToken ct)
    {
        try
        {
            return await Task.Run(() => Find(printerName), ct).WaitAsync(Timeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidPrinterException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// A picture is 576 or 384 dots wide for a print head of 8 dots to a millimetre (203 dpi). Another resolution or width,
    /// as of an office printer or Windows' text-only driver, says nothing about receipts.
    /// </summary>
    internal static string? FormFor(double printableMillimetres, int dotsPerInch) =>
        dotsPerInch is < 200 or > 206
            ? null
            : printableMillimetres switch
            {
                >= 71.5 and <= 82 => ReceiptForms.Mm80,
                >= 47.5 and <= 60 => ReceiptForms.Mm58,
                _ => null
            };

    private static string? Find(string printerName)
    {
        var page = new PrinterSettings { PrinterName = printerName }.DefaultPageSettings;
        return FormFor(page.PrintableArea.Width * 0.254, page.PrinterResolution.X);
    }
}
