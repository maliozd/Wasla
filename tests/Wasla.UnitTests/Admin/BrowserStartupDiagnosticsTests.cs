using System.Diagnostics;

namespace Wasla.UnitTests.Admin;

/// <summary>
/// The report a failed headless-browser startup writes before its cleanup: the output tail stays within its line and
/// length limits, the port file state is the one the startup wait last saw, a part that cannot be read is named in place
/// of its value, and a report that cannot be written does not replace the startup failure. The startup tests check the report through the driver with a stand-in browser.
/// </summary>
public sealed class BrowserStartupDiagnosticsTests
{
    [Fact]
    public async Task Tail_KeepsOnlyTheNewestLines_CutsLongOnes_AndReplacesControlCharacters()
    {
        using var current = Process.GetCurrentProcess();
        var diagnostics = BrowserStartupDiagnostics.Attach(current, "browser.exe");
        for (var i = 1; i <= 24; i++)
            diagnostics.Add("stdout", $"line {i:00}");
        diagnostics.Add("stderr", new string('x', BrowserStartupDiagnostics.MaxLineLength + 100));
        diagnostics.Add("stderr", "\u001b[31mred\tline\r");
        diagnostics.Add("stdout", null); // the end of a stream adds nothing

        var report = await diagnostics.DescribeAsync(
            new TimeoutException(), TimeSpan.FromSeconds(30), "absent", TimeSpan.FromSeconds(29.98));

        var lines = report.Split(Environment.NewLine);
        Assert.Equal(5 + BrowserStartupDiagnostics.MaxLines, lines.Length);
        Assert.Equal("Headless browser startup failed (TimeoutException); its state before cleanup:", lines[0]);
        Assert.Equal($"  browser: browser.exe, PID {current.Id}, still running", lines[1]);
        Assert.Matches(@"^  launched: \d\d:\d\d:\d\d\.\d{3} UTC; the startup failed 30\.0 s later$", lines[2]);
        Assert.Equal("  DevToolsActivePort: absent (the startup wait's last read, 30.0 s after launch)", lines[3]);
        Assert.Equal("  output: 24 stdout and 2 stderr line(s); the last 20, oldest first:", lines[4]);
        Assert.Equal("    [stdout] line 07", lines[5]);
        Assert.Equal("    [stdout] line 24", lines[22]);
        Assert.Equal($"    [stderr] {new string('x', BrowserStartupDiagnostics.MaxLineLength)} [cut]", lines[23]);
        Assert.Equal("    [stderr] ?[31mred line?", lines[24]);
    }

    [Fact]
    public async Task NoOutput_IsSaid_AndAStartupThatFailedBeforeTheFirstRead_SaysTheFileWasNotReadYet()
    {
        using var current = Process.GetCurrentProcess();
        var diagnostics = BrowserStartupDiagnostics.Attach(current, "browser.exe");

        var report = await diagnostics.DescribeAsync(
            new InvalidOperationException(), TimeSpan.FromSeconds(0.1), BrowserStartupDiagnostics.NotReadYet, TimeSpan.Zero);

        Assert.Contains("  DevToolsActivePort: not read yet" + Environment.NewLine, report);
        Assert.EndsWith("  output: none on stdout or stderr", report);
    }

    [Fact]
    public async Task TheWait_PassesEachReadsState_IncludingTheCompleteFileWithItsPort()
    {
        var reads = new Queue<Func<string>>([() => throw new FileNotFoundException(), () => "53017", () => Valid]);
        var states = new List<string>();

        var endpoint = await DevToolsActivePort.WaitAsync(
            _ => Task.FromResult(reads.Dequeue()()), () => null, () => TimeSpan.Zero, (_, _) => Task.CompletedTask,
            TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken, states.Add);

        Assert.Equal(53017, endpoint.Port);
        Assert.Equal(
            ["absent", "malformed (no complete browser WebSocket path on its second line)", "complete (port 53017)"],
            states);
    }

    [Fact]
    public async Task APartThatCannotBeRead_IsNamedInPlaceOfItsValue_AndTheRestIsReported()
    {
        // A process object that was never started: its id and exit state cannot be read.
        using var neverStarted = new Process();
        var diagnostics = BrowserStartupDiagnostics.Attach(neverStarted, "browser.exe");
        diagnostics.Add("stderr", "still reported");

        var report = await diagnostics.DescribeAsync(
            new InvalidOperationException(), TimeSpan.FromSeconds(1), "empty", TimeSpan.FromSeconds(0.9));

        Assert.Contains("  browser: browser.exe, PID unknown (InvalidOperationException: ", report);
        Assert.Contains("  DevToolsActivePort: empty (the startup wait's last read, 0.9 s after launch)", report);
        Assert.Contains("    [stderr] still reported", report);
    }

    [Fact]
    public async Task AReportThatCannotBeWritten_DoesNotThrow()
    {
        using var current = Process.GetCurrentProcess();
        var diagnostics = BrowserStartupDiagnostics.Attach(current, "browser.exe");
        var attempts = 0;

        await diagnostics.ReportAsync(
            new TimeoutException(), TimeSpan.FromSeconds(30), "absent", TimeSpan.FromSeconds(30),
            _ => { attempts++; throw new IOException("The output is closed."); });

        Assert.Equal(1, attempts);
    }

    private const string Valid = "53017\n/devtools/browser/0b5c6e7e-9d55-4c43-8a5f-6f4d1c1c2a91";
}
