using Wasla.PrintBridge.Models;
using Wasla.PrintBridge.WebShell;
using static Wasla.PrintBridge.Tests.WebShell.WebShellTestSupport;

namespace Wasla.PrintBridge.Tests.WebShell;

public sealed class ShellMessageParserTests
{
    [Theory]
    [InlineData("ui.ready", ShellCommandType.UiReady)]
    [InlineData("snapshot.request", ShellCommandType.SnapshotRequest)]
    public void AcceptsEachAllowlistedCommand(string type, ShellCommandType expected)
    {
        Assert.True(ShellMessageParser.TryParse(Command(type), out var command, out var rejection));

        Assert.Equal(ShellMessageRejection.None, rejection);
        Assert.Equal(new ShellCommand(expected), command);
    }

    [Fact]
    public void AcceptsCommandWithoutPayload()
    {
        Assert.True(ShellMessageParser.TryParse("""{"version":9,"type":"ui.ready"}""", out var command, out _));
        Assert.Equal(ShellCommandType.UiReady, command!.Type);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public void AcceptsLanguageChangeForEverySupportedCulture(string culture)
    {
        Assert.True(ShellMessageParser.TryParse(
            Command("language.change", $$"""{"culture":"{{culture}}"}"""),
            out var command,
            out _));

        Assert.Equal(new ShellCommand(ShellCommandType.LanguageChange, Culture: culture), command);
    }

    [Fact]
    public void ContractListsExactlyTheParsedCommands()
    {
        Assert.Equal(
            [
                "ui.ready", "snapshot.request", "language.change",
                "engine.start", "engine.stop", "connection.test", "connection.openSetup", "connection.reset",
                "printers.refresh", "printer.save", "printer.testPrint", "history.query", "history.reprint", "history.resolve",
                "receipt.load", "receiptSettings.load", "receiptSettings.save", "receiptPreview.draw",
                "logs.openFolder", "settings.save", "theme.save", "update.check", "update.start", "update.cancel"
            ],
            ShellMessageContract.CommandTypes);
        Assert.Equal(ShellMessageContract.CommandTypes.Count, Enum.GetValues<ShellCommandType>().Length);
    }

    [Theory]
    [InlineData("engine.start", ShellCommandType.EngineStart)]
    [InlineData("engine.stop", ShellCommandType.EngineStop)]
    [InlineData("connection.test", ShellCommandType.ConnectionTest)]
    [InlineData("connection.openSetup", ShellCommandType.ConnectionOpenSetup)]
    [InlineData("connection.reset", ShellCommandType.ConnectionReset)]
    [InlineData("printers.refresh", ShellCommandType.PrintersRefresh)]
    [InlineData("printer.testPrint", ShellCommandType.PrinterTestPrint)]
    [InlineData("logs.openFolder", ShellCommandType.LogsOpenFolder)]
    [InlineData("receiptSettings.load", ShellCommandType.ReceiptSettingsLoad)]
    [InlineData("update.check", ShellCommandType.UpdateCheck)]
    [InlineData("update.start", ShellCommandType.UpdateStart)]
    [InlineData("update.cancel", ShellCommandType.UpdateCancel)]
    public void AcceptsTrackedCommandsWithOnlyARequestId(string type, ShellCommandType expected)
    {
        const string requestId = "a1b2c3d4-0000-4000-8000-000000000001";

        Assert.True(ShellMessageParser.TryParse(Tracked(type, requestId: requestId), out var command, out _));

        Assert.Equal(new ShellCommand(expected, requestId), command);
    }

    [Theory]
    [InlineData(false, 5, 1, 15)]
    [InlineData(true, 300, 60, 300)]
    // Out-of-range but whole numbers inside the envelope reach the host, which answers with a localized message.
    [InlineData(false, 0, 0, 86400)]
    public void AcceptsOperationalSettingsAsExactlyFourTypedFields(bool testMode, int idle, int busy, int error)
    {
        const string requestId = "a1b2c3d4-0000-4000-8000-000000000001";
        var fields = $"\"testMode\":{(testMode ? "true" : "false")},\"idlePollSeconds\":{idle},\"busyPollSeconds\":{busy},\"errorPollSeconds\":{error}";

        Assert.True(ShellMessageParser.TryParse(Tracked("settings.save", fields, requestId), out var command, out _));

        Assert.Equal(
            new ShellCommand(ShellCommandType.SettingsSave, requestId, TestMode: testMode, IdlePollSeconds: idle, BusyPollSeconds: busy, ErrorPollSeconds: error),
            command);
    }

    [Theory]
    [InlineData("POS-58")]
    [InlineData("Microsoft Print to PDF")]
    [InlineData(@"\\\\print-server\\Kitchen")]
    [InlineData("Ödeme Yazıcısı")]
    [InlineData("طابعة الإيصالات")]
    public void AcceptsPrinterSaveWithAPrinterName(string jsonName)
    {
        Assert.True(ShellMessageParser.TryParse(Tracked("printer.save", $"\"name\":\"{jsonName}\",\"autoCut\":false"), out var command, out _));

        Assert.Equal(ShellCommandType.PrinterSave, command!.Type);
        Assert.Equal(jsonName.Replace(@"\\", @"\"), command.PrinterName);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void PrinterSave_CarriesTheAutoCutChoice(string json, bool expected)
    {
        Assert.True(ShellMessageParser.TryParse(Tracked("printer.save", $"\"name\":\"POS-58\",\"autoCut\":{json}"), out var command, out _));

        Assert.Equal(expected, command!.AutoCut);
    }

    [Theory]
    [InlineData("\"name\":\"POS-58\"")]
    [InlineData("\"name\":\"POS-58\",\"autoCut\":\"true\"")]
    [InlineData("\"name\":\"POS-58\",\"autoCut\":1")]
    [InlineData("\"name\":\"POS-58\",\"autoCut\":null")]
    public void PrinterSave_WithoutABooleanAutoCut_IsRejected(string payload)
    {
        Assert.False(ShellMessageParser.TryParse(Tracked("printer.save", payload), out _, out var rejection));
        Assert.NotEqual(ShellMessageRejection.None, rejection);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData(",\"receiptForm\":\"80mm\"", "80mm")]
    [InlineData(",\"receiptForm\":\"58mm\"", "58mm")]
    [InlineData(",\"receiptForm\":\"text\"", "text")]
    public void PrinterSave_CarriesTheReceiptsForm_WhenTheUserChoseOne(string json, string? expected)
    {
        Assert.True(ShellMessageParser.TryParse(Tracked("printer.save", $"\"name\":\"POS-58\",\"autoCut\":false{json}"), out var command, out _));

        Assert.Equal(expected, command!.ReceiptForm);
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("\"A4\"")]
    [InlineData("80")]
    [InlineData("null")]
    public void PrinterSave_WithAnUnknownReceiptForm_IsRejected(string json) =>
        Assert.False(ShellMessageParser.TryParse(Tracked("printer.save", $"\"name\":\"POS-58\",\"autoCut\":false,\"receiptForm\":{json}"), out _, out _));

    [Fact]
    public void AcceptsPrinterNamesUpToTheLimit()
    {
        var name = new string('P', ShellMessageContract.MaxPrinterNameLength);

        Assert.True(ShellMessageParser.TryParse(Tracked("printer.save", $"\"name\":\"{name}\",\"autoCut\":false"), out _, out _));
        Assert.False(ShellMessageParser.TryParse(Tracked("printer.save", $"\"name\":\"{name}P\",\"autoCut\":false"), out _, out var rejection));
        Assert.Equal(ShellMessageRejection.InvalidPayload, rejection);
    }

    [Fact]
    public void AcceptsAHistoryQueryWithAPageAndASearch()
    {
        Assert.True(ShellMessageParser.TryParse(Tracked("history.query", "\"page\":3,\"search\":\"GTR-1\""), out var command, out _));
        Assert.Equal((3, "GTR-1"), (command!.HistoryPage, command.HistorySearch));
    }

    [Fact]
    public void AcceptsHistoryQueryWithoutSearch_AndReprintWithAnOpaqueRef()
    {
        Assert.True(ShellMessageParser.TryParse(Tracked("history.query", "\"page\":0"), out var query, out _));
        Assert.True(ShellMessageParser.TryParse(Tracked("history.reprint", "\"itemRef\":\"h0123456789abcdef\""), out var reprint, out _));

        Assert.Null(query!.HistorySearch);
        Assert.Equal("h0123456789abcdef", reprint!.HistoryItemRef);
    }

    [Theory]
    [InlineData("system")]
    [InlineData("light")]
    [InlineData("dark")]
    public void AcceptsEachTheme(string theme)
    {
        Assert.True(ShellMessageParser.TryParse(Tracked("theme.save", $"\"theme\":\"{theme}\""), out var command, out _));
        Assert.Equal(theme, command!.Theme);
    }

    [Fact]
    public void AcceptsReceiptSettings_UpToTheirLimits()
    {
        var header = new string('Ş', 60);
        var footer = new string('"', 159) + "\n";
        var fields = System.Text.Json.JsonSerializer.Serialize(Wasla.Application.Abstractions.Printing.ReceiptFieldNames.All);
        var payload = $"\"version\":\"{new string('a', 32)}\",\"shown\":{fields},\"language\":\"ar\",\"headerText\":{System.Text.Json.JsonSerializer.Serialize(header)},\"footerText\":{System.Text.Json.JsonSerializer.Serialize(footer)},\"textSize\":\"extraLarge\"";

        Assert.True(ShellMessageParser.TryParse(Tracked("receiptSettings.save", payload), out var command, out _));

        var settings = command!.ReceiptSettings!;
        Assert.Equal((new string('a', 32), "ar", header, footer), (settings.Version, settings.Language, settings.HeaderText, settings.FooterText));
        Assert.Equal(Wasla.Application.Abstractions.Printing.ReceiptFieldNames.All, settings.Shown);
        Assert.Equal("extraLarge", settings.TextSize);
    }

    /// <summary>The sample receipt (WAS-396) takes what a save takes, and the paper in place of the version.</summary>
    [Fact]
    public void AcceptsTheSettingsOfASampleReceipt()
    {
        const string fields = "\"receiptForm\":\"58mm\",\"shown\":[\"subtotal\"],\"language\":\"ru\",\"headerText\":\"\",\"footerText\":\"a\\nb\",\"textSize\":\"small\"";

        Assert.True(ShellMessageParser.TryParse(Tracked("receiptPreview.draw", fields), out var command, out _));

        Assert.Equal((ShellCommandType.ReceiptPreviewDraw, "58mm"), (command!.Type, command.ReceiptForm));
        var settings = command.ReceiptSettings!;
        Assert.Equal(("ru", string.Empty, "a\nb", "small"), (settings.Language, settings.HeaderText, settings.FooterText, settings.TextSize));
        Assert.Equal(["subtotal"], settings.Shown);
    }

    [Theory]
    [InlineData("receiptPreview.draw", "\"shown\":[],\"language\":\"tr\",\"headerText\":\"\",\"footerText\":\"\",\"textSize\":\"normal\"")]
    [InlineData("receiptPreview.draw", "\"receiptForm\":\"A4\",\"shown\":[],\"language\":\"tr\",\"headerText\":\"\",\"footerText\":\"\",\"textSize\":\"normal\"")]
    [InlineData("receiptPreview.draw", "\"receiptForm\":\"80mm\",\"version\":\"v\",\"shown\":[],\"language\":\"tr\",\"headerText\":\"\",\"footerText\":\"\",\"textSize\":\"normal\"")]
    [InlineData("theme.save", "\"theme\":\"blue\"")]
    [InlineData("theme.save", "\"theme\":null")]
    [InlineData("receipt.load", "\"itemRef\":\"6f1f4a52-7d0e-4c55-9d0c-2a4b8f0e1d91\"")]
    [InlineData("receiptSettings.save", "\"version\":\"v\",\"shown\":[],\"language\":\"tr\",\"headerText\":\"\"")]
    [InlineData("receiptSettings.save", "\"version\":\"\",\"shown\":[],\"language\":\"tr\",\"headerText\":\"\",\"footerText\":\"\",\"textSize\":\"normal\"")]
    [InlineData("receiptSettings.save", "\"version\":\"v\",\"shown\":[\"token\"],\"language\":\"tr\",\"headerText\":\"\",\"footerText\":\"\",\"textSize\":\"normal\"")]
    [InlineData("receiptSettings.save", "\"version\":\"v\",\"shown\":[\"subtotal\",\"subtotal\"],\"language\":\"tr\",\"headerText\":\"\",\"footerText\":\"\",\"textSize\":\"normal\"")]
    [InlineData("receiptSettings.save", "\"version\":\"v\",\"shown\":\"subtotal\",\"language\":\"tr\",\"headerText\":\"\",\"footerText\":\"\",\"textSize\":\"normal\"")]
    [InlineData("receiptSettings.save", "\"version\":\"v\",\"shown\":[],\"language\":\"de\",\"headerText\":\"\",\"footerText\":\"\",\"textSize\":\"normal\"")]
    [InlineData("receiptSettings.save", "\"version\":\"v\",\"shown\":[],\"language\":\"tr\",\"headerText\":\"a\\nb\",\"footerText\":\"\",\"textSize\":\"normal\"")]
    [InlineData("receiptSettings.save", "\"version\":\"v\",\"shown\":[],\"language\":\"tr\",\"headerText\":\"\",\"footerText\":\"a\\tb\",\"textSize\":\"normal\"")]
    [InlineData("receiptSettings.save", "\"version\":\"v\",\"shown\":[],\"language\":\"tr\",\"headerText\":\"\",\"footerText\":\"\",\"textSize\":\"huge\"")]
    [InlineData("receiptSettings.save", "\"version\":\"v\",\"shown\":[],\"language\":\"tr\",\"headerText\":\"\",\"footerText\":\"\"")]
    public void RejectsInvalidThemesAndReceiptSettings(string type, string fields)
    {
        Assert.False(ShellMessageParser.TryParse(Tracked(type, fields), out _, out var rejection));
        Assert.Equal(ShellMessageRejection.InvalidPayload, rejection);
    }

    [Theory]
    // Request ids: required, bounded, no separators or paths.
    [InlineData("engine.start", "{}")]
    [InlineData("engine.start", """{"requestId":"short"}""")]
    [InlineData("engine.start", """{"requestId":"-a1b2c3d4-0000"}""")]
    [InlineData("engine.start", """{"requestId":"a1b2c3d4/../0000"}""")]
    [InlineData("engine.start", """{"requestId":"a1b2c3d4 0000 4000"}""")]
    [InlineData("engine.start", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001\n"}""")]
    [InlineData("engine.start", """{"requestId":42}""")]
    [InlineData("engine.start", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","requestId":"a1b2c3d4-0000-4000-8000-000000000002"}""")]
    [InlineData("engine.stop", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","force":true}""")]
    // The connection dialog takes nothing from the page but a request id: no address, no credential.
    [InlineData("connection.openSetup", "{}")]
    [InlineData("connection.openSetup", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","serverUrl":"https://evil.example"}""")]
    [InlineData("connection.openSetup", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","token":"x"}""")]
    [InlineData("connection.openSetup", """{"serverUrl":"https://evil.example","token":"x"}""")]
    [InlineData("connection.reset", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","token":""}""")]
    [InlineData("logs.openFolder", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","path":"C:\\Windows"}""")]
    // Printer names: present, trimmed, bounded, no control characters.
    [InlineData("printer.save", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","autoCut":false}""")]
    [InlineData("printer.save", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","name":"","autoCut":false}""")]
    [InlineData("printer.save", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","name":" POS-58","autoCut":false}""")]
    [InlineData("printer.save", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","name":"POS-58 ","autoCut":false}""")]
    [InlineData("printer.save", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","name":"POS\n58","autoCut":false}""")]
    [InlineData("printer.save", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","name":"POS\u000058","autoCut":false}""")]
    [InlineData("printer.save", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","name":7,"autoCut":false}""")]
    [InlineData("printer.save", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","name":"POS-58","autoCut":false,"mode":"Raw"}""")]
    // History: no date range, bounded pages and searches, opaque refs only.
    [InlineData("history.query", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","since":"today","page":0}""")]
    [InlineData("history.query", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001"}""")]
    [InlineData("history.query", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","page":-1}""")]
    [InlineData("history.query", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","page":1001}""")]
    [InlineData("history.query", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","page":1.5}""")]
    [InlineData("history.query", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","page":"1"}""")]
    [InlineData("history.query", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","page":0,"search":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""")]
    [InlineData("history.query", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","page":0,"search":"a\tb"}""")]
    [InlineData("history.reprint", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001"}""")]
    [InlineData("history.reprint", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","itemRef":"4b6f0c8e-1f8a-4f5e-9d9e-0f3a9c000001"}""")]
    [InlineData("history.reprint", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","itemRef":"h0123456789ABCDEF"}""")]
    [InlineData("history.reprint", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","itemRef":"h0123456789abcde"}""")]
    [InlineData("history.reprint", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","itemRef":"h0123456789abcdef\n"}""")]
    [InlineData("history.reprint", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","itemRef":"h0123456789abcdef","copies":3}""")]
    // Operational settings: exactly four typed fields; no other setting can be named or written.
    [InlineData("settings.save", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","testMode":false,"idlePollSeconds":5,"busyPollSeconds":1}""")]
    [InlineData("settings.save", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","testMode":"false","idlePollSeconds":5,"busyPollSeconds":1,"errorPollSeconds":15}""")]
    [InlineData("settings.save", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","testMode":0,"idlePollSeconds":5,"busyPollSeconds":1,"errorPollSeconds":15}""")]
    [InlineData("settings.save", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","testMode":false,"idlePollSeconds":"5","busyPollSeconds":1,"errorPollSeconds":15}""")]
    [InlineData("settings.save", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","testMode":false,"idlePollSeconds":5.5,"busyPollSeconds":1,"errorPollSeconds":15}""")]
    [InlineData("settings.save", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","testMode":false,"idlePollSeconds":-1,"busyPollSeconds":1,"errorPollSeconds":15}""")]
    [InlineData("settings.save", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","testMode":false,"idlePollSeconds":86401,"busyPollSeconds":1,"errorPollSeconds":15}""")]
    [InlineData("settings.save", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","testMode":false,"idlePollSeconds":5,"busyPollSeconds":1,"errorPollSeconds":15,"maxJobsPerPoll":10}""")]
    [InlineData("settings.save", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","testMode":false,"idlePollSeconds":5,"busyPollSeconds":1,"errorPollSeconds":15,"serverUrl":"https://evil.example"}""")]
    [InlineData("settings.save", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","key":"Wasla:AgentToken","value":"x"}""")]
    [InlineData("settings.save", """{"testMode":false,"idlePollSeconds":5,"busyPollSeconds":1,"errorPollSeconds":15}""")]
    // Updates (WAS-63): a request id and nothing else. The page never names a version, a setup path or an attempt.
    [InlineData("update.check", "{}")]
    [InlineData("update.check", """{"requestId":"short"}""")]
    [InlineData("update.check", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","channel":"beta"}""")]
    [InlineData("update.start", "{}")]
    [InlineData("update.start", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","version":"9.9.9"}""")]
    [InlineData("update.start", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","path":"C:\\Users\\Public\\setup.exe"}""")]
    [InlineData("update.start", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","arguments":"/quiet"}""")]
    [InlineData("update.start", """{"version":"9.9.9"}""")]
    [InlineData("update.cancel", "{}")]
    [InlineData("update.cancel", """{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","attemptId":"0f3a9c00-0000-4000-8000-000000000001"}""")]
    [InlineData("update.cancel", """{"requestId":42}""")]
    public void RejectsInvalidCommandPayloads(string type, string payload)
    {
        Assert.False(ShellMessageParser.TryParse(Command(type, payload), out var command, out var rejection));

        Assert.Null(command);
        Assert.Equal(ShellMessageRejection.InvalidPayload, rejection);
    }

    [Theory]
    [InlineData("host.exec")]
    [InlineData("Dispose")]
    [InlineData("Start")]
    [InlineData("UI.READY")]
    [InlineData("ui.ready ")]
    [InlineData("snapshot.updated")]
    [InlineData("")]
    // The service's own commands are not page commands.
    [InlineData("update.prepare")]
    [InlineData("update.install")]
    [InlineData("Update.Check")]
    public void RejectsUnknownTypes(string type)
    {
        Assert.False(ShellMessageParser.TryParse(Command(type), out var command, out var rejection));

        Assert.Null(command);
        Assert.Equal(ShellMessageRejection.UnknownType, rejection);
    }

    [Theory]
    [InlineData("""{"version":9,"type":42}""", ShellMessageRejection.UnknownType)]
    [InlineData("""{"version":9}""", ShellMessageRejection.UnknownType)]
    [InlineData("""{"type":"ui.ready"}""", ShellMessageRejection.UnsupportedVersion)]
    // Version 2 (WAS-54) is no longer accepted: its connection.openSetup had no request id and no settings.save.
    [InlineData("""{"version":2,"type":"ui.ready"}""", ShellMessageRejection.UnsupportedVersion)]
    [InlineData("""{"version":3,"type":"ui.ready"}""", ShellMessageRejection.UnsupportedVersion)]
    [InlineData("""{"version":3,"type":"update.check","payload":{"requestId":"a1b2c3d4-0000-4000-8000-000000000001"}}""", ShellMessageRejection.UnsupportedVersion)]
    // Version 4 had no automatic-cut choice in printer.save or the snapshot.
    [InlineData("""{"version":4,"type":"ui.ready"}""", ShellMessageRejection.UnsupportedVersion)]
    [InlineData("""{"version":4,"type":"printer.save","payload":{"requestId":"a1b2c3d4-0000-4000-8000-000000000001","name":"POS-58"}}""", ShellMessageRejection.UnsupportedVersion)]
    // Version 5 had a Printer tab, no restaurant name and one text per update stage.
    [InlineData("""{"version":5,"type":"ui.ready"}""", ShellMessageRejection.UnsupportedVersion)]
    // Version 6 had an overview, a history of separate pages and an action bar.
    [InlineData("""{"version":6,"type":"ui.ready"}""", ShellMessageRejection.UnsupportedVersion)]
    // Version 7 had no light or dark choice, no receipt content and no receipt settings (raised to 8).
    [InlineData("""{"version":7,"type":"ui.ready"}""", ShellMessageRejection.UnsupportedVersion)]
    [InlineData("""{"version":10,"type":"ui.ready"}""", ShellMessageRejection.UnsupportedVersion)]
    [InlineData("""{"version":1,"type":"ui.ready","payload":{}}""", ShellMessageRejection.UnsupportedVersion)]
    [InlineData("""{"version":"1","type":"ui.ready"}""", ShellMessageRejection.UnsupportedVersion)]
    [InlineData("""{"version":1.5,"type":"ui.ready"}""", ShellMessageRejection.UnsupportedVersion)]
    [InlineData("""{"version":9,"type":"ui.ready","method":"Exit"}""", ShellMessageRejection.UnexpectedProperty)]
    [InlineData("""{"version":9,"type":"ui.ready","Type":"x"}""", ShellMessageRejection.UnexpectedProperty)]
    [InlineData("""{"version":9,"type":"ui.ready","type":"snapshot.request"}""", ShellMessageRejection.DuplicateProperty)]
    [InlineData("""{"version":9,"version":9,"type":"ui.ready"}""", ShellMessageRejection.DuplicateProperty)]
    [InlineData("""{"version":9,"type":"ui.ready","payload":[]}""", ShellMessageRejection.InvalidPayload)]
    [InlineData("""{"version":9,"type":"ui.ready","payload":"x"}""", ShellMessageRejection.InvalidPayload)]
    [InlineData("""{"version":9,"type":"ui.ready","payload":{"force":true}}""", ShellMessageRejection.InvalidPayload)]
    [InlineData("""{"version":9,"type":"snapshot.request","payload":{"tab":"settings"}}""", ShellMessageRejection.InvalidPayload)]
    public void RejectsMalformedEnvelopes(string raw, ShellMessageRejection expected)
    {
        Assert.False(ShellMessageParser.TryParse(raw, out var command, out var rejection));

        Assert.Null(command);
        Assert.Equal(expected, rejection);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"culture":"de-DE"}""")]
    [InlineData("""{"culture":"tr-tr"}""")]
    [InlineData("""{"culture":" tr-TR"}""")]
    [InlineData("""{"culture":""}""")]
    [InlineData("""{"culture":null}""")]
    [InlineData("""{"culture":7}""")]
    [InlineData("""{"culture":"tr-TR","path":"C:\\x"}""")]
    [InlineData("""{"culture":"tr-TR","culture":"en-US"}""")]
    [InlineData("""{"Culture":"tr-TR"}""")]
    public void RejectsInvalidLanguagePayloads(string payload)
    {
        Assert.False(ShellMessageParser.TryParse(Command("language.change", payload), out _, out var rejection));
        Assert.Equal(ShellMessageRejection.InvalidPayload, rejection);
    }

    [Fact]
    public void RejectsLanguageChangeWithoutPayload()
    {
        Assert.False(ShellMessageParser.TryParse("""{"version":9,"type":"language.change"}""", out _, out var rejection));
        Assert.Equal(ShellMessageRejection.InvalidPayload, rejection);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{")]
    [InlineData("""{"version":9,"type":"ui.ready",}""")]
    [InlineData("""{"version":1 /* c */,"type":"ui.ready"}""")]
    [InlineData("""{"version":9,"type":"ui.ready"} trailing""")]
    [InlineData("""{'version':1,'type':'ui.ready'}""")]
    public void RejectsMalformedJson(string raw)
    {
        Assert.False(ShellMessageParser.TryParse(raw, out _, out var rejection));
        Assert.Equal(ShellMessageRejection.MalformedJson, rejection);
    }

    [Fact]
    public void RejectsDeeplyNestedPayloadsAsMalformed()
    {
        var raw = """{"version":9,"type":"ui.ready","payload":{"a":{"b":{"c":{"d":1}}}}}""";

        Assert.False(ShellMessageParser.TryParse(raw, out _, out var rejection));
        Assert.Equal(ShellMessageRejection.MalformedJson, rejection);
    }

    [Theory]
    [InlineData("[1,2,3]")]
    [InlineData("\"ui.ready\"")]
    [InlineData("1")]
    [InlineData("null")]
    public void RejectsNonObjectMessages(string raw)
    {
        Assert.False(ShellMessageParser.TryParse(raw, out _, out var rejection));
        Assert.Equal(ShellMessageRejection.NotAnObject, rejection);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void RejectsEmptyMessages(string? raw)
    {
        Assert.False(ShellMessageParser.TryParse(raw, out _, out var rejection));
        Assert.Equal(ShellMessageRejection.Empty, rejection);
    }

    [Fact]
    public void EnforcesThePayloadSizeLimitBeforeParsing()
    {
        var padding = new string(' ', ShellMessageContract.MaxInboundMessageLength);
        var oversized = Command("ui.ready") + padding;
        var atLimit = Command("ui.ready").PadRight(ShellMessageContract.MaxInboundMessageLength);

        Assert.False(ShellMessageParser.TryParse(oversized, out _, out var rejection));
        Assert.Equal(ShellMessageRejection.TooLarge, rejection);
        Assert.True(ShellMessageParser.TryParse(atLimit, out _, out _));
    }
}
