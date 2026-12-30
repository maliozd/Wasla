using Microsoft.Extensions.Logging;
using Wasla.PrintBridge.Services;

namespace Wasla.PrintBridge.WebShell;

/// <summary>
/// Gives a printer that was chosen before receipts were pictures (WAS-332) the form its driver's paper asks for, once, when
/// the app starts after the update. Until then, and for a printer whose paper is not known, receipts stay text. A form the
/// user chose is never changed.
/// </summary>
internal sealed class ReceiptFormAdoption(IPrintBridgeEngine engine, Func<string, CancellationToken, Task<string?>> findForm, ILogger logger)
{
    private string? _asked;

    /// <summary>Called whenever the service's state arrives; asks each printer's driver at most once.</summary>
    public Task CheckAsync(CancellationToken ct)
    {
        var printer = NeedsForm();
        return printer is null || string.Equals(Interlocked.Exchange(ref _asked, printer), printer, StringComparison.OrdinalIgnoreCase)
            ? Task.CompletedTask
            : AdoptAsync(printer, ct);
    }

    private string? NeedsForm()
    {
        var bridge = engine.Settings.Bridge;
        return string.IsNullOrWhiteSpace(bridge.PrinterName) || bridge.ReceiptFormFor(bridge.PrinterName) is not null
            ? null
            : bridge.PrinterName.Trim();
    }

    private async Task AdoptAsync(string printer, CancellationToken ct)
    {
        try
        {
            var form = await findForm(printer, ct).ConfigureAwait(false);
            // The user may have chosen another printer or a form meanwhile.
            if (form is null || !string.Equals(NeedsForm(), printer, StringComparison.OrdinalIgnoreCase))
                return;

            var errorKey = await engine.SavePrinterAsync(printer, engine.Settings.Bridge.CutsAfterEachCopy(printer), form, ct).ConfigureAwait(false);
            logger.LogInformation("The receipt's form was taken from the printer's driver. Form={Form}, Saved={Saved}", form, errorKey is null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Asked again when the next state arrives, for example when the service was just starting.
            Interlocked.Exchange(ref _asked, null);
            logger.LogWarning("The receipt's form could not be saved. Error={Error}", ex.GetType().Name);
        }
    }
}
