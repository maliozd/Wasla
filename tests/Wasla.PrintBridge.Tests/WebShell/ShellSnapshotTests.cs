using System.Text.Json;
using System.Text.Json.Nodes;
using Wasla.PrintBridge.Localization;
using Wasla.PrintBridge.Models;
using Wasla.PrintBridge.WebShell;
using static Wasla.PrintBridge.Tests.WebShell.WebShellTestSupport;

namespace Wasla.PrintBridge.Tests.WebShell;

[Collection(ProcessCultureCollection.Name)]
public sealed class ShellSnapshotTests : IDisposable
{
    private readonly CultureScope _cultureScope = new();

    public void Dispose() => _cultureScope.Dispose();

    public static TheoryData<BridgeServerConnectionStatus, PrintBridgeRuntimeIssueCode?, bool, string> ConnectionCases => new()
    {
        { BridgeServerConnectionStatus.Connected, null, true, ShellConnectionStates.Online },
        { BridgeServerConnectionStatus.Disconnected, null, true, ShellConnectionStates.Connecting },
        { BridgeServerConnectionStatus.Stopped, null, false, ShellConnectionStates.Stopped },
        { BridgeServerConnectionStatus.NotConfigured, null, false, ShellConnectionStates.NotConfigured },
        { BridgeServerConnectionStatus.Error, PrintBridgeRuntimeIssueCode.ServerUnreachable, true, ShellConnectionStates.Offline },
        { BridgeServerConnectionStatus.Error, PrintBridgeRuntimeIssueCode.SslError, true, ShellConnectionStates.Error },
        { BridgeServerConnectionStatus.Error, PrintBridgeRuntimeIssueCode.EndpointNotFound, true, ShellConnectionStates.Error },
        { BridgeServerConnectionStatus.Error, PrintBridgeRuntimeIssueCode.RequestFailed, true, ShellConnectionStates.Error },
        { BridgeServerConnectionStatus.Error, PrintBridgeRuntimeIssueCode.Unexpected, true, ShellConnectionStates.Error },
        { BridgeServerConnectionStatus.Error, PrintBridgeRuntimeIssueCode.ReconnectRequired, false, ShellConnectionStates.Error },
        { BridgeServerConnectionStatus.Error, PrintBridgeRuntimeIssueCode.DisabledByAdmin, true, ShellConnectionStates.Error },
        { BridgeServerConnectionStatus.Error, PrintBridgeRuntimeIssueCode.DuplicateInstallation, false, ShellConnectionStates.Error },
        // A blocking lifecycle issue wins even if the engine still reports no configuration.
        { BridgeServerConnectionStatus.NotConfigured, PrintBridgeRuntimeIssueCode.ReconnectRequired, false, ShellConnectionStates.Error }
    };

    [Theory]
    [MemberData(nameof(ConnectionCases))]
    public void ConnectionState_MapsEngineTruth(
        BridgeServerConnectionStatus connection,
        PrintBridgeRuntimeIssueCode? issueCode,
        bool running,
        string expected)
    {
        var issue = issueCode is null ? null : new PrintBridgeRuntimeIssue(issueCode.Value);

        Assert.Equal(expected, ShellSnapshotFactory.MapConnectionState(Status(connection, issue, running)));
    }

    [Fact]
    public void EveryMappedState_IsOneThePageKnows()
    {
        foreach (var row in ConnectionCases)
            Assert.Contains(row.Data.Item4, ShellConnectionStates.All);
    }

    [Fact]
    public void BlockingIssue_UsesTheExistingLocalizedTitleAndDetail()
    {
        var culture = Culture();
        var snapshot = Factory(culture).Create(Status(
            BridgeServerConnectionStatus.Error,
            new PrintBridgeRuntimeIssue(PrintBridgeRuntimeIssueCode.DisabledByAdmin)));
        var localizer = new PrintBridgeLocalizer(culture);

        Assert.Equal(ShellConnectionStates.Error, snapshot.Connection.State);
        Assert.Equal(localizer["RuntimeIssue.DisabledByAdmin.Title"], snapshot.Printing.Title);
        Assert.Equal(localizer["RuntimeIssue.DisabledByAdmin.Detail"], snapshot.Printing.Message);
        Assert.Equal(localizer["RuntimeIssue.DisabledByAdmin.Detail"], snapshot.Connection.Summary);
    }

