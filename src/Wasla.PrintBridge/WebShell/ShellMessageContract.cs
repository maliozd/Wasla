using System.Text.Json;
using System.Text.RegularExpressions;
using Wasla.Application.Abstractions.Printing;
using Wasla.PrintBridge.Ipc;
using Wasla.PrintBridge.Localization;
using Wasla.PrintBridge.Models;
using Wasla.PrintBridge.Options;

namespace Wasla.PrintBridge.WebShell;

/// <summary>
/// Version 8 of the message contract between the WebView2 page and the desktop host (the light or dark choice, a
/// receipt's content and the receipt settings: WAS-361 to WAS-363; version 7 was the Receipts screen, version 6 the one
/// Settings page, version 5 automatic cutting, version 4 WAS-63, version 3 WAS-57, version 2 WAS-54). Every message is a
/// JSON object <c>{ "version": 8, "type": "...", "payload": { ... } }</c>.
/// The page may only send the commands in <see cref="CommandTypes"/>; the host only sends
/// <see cref="SnapshotUpdated"/>, <see cref="OperationResult"/>, <see cref="HistoryResult"/>, <see cref="ReceiptContent"/>,
/// <see cref="ReceiptSettingsResult"/>, <see cref="ReceiptPreviewResult"/> and <see cref="UiNavigate"/>.
/// </summary>
public static partial class ShellMessageContract
{
    public const int Version = 9;

    /// <summary>Upper bound for one inbound message, in UTF-16 characters, checked before parsing.</summary>
    public const int MaxInboundMessageLength = 2048;

    public const int MaxPrinterNameLength = 256;
    public const int MaxHistorySearchLength = 64;
    public const int MaxHistoryPage = 1000;

    /// <summary>
    /// Envelope bounds for the poll-interval fields of <see cref="SettingsSave"/>. The page may send any whole
    /// number in this envelope; the host then applies the real ranges of <c>PrintBridgeSettingsValidator</c> and
    /// answers with a localized message, so an out-of-range value is explained instead of silently dropped.
    /// </summary>
    public const int MinSecondsField = 0;
    public const int MaxSecondsField = 86400;

    public const string UiReady = "ui.ready";
    public const string SnapshotRequest = "snapshot.request";
    public const string LanguageChange = "language.change";
    public const string EngineStart = "engine.start";
    public const string EngineStop = "engine.stop";
    public const string ConnectionTest = "connection.test";
    public const string ConnectionOpenSetup = "connection.openSetup";
    public const string ConnectionReset = "connection.reset";
    public const string PrintersRefresh = "printers.refresh";
    public const string PrinterSave = "printer.save";
    public const string PrinterTestPrint = "printer.testPrint";
    public const string HistoryQuery = "history.query";
    public const string HistoryReprint = "history.reprint";
    public const string HistoryResolve = "history.resolve";
    public const string ReceiptLoad = "receipt.load";
    public const string ReceiptSettingsLoad = "receiptSettings.load";
    public const string ReceiptSettingsSave = "receiptSettings.save";
    public const string ReceiptPreviewDraw = "receiptPreview.draw";
    public const string LogsOpenFolder = "logs.openFolder";
    public const string SettingsSave = "settings.save";
    public const string ThemeSave = "theme.save";
    public const string UpdateCheck = "update.check";
    public const string UpdateStart = "update.start";
    public const string UpdateCancel = "update.cancel";

    public const string SnapshotUpdated = "snapshot.updated";
    public const string OperationResult = "operation.result";
    public const string HistoryResult = "history.result";
    public const string ReceiptContent = "receipt.content";
    public const string ReceiptSettingsResult = "receiptSettings.result";
    public const string ReceiptPreviewResult = "receiptPreview.result";

    /// <summary>Host to page: show one of <see cref="Tabs"/> (the tray's Settings, and the printer choice after connecting).</summary>
    public const string UiNavigate = "ui.navigate";

    /// <summary>The page's sections, in order. <see cref="UiNavigate"/> names one of them.</summary>
    public static readonly IReadOnlyList<string> Tabs = ["receipts", "settings"];

    internal enum FieldKind
    {
        RequestId,
        Culture,
        Theme,
        PrinterName,
        AutoCut,
        ReceiptForm,
        HistoryPage,
        HistorySearch,
        HistoryItemRef,
        Printed,
        TestMode,
        IdlePollSeconds,
        BusyPollSeconds,
        ErrorPollSeconds,
        ReceiptVersion,
        ReceiptShown,
        ReceiptLanguage,
        ReceiptHeader,
        ReceiptFooter,
        ReceiptTextSize
    }

