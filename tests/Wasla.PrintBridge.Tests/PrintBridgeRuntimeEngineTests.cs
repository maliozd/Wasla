using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.PrintBridge.Configuration;
using Wasla.PrintBridge.Models;
using Wasla.PrintBridge.Options;
using Wasla.PrintBridge.Printing;
using Wasla.PrintBridge.Services;

namespace Wasla.PrintBridge.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PrintBridgeDataRootCollection
{
    public const string Name = "Print Bridge isolated data root";
}

/// <summary>
/// Drives the real <see cref="PrintBridgeRuntime"/> from Wasla.PrintBridge.Core against a fake Wasla API
/// and a fake printer. Every path is redirected to a temporary directory, so the machine's real settings,
/// device token and print history are never read or written, and nothing is sent to a physical printer.
/// </summary>
[Collection(PrintBridgeDataRootCollection.Name)]
public sealed class PrintBridgeRuntimeEngineTests : IDisposable
{
    private const string ServerUrl = "http://print-bridge.test";
    private const string FakeToken = "test-token-not-a-real-credential";

    // Each test disposes its engine (which waits for the polling loop) before this root is released.
    private readonly IsolatedDataRoot _dataRoot = new("wasla-pb-engine-tests");

    public void Dispose() => _dataRoot.Dispose();

    [Fact]
    public void PollingDefaults_AreUnchanged()
    {
        var options = new PrintBridgeOptions();

        Assert.Equal(5, options.IdlePollIntervalSeconds);
        Assert.Equal(1, options.BusyPollIntervalSeconds);
        Assert.Equal(15, options.ErrorPollIntervalSeconds);
        Assert.Equal(3, options.MaxJobsPerPoll);
    }

