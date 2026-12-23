using System.Net;
using Wasla.PrintBridge.Configuration;
using Wasla.PrintBridge.Models;
using Wasla.PrintBridge.Options;
using Wasla.PrintBridge.Services;
using static Wasla.PrintBridge.Tests.PrintBridgeStopRaceTests;

namespace Wasla.PrintBridge.Tests;

/// <summary>
/// WAS-342: a claim (<c>mark-printing</c>) whose answer never reaches Print Bridge. The real engine runs against the fake
/// server of <see cref="PrintBridgeStopRaceTests"/>, which can process a claim and then lose its answer, and a printer
/// that only records copies. No path may print a receipt twice; a job the server holds for this computer ends printed
/// once or failed (printable by hand), never stuck in Printing.
/// </summary>
[Collection(PrintBridgeDataRootCollection.Name)]
public sealed class PrintBridgeLostClaimTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private readonly IsolatedDataRoot _dataRoot = new("wasla-pb-lost-claim-tests");

    public void Dispose() => _dataRoot.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheClaim_IsRecordedInTheJournalBeforeItIsSent_AndTheJournalIsEmptyOnceTheJobIsReported()
    {
        var claim = new Gate();
        var server = new FakePrintServer { HoldClaim = claim };
        var jobId = server.AddJob(copies: 1);
        var printer = new RecordingPrinter();
        using var bridge = Bridge.Create(server, printer);
        bridge.Runtime.Start();

        await claim.Entered.Task.WaitAsync(Wait, Ct);
        var entry = Assert.Single(Journal().Entries);
        Assert.Equal((jobId, PrintJournalStage.Claiming), (entry.JobId, entry.Stage));
        claim.Open();

        await WaitUntilAsync(() => server.State(jobId) == JobState.Printed);
        await bridge.Runtime.StopAsync().WaitAsync(Wait, Ct);
        Assert.Equal(1, printer.Copies);
        Assert.Equal(["mark-printing", "mark-printed"], server.Received(jobId));
        Assert.Empty(Journal().Entries);
    }

    [Fact]
    public async Task AClaimWhoseAnswerIsLost_IsRepeated_AndTheReceiptPrintsOnce()
    {
        var server = new FakePrintServer { DropClaimAnswers = 1 };
        var jobId = server.AddJob(copies: 2);
        var printer = new RecordingPrinter();
        using var bridge = Bridge.Create(server, printer);
        bridge.Runtime.ClaimRetryDelays = [TimeSpan.Zero, TimeSpan.Zero];

        bridge.Runtime.Start();
        await WaitUntilAsync(() => server.State(jobId) == JobState.Printed);
        await bridge.Runtime.StopAsync().WaitAsync(Wait, Ct);

        // The server claimed it on the first request; the repeat was answered "claimed" without a change.
        Assert.Equal(2, printer.Copies);
        Assert.Equal(["mark-printing", "mark-printing", "mark-printed"], server.Received(jobId));
        Assert.DoesNotContain("mark-claim-lost", server.Attempted(jobId));
        Assert.DoesNotContain("mark-failed", server.Attempted(jobId));
        Assert.Equal(LocalPrintJobStatus.Printed, bridge.History.FindByJobId(jobId)?.Status);
        Assert.Empty(Journal().Entries);
    }

    [Fact]
    public async Task AClaimWhoseEveryAnswerIsLost_IsReportedLostInALaterCycle_AndTheJobFailsWithoutBeingPrinted()
    {
        var server = new FakePrintServer { DropClaimAnswers = 3 };
        var jobId = server.AddJob(copies: 1);
        var printer = new RecordingPrinter();
        using var bridge = Bridge.Create(server, printer);
        bridge.Runtime.ClaimRetryDelays = [TimeSpan.Zero, TimeSpan.Zero];
        bridge.Runtime.JournalRetryInterval = TimeSpan.Zero;

        bridge.Runtime.Start();
        await WaitUntilAsync(() => server.State(jobId) == JobState.Failed);
        // Later cycles leave it alone: Wasla now shows it failed, and it is printed by hand from there.
        await server.NextPoll().WaitAsync(Wait, Ct);
        await server.NextPoll().WaitAsync(Wait, Ct);
        await bridge.Runtime.StopAsync().WaitAsync(Wait, Ct);

        Assert.Equal(0, printer.Copies);
        Assert.Equal(["mark-printing", "mark-printing", "mark-printing", "mark-claim-lost"], server.Received(jobId));
        Assert.DoesNotContain("mark-printed", server.Attempted(jobId));
        Assert.Equal(JobState.Failed, server.State(jobId));
        Assert.Empty(Journal().Entries);
    }

    [Fact]
    public async Task AClaimThatNeverReachedTheServer_LeavesTheJobPending_AndALaterPollPrintsItOnce()
    {
        var server = new FakePrintServer { LoseClaimsBeforeTheServer = 3 };
        var jobId = server.AddJob(copies: 1);
        var printer = new RecordingPrinter();
        using var bridge = Bridge.Create(server, printer);
        bridge.Runtime.ClaimRetryDelays = [TimeSpan.Zero, TimeSpan.Zero];
        bridge.Runtime.JournalRetryInterval = TimeSpan.Zero;

        bridge.Runtime.Start();
        await WaitUntilAsync(() => server.State(jobId) == JobState.Printed);
        await bridge.Runtime.StopAsync().WaitAsync(Wait, Ct);

        // The lost-claim report found the job still Pending and changed nothing; the next poll claimed and printed it.
        Assert.Equal(1, printer.Copies);
        Assert.Equal(["mark-claim-lost", "mark-printing", "mark-printed"], server.Received(jobId));
        Assert.Equal(4, server.Attempted(jobId).Count(a => a == "mark-printing"));
        Assert.DoesNotContain("mark-failed", server.Attempted(jobId));
        Assert.Empty(Journal().Entries);
    }

    [Fact]
    public async Task AJobClaimedRightBeforeACrash_IsReportedLostAtTheNextStart_AndNeverPrinted()
    {
        var server = new FakePrintServer();
        var jobId = server.AddClaimedJob(InstallationOfThisComputer(server));
        Journal().Record(jobId, PrintJournalStage.Claiming, SavedConnection);
        var printer = new RecordingPrinter();

        using var restarted = Bridge.Create(server, printer);
        await restarted.StartAndSettleAsync(server);

        Assert.Equal(0, printer.Copies);
        Assert.Equal(JobState.Failed, server.State(jobId));
        Assert.Equal(["mark-claim-lost"], server.Received(jobId));
        Assert.Empty(Journal().Entries);
    }

    [Fact]
    public async Task ALostClaim_LeavesAJobAnotherDeviceHolds_SoThatDeviceStillPrintsAndReportsIt()
    {
        var server = new FakePrintServer();
        _ = InstallationOfThisComputer(server);
        var jobId = server.AddClaimedJob(installationId: Guid.NewGuid().ToString("D"));
        Journal().Record(jobId, PrintJournalStage.Claiming, SavedConnection);
        var printer = new RecordingPrinter();

        using var restarted = Bridge.Create(server, printer);
        await restarted.StartAndSettleAsync(server);

        Assert.Equal(0, printer.Copies);
        Assert.Equal(JobState.Printing, server.State(jobId));
        Assert.Equal(["mark-claim-lost"], server.Received(jobId));
        Assert.Empty(Journal().Entries);
    }

    [Fact]
    public async Task ALostClaim_ToAServerWithoutTheReport_IsDropped_AndPrintingGoesOn()
    {
        var server = new FakePrintServer { WithoutClaimLostReport = true };
        var lostJob = server.AddClaimedJob(InstallationOfThisComputer(server));
        var nextJob = server.AddJob(copies: 1);
        Journal().Record(lostJob, PrintJournalStage.Claiming, SavedConnection);
        var printer = new RecordingPrinter();

        using var restarted = Bridge.Create(server, printer);
        await restarted.StartAndSettleAsync(server);

        // The 404 never stops polling: the job stays as the server has it (as before WAS-342) and the next one prints.
        Assert.Equal(["mark-claim-lost"], server.Attempted(lostJob));
        Assert.Equal(JobState.Printing, server.State(lostJob));
        Assert.Equal(1, printer.Copies);
        Assert.Equal(JobState.Printed, server.State(nextJob));
        Assert.Empty(Journal().Entries);
    }

    [Fact]
    public async Task AgainstAServerWithoutWas342_ALostClaimAnswer_LeavesTheJobAsBefore_AndNeverPrintsIt()
    {
        var server = new FakePrintServer { DropClaimAnswers = 1, WithoutRepeatedClaim = true, WithoutClaimLostReport = true };
        var jobId = server.AddJob(copies: 1);
        var printer = new RecordingPrinter();
        using var bridge = Bridge.Create(server, printer);
        bridge.Runtime.ClaimRetryDelays = [TimeSpan.Zero, TimeSpan.Zero];
        bridge.Runtime.JournalRetryInterval = TimeSpan.Zero;

        bridge.Runtime.Start();
        await WaitUntilAsync(() => server.Attempted(jobId).Contains("mark-claim-lost"));
        var nextJob = server.AddJob(copies: 1);
        await WaitUntilAsync(() => server.State(nextJob) == JobState.Printed);
        await bridge.Runtime.StopAsync().WaitAsync(Wait, Ct);

        // The repeat was answered "skipped", so nothing was printed; the job stays in Printing on that server.
        Assert.Equal(1, printer.Copies);
        Assert.Equal(["mark-printing", "mark-printing"], server.Received(jobId));
        Assert.Equal(JobState.Printing, server.State(jobId));
        Assert.DoesNotContain("mark-failed", server.Attempted(jobId));
        Assert.DoesNotContain("mark-printed", server.Attempted(jobId));
        Assert.Empty(Journal().Entries);
    }

    [Fact]
    public async Task AClaimWhoseOrderIsCancelledBeforeItsRepeat_IsReportedLost_AndTheJobIsCancelledWithoutBeingPrinted()
    {
        // The claim's answer is lost and the order is cancelled before Print Bridge asks again (WAS-341). The server refuses
        // the repeat; Print Bridge prints nothing and reports the claim lost, and the job ends Cancelled.
        var server = new FakePrintServer { DropClaimAnswers = 1, CancelOrdersOnClaim = true };
        var jobId = server.AddJob(copies: 1);
        var printer = new RecordingPrinter();
        using var bridge = Bridge.Create(server, printer);
        bridge.Runtime.ClaimRetryDelays = [TimeSpan.Zero, TimeSpan.Zero];
        bridge.Runtime.JournalRetryInterval = TimeSpan.Zero;

        bridge.Runtime.Start();
        await WaitUntilAsync(() => server.State(jobId) == JobState.Cancelled);
        await server.NextPoll().WaitAsync(Wait, Ct);
        await bridge.Runtime.StopAsync().WaitAsync(Wait, Ct);

        Assert.Equal(0, printer.Copies);
        Assert.Equal(["mark-printing", "mark-printing", "mark-claim-lost"], server.Received(jobId));
        Assert.DoesNotContain("mark-printed", server.Attempted(jobId));
        Assert.DoesNotContain("mark-failed", server.Attempted(jobId));
        Assert.Equal(JobState.Cancelled, server.State(jobId));
        Assert.Empty(Journal().Entries);
    }

    [Fact]
    public async Task ALostClaimOfAReplacedConnection_IsNeverReportedWithTheNewToken()
    {
        var server = new FakePrintServer();
        var jobId = server.AddClaimedJob(InstallationOfThisComputer(server));
        Journal().Record(jobId, PrintJournalStage.Claiming, new WaslaOptions
        {
            ServerUrl = ServerUrl,
            AgentToken = "an-earlier-token-not-a-real-credential"
        });

        using var restarted = Bridge.Create(server, new RecordingPrinter());
        await restarted.StartAndSettleAsync(server);

        Assert.Empty(server.Attempted(jobId));
        Assert.Equal(JobState.Printing, server.State(jobId));
        // Nothing of it reached Windows, so it is not shown as needing a check.
        Assert.Null(restarted.History.FindByJobId(jobId));
        Assert.Empty(Journal().Entries);
    }

    [Fact]
    public async Task ARefusedClaim_IsNotRepeated_AndLeavesNothingInTheJournal()
    {
        var server = new FakePrintServer { RefuseClaimsWith = HttpStatusCode.Conflict };
        var jobId = server.AddJob(copies: 1);
        var printer = new RecordingPrinter();
        using var bridge = Bridge.Create(server, printer);
        bridge.Runtime.ClaimRetryDelays = [TimeSpan.Zero, TimeSpan.Zero];

        bridge.Runtime.Start();
        await WaitUntilAsync(() => server.Attempted(jobId).Length >= 1);
        // A repeat would follow at once (zero delays); the next cycle comes only after the one-second error interval.
        await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
        var attemptsInTheFirstCycle = server.Attempted(jobId).Length;
        var journalAfterTheRefusal = Journal().Entries;
        await bridge.Runtime.StopAsync().WaitAsync(Wait, Ct);

        Assert.Equal(1, attemptsInTheFirstCycle);
        Assert.Empty(journalAfterTheRefusal);
        Assert.Equal(0, printer.Copies);
        Assert.Empty(server.Received(jobId));
        Assert.Equal(JobState.Pending, server.State(jobId));
    }

    /// <summary>
    /// The installation id this computer sends, read from the settings a first engine saved on the isolated data root (as
    /// an earlier run would have), so a job can be set up as held by this computer before the next start.
    /// </summary>
    private static string InstallationOfThisComputer(FakePrintServer server)
    {
        using (Bridge.Create(server, new RecordingPrinter()))
        {
        }

        var installationId = new PrintBridgeSettingsStore().Load().PrintBridge.InstallationId;
        Assert.False(string.IsNullOrEmpty(installationId));
        return installationId;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > until)
                throw new TimeoutException("The condition was not met in time.");
            await Task.Delay(25, Ct);
        }
    }
}