    internal sealed record Field(string Name, FieldKind Kind, bool Required);

    internal sealed record CommandSpec(ShellCommandType Type, IReadOnlyList<Field> Fields);

    private static readonly Field RequestIdField = new("requestId", FieldKind.RequestId, Required: true);

    /// <summary>The complete allowlist. A command and its payload fields are accepted only if listed here.</summary>
    internal static readonly IReadOnlyDictionary<string, CommandSpec> Commands =
        new Dictionary<string, CommandSpec>(StringComparer.Ordinal)
        {
            [UiReady] = new(ShellCommandType.UiReady, []),
            [SnapshotRequest] = new(ShellCommandType.SnapshotRequest, []),
            [LanguageChange] = new(ShellCommandType.LanguageChange, [new("culture", FieldKind.Culture, Required: true)]),
            [EngineStart] = new(ShellCommandType.EngineStart, [RequestIdField]),
            [EngineStop] = new(ShellCommandType.EngineStop, [RequestIdField]),
            [ConnectionTest] = new(ShellCommandType.ConnectionTest, [RequestIdField]),
            [ConnectionOpenSetup] = new(ShellCommandType.ConnectionOpenSetup, [RequestIdField]),
            [ConnectionReset] = new(ShellCommandType.ConnectionReset, [RequestIdField]),
            [PrintersRefresh] = new(ShellCommandType.PrintersRefresh, [RequestIdField]),
            // The printer and its own choices are saved together, so a choice always names the printer it is for. Without a
            // receiptForm the host finds out what the printer's driver says about its paper.
            [PrinterSave] = new(ShellCommandType.PrinterSave,
            [
                RequestIdField,
                new("name", FieldKind.PrinterName, Required: true),
                new("autoCut", FieldKind.AutoCut, Required: true),
                new("receiptForm", FieldKind.ReceiptForm, Required: false)
            ]),
            [PrinterTestPrint] = new(ShellCommandType.PrinterTestPrint, [RequestIdField]),
            [HistoryQuery] = new(ShellCommandType.HistoryQuery,
            [
                RequestIdField,
                new("page", FieldKind.HistoryPage, Required: true),
                new("search", FieldKind.HistorySearch, Required: false)
            ]),
            [HistoryReprint] = new(ShellCommandType.HistoryReprint, [RequestIdField, new("itemRef", FieldKind.HistoryItemRef, Required: true)]),
            // WAS-61: the user's check of a receipt whose paper outcome is unknown.
            [HistoryResolve] = new(ShellCommandType.HistoryResolve,
            [
                RequestIdField,
                new("itemRef", FieldKind.HistoryItemRef, Required: true),
                new("printed", FieldKind.Printed, Required: true)
            ]),
            // WAS-362: the content of a receipt in the list.
            [ReceiptLoad] = new(ShellCommandType.ReceiptLoad, [RequestIdField, new("itemRef", FieldKind.HistoryItemRef, Required: true)]),
            // WAS-363: the restaurant's receipt settings. `shown` names the optional parts that are printed.
            [ReceiptSettingsLoad] = new(ShellCommandType.ReceiptSettingsLoad, [RequestIdField]),
            [ReceiptSettingsSave] = new(ShellCommandType.ReceiptSettingsSave,
            [
                RequestIdField,
                new("version", FieldKind.ReceiptVersion, Required: true),
                new("shown", FieldKind.ReceiptShown, Required: true),
                new("language", FieldKind.ReceiptLanguage, Required: true),
                new("headerText", FieldKind.ReceiptHeader, Required: true),
                new("footerText", FieldKind.ReceiptFooter, Required: true),
                new("textSize", FieldKind.ReceiptTextSize, Required: true)
            ]),
            // WAS-396: the sample receipt with these settings, which need not be saved. It names no version: nothing is changed.
            [ReceiptPreviewDraw] = new(ShellCommandType.ReceiptPreviewDraw,
            [
                RequestIdField,
                new("receiptForm", FieldKind.ReceiptForm, Required: true),
                new("shown", FieldKind.ReceiptShown, Required: true),
                new("language", FieldKind.ReceiptLanguage, Required: true),
                new("headerText", FieldKind.ReceiptHeader, Required: true),
                new("footerText", FieldKind.ReceiptFooter, Required: true),
                new("textSize", FieldKind.ReceiptTextSize, Required: true)
            ]),
            [LogsOpenFolder] = new(ShellCommandType.LogsOpenFolder, [RequestIdField]),
            // Exactly the operational settings the app edits (test mode and poll intervals); no other setting can be named.
            [SettingsSave] = new(ShellCommandType.SettingsSave,
            [
                RequestIdField,
                new("testMode", FieldKind.TestMode, Required: true),
                new("idlePollSeconds", FieldKind.IdlePollSeconds, Required: true),
                new("busyPollSeconds", FieldKind.BusyPollSeconds, Required: true),
                new("errorPollSeconds", FieldKind.ErrorPollSeconds, Required: true)
            ]),
            [ThemeSave] = new(ShellCommandType.ThemeSave, [RequestIdField, new("theme", FieldKind.Theme, Required: true)]),
            // WAS-63: only a request id. The version to install is the one the host's last check found and the setup is the
            // one the service staged; the page never names a version, a path or an attempt.
            [UpdateCheck] = new(ShellCommandType.UpdateCheck, [RequestIdField]),
            [UpdateStart] = new(ShellCommandType.UpdateStart, [RequestIdField]),
            [UpdateCancel] = new(ShellCommandType.UpdateCancel, [RequestIdField])
        };

