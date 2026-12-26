using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Printing;
using Wasla.PrintBridge.Localization;
using Wasla.PrintBridge.Services;

namespace Wasla.PrintBridge.WebShell;

/// <summary>The restaurant's receipt settings as the page shows and sends them (WAS-363).</summary>
/// <param name="Version">Names the settings a change starts from.</param>
/// <param name="Shown">The optional parts that are printed, of <see cref="ReceiptFieldNames.All"/>.</param>
public sealed record ShellReceiptSettings(
    string Version,
    IReadOnlyList<string> Shown,
    string Language,
    string HeaderText,
    string FooterText)
{
    public static readonly ShellReceiptSettings Empty = new(string.Empty, [], string.Empty, string.Empty, string.Empty);
}

/// <summary>Reply to <c>receiptSettings.load</c> and <c>receiptSettings.save</c>.</summary>
/// <param name="Outcome">One of <see cref="ShellReceiptSettingsOutcomes"/>.</param>
/// <param name="Message">Localized; empty when there is nothing to say.</param>
/// <param name="Settings">The current settings on the server; null only when they could not be read.</param>
/// <param name="DefaultFooters">The footer Wasla starts with in each receipt language.</param>
public sealed record ShellReceiptSettingsResult(
    string RequestId,
    string Outcome,
    string Message,
    ShellReceiptSettings? Settings,
    IReadOnlyDictionary<string, string> DefaultFooters)
{
    public static ShellReceiptSettingsResult Failed(string requestId, string message) =>
        new(requestId, ShellReceiptSettingsOutcomes.Failed, message, null, ReceiptLabelLocalizer.GetDefaultFooters());
}

public static class ShellReceiptSettingsOutcomes
{
    public const string Loaded = "loaded";
    public const string Saved = "saved";

    /// <summary>Not saved: the settings were changed somewhere else meanwhile. The reply carries the current ones.</summary>
    public const string Changed = "changed";

    public const string Failed = "failed";
}

/// <summary>
/// The page's two requests about receipts that go to the server: the content of a receipt (WAS-362) and the restaurant's
/// receipt settings (WAS-363). Nothing here is kept or logged.
/// </summary>
public sealed class ShellReceiptCommands(IPrintBridgeEngine engine, ShellHistory history, PrintBridgeLocalizer localizer)
{
    /// <summary>Null for a handle this host did not issue and for a receipt the server does not have.</summary>
    public async Task<string?> GetTextAsync(string itemRef, CancellationToken ct) =>
        history.Resolve(itemRef) is { } jobId ? await engine.GetReceiptTextAsync(jobId, ct).ConfigureAwait(true) : null;

    public async Task<ShellReceiptSettingsResult> LoadSettingsAsync(string requestId, CancellationToken ct) =>
        Result(requestId, ShellReceiptSettingsOutcomes.Loaded, string.Empty, await engine.GetReceiptSettingsAsync(ct).ConfigureAwait(true));

    public async Task<ShellReceiptSettingsResult> SaveSettingsAsync(string requestId, ShellReceiptSettings settings, CancellationToken ct)
    {
        var change = new PrintBridgeReceiptSettingsChange(
            settings.Version,
            ReceiptFieldNames.All.ToDictionary(f => f, f => settings.Shown.Contains(f, StringComparer.Ordinal), StringComparer.Ordinal),
            settings.Language,
            settings.HeaderText,
            settings.FooterText);
        var update = await engine.SaveReceiptSettingsAsync(change, ct).ConfigureAwait(true);
        return update.Saved
            ? Result(requestId, ShellReceiptSettingsOutcomes.Saved, localizer["Shell.ReceiptSettings.Saved"], update.Settings)
            : Result(requestId, ShellReceiptSettingsOutcomes.Changed, localizer["Shell.ReceiptSettings.Changed"], update.Settings);
    }

    private static ShellReceiptSettingsResult Result(string requestId, string outcome, string message, PrintBridgeReceiptSettings settings) =>
        new(
            requestId,
            outcome,
            message,
            new ShellReceiptSettings(
                settings.Version,
                ReceiptFieldNames.All.Where(f => settings.Fields.GetValueOrDefault(f)).ToArray(),
                ReceiptLanguageCodes.Normalize(settings.Language),
                settings.HeaderText ?? string.Empty,
                settings.FooterText ?? string.Empty),
            ReceiptLabelLocalizer.GetDefaultFooters());
}
