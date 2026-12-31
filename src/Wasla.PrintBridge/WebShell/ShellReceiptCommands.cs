using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Printing;
using Wasla.PrintBridge.Localization;
using Wasla.PrintBridge.Services;

namespace Wasla.PrintBridge.WebShell;

/// <summary>The restaurant's receipt settings as the page shows and sends them (WAS-363).</summary>
/// <param name="Version">Names the settings a change starts from.</param>
/// <param name="Shown">The optional parts that are printed, of <see cref="ReceiptFieldNames.All"/>.</param>
/// <param name="TextSize">One of <see cref="ReceiptTextSizes"/>.</param>
public sealed record ShellReceiptSettings(
    string Version,
    IReadOnlyList<string> Shown,
    string Language,
    string HeaderText,
    string FooterText,
    string TextSize)
{
    public static readonly ShellReceiptSettings Empty = new(string.Empty, [], string.Empty, string.Empty, string.Empty, string.Empty);
}

/// <summary>Reply to <c>receiptSettings.load</c> and <c>receiptSettings.save</c>.</summary>
/// <param name="Outcome">One of <see cref="ShellReceiptSettingsOutcomes"/>.</param>
/// <param name="Message">Localized; empty when there is nothing to say.</param>
/// <param name="Settings">The current settings on the server; null when they could not be read or nothing was saved.</param>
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

    /// <summary>Not saved, or not read.</summary>
    public const string Failed = "failed";

    /// <summary>The answer to a save was lost and the settings could not be read again: nobody here knows whether it was saved.</summary>
    public const string Unknown = "unknown";
}

/// <summary>
/// The page's requests about receipts: the content of a receipt (WAS-362) and the restaurant's receipt settings (WAS-363),
/// which go to the server, and the sample receipt beside those settings (WAS-396), which does not. Nothing here is kept or
/// logged.
/// </summary>
public sealed class ShellReceiptCommands(IPrintBridgeEngine engine, ShellHistory history, PrintBridgeLocalizer localizer)
{
    private readonly ShellReceiptSample _sample = new(localizer);

    public PrintBridgeReceiptCopy DrawSample(ShellReceiptSettings settings, string form, string? restaurantName) =>
        _sample.Draw(settings, form, restaurantName);

    /// <summary>Null for a handle this host did not issue and for a receipt the server does not have.</summary>
    public async Task<PrintBridgeReceiptCopy?> GetReceiptAsync(string itemRef, CancellationToken ct) =>
        history.Resolve(itemRef) is { } jobId ? await engine.GetReceiptAsync(jobId, ct).ConfigureAwait(true) : null;

    public async Task<ShellReceiptSettingsResult> LoadSettingsAsync(string requestId, CancellationToken ct) =>
        Result(requestId, ShellReceiptSettingsOutcomes.Loaded, string.Empty, await engine.GetReceiptSettingsAsync(ct).ConfigureAwait(true));

    public async Task<ShellReceiptSettingsResult> SaveSettingsAsync(string requestId, ShellReceiptSettings settings, CancellationToken ct)
    {
        var change = new PrintBridgeReceiptSettingsChange(
            settings.Version,
            ReceiptFieldNames.All.ToDictionary(f => f, f => settings.Shown.Contains(f, StringComparer.Ordinal), StringComparer.Ordinal),
            settings.Language,
            settings.HeaderText,
            settings.FooterText,
            settings.TextSize);
        PrintBridgeReceiptSettingsUpdate update;
        try
        {
            update = await engine.SaveReceiptSettingsAsync(change, ct).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not PrintBridgeConnectionException { StatusCode: >= 400 and < 500 })
        {
            // Only a clear refusal says that nothing was saved. After anything else the server may have saved it and only
            // its answer was lost, so what it has now decides.
            if (await ReadBackAsync(requestId, settings).ConfigureAwait(true) is { } known)
                return known;
            throw;
        }

        return update.Saved
            ? Result(requestId, ShellReceiptSettingsOutcomes.Saved, localizer["Shell.ReceiptSettings.Saved"], update.Settings)
            : Result(requestId, ShellReceiptSettingsOutcomes.Changed, localizer["Shell.ReceiptSettings.Changed"], update.Settings);
    }

    /// <summary>Null when the server still has the settings the change started from: it was not saved.</summary>
    private async Task<ShellReceiptSettingsResult?> ReadBackAsync(string requestId, ShellReceiptSettings wanted)
    {
        PrintBridgeReceiptSettings now;
        try
        {
            // The save may have used up its own time.
            using var timeout = new CancellationTokenSource(ShellOperations.DefaultTimeout);
            now = await engine.GetReceiptSettingsAsync(timeout.Token).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new ShellReceiptSettingsResult(
                requestId,
                ShellReceiptSettingsOutcomes.Unknown,
                localizer["Shell.ReceiptSettings.Unknown"],
                null,
                ReceiptLabelLocalizer.GetDefaultFooters());
        }

        if (now.Version == wanted.Version)
            return null;

        var saved = Result(requestId, ShellReceiptSettingsOutcomes.Saved, localizer["Shell.ReceiptSettings.Saved"], now);
        return saved.Settings!.Shown.ToHashSet(StringComparer.Ordinal).SetEquals(wanted.Shown)
               && (saved.Settings.Language, saved.Settings.HeaderText, saved.Settings.FooterText, saved.Settings.TextSize)
                   == (wanted.Language, wanted.HeaderText, wanted.FooterText, wanted.TextSize)
            ? saved
            : Result(requestId, ShellReceiptSettingsOutcomes.Changed, localizer["Shell.ReceiptSettings.Changed"], now);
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
                settings.FooterText ?? string.Empty,
                ReceiptTextSizes.Normalize(settings.TextSize)),
            ReceiptLabelLocalizer.GetDefaultFooters());
}