    public static readonly IReadOnlyList<string> CommandTypes = Commands.Keys.ToArray();

    // \z rather than $: in .NET, $ also matches before a trailing newline.
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9-]{7,63}\z")]
    internal static partial Regex RequestIdPattern();

    [GeneratedRegex(@"^h[0-9a-f]{16}\z")]
    internal static partial Regex HistoryItemRefPattern();
}

public enum ShellCommandType
{
    UiReady,
    SnapshotRequest,
    LanguageChange,
    EngineStart,
    EngineStop,
    ConnectionTest,
    ConnectionOpenSetup,
    ConnectionReset,
    PrintersRefresh,
    PrinterSave,
    PrinterTestPrint,
    HistoryQuery,
    HistoryReprint,
    HistoryResolve,
    ReceiptLoad,
    ReceiptSettingsLoad,
    ReceiptSettingsSave,
    ReceiptPreviewDraw,
    LogsOpenFolder,
    SettingsSave,
    ThemeSave,
    UpdateCheck,
    UpdateStart,
    UpdateCancel
}

/// <summary>A validated command from the page. Only the fields its type allows are ever set.</summary>
public sealed record ShellCommand(
    ShellCommandType Type,
    string? RequestId = null,
    string? Culture = null,
    string? Theme = null,
    string? PrinterName = null,
    bool? AutoCut = null,
    string? ReceiptForm = null,
    int? HistoryPage = null,
    string? HistorySearch = null,
    string? HistoryItemRef = null,
    bool? Printed = null,
    bool? TestMode = null,
    int? IdlePollSeconds = null,
    int? BusyPollSeconds = null,
    int? ErrorPollSeconds = null,
    ShellReceiptSettings? ReceiptSettings = null);

public enum ShellMessageRejection
{
    None,
    Empty,
    TooLarge,
    MalformedJson,
    NotAnObject,
    UnexpectedProperty,
    DuplicateProperty,
    UnsupportedVersion,
    UnknownType,
    InvalidPayload,
    UntrustedSource
}

