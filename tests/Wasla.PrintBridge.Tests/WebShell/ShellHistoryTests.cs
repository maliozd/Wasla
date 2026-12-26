using System.Text.RegularExpressions;
using Wasla.Application.Printing;
using Wasla.PrintBridge.Localization;
using Wasla.PrintBridge.Models;
using Wasla.PrintBridge.Services;
using Wasla.PrintBridge.WebShell;
using static Wasla.PrintBridge.Tests.WebShell.WebShellTestSupport;

namespace Wasla.PrintBridge.Tests.WebShell;

[Collection(ProcessCultureCollection.Name)]
public sealed partial class ShellHistoryTests : IDisposable
{
    private readonly CultureScope _cultureScope = new();
    private readonly ShellTestRig _rig;
    private readonly PrintBridgeLocalizer _localizer;

    public ShellHistoryTests()
    {
        _rig = new ShellTestRig(Culture());
        _localizer = new PrintBridgeLocalizer(_rig.Culture);
    }

    public void Dispose()
    {
        _rig.Dispose();
        _cultureScope.Dispose();
    }

    [Theory]
    [InlineData(0, 0, 20, true)]
    [InlineData(1, 1, 40, true)]
    // Read from the engine in two requests: the service hands out at most 50 rows at a time.
    [InlineData(3, 3, 80, true)]
    [InlineData(5, 5, 115, false)]
    [InlineData(99, 5, 115, false)]
    [InlineData(-3, 0, 20, true)]
    public async Task TheList_HoldsEverythingUpToTheAskedBlock_NewestFirst(int requested, int page, int count, bool hasNext)
    {
        var jobs = Jobs(115);
        _rig.Engine.History = jobs;

        var result = await _rig.History.QueryAsync(requested, null, TestContext.Current.CancellationToken);

        Assert.Equal(page, result.Page);
        Assert.Equal(ShellHistory.PageSize, result.PageSize);
        Assert.Equal((115, hasNext), (result.Total, result.HasNext));
        Assert.Equal("115 fiş", result.CountLabel);
        Assert.Null(result.Empty);
        Assert.Equal(jobs.Take(count).Select(j => (Guid?)j.JobId), result.Items.Select(i => _rig.History.Resolve(i.Ref)));
    }

    [Fact]
    public async Task TheLongestList_StillKnowsEveryReceiptOnTheScreen()
    {
        _rig.Engine.History = Jobs(2_500);

        var result = await _rig.History.QueryAsync(ShellMessageContract.MaxHistoryPage, null, TestContext.Current.CancellationToken);

        Assert.Equal(2_500, result.Items.Count);
        Assert.All(result.Items, item => Assert.NotNull(_rig.History.Resolve(item.Ref)));
    }

    [Theory]
    [InlineData(null, "PrintHistory.Empty")]
    [InlineData("GTR", "PrintHistory.EmptyFiltered")]
    public async Task AnEmptyList_SaysWhyItIsEmpty(string? search, string expectedKey)
    {
        var result = await _rig.History.QueryAsync(3, search, TestContext.Current.CancellationToken);

        Assert.Empty(result.Days);
        Assert.Equal((0, 0, false, "0 fiş"), (result.Page, result.Total, result.HasNext, result.CountLabel));
        Assert.Equal(_localizer[expectedKey], result.Empty);
        Assert.Empty(result.Items);
    }

    [Theory]
    [InlineData(SupportedCultures.Turkish, "1 fiş|2 fiş|5 fiş|11 fiş|21 fiş|100 fiş|102 fiş")]
    [InlineData(SupportedCultures.English, "1 receipt|2 receipts|5 receipts|11 receipts|21 receipts|100 receipts|102 receipts")]
    [InlineData(SupportedCultures.Russian, "1 чек|2 чека|5 чеков|11 чеков|21 чек|100 чеков|102 чека")]
    [InlineData(SupportedCultures.Arabic, "1 إيصال|2 إيصال|5 إيصالات|11 إيصالًا|21 إيصالًا|100 إيصال|102 إيصال")]
    public void TheCount_UsesTheLanguagesOwnPluralForm(string culture, string expected)
    {
        _rig.Culture.Initialize(culture);

        Assert.Equal(expected, string.Join('|', new[] { 1, 2, 5, 11, 21, 100, 102 }.Select(n => _localizer.GetPlural("Shell.History.Count", n))));
    }