    [Fact]
    public void Paths_AreRedirectedToTheIsolatedTestRoot()
    {
        Assert.StartsWith(_dataRoot.Path, PrintBridgePaths.ProgramDataConfigPath, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(_dataRoot.Path, PrintBridgePaths.ProgramDataHistoryPath, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(_dataRoot.Path, PrintBridgePaths.ProgramDataLogDirectory, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Start_WhenAlreadyRunning_DoesNotStartASecondPollingLoop()
    {
        var api = new FakeWaslaApi { HoldHealthRequests = true };
        using var harness = CreateHarness(api, dryRun: true);

        harness.Runtime.Start();
        harness.Runtime.Start();
        await api.FirstHealthRequest.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        Assert.True(harness.Runtime.IsRunning);
        Assert.Equal(1, api.CountRequests("api/print-bridge/health"));
        Assert.Equal(1, api.MaxConcurrentHealthRequests);

        api.ReleaseHealthRequests();
        await harness.Runtime.StopAsync();
    }

    [Fact]
    public async Task PendingJob_IsClaimedThenPrintedWithItsCopyCountThenMarkedPrinted()
    {
        var jobId = Guid.NewGuid();
        var api = new FakeWaslaApi();
        api.EnqueueJob(jobId, copyCount: 2);
        using var harness = CreateHarness(api, dryRun: false);

        harness.Runtime.Start();
        // JobFinished fires when mark-printed arrives; stopping before the runtime has read the response would
        // cancel that request. The next poll proves the job is completely handled.
        await api.JobFinished.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await api.PolledAfterJobFinished.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await harness.Runtime.StopAsync();

        // One Windows job per copy (WAS-216 tracks each), all on the selected printer.
        Assert.Equal(2, harness.Printer.Calls.Count);
        Assert.All(harness.Printer.Calls, print =>
        {
            Assert.Equal(harness.PrinterName, print.PrinterName);
            Assert.Equal(1, print.CopyCount);
        });
        Assert.Equal(
            new[]
            {
                $"api/print-bridge/jobs/{jobId:D}/mark-printing",
                $"api/print-bridge/jobs/{jobId:D}/mark-printed"
            },
            api.JobActionPaths(jobId));

        var job = Assert.Single(harness.Runtime.GetStatus().RecentJobs);
        Assert.Equal(LocalPrintJobStatus.Printed, job.Status);
        Assert.Equal("QA-1001", job.OrderDisplay);
    }

    /// <summary>WAS-362: the preview's text is the printed text, and none of it stays on this computer.</summary>
    [Fact]
    public async Task ReceiptText_IsExactlyWhatWasPrinted_AndIsNotKeptOnDisk()
    {
        const string payload = """
            {"tenantDisplayName":"QA","platform":"Yemeksepeti","externalOrderCode":"QA-1001","customerName":"Sentinel Customer","totalAmount":10.0,
             "template":{"showCustomerName":true,"language":"tr"}}
            """;
        var jobId = Guid.NewGuid();
        var api = new FakeWaslaApi();
        api.EnqueueJob(jobId, copyCount: 1, payload);
        using var harness = CreateHarness(api, dryRun: false);
        harness.Runtime.Start();
        await api.JobFinished.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await api.PolledAfterJobFinished.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await harness.Runtime.StopAsync();

        Assert.Null(await harness.Runtime.GetReceiptAsync(jobId, TestContext.Current.CancellationToken));
        api.ReceiptPayloads[jobId] = payload;
        var receipt = await harness.Runtime.GetReceiptAsync(jobId, TestContext.Current.CancellationToken);
        var text = receipt!.Text;
        Assert.Null(receipt.Picture);

        Assert.Contains("Sentinel Customer", text, StringComparison.Ordinal);
        // The printed data ends with the empty lines that feed the paper out; the text is the same up to there.
        Assert.Equal(Assert.Single(harness.Printer.Calls).Text.TrimEnd(), text.TrimEnd());
        // A job this computer never handled is not asked for.
        var requests = api.JobActionPaths(jobId).Length;
        Assert.Null(await harness.Runtime.GetReceiptAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));
        Assert.Equal(requests, api.JobActionPaths(jobId).Length);
        foreach (var file in Directory.EnumerateFiles(_dataRoot.Path, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain("Sentinel Customer", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    /// <summary>A reprint asked for in the app does not wait for the next poll, here a minute away, and prints once.</summary>
    [Fact]
    public async Task Reprint_IsPrintedAtOnce_AndNotAtTheNextPoll()
    {
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        var api = new FakeWaslaApi { ReprintCreates = second };
        api.EnqueueJob(first, copyCount: 1);
        using var harness = CreateHarness(api, dryRun: false, bridge =>
        {
            bridge.BusyPollIntervalSeconds = 1;
            bridge.IdlePollIntervalSeconds = 60;
        });
        harness.Runtime.Start();
        await api.PolledAfterJobFinished.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        await harness.Runtime.ReprintJobAsync(first, TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => harness.Runtime.GetStatus().RecentJobs.Any(j => j.JobId == second && j.Status == LocalPrintJobStatus.Printed));
        var polls = api.CountRequests("api/print-bridge/jobs/pending");
        await harness.Runtime.StopAsync();

        Assert.Equal(2, harness.Printer.Calls.Count);
        Assert.InRange(polls, 3, 4);
    }

    [Fact]
    public async Task ClaimSkipped_DoesNotPrintAndDoesNotMarkPrinted()
    {
        var jobId = Guid.NewGuid();
        var api = new FakeWaslaApi { ClaimResult = (Success: false, Skipped: true) };
        api.EnqueueJob(jobId, copyCount: 1);
        using var harness = CreateHarness(api, dryRun: false);

        harness.Runtime.Start();
        await api.ClaimAttempted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => harness.Runtime.GetStatus().RecentJobs.Any(j => j.Status == LocalPrintJobStatus.Skipped));
        await harness.Runtime.StopAsync();

        Assert.Empty(harness.Printer.Calls);
        Assert.Equal(new[] { $"api/print-bridge/jobs/{jobId:D}/mark-printing" }, api.JobActionPaths(jobId));
    }

    [Fact]
    public async Task PrinterFailure_MarksTheJobFailedAndNeverPrinted()
    {
        var jobId = Guid.NewGuid();
        var api = new FakeWaslaApi();
        api.EnqueueJob(jobId, copyCount: 1);
        using var harness = CreateHarness(api, dryRun: false);
        harness.Printer.FailWith = new InvalidOperationException("Paper out");

        harness.Runtime.Start();
        await api.JobFinished.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await harness.Runtime.StopAsync();

        Assert.Equal(
            new[]
            {
                $"api/print-bridge/jobs/{jobId:D}/mark-printing",
                $"api/print-bridge/jobs/{jobId:D}/mark-failed"
            },
            api.JobActionPaths(jobId));
        Assert.Equal(LocalPrintJobStatus.Failed, Assert.Single(harness.Runtime.GetStatus().RecentJobs).Status);
    }

    [Fact]
    public async Task DryRun_SkipsThePrinterButStillCompletesTheJob()
    {
        var jobId = Guid.NewGuid();
        var api = new FakeWaslaApi();
        api.EnqueueJob(jobId, copyCount: 3);
        using var harness = CreateHarness(api, dryRun: true);

        harness.Runtime.Start();
        await api.JobFinished.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await harness.Runtime.StopAsync();

        Assert.Empty(harness.Printer.Calls);
        Assert.Contains($"api/print-bridge/jobs/{jobId:D}/mark-printed", api.JobActionPaths(jobId));
        Assert.True(File.Exists(Path.Combine(_dataRoot.Path, "logs", "test-receipts", $"receipt-{jobId:N}.txt")));
    }

    [Fact]
    public async Task ReconnectRequiredResponse_ClearsOnlyTheTokenAndStopsPolling()
    {
        var api = new FakeWaslaApi { HealthFailure = (HttpStatusCode.Unauthorized, "device_auth_invalid") };
        using var harness = CreateHarness(api, dryRun: true);

        harness.Runtime.Start();
        await WaitUntilAsync(() => !harness.Runtime.IsRunning);

        var status = harness.Runtime.GetStatus();
        Assert.Equal(PrintBridgeRuntimeIssueCode.ReconnectRequired, status.LastIssue?.Code);
        Assert.False(status.IsConnected);
        Assert.Equal(string.Empty, harness.Holder.Connection.AgentToken);
        Assert.Equal(ServerUrl, harness.Holder.Connection.ServerUrl);
        Assert.Equal(harness.PrinterName, harness.Holder.Bridge.PrinterName);

        var persisted = File.ReadAllText(PrintBridgePaths.ProgramDataConfigPath);
        Assert.DoesNotContain(FakeToken, persisted, StringComparison.Ordinal);
        Assert.Equal(1, api.CountRequests("api/print-bridge/health"));
    }

    /// <summary>
    /// WAS-299: the server answers 429 while its network is over the limit of wrong tokens. That says nothing about this
    /// device: it keeps its token and its place, and is connected again at a later poll.
    /// </summary>
    [Fact]
    public async Task TooManyRequests_KeepsTheTokenAndKeepsPolling()
    {
        var api = new FakeWaslaApi { HealthFailure = (HttpStatusCode.TooManyRequests, "too_many_requests") };
        using var harness = CreateHarness(api, dryRun: true);

        harness.Runtime.Start();
        await WaitUntilAsync(() => api.CountRequests("api/print-bridge/health") >= 2);

        Assert.True(harness.Runtime.IsRunning);
        Assert.Equal(PrintBridgeRuntimeIssueCode.RequestFailed, harness.Runtime.GetStatus().LastIssue?.Code);
        Assert.Equal(FakeToken, harness.Holder.Connection.AgentToken);

        api.HealthFailure = null;
        await WaitUntilAsync(() => harness.Runtime.GetStatus().IsConnected);
        await harness.Runtime.StopAsync();
        Assert.Equal(FakeToken, new PrintBridgeSettingsStore().Load().Wasla.AgentToken);
    }

    /// <summary>WAS-299: a claim or a result answered 429 is sent again later; the receipt is printed once.</summary>
    [Theory]
    [InlineData("mark-printing")]
    [InlineData("mark-printed")]
    public async Task TooManyRequests_ForAClaimOrAResult_PrintsOnceAndReportsPrinted(string action)
    {
        var jobId = Guid.NewGuid();
        var api = new FakeWaslaApi { RefuseOnce = action };
        api.EnqueueJob(jobId, copyCount: 1);
        using var harness = CreateHarness(api, dryRun: false);
        harness.Runtime.JournalRetryInterval = TimeSpan.Zero;

        harness.Runtime.Start();
        await WaitUntilAsync(() => api.RefuseOnce is null);
        // A refused claim leaves the job Pending on the server, which offers it again.
        if (action == "mark-printing")
            api.EnqueueJob(jobId, copyCount: 1);
        await api.JobFinished.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await api.PolledAfterJobFinished.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await harness.Runtime.StopAsync();

        Assert.Single(harness.Printer.Calls);
        var actions = api.JobActionPaths(jobId).Select(path => path.Split('/')[^1]).ToArray();
        Assert.Equal(
            action == "mark-printing" ? ["mark-printing", "mark-printing", "mark-printed"] : ["mark-printing", "mark-printed", "mark-printed"],
            actions);
        Assert.Equal(FakeToken, harness.Holder.Connection.AgentToken);
    }

    [Fact]
    public async Task SuccessfulContact_IsReportedAsConnectedWithTheServersDeviceAndRestaurantNames()
    {
        var api = new FakeWaslaApi { HoldHealthRequests = false };
        using var harness = CreateHarness(api, dryRun: true);

        harness.Runtime.Start();
        await WaitUntilAsync(() => harness.Runtime.GetStatus().IsConnected);
        var status = harness.Runtime.GetStatus();
        await harness.Runtime.StopAsync();

        Assert.Equal(BridgeServerConnectionStatus.Connected, status.ServerConnectionStatus);
        Assert.Equal(("Kasa 1", "QA"), (status.DisplayName, status.TenantName));
        Assert.True(status.ServerDeviceNameResolved);
        Assert.NotNull(status.LastSuccessfulContactUtc);
        // Kept for the next start, so the window can name the restaurant before the first contact.
        Assert.Equal("QA", new PrintBridgeSettingsStore().Load().PrintBridge.TenantName);
    }

    [Fact]
    public async Task TestPrint_InTestMode_NeverReachesThePrinter()
    {
        using var harness = CreateHarness(new FakeWaslaApi(), dryRun: true);

        var error = await Assert.ThrowsAsync<LocalizedApplicationException>(
            () => harness.Runtime.TestPrinterAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Error.DryRunEnabled", error.ResourceKey);
        Assert.Empty(harness.Printer.Calls);
    }

    [Fact]
    public async Task TestPrint_InArabic_StampsTheGregorianDate()
    {
        var original = System.Globalization.CultureInfo.CurrentCulture;
        var arabic = System.Globalization.CultureInfo.GetCultureInfo("ar-SA");
        using var harness = CreateHarness(new FakeWaslaApi(), dryRun: false);
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = arabic;
            await harness.Runtime.TestPrinterAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = original;
        }

        var print = Assert.Single(harness.Printer.Calls);
        Assert.Equal(harness.PrinterName, print.PrinterName);
        Assert.Equal(1, print.CopyCount);
        Assert.Contains(DateTime.Now.Year.ToString(System.Globalization.CultureInfo.InvariantCulture), print.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(DateTime.Now.ToString("yyyy", arabic), print.Text, StringComparison.Ordinal);
    }

    /// <summary>The receipt payload <see cref="FakeWaslaApi.EnqueueJob"/> hands out.</summary>
    private const string QaReceiptPayload = """{"platform":"Yemeksepeti","externalOrderCode":"QA-1001"}""";

    private static readonly byte[] FeedAndPartialCut = [0x1D, 0x56, 0x42, 0x00];

    /// <summary>A last printed line, its line end, then exactly seven empty lines at the very end of the text.</summary>
    private const string LastLineThenSevenEmptyLines = @"[^\r\n](\r\n){8}\z";

    [Fact]
    public async Task AutoCutOff_EndsEachOfTwoCopiesWithSevenEmptyLinesAfterItsLastLine_SoItClearsTheTearBar()
    {
        var api = new FakeWaslaApi();
        api.EnqueueJob(Guid.NewGuid(), copyCount: 2);
        using var harness = CreateHarness(api, dryRun: false);

        await PrintTheQueuedJobAsync(harness, api);

        var receipt = new ReceiptFormatter().Format(QaReceiptPayload);
        // The receipt text unchanged, then four line ends after the three empty lines it ends with; no printer command.
        var expected = System.Text.Encoding.UTF8.GetBytes(receipt + "\r\n\r\n\r\n\r\n");
        var copies = harness.Spooler.Submissions.ToArray();
        Assert.Equal(2, copies.Length);
        Assert.All(copies, copy =>
        {
            Assert.Equal(expected, copy.Data);
            Assert.Matches(LastLineThenSevenEmptyLines, System.Text.Encoding.UTF8.GetString(copy.Data));
            Assert.Equal(0, ReceiptPrintDataTests.CountCuts(copy.Data));
        });
    }

    [Fact]
    public async Task AutoCutOff_AnInvalidPayloadReceipt_EndsItsOpenLastLineThenSevenEmptyLines()
    {
        var api = new FakeWaslaApi();
        api.EnqueueJob(Guid.NewGuid(), copyCount: 1, payloadJson: "not json");
        using var harness = CreateHarness(api, dryRun: false);

        await PrintTheQueuedJobAsync(harness, api);

        var copy = Assert.Single(harness.Spooler.Submissions);
        Assert.Equal(
            System.Text.Encoding.UTF8.GetBytes("Wasla Receipt\nInvalid payload." + string.Concat(Enumerable.Repeat("\r\n", 1 + 7))),
            copy.Data);
        Assert.Equal(0, ReceiptPrintDataTests.CountCuts(copy.Data));
    }

    [Fact]
    public async Task AutoCutOnForTheSelectedPrinter_EndsEachOfTwoCopiesWithOneFeedAndPartialCut()
    {
        var jobId = Guid.NewGuid();
        var api = new FakeWaslaApi();
        api.EnqueueJob(jobId, copyCount: 2);
        // Windows compares printer names without regard to case.
        using var harness = CreateHarness(api, dryRun: false, bridge => bridge.AutoCutPrinterName = bridge.PrinterName.ToUpperInvariant());

        await PrintTheQueuedJobAsync(harness, api);

        var text = System.Text.Encoding.UTF8.GetBytes(new ReceiptFormatter().Format(QaReceiptPayload));
        var copies = harness.Spooler.Submissions.ToArray();
        // Still one Windows job per copy, each tracked by its own document name.
        Assert.Equal(2, copies.Length);
        Assert.NotEqual(copies[0].DocumentName, copies[1].DocumentName);
        Assert.All(copies, copy =>
        {
            Assert.Equal(harness.PrinterName, copy.PrinterName);
            Assert.Equal(text, copy.Data.Take(text.Length));
            Assert.Equal(FeedAndPartialCut, copy.Data[^FeedAndPartialCut.Length..]);
            Assert.Equal(1, ReceiptPrintDataTests.CountCuts(copy.Data));
            // #189's bytes exactly: the receipt already ends its last line, so the cut follows it with no feed added.
            Assert.Equal(text.Concat(FeedAndPartialCut).ToArray(), copy.Data);
        });
        Assert.Equal(
            new[] { $"api/print-bridge/jobs/{jobId:D}/mark-printing", $"api/print-bridge/jobs/{jobId:D}/mark-printed" },
            api.JobActionPaths(jobId));
    }

    [Fact]
    public async Task AutoCutChosenForAnotherPrinter_IsNotUsedForTheSelectedOne()
    {
        var api = new FakeWaslaApi();
        api.EnqueueJob(Guid.NewGuid(), copyCount: 1);
        using var harness = CreateHarness(api, dryRun: false, bridge => bridge.AutoCutPrinterName = "Previous Receipt Printer");

        await PrintTheQueuedJobAsync(harness, api);

        var copy = Assert.Single(harness.Spooler.Submissions);
        // Printed as with the switch off: the tear-off line ends, no cut.
        Assert.Equal(
            System.Text.Encoding.UTF8.GetBytes(new ReceiptFormatter().Format(QaReceiptPayload) + "\r\n\r\n\r\n\r\n"),
            copy.Data);
        Assert.Equal(0, ReceiptPrintDataTests.CountCuts(copy.Data));
    }

    /// <summary>
    /// A representative order with no customer data: a made-up order code, three items, one of them with an option, the
    /// subtotal, the total and the footer, with the template settings of the order printed on paper for WAS-28.
    /// </summary>
    private const string RepresentativeOrderPayload = """
        {"tenantDisplayName":"Print Test","platform":"Yemeksepeti","externalOrderCode":"YS-ORDER-10001","subtotal":795.00,"totalAmount":795.00,
         "items":[{"productName":"Mengen Pilavı","quantity":1,"unitPrice":360.00,"lineTotal":400.00,"options":[{"name":"Ekstra pilav","price":40.00}]},
                  {"productName":"Tavuk Sote","quantity":1,"unitPrice":275.00,"lineTotal":275.00},
                  {"productName":"Su","quantity":3,"unitPrice":40.00,"lineTotal":120.00}],
         "template":{"footerText":"Bizi tercih ettiğiniz için teşekkür ederiz.","showRestaurantName":true,"showPlatformName":true,
                     "showReceivedTime":true,"showCustomerName":true,"showCustomerPhone":true,"showDeliveryAddress":true,
                     "showProductNotes":true,"showProductOptions":true,"showSubtotal":true,"showDiscount":false,"showDeliveryFee":true,
                     "showPaymentMethod":false,"showFooterMessage":true,"language":"tr"}}
        """;

    /// <summary>The receipt text of <see cref="RepresentativeOrderPayload"/>, written out in full.</summary>
    private const string RepresentativeOrderReceipt =
        "           Print Test\r\n" +
        "--------------------------------\r\n" +
        "          Yemeksepeti\r\n" +
        "Siparis: YS-ORDER-10001\r\n" +
        "--------------------------------\r\n" +
        "1x Mengen Pilavi\r\n" +
        "  Satir: 400.00\r\n" +
        "  +  Ekstra pilav (40.00)\r\n" +
        "1x Tavuk Sote\r\n" +
        "  Satir: 275.00\r\n" +
        "3x Su\r\n" +
        "  Satir: 120.00\r\n" +
        "--------------------------------\r\n" +
        "Ara Toplam: 795.00\r\n" +
        "TOPLAM: 795.00\r\n" +
        "--------------------------------\r\n" +
        "Bizi tercih ettiginiz icin tesekkur ederiz.\r\n" +
        "\r\n" +
        "\r\n" +
        "\r\n";

    [Fact]
    public async Task AutoCutOff_ARepresentativeOrder_SendsTheWholeReceiptThenFourMoreLineEnds()
    {
        var api = new FakeWaslaApi();
        api.EnqueueJob(Guid.NewGuid(), copyCount: 1, payloadJson: RepresentativeOrderPayload);
        using var harness = CreateHarness(api, dryRun: false);

        await PrintTheQueuedJobAsync(harness, api);

        var copy = Assert.Single(harness.Spooler.Submissions);
        // The receipt's three empty lines and four more: seven after the footer, plain text, 412 + 8 bytes.
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(RepresentativeOrderReceipt + "\r\n\r\n\r\n\r\n"), copy.Data);
        Assert.Equal(420, copy.Data.Length);
    }

    [Fact]
    public async Task AutoCutOn_ARepresentativeOrder_SendsTheWholeReceiptThenTheCut_As189Did()
    {
        var api = new FakeWaslaApi();
        api.EnqueueJob(Guid.NewGuid(), copyCount: 1, payloadJson: RepresentativeOrderPayload);
        using var harness = CreateHarness(api, dryRun: false, bridge => bridge.AutoCutPrinterName = bridge.PrinterName);

        await PrintTheQueuedJobAsync(harness, api);

        var copy = Assert.Single(harness.Spooler.Submissions);
        // The receipt ends its last line already, so the cut follows its three empty lines directly: 412 + 4 bytes.
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(RepresentativeOrderReceipt).Concat(FeedAndPartialCut).ToArray(), copy.Data);
        Assert.Equal(416, copy.Data.Length);
    }

    [Fact]
    public async Task TestPrint_WithAutoCutOff_EndsItsTimeLineThenFeedsSevenEmptyLinesAsPlainText()
    {
        using var harness = CreateHarness(new FakeWaslaApi(), dryRun: false);

        await harness.Runtime.TestPrinterAsync(TestContext.Current.CancellationToken);

        var copy = Assert.Single(harness.Spooler.Submissions);
        var text = System.Text.Encoding.UTF8.GetString(copy.Data);
        // The same rule as a receipt's: the open time line is ended, then seven empty lines take it past the tear bar.
        Assert.Matches(@"\AWasla Print Bridge\r\nTest print\r\n[^\r\n]+(\r\n){8}\z", text);
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(text), copy.Data);
        Assert.DoesNotContain(text, c => char.IsControl(c) && c is not '\r' and not '\n');
        Assert.Equal(0, ReceiptPrintDataTests.CountCuts(copy.Data));
    }

    [Fact]
    public async Task TestPrint_WithAutoCutOn_EndsItsLastLineThenFeedsAndCutsOnce()
    {
        using var harness = CreateHarness(new FakeWaslaApi(), dryRun: false, bridge => bridge.AutoCutPrinterName = bridge.PrinterName);

        await harness.Runtime.TestPrinterAsync(TestContext.Current.CancellationToken);

        var copy = Assert.Single(harness.Spooler.Submissions);
        var tail = new byte[] { 0x0A }.Concat(FeedAndPartialCut).ToArray();
        Assert.Equal(tail, copy.Data[^tail.Length..]);
        Assert.Equal(1, ReceiptPrintDataTests.CountCuts(copy.Data));
        // #189's bytes: no tear-off line ends before the cut.
        Assert.Matches(
            @"\AWasla Print Bridge\r\nTest print\r\n[^\r\n]+\z",
            System.Text.Encoding.UTF8.GetString(copy.Data, 0, copy.Data.Length - tail.Length));
    }

    /// <summary>WAS-332: a printer chosen for pictures gets every copy as one, each with its own cut.</summary>
    [Theory]
    [InlineData(ReceiptForms.Mm80, 72)]
    [InlineData(ReceiptForms.Mm58, 48)]
    public async Task APrinterThatTakesPictures_GetsEachCopyOfTheReceiptAsOne(string form, int bytesInARow)
    {
        var api = new FakeWaslaApi();
        api.EnqueueJob(Guid.NewGuid(), copyCount: 2, payloadJson: RepresentativeOrderPayload);
        using var harness = CreateHarness(api, dryRun: false, bridge =>
        {
            bridge.AutoCutPrinterName = bridge.PrinterName;
            (bridge.ReceiptForm, bridge.ReceiptFormPrinterName) = (form, bridge.PrinterName);
        });

        await PrintTheQueuedJobAsync(harness, api);

        Assert.Equal(2, harness.Spooler.Submissions.Count);
        Assert.All(harness.Spooler.Submissions, copy =>
        {
            var (picture, bands, tail) = ReceiptImagePrintDataTests.Read(copy.Data);
            Assert.Equal(bands.Sum() * bytesInARow, picture.Length);
            Assert.Contains(picture, dots => dots != 0);
            Assert.Equal(FeedAndPartialCut, tail);
        });
    }

    /// <summary>
    /// WAS-332: today's text receipt, byte for byte, for a printer set to text, for one nobody chose a form for, for a form
    /// that belongs to another printer, and for a payload that is no receipt.
    /// </summary>
    [Theory]
    [InlineData(ReceiptForms.Text, true, RepresentativeOrderPayload)]
    [InlineData("", true, RepresentativeOrderPayload)]
    [InlineData("A4", true, RepresentativeOrderPayload)]
    [InlineData(ReceiptForms.Mm80, false, RepresentativeOrderPayload)]
    [InlineData(ReceiptForms.Mm80, true, "not json")]
    public async Task EveryOtherReceipt_IsTheTextReceipt(string form, bool forThisPrinter, string payload)
    {
        var api = new FakeWaslaApi();
        api.EnqueueJob(Guid.NewGuid(), copyCount: 1, payloadJson: payload);
        using var harness = CreateHarness(api, dryRun: false, bridge =>
            (bridge.ReceiptForm, bridge.ReceiptFormPrinterName) = (form, forThisPrinter ? bridge.PrinterName : "Another printer"));

        await PrintTheQueuedJobAsync(harness, api);

        Assert.Equal(ReceiptPrintData.Encode(new ReceiptFormatter().Format(payload), autoCut: false), Assert.Single(harness.Spooler.Submissions).Data);
    }

    /// <summary>WAS-332: a drawing that fails costs nothing: each copy is printed once, as text, and reported printed.</summary>
    [Fact]
    public async Task AReceiptThatCannotBeDrawn_IsPrintedOnceAsText()
    {
        var api = new FakeWaslaApi();
        var jobId = Guid.NewGuid();
        api.EnqueueJob(jobId, copyCount: 2, payloadJson: RepresentativeOrderPayload);
        using var harness = CreateHarness(api, dryRun: false, bridge =>
            (bridge.ReceiptForm, bridge.ReceiptFormPrinterName) = (ReceiptForms.Mm80, bridge.PrinterName));
        var attempts = 0;
        harness.Runtime.DrawReceipt = (_, _) =>
        {
            attempts++;
            throw new InvalidOperationException("no font");
        };

        await PrintTheQueuedJobAsync(harness, api);

        Assert.Equal(1, attempts);
        Assert.Equal(2, harness.Spooler.Submissions.Count);
        Assert.All(harness.Spooler.Submissions, copy =>
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(RepresentativeOrderReceipt + "\r\n\r\n\r\n\r\n"), copy.Data));
        Assert.Equal(
            new[] { $"api/print-bridge/jobs/{jobId:D}/mark-printing", $"api/print-bridge/jobs/{jobId:D}/mark-printed" },
            api.JobActionPaths(jobId));
    }

    /// <summary>The text size reaches the app; a server that does not know it prints Normal, and that is what is shown.</summary>
    [Theory]
    [InlineData("", "normal")]
    [InlineData(""","textSize":"extraSmall" """, "extraSmall")]
    public async Task TheReceiptSettings_CarryTheTextSize_AlsoFromAnOlderServer(string sent, string size)
    {
        var api = new FakeWaslaApi { ReceiptSettings = $$"""{"version":"v1","fields":{"subtotal":true},"language":"tr"{{sent}}}""" };
        using var harness = CreateHarness(api, dryRun: false);

        var settings = await harness.Runtime.GetReceiptSettingsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(size, settings.TextSize);
    }

    /// <summary>WAS-332: the app's preview is the picture that was printed, dot by dot, with the text beside it.</summary>
    [Fact]
    public async Task TheAppsPreview_IsThePictureThatWasPrinted()
    {
        var api = new FakeWaslaApi();
        var jobId = Guid.NewGuid();
        api.EnqueueJob(jobId, copyCount: 1, payloadJson: RepresentativeOrderPayload);
        api.ReceiptPayloads[jobId] = RepresentativeOrderPayload;
        using var harness = CreateHarness(api, dryRun: false, bridge =>
            (bridge.ReceiptForm, bridge.ReceiptFormPrinterName) = (ReceiptForms.Mm58, bridge.PrinterName));
        await PrintTheQueuedJobAsync(harness, api);

        var receipt = await harness.Runtime.GetReceiptAsync(jobId, TestContext.Current.CancellationToken);

        var (printed, bands, _) = ReceiptImagePrintDataTests.Read(Assert.Single(harness.Spooler.Submissions).Data);
        Assert.Equal((384, bands.Sum()), (receipt!.Picture!.Width, receipt.Picture.Height));
        Assert.Equal(printed, receipt.Picture.Dots);
        Assert.Equal(RepresentativeOrderReceipt, receipt.Text);
    }

    /// <summary>
    /// The same with the real renderer and real failures of the font library (SixLabors.Fonts 1.0.1): it throws on a Hindi
    /// vowel sign that stands by itself beside Arabic, and on Tibetan after another script. The first check shows that it
    /// still does.
    /// </summary>
    [Theory]
    [InlineData("مرحبا \u093F")]
    [InlineData("Kapı \u0F56\u0F7C\u0F51")]
    public async Task AReceiptTheFontLibraryFailsOn_IsPrintedOnceAsText(string note)
    {
        var payload = System.Text.Json.Nodes.JsonNode.Parse(RepresentativeOrderPayload)!;
        payload["customerNote"] = note;
        var json = payload.ToJsonString();
        Assert.ThrowsAny<Exception>(() => new Wasla.PrintBridge.Printing.Imaging.ReceiptImageRenderer().Render(json, Wasla.PrintBridge.Printing.Imaging.ReceiptPaper.Mm80));

        var api = new FakeWaslaApi();
        var jobId = Guid.NewGuid();
        api.EnqueueJob(jobId, copyCount: 2, payloadJson: json);
        using var harness = CreateHarness(api, dryRun: false, bridge =>
            (bridge.ReceiptForm, bridge.ReceiptFormPrinterName) = (ReceiptForms.Mm80, bridge.PrinterName));

        await PrintTheQueuedJobAsync(harness, api);

        Assert.Equal(2, harness.Spooler.Submissions.Count);
        Assert.All(harness.Spooler.Submissions, copy =>
            Assert.Equal(ReceiptPrintData.Encode(new ReceiptFormatter().Format(json), autoCut: false), copy.Data));
        Assert.Equal(
            new[] { $"api/print-bridge/jobs/{jobId:D}/mark-printing", $"api/print-bridge/jobs/{jobId:D}/mark-printed" },
            api.JobActionPaths(jobId));
        // The failure leaves nothing behind: the next receipt is a picture again.
        Assert.NotNull(new Wasla.PrintBridge.Printing.Imaging.ReceiptImageRenderer().Render(RepresentativeOrderPayload, Wasla.PrintBridge.Printing.Imaging.ReceiptPaper.Mm80));
    }

    [Fact]
    public async Task TheTestPrint_IsAPictureWhereReceiptsAreOne()
    {
        using var harness = CreateHarness(new FakeWaslaApi(), dryRun: false, bridge =>
            (bridge.ReceiptForm, bridge.ReceiptFormPrinterName) = (ReceiptForms.Mm58, bridge.PrinterName));

        await harness.Runtime.TestPrinterAsync(TestContext.Current.CancellationToken);

        var (picture, _, _) = ReceiptImagePrintDataTests.Read(Assert.Single(harness.Spooler.Submissions).Data);
        Assert.Contains(picture, dots => dots != 0);
    }

    private static async Task PrintTheQueuedJobAsync(Harness harness, FakeWaslaApi api)
    {
        harness.Runtime.Start();
        // As in PendingJob_IsClaimedThenPrintedWithItsCopyCountThenMarkedPrinted: the next poll proves the job is handled.
        await api.JobFinished.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await api.PolledAfterJobFinished.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await harness.Runtime.StopAsync();
    }

    private Harness CreateHarness(FakeWaslaApi api, bool dryRun, Action<PrintBridgeOptions>? configure = null)
    {
        var printerName = FirstInstalledPrinterOrSkip();
        var store = new PrintBridgeSettingsStore();
        var document = store.Load();
        document.Wasla.ServerUrl = ServerUrl;
        document.Wasla.AgentToken = FakeToken;
        document.PrintBridge.PrinterName = printerName;
        document.PrintBridge.DryRun = dryRun;
        document.PrintBridge.IdlePollIntervalSeconds = 1;
        document.PrintBridge.BusyPollIntervalSeconds = 1;
        document.PrintBridge.ErrorPollIntervalSeconds = 1;
        configure?.Invoke(document.PrintBridge);
        store.Save(document);

        var holder = new PrintBridgeSettingsHolder();
        holder.Replace(document.Wasla, document.PrintBridge, document.Ui);

        var http = new HttpClient(api);
        var client = new WaslaPrintBridgeClient(
            http,
            holder,
            new PrintBridgeSetupHttpClientFactory(),
            NullLogger<WaslaPrintBridgeClient>.Instance,
            "1.0.0.0");
        var printer = new RecordingPrinter();
        var spooler = new RecordingPrinterSpooler(printer);
        var runtime = new PrintBridgeRuntime(
            client,
            new ReceiptFormatter(),
            spooler,
            holder,
            store,
            new PrintBridgeDeviceMetadataSync(store, holder, NullLogger<PrintBridgeDeviceMetadataSync>.Instance),
            new LocalPrintJobHistoryStore(NullLogger<LocalPrintJobHistoryStore>.Instance),
            new AppVersionInfo(typeof(PrintBridgeRuntimeEngineTests).Assembly),
            NullLogger<PrintBridgeRuntime>.Instance);

        return new Harness(runtime, printer, spooler, holder, printerName, http);
    }

    private static string FirstInstalledPrinterOrSkip()
    {
        // Start() checks that the configured printer exists in Windows (read-only enumeration).
        // Output always goes to the recording fake, never to this printer.
        foreach (string installed in System.Drawing.Printing.PrinterSettings.InstalledPrinters)
            return installed;

        Assert.Skip("No Windows printer is installed; the runtime refuses to start without one.");
        return string.Empty;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition was not reached in time.");

            await Task.Delay(25, TestContext.Current.CancellationToken);
        }
    }

    private sealed record Harness(
        PrintBridgeRuntime Runtime,
        RecordingPrinter Printer,
        RecordingPrinterSpooler Spooler,
        PrintBridgeSettingsHolder Holder,
        string PrinterName,
        HttpClient Http) : IDisposable
    {
        public void Dispose()
        {
            Runtime.Dispose();
            Http.Dispose();
        }
    }

    private sealed class RecordingPrinter : ITestReceiptPrinter
    {
        public ConcurrentQueue<(string PrinterName, string Text, int CopyCount)> Calls { get; } = new();

        public Exception? FailWith { get; set; }

        public Task PrintAsync(string printerName, string text, int copyCount, CancellationToken ct)
        {
            if (FailWith is not null)
                throw FailWith;

            Calls.Enqueue((printerName, text, copyCount));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeWaslaApi : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> _requests = new();
        private readonly ConcurrentQueue<object> _pendingJobs = new();
        private readonly TaskCompletionSource _releaseHealth = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _healthInFlight;
        private int _maxHealthInFlight;

        public bool HoldHealthRequests { get; init; }

        public (bool Success, bool Skipped) ClaimResult { get; init; } = (true, false);

        public (HttpStatusCode Status, string ErrorCode)? HealthFailure { get; set; }

        /// <summary>A job action (such as <c>mark-printed</c>) whose next request is answered 429; null once it was.</summary>
        public string? RefuseOnce { get; set; }

        public TaskCompletionSource FirstHealthRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ClaimAttempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource JobFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The first pending-jobs poll after a job finished: the runtime is done with that job.</summary>
        public TaskCompletionSource PolledAfterJobFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int MaxConcurrentHealthRequests => Volatile.Read(ref _maxHealthInFlight);

        public void ReleaseHealthRequests() => _releaseHealth.TrySetResult();

        public void EnqueueJob(Guid jobId, int copyCount, string payloadJson = QaReceiptPayload) =>
            _pendingJobs.Enqueue(new
            {
                id = jobId,
                orderId = Guid.NewGuid(),
                type = "Receipt",
                copyCount,
                payloadJson,
                createdAtUtc = DateTime.UtcNow
            });

        /// <summary>The job a reprint request creates; without one such a request is not found.</summary>
        public Guid? ReprintCreates { get; init; }

        /// <summary>What <c>jobs/{id}/receipt</c> answers; any other job is not found.</summary>
        public ConcurrentDictionary<Guid, string> ReceiptPayloads { get; } = new();

        /// <summary>What <c>receipt-settings</c> answers.</summary>
        public string? ReceiptSettings { get; init; }

        public int CountRequests(string path) => _requests.Count(r => r == path);

        public string[] JobActionPaths(Guid jobId) =>
            _requests.Where(r => r.Contains(jobId.ToString("D"), StringComparison.Ordinal)).ToArray();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(FakeToken, request.Headers.GetValues("X-PrintBridge-Token").Single());

            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            _requests.Enqueue(path);

            if (path == "api/print-bridge/health")
                return await HealthAsync(cancellationToken);

            if (path == "api/print-bridge/receipt-settings" && ReceiptSettings is not null)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ReceiptSettings, System.Text.Encoding.UTF8, "application/json") };

            if (path == "api/print-bridge/jobs/pending")
            {
                if (JobFinished.Task.IsCompleted)
                    PolledAfterJobFinished.TrySetResult();
                var jobs = new List<object>();
                while (_pendingJobs.TryDequeue(out var job))
                    jobs.Add(job);
                return Json(new { jobs });
            }

            if (RefuseOnce is { } refused && path.EndsWith("/" + refused, StringComparison.Ordinal))
            {
                RefuseOnce = null;
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":"too_many_requests"}""", Encoding.UTF8, "application/json")
                };
            }