    [Fact]
    public void UnexpectedErrors_NeverExposeRawExceptionText()
    {
        const string raw = "System.Net.Http.HttpRequestException: secret-host.internal:4431 refused, X-PrintBridge-Token=abc";
        using var rig = new ShellTestRig(Culture());
        var snapshot = rig.Factory.Create(Status(BridgeServerConnectionStatus.Error, PrintBridgeRuntimeIssue.FromRaw(raw)));

        var json = ShellMessageSerializer.SerializePayload(snapshot);

        var expected = new PrintBridgeLocalizer(rig.Culture)["Shell.Detail.UnexpectedError"];
        Assert.Equal((ShellPrintingStates.Problem, expected), (snapshot.Printing.State, snapshot.Printing.Message));
        Assert.Equal(expected, snapshot.Connection.Summary);
        Assert.DoesNotContain("secret-host", json, StringComparison.Ordinal);
        Assert.DoesNotContain("HttpRequestException", json, StringComparison.Ordinal);
    }

    [Fact]
    public void SerializedSnapshot_ContainsNoTokenServerUrlOrInstallationIdentity()
    {
        // The factory reads the live settings (printer, test mode, whether a token exists), so give it real ones.
        using var rig = new ShellTestRig(Culture(), ShellTestRig.NewSettings(SentinelToken));
        var snapshot = rig.Factory.Create(Status());

        var json = ShellMessageSerializer.SerializeSnapshotMessage(snapshot, 7);
        var withoutStrings = JsonNode.Parse(json)!.AsObject();
        withoutStrings["payload"]!.AsObject().Remove("strings");

        Assert.DoesNotContain(SentinelToken, json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SENTINEL", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(SentinelServerUrl, json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sentinel-tenant", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("QA-MACHINE", json, StringComparison.Ordinal);
        Assert.DoesNotContain(Environment.MachineName, json, StringComparison.OrdinalIgnoreCase);
        // Outside the static UI strings (which may explain what a token is), no field names or values mention one.
        Assert.DoesNotContain("token", withoutStrings.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("serverUrl", withoutStrings.ToJsonString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SnapshotModel_HasNoCredentialOrTenantFields()
    {
        var forbidden = new[] { "token", "secret", "password", "serverurl", "url", "installation", "tenant", "credential", "machine", "path" };
        var types = new[]
        {
            typeof(ShellSnapshot), typeof(ShellConnectionView), typeof(ShellPrintingView), typeof(ShellPrintingAction),
            typeof(ShellPrinterView), typeof(ShellReceipt), typeof(ShellLanguageOption), typeof(ShellHostMessage<ShellSnapshot>),
            typeof(ShellActionsView), typeof(ShellBusyState), typeof(ShellDiagnosticsView),
            typeof(ShellHistoryPage), typeof(ShellHistoryResult), typeof(ShellOperationResultView),
            typeof(ShellOperationalView), typeof(ShellSecondsSetting), typeof(ShellNavigateView), typeof(ShellUpdateView),
            typeof(ShellUpdateActionsView), typeof(ShellUpdateBusyView)
        };

        foreach (var property in types.SelectMany(t => t.GetProperties()))
        {
            foreach (var word in forbidden)
                Assert.DoesNotContain(word, property.Name, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Envelope_UsesTheVersionedCamelCaseContract()
    {
        var snapshot = Factory(Culture()).Create(Status());

        var root = JsonNode.Parse(ShellMessageSerializer.SerializeSnapshotMessage(snapshot, 3))!.AsObject();

        Assert.Equal(["version", "type", "sequence", "payload"], root.Select(p => p.Key));
        Assert.Equal(ShellMessageContract.Version, root["version"]!.GetValue<int>());
        Assert.Equal("snapshot.updated", root["type"]!.GetValue<string>());
        Assert.Equal(3, root["sequence"]!.GetValue<long>());
    }

    [Fact]
    public async Task SerializedShape_MatchesTheSharedFixtureUsedByThePageTests()
    {
        var fixturePath = Path.Combine(FindRepositoryRoot(), "tests", "Wasla.PrintBridge.Tests", "WebShell", "shell-snapshot.fixture.json");
        var fixture = JsonNode.Parse(File.ReadAllText(fixturePath))!;
        var printed = new LocalPrintJobRecord
        {
            JobId = Guid.NewGuid(),
            OrderDisplay = "47 · 10482213907 · 2K7",
            Platform = "TrendyolYemek",
            Status = LocalPrintJobStatus.Printed,
            CreatedAtUtc = DateTime.UtcNow,
            PrintedAtUtc = DateTime.UtcNow
        };
        var toCheck = new LocalPrintJobRecord
        {
            JobId = Guid.NewGuid(),
            OrderDisplay = "45 · 10482209355 · 8F1",
            Platform = "TrendyolYemek",
            Status = LocalPrintJobStatus.Uncertain,
            CreatedAtUtc = DateTime.UtcNow
        };
        // A problem, a receipt to check and a discovered printer list, so every optional value and array is populated.
        using var rig = new ShellTestRig(Culture());
        await rig.Catalog.RefreshAsync(TestContext.Current.CancellationToken);
        var snapshot = rig.Factory.Create(Status(
            BridgeServerConnectionStatus.Error,
            new PrintBridgeRuntimeIssue(PrintBridgeRuntimeIssueCode.ServerUnreachable),
            lastReceipt: printed,
            receiptToCheck: toCheck));
        var actual = JsonNode.Parse(ShellMessageSerializer.SerializeSnapshotMessage(snapshot, 1))!;

        Assert.Equal(Shape(fixture), Shape(actual));
    }

    [Fact]
    public void Strings_CarryEveryPageLabelWithoutPlaceholders()
    {
        var snapshot = Factory(Culture(SupportedCultures.Russian)).Create(Status());

        Assert.Equal(ShellSnapshotFactory.StringKeys.Order(), snapshot.Strings.Keys.Order());
        foreach (var (key, value) in snapshot.Strings)
        {
            Assert.False(string.IsNullOrWhiteSpace(value), key);
            Assert.NotEqual(key, value);
            Assert.DoesNotMatch(@"\{\d+\}", value);
        }
    }

    [Theory]
    [InlineData(SupportedCultures.Turkish, "ltr")]
    [InlineData(SupportedCultures.English, "ltr")]
    [InlineData(SupportedCultures.Arabic, "rtl")]
    [InlineData(SupportedCultures.Russian, "ltr")]
    public void Culture_AndDirection_FollowTheHostCulture(string culture, string direction)
    {
        var snapshot = Factory(Culture(culture)).Create(Status());

        Assert.Equal(culture, snapshot.Culture);
        Assert.Equal(direction, snapshot.Direction);
        Assert.Equal(SupportedCultures.All, snapshot.Languages.Select(l => l.Culture));
    }

    [Fact]
    public void LastReceipt_IsShownOnlyOnItsOwnDay()
    {
        var factory = Factory(Culture());
        LocalPrintJobRecord Printed(DateTime localTime) => new()
        {
            JobId = Guid.NewGuid(),
            OrderDisplay = "47 · 10482213907 · 2K7",
            Status = LocalPrintJobStatus.Printed,
            CreatedAtUtc = localTime.ToUniversalTime(),
            PrintedAtUtc = localTime.ToUniversalTime()
        };

        // A few seconds before midnight on either side of the call would still be today or yesterday for both.
        Assert.Equal("47", factory.Create(Status(lastReceipt: Printed(DateTime.Now))).LastReceipt!.Number);
        Assert.Null(factory.Create(Status(lastReceipt: Printed(DateTime.Now.AddDays(-2)))).LastReceipt);
        Assert.Null(factory.Create(Status()).LastReceipt);
    }

    [Fact]
    public void ReceiptsVersion_ChangesWithTheReceipts_AndWithNothingElse()
    {
        var factory = Factory(Culture());
        var job = new LocalPrintJobRecord { JobId = Guid.NewGuid(), Status = LocalPrintJobStatus.Printing, CreatedAtUtc = DateTime.UtcNow };
        string Version(PrintBridgeRuntimeStatus status) => factory.Create(status).ReceiptsVersion;

        var before = Version(Status(jobs: [job]));

        Assert.Equal(before, Version(Status(jobs: [job])));
        Assert.Equal(before, Version(Status(
            BridgeServerConnectionStatus.Error,
            new PrintBridgeRuntimeIssue(PrintBridgeRuntimeIssueCode.ServerUnreachable),
            jobs: [job],
            printerHealth: PrinterHealthStatus.Offline,
            lastContactUtc: DateTime.UtcNow)));

        Assert.NotEqual(before, Version(Status(jobs: [])));
        Assert.NotEqual(before, Version(Status(jobs: [job], lastReceipt: job)));
        Assert.NotEqual(before, Version(Status(jobs: [job], receiptToCheck: job)));
        // The user's answer to a check changes only the note and the status of an older job.
        job.StatusNote = "checked";
        var noted = Version(Status(jobs: [job]));
        Assert.NotEqual(before, noted);
        job.Status = LocalPrintJobStatus.Printed;
        Assert.NotEqual(noted, Version(Status(jobs: [job])));
        Assert.DoesNotContain(job.JobId.ToString("N"), before, StringComparison.OrdinalIgnoreCase);
    }

    private static string Shape(JsonNode? node) => node switch
    {
        JsonObject obj => "{" + string.Join(",", obj.Select(p => p.Key + ":" + Shape(p.Value))) + "}",
        JsonArray array => "[" + (array.Count > 0 ? Shape(array[0]) : string.Empty) + "]",
        JsonValue value => value.GetValueKind() switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.Number => "number",
            JsonValueKind.True or JsonValueKind.False => "bool",
            _ => "null"
        },
        null => "null",
        _ => "?"
    };
}