    [Fact]
    public async Task TheSearch_IsForwardedToTheEngine()
    {
        var result = await _rig.History.QueryAsync(0, "  GTR-10  ", TestContext.Current.CancellationToken);

        Assert.True(result.Filtered);
        Assert.Equal((true, "GTR-10"), _rig.Engine.LastHistoryQuery);
    }

    /// <summary>A day's number counts all its receipts, and only the days that have a row in the list are named.</summary>
    [Fact]
    public async Task TheDays_AreCountedWhole_AndNamedAsTheirReceipts()
    {
        var noon = DateTime.Today.AddHours(12);
        _rig.Engine.History = [.. new[] { (0, 3), (1, 22), (2, 4) }.SelectMany(d => Enumerable.Range(0, d.Item2).Select(i => new LocalPrintJobRecord
        {
            JobId = Guid.NewGuid(),
            Status = LocalPrintJobStatus.Printed,
            CreatedAtUtc = noon.AddDays(-d.Item1).AddMinutes(-i).ToUniversalTime()
        }))];

        var first = await _rig.History.QueryAsync(0, null, TestContext.Current.CancellationToken);
        var all = await _rig.History.QueryAsync(1, null, TestContext.Current.CancellationToken);

        Assert.Equal(["3 fiş", "22 fiş"], first.Days.Select(d => d.CountLabel));
        Assert.Equal(["3 fiş", "22 fiş", "4 fiş"], all.Days.Select(d => d.CountLabel));
        Assert.Equal(all.Items.Select(i => i.Day).Distinct(), all.Days.Select(d => d.Day));
        Assert.Equal(_localizer["Shell.History.Today"], all.Days[0].Day);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task BlankSearch_IsNoFilter(string? search)
    {
        var result = await _rig.History.QueryAsync(0, search, TestContext.Current.CancellationToken);

        Assert.False(result.Filtered);
        Assert.Equal((true, (string?)null), _rig.Engine.LastHistoryQuery);
    }

    [Fact]
    public async Task Rows_UseOpaqueHandles_NeverTheServerJobId()
    {
        var jobs = Jobs(3);
        _rig.Engine.History = jobs;

        var first = await _rig.History.QueryAsync(0, null, TestContext.Current.CancellationToken);
        var again = await _rig.History.QueryAsync(0, null, TestContext.Current.CancellationToken);
        var json = ShellMessageSerializer.SerializeHistoryResult(new ShellHistoryResult(NewRequestId(), first), 1);

        Assert.All(first.Items, item => Assert.Matches(HandleRegex(), item.Ref));
        Assert.Equal(3, first.Items.Select(i => i.Ref).Distinct().Count());
        Assert.Equal(first.Items.Select(i => i.Ref), again.Items.Select(i => i.Ref));
        foreach (var job in jobs)
        {
            Assert.DoesNotContain(job.JobId.ToString("D"), json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(job.JobId.ToString("N"), json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(job.OrderId.ToString("D"), json, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(jobs.Select(j => (Guid?)j.JobId), first.Items.Select(i => _rig.History.Resolve(i.Ref)));
    }

    [Theory]
    [InlineData("h0000000000000000")]
    [InlineData("")]
    [InlineData("../../job")]
    [InlineData("4b6f0c8e-1f8a-4f5e-9d9e-0f3a9c000001")]
    public async Task UnknownHandles_ResolveToNothing(string itemRef)
    {
        _rig.Engine.History = Jobs(2);
        await _rig.History.QueryAsync(0, null, TestContext.Current.CancellationToken);

        Assert.Null(_rig.History.Resolve(itemRef));
    }

    [Theory]
    [InlineData(@"Printer not found: \\print-server\Kitchen (token=" + SentinelToken + ")", "Shell.History.Error.Printer")]
    [InlineData("Unable to open printer 'POS-58'. Win32 error 1801", "Shell.History.Error.Printer")]
    [InlineData("Unable to write to printer 'POS-58'.", "Shell.History.Error.Printer")]
    [InlineData("Claim failed: 409 at " + SentinelServerUrl + "/api/print-bridge/jobs", "Shell.History.Error.Server")]
    [InlineData("System.NullReferenceException: Object reference not set", "Shell.History.Error.Generic")]
    [InlineData(null, "Shell.History.Error.Generic")]
    public async Task FailedRows_ShowACategory_NeverTheRawError(string? error, string expectedKey)
    {
        _rig.Engine.History = [Job(LocalPrintJobStatus.Failed, error: error)];

        var page = await _rig.History.QueryAsync(0, null, TestContext.Current.CancellationToken);
        var json = ShellMessageSerializer.SerializeHistoryResult(new ShellHistoryResult(NewRequestId(), page), 1);

        var item = Assert.Single(page.Items);
        Assert.Equal("failed", item.Status);
        Assert.Equal(_localizer[expectedKey], item.Detail);
        Assert.Equal(_localizer["JobStatus.Failed"], item.StatusLabel);
        Assert.False(item.CanReprint);
        foreach (var leak in new[] { "print-server", SentinelToken, SentinelServerUrl, "secret-host", "Exception", "Win32", "Claim failed", "mark-printed", "Unable to", "Object reference" })
            Assert.DoesNotContain(leak, json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AReceiptThatPrintedButCouldNotBeReported_IsNotCalledUnprinted()
    {
        _rig.Engine.History = [Job(LocalPrintJobStatus.Failed, error: "mark-printed: HttpRequestException secret-host.internal")];

        var page = await _rig.History.QueryAsync(0, null, TestContext.Current.CancellationToken);

        var item = Assert.Single(page.Items);
        Assert.Equal((ShellReceiptStatuses.Unreported, _localizer["JobStatus.Unreported"]), (item.Status, item.StatusLabel));
        Assert.Equal(_localizer["Shell.History.Error.Unreported"], item.Detail);
        Assert.False(item.CanReprint);
        Assert.DoesNotContain("secret-host", ShellMessageSerializer.SerializeHistoryResult(new ShellHistoryResult(NewRequestId(), page), 1), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SkippedDryRunAndPrintedRows_AreDescribedAndOnlyPrintedRowsCanBeReprinted()
    {
        _rig.Engine.History =
        [
            Job(LocalPrintJobStatus.Skipped),
            Job(LocalPrintJobStatus.Printed, note: "Dry run"),
            Job(LocalPrintJobStatus.Printed),
            Job(LocalPrintJobStatus.Printing),
            Job(LocalPrintJobStatus.Received),
            Job(LocalPrintJobStatus.Printing, note: PrintBridgeRuntime.InWindowsQueueNote),
            Job(LocalPrintJobStatus.Failed, error: "Not printed (checked by the user)", note: PrintBridgeRuntime.NotPrintedByUserNote)
        ];

        var items = (await _rig.History.QueryAsync(0, null, TestContext.Current.CancellationToken)).Items;

        Assert.Equal(["skipped", "printed", "printed", "printing", "pending", "pending", "failed"], items.Select(i => i.Status));
        Assert.Equal(
            [
                _localizer["Shell.History.Skipped"], _localizer["Shell.History.DryRun"], null, null, null,
                _localizer["Shell.History.InWindowsQueue"], _localizer["Shell.History.Error.CheckedByUser"]
            ],
            items.Select(i => i.Detail));
        Assert.Equal([false, true, true, false, false, false, false], items.Select(i => i.CanReprint));
        Assert.All(items, i => Assert.Equal(_localizer["JobStatus." + char.ToUpperInvariant(i.Status[0]) + i.Status[1..]], i.StatusLabel));
    }

    [Fact]
    public async Task UncertainRows_AreShownAsNeedingACheck_AndOnlyThoseThisComputerCanReportAreResolvable()
    {
        // WAS-61: a receipt whose paper outcome is unknown is never hidden; the user resolves it, or Wasla does when the
        // connection that claimed it was replaced.
        _rig.Engine.History =
        [
            Job(LocalPrintJobStatus.Uncertain),
            Job(LocalPrintJobStatus.Uncertain, note: PrintBridgeRuntime.UncertainResolveInWaslaNote)
        ];

        var items = (await _rig.History.QueryAsync(0, null, TestContext.Current.CancellationToken)).Items;

        Assert.Equal(["uncertain", "uncertain"], items.Select(i => i.Status));
        Assert.Equal([_localizer["Shell.History.Uncertain"], _localizer["Shell.History.UncertainInWasla"]], items.Select(i => i.Detail));
        Assert.Equal([true, false], items.Select(i => i.CanResolve));
        Assert.All(items, i => Assert.False(i.CanReprint));
        Assert.All(items, i => Assert.Equal(_localizer["JobStatus.Uncertain"], i.StatusLabel));
        Assert.NotEqual("JobStatus.Uncertain", items[0].StatusLabel);
    }

    [Fact]
    public async Task AnOrderWithoutCodes_ShowsTheShortJobId()
    {
        var job = new LocalPrintJobRecord { JobId = Guid.NewGuid(), Status = LocalPrintJobStatus.Printed, CreatedAtUtc = DateTime.UtcNow };
        _rig.Engine.History = [job];

        var item = Assert.Single((await _rig.History.QueryAsync(0, null, TestContext.Current.CancellationToken)).Items);

        Assert.Equal((string.Empty, job.ShortJobId), (item.Number, item.Codes));
        Assert.Equal(_localizer.GetShortPlatform(null), item.Platform);
    }

    /// <summary>
    /// WAS-358: the restaurant's own number is the first code, and only digits; an order from before it has the
    /// platform's codes alone.
    /// </summary>
    [Theory]
    [InlineData("47 · 10482213907 · 2K7", "47", "10482213907 · 2K7")]
    [InlineData("46 · x7kd-2614", "46", "x7kd-2614")]
    [InlineData("10482213907", "", "10482213907")]
    [InlineData("x7kd-2614", "", "x7kd-2614")]
    [InlineData("x7kd-2614 · 2K7", "", "x7kd-2614 · 2K7")]
    [InlineData(" · 2K7", "", "· 2K7")]
    public async Task TheOwnOrderNumber_IsShownApartFromThePlatformsCodes(string display, string number, string codes)
    {
        _rig.Engine.History = [Job(LocalPrintJobStatus.Printed, display: display)];

        var item = Assert.Single((await _rig.History.QueryAsync(0, null, TestContext.Current.CancellationToken)).Items);

        Assert.Equal((number, codes), (item.Number, item.Codes));
    }

    [Theory]
    [InlineData(SupportedCultures.Turkish, "Bugün|Dün · 9 Ekim Cuma|8 Ekim Perşembe")]
    [InlineData(SupportedCultures.English, "Today|Yesterday · Friday, October 9|Thursday, October 8")]
    [InlineData(SupportedCultures.Arabic, "اليوم|أمس · الجمعة 9 أكتوبر|الخميس 8 أكتوبر")]
    [InlineData(SupportedCultures.Russian, "Сегодня|Вчера · 9 октября, пятница|8 октября, четверг")]
    public void EachReceipt_KnowsItsDayAndTime_OnThisComputer(string culture, string expected)
    {
        _rig.Culture.Initialize(culture);
        var now = new DateTime(2026, 10, 10, 0, 5, 0, DateTimeKind.Local);
        var receipts = new ShellReceipts(_localizer, _rig.Culture, _ => "h0123456789abcdef", () => now);
        ShellReceipt At(DateTime local) => receipts.Create(new LocalPrintJobRecord { JobId = Guid.NewGuid(), Status = LocalPrintJobStatus.Received, CreatedAtUtc = local.ToUniversalTime() });

        // Five minutes ago is yesterday already.
        var shown = new[] { now, now.AddMinutes(-10), now.AddDays(-2) }.Select(At).ToArray();

        Assert.Equal(expected, string.Join('|', shown.Select(r => string.Concat(r.Day.Where(c => c is not ('\u200E' or '\u200F'))))));
        Assert.Equal(["00:05", "23:55", "00:05"], shown.Select(r => r.Time));
        Assert.Equal([true, false, false], shown.Select(r => r.Today));
    }

    /// <summary>
    /// The list has little room, so Trendyol's name is the short one of the brand (WAS-327); it is the same in every
    /// language and looked up by the payload's enum name.
    /// </summary>
    [Theory]
    [InlineData(SupportedCultures.Turkish)]
    [InlineData(SupportedCultures.English)]
    [InlineData(SupportedCultures.Arabic)]
    [InlineData(SupportedCultures.Russian)]
    public async Task PlatformNames_AreTheShortBrandNames_InEveryLanguage(string culture)
    {
        _rig.Culture.Initialize(culture);
        _rig.Engine.History = Jobs(2);
        _rig.Engine.History[0].Platform = "TrendyolYemek";

        var items = (await _rig.History.QueryAsync(0, null, TestContext.Current.CancellationToken)).Items;

        Assert.Equal(
            ["Trendyol Go", ReceiptPlatformNames.Yemeksepeti],
            items.Select(i => i.Platform).Order(StringComparer.Ordinal));
    }

    /// <summary>The page is told which logo to show; a platform without one keeps its name.</summary>
    [Theory]
    [InlineData("TrendyolYemek", ShellPlatformLogos.TrendyolGo)]
    [InlineData("Yemeksepeti", ShellPlatformLogos.Yemeksepeti)]
    [InlineData("AnotherPlatform", null)]
    [InlineData(null, null)]
    public async Task APlatformWithALogo_NamesIt(string? platform, string? logo)
    {
        _rig.Engine.History = Jobs(1);
        _rig.Engine.History[0].Platform = platform!;

        var item = Assert.Single((await _rig.History.QueryAsync(0, null, TestContext.Current.CancellationToken)).Items);

        Assert.Equal(logo, item.Logo);
        Assert.Equal(_localizer.GetShortPlatform(platform), item.Platform);
    }

    [Fact]
    public void HistoryModel_CarriesNoReceiptContentIdsOrErrors()
    {
        var names = typeof(ShellReceipt).GetProperties().Select(p => p.Name)
            .Concat(typeof(ShellHistoryPage).GetProperties().Select(p => p.Name))
            .ToArray();

        foreach (var forbidden in new[] { "JobId", "OrderId", "Error", "Payload", "Receipt", "Token", "Url", "Path", "Machine" })
            Assert.DoesNotContain(names, n => n.Contains(forbidden, StringComparison.OrdinalIgnoreCase));
    }

    private static LocalPrintJobRecord[] Jobs(int count) =>
        Enumerable.Range(1, count)
            .Select(i => new LocalPrintJobRecord
            {
                JobId = Guid.NewGuid(),
                OrderId = Guid.NewGuid(),
                OrderDisplay = $"GTR-{1000 + i}",
                Platform = "Yemeksepeti",
                PrinterName = "POS-58",
                Status = LocalPrintJobStatus.Printed,
                CreatedAtUtc = DateTime.UtcNow.AddMinutes(-i),
                PrintedAtUtc = DateTime.UtcNow.AddMinutes(-i)
            })
            .ToArray();

    private int _jobs;

    /// <summary>One receipt; each further one is a second older, as the list is sorted by time.</summary>
    private LocalPrintJobRecord Job(LocalPrintJobStatus status, string? error = null, string? note = null, string display = "GTR-1001") =>
        new()
        {
            JobId = Guid.NewGuid(),
            OrderDisplay = display,
            PrinterName = "POS-58",
            Status = status,
            CreatedAtUtc = DateTime.UtcNow.AddSeconds(-_jobs++),
            ErrorMessage = error,
            StatusNote = note
        };

    [GeneratedRegex("^h[0-9a-f]{16}$")]
    private static partial Regex HandleRegex();
}