            if (path.EndsWith("/mark-printing", StringComparison.Ordinal))
            {
                ClaimAttempted.TrySetResult();
                return Json(new { success = ClaimResult.Success, skipped = ClaimResult.Skipped, result = "claim" });
            }

            if (path.EndsWith("/mark-printed", StringComparison.Ordinal)
                || path.EndsWith("/mark-failed", StringComparison.Ordinal))
            {
                JobFinished.TrySetResult();
                return Json(new { success = true, skipped = false, result = "ok" });
            }

            if (path.EndsWith("/reprint", StringComparison.Ordinal) && ReprintCreates is { } created)
            {
                EnqueueJob(created, copyCount: 1);
                return Json(new { success = true, messageKey = "Reprint.Created", newPrintJobId = created });
            }

            if (path.EndsWith("/receipt", StringComparison.Ordinal)
                && ReceiptPayloads.TryGetValue(Guid.Parse(path.Split('/')[^2]), out var receipt))
            {
                return Json(new { payloadJson = receipt });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private async Task<HttpResponseMessage> HealthAsync(CancellationToken cancellationToken)
        {
            var inFlight = Interlocked.Increment(ref _healthInFlight);
            InterlockedMax(ref _maxHealthInFlight, inFlight);
            FirstHealthRequest.TrySetResult();
            try
            {
                if (HoldHealthRequests)
                    await _releaseHealth.Task.WaitAsync(cancellationToken);

                if (HealthFailure is { } failure)
                {
                    return new HttpResponseMessage(failure.Status)
                    {
                        Content = new StringContent(
                            JsonSerializer.Serialize(new { error = failure.ErrorCode }),
                            Encoding.UTF8,
                            "application/json")
                    };
                }

                return Json(new
                {
                    success = true,
                    tenantName = "QA",
                    deviceName = "Kasa 1",
                    serverTimeUtc = DateTime.UtcNow
                });
            }
            finally
            {
                Interlocked.Decrement(ref _healthInFlight);
            }
        }

        private static void InterlockedMax(ref int target, int value)
        {
            int current;
            while ((current = Volatile.Read(ref target)) < value
                   && Interlocked.CompareExchange(ref target, value, current) != current)
            {
            }
        }

        private static HttpResponseMessage Json(object body) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
            };
    }
}