/// <summary>
/// Strict parser for page-to-host messages. It never dispatches anything itself and never maps a string from the
/// page to a method name: the only possible results are the fixed <see cref="ShellCommandType"/> values from the
/// allowlist. Unknown properties, versions, types and payload fields, and out-of-range values, are rejected.
/// </summary>
public static class ShellMessageParser
{
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        MaxDepth = 4,
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow
    };

    public static bool TryParse(string? raw, out ShellCommand? command, out ShellMessageRejection rejection)
    {
        command = null;

        if (string.IsNullOrEmpty(raw))
            return Reject(ShellMessageRejection.Empty, out rejection);

        if (raw.Length > ShellMessageContract.MaxInboundMessageLength)
            return Reject(ShellMessageRejection.TooLarge, out rejection);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(raw, DocumentOptions);
        }
        catch (JsonException)
        {
            return Reject(ShellMessageRejection.MalformedJson, out rejection);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Reject(ShellMessageRejection.NotAnObject, out rejection);

            JsonElement? version = null;
            JsonElement? type = null;
            JsonElement? payload = null;
            foreach (var property in root.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "version" when version is null:
                        version = property.Value;
                        break;
                    case "type" when type is null:
                        type = property.Value;
                        break;
                    case "payload" when payload is null:
                        payload = property.Value;
                        break;
                    case "version" or "type" or "payload":
                        return Reject(ShellMessageRejection.DuplicateProperty, out rejection);
                    default:
                        return Reject(ShellMessageRejection.UnexpectedProperty, out rejection);
                }
            }

            if (version is not { ValueKind: JsonValueKind.Number } v
                || !v.TryGetInt32(out var versionNumber)
                || versionNumber != ShellMessageContract.Version)
            {
                return Reject(ShellMessageRejection.UnsupportedVersion, out rejection);
            }

            if (type is not { ValueKind: JsonValueKind.String } t
                || !ShellMessageContract.Commands.TryGetValue(t.GetString()!, out var spec))
            {
                return Reject(ShellMessageRejection.UnknownType, out rejection);
            }

            if (payload is { } p && p.ValueKind != JsonValueKind.Object)
                return Reject(ShellMessageRejection.InvalidPayload, out rejection);

            if (!TryReadPayload(spec, payload, out command))
                return Reject(ShellMessageRejection.InvalidPayload, out rejection);
        }

        rejection = ShellMessageRejection.None;
        return true;
    }

    private static bool TryReadPayload(ShellMessageContract.CommandSpec spec, JsonElement? payload, out ShellCommand? command)
    {
        command = null;
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (payload is { } p)
        {
            foreach (var property in p.EnumerateObject())
            {
                if (!spec.Fields.Any(f => f.Name == property.Name) || !values.TryAdd(property.Name, property.Value))
                    return false;
            }
        }

        var result = new ShellCommand(spec.Type);
        foreach (var field in spec.Fields)
        {
            if (!values.TryGetValue(field.Name, out var value))
            {
                if (field.Required)
                    return false;
                continue;
            }

            if (!TryApply(field.Kind, value, ref result))
                return false;
        }

        command = result;
        return true;
    }

    private static bool TryApply(ShellMessageContract.FieldKind kind, JsonElement value, ref ShellCommand command)
    {
        switch (kind)
        {
            case ShellMessageContract.FieldKind.RequestId:
                if (!TryString(value, out var requestId) || !ShellMessageContract.RequestIdPattern().IsMatch(requestId))
                    return false;
                command = command with { RequestId = requestId };
                return true;

            case ShellMessageContract.FieldKind.Culture:
                if (!TryString(value, out var culture) || !SupportedCultures.IsExactSupportedName(culture))
                    return false;
                command = command with { Culture = culture };
                return true;

            case ShellMessageContract.FieldKind.Theme:
                if (!TryString(value, out var theme) || !UiThemes.IsKnown(theme))
                    return false;
                command = command with { Theme = theme };
                return true;

            case ShellMessageContract.FieldKind.PrinterName:
                if (!TryString(value, out var name)
                    || name.Length is 0 or > ShellMessageContract.MaxPrinterNameLength
                    || name.Trim().Length != name.Length
                    || name.Any(char.IsControl))
                {
                    return false;
                }
                command = command with { PrinterName = name };
                return true;

            case ShellMessageContract.FieldKind.HistoryPage:
                if (value.ValueKind != JsonValueKind.Number
                    || !value.TryGetInt32(out var page)
                    || page < 0
                    || page > ShellMessageContract.MaxHistoryPage)
                {
                    return false;
                }
                command = command with { HistoryPage = page };
                return true;

            case ShellMessageContract.FieldKind.HistorySearch:
                if (!TryString(value, out var search)
                    || search.Length > ShellMessageContract.MaxHistorySearchLength
                    || search.Any(char.IsControl))
                {
                    return false;
                }
                command = command with { HistorySearch = search };
                return true;

            case ShellMessageContract.FieldKind.HistoryItemRef:
                if (!TryString(value, out var itemRef) || !ShellMessageContract.HistoryItemRefPattern().IsMatch(itemRef))
                    return false;
                command = command with { HistoryItemRef = itemRef };
                return true;

            case ShellMessageContract.FieldKind.AutoCut:
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return false;
                command = command with { AutoCut = value.GetBoolean() };
                return true;

            case ShellMessageContract.FieldKind.ReceiptForm:
                if (!TryString(value, out var receiptForm) || !ReceiptForms.IsKnown(receiptForm))
                    return false;
                command = command with { ReceiptForm = receiptForm };
                return true;

            case ShellMessageContract.FieldKind.Printed:
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return false;
                command = command with { Printed = value.GetBoolean() };
                return true;

            case ShellMessageContract.FieldKind.TestMode:
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return false;
                command = command with { TestMode = value.GetBoolean() };
                return true;

            case ShellMessageContract.FieldKind.IdlePollSeconds:
                if (!TrySeconds(value, out var idle))
                    return false;
                command = command with { IdlePollSeconds = idle };
                return true;

            case ShellMessageContract.FieldKind.BusyPollSeconds:
                if (!TrySeconds(value, out var busy))
                    return false;
                command = command with { BusyPollSeconds = busy };
                return true;

            case ShellMessageContract.FieldKind.ErrorPollSeconds:
                if (!TrySeconds(value, out var error))
                    return false;
                command = command with { ErrorPollSeconds = error };
                return true;

            case ShellMessageContract.FieldKind.ReceiptVersion:
                if (!TryString(value, out var receiptVersion) || receiptVersion.Length is 0 or > PrintBridgeIpcMapping.MaxReceiptVersionLength || receiptVersion.Any(char.IsControl))
                    return false;
                command = command with { ReceiptSettings = Settings(command) with { Version = receiptVersion } };
                return true;

            case ShellMessageContract.FieldKind.ReceiptShown:
                if (!TryReceiptFields(value, out var shown))
                    return false;
                command = command with { ReceiptSettings = Settings(command) with { Shown = shown } };
                return true;

            case ShellMessageContract.FieldKind.ReceiptLanguage:
                if (!TryString(value, out var receiptLanguage) || !ReceiptLanguageCodes.Supported.Contains(receiptLanguage, StringComparer.Ordinal))
                    return false;
                command = command with { ReceiptSettings = Settings(command) with { Language = receiptLanguage } };
                return true;

            case ShellMessageContract.FieldKind.ReceiptHeader:
                if (!TryString(value, out var headerText) || headerText.Length > ReceiptTemplateLimits.HeaderMaxLength || headerText.Any(char.IsControl))
                    return false;
                command = command with { ReceiptSettings = Settings(command) with { HeaderText = headerText } };
                return true;

            case ShellMessageContract.FieldKind.ReceiptFooter:
                // The footer may have more than one line; no other control character.
                if (!TryString(value, out var footerText) || footerText.Length > ReceiptTemplateLimits.FooterMaxLength || footerText.Any(c => char.IsControl(c) && c != '\n'))
                    return false;
                command = command with { ReceiptSettings = Settings(command) with { FooterText = footerText } };
                return true;

            case ShellMessageContract.FieldKind.ReceiptTextSize:
                if (!TryString(value, out var textSize) || !ReceiptTextSizes.IsKnown(textSize))
                    return false;
                command = command with { ReceiptSettings = Settings(command) with { TextSize = textSize } };
                return true;

            default:
                return false;
        }
    }

    private static ShellReceiptSettings Settings(ShellCommand command) => command.ReceiptSettings ?? ShellReceiptSettings.Empty;

    /// <summary>Names of <see cref="ReceiptFieldNames.All"/>, each at most once.</summary>
    private static bool TryReceiptFields(JsonElement value, out IReadOnlyList<string> fields)
    {
        var names = new List<string>();
        fields = names;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > ReceiptFieldNames.All.Count)
            return false;

        foreach (var item in value.EnumerateArray())
        {
            if (!TryString(item, out var name) || !ReceiptFieldNames.All.Contains(name, StringComparer.Ordinal) || names.Contains(name))
                return false;
            names.Add(name);
        }

        return true;
    }

    /// <summary>A whole JSON number (no fraction, exponent or string) inside the contract envelope.</summary>
    private static bool TrySeconds(JsonElement value, out int seconds)
    {
        seconds = 0;
        return value.ValueKind == JsonValueKind.Number
               && value.TryGetInt32(out seconds)
               && seconds is >= ShellMessageContract.MinSecondsField and <= ShellMessageContract.MaxSecondsField;
    }

    private static bool TryString(JsonElement value, out string text)
    {
        text = value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
        return value.ValueKind == JsonValueKind.String;
    }

    private static bool Reject(ShellMessageRejection reason, out ShellMessageRejection rejection)
    {
        rejection = reason;
        return false;
    }
}
