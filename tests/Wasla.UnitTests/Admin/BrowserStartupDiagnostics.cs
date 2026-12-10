using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Wasla.UnitTests.Admin;

/// <summary>
/// What a headless browser whose DevTools startup failed can still tell before the cleanup kills it and deletes its
/// profile: its last output lines, its process id and exit state, the time since launch and the state of
/// <c>DevToolsActivePort</c> as the startup wait last saw it (the report reads no file, so the cleanup waits for no
/// extra read). The report goes to the current test's output, which the CI log shows under a failed test; a successful
/// startup writes nothing. The output kept is a short tail, and a failure while collecting is named in place of the
/// item it concerns, never raised over the startup failure.
/// </summary>
internal sealed class BrowserStartupDiagnostics
{
    /// <summary>The newest output lines kept, stdout and stderr together.</summary>
    internal const int MaxLines = 20;

    /// <summary>The longest output line kept; a longer one is cut.</summary>
    internal const int MaxLineLength = 300;

    /// <summary>The port file state before the startup wait's first read.</summary>
    internal const string NotReadYet = "not read yet";

    /// <summary>How long a browser that has exited may take to deliver the rest of its output to the report.</summary>
    internal static readonly TimeSpan OutputDrainTimeout = TimeSpan.FromSeconds(2);

    private readonly Process _browser;
    private readonly string _name;
    private readonly DateTime _launchedUtc;
    private readonly object _gate = new();
    private readonly Queue<string> _tail = new();
    private int _stdoutLines;
    private int _stderrLines;

    private BrowserStartupDiagnostics(Process browser, string name, DateTime launchedUtc)
    {
        _browser = browser;
        _name = name;
        _launchedUtc = launchedUtc;
    }

    /// <summary>
    /// Starts keeping the output tail of <paramref name="browser"/>; call it before the process's asynchronous reads
    /// begin, right after launch.
    /// </summary>
    public static BrowserStartupDiagnostics Attach(Process browser, string name)
    {
        var diagnostics = new BrowserStartupDiagnostics(browser, name, DateTime.UtcNow);
        browser.OutputDataReceived += (_, e) => diagnostics.Add("stdout", e.Data);
        browser.ErrorDataReceived += (_, e) => diagnostics.Add("stderr", e.Data);
        return diagnostics;
    }

    /// <summary>Keeps <paramref name="line"/> as the newest line of the tail; null marks the end of a stream.</summary>
    internal void Add(string stream, string? line)
    {
        if (line is null)
            return;
        var kept = $"[{stream}] {Clean(line)}";
        lock (_gate)
        {
            if (stream == "stderr") _stderrLines++;
            else _stdoutLines++;
            _tail.Enqueue(kept);
            if (_tail.Count > MaxLines)
                _tail.Dequeue();
        }
    }

    /// <summary>
    /// Writes the report for <paramref name="failure"/> to the current test's output (to <paramref name="write"/> in
    /// this class's tests). Never throws: the startup failure stays the one the caller propagates.
    /// </summary>
    public async Task ReportAsync(
        Exception failure, TimeSpan sinceLaunch, string portState, TimeSpan portStateAt, Action<string>? write = null)
    {
        try
        {
            var report = await DescribeAsync(failure, sinceLaunch, portState, portStateAt);
            (write ?? WriteToTestOutput)(report);
        }
        catch (Exception)
        {
            // The diagnostics are a help to the startup failure, never a replacement for it.
        }
    }

    /// <param name="portState">The state of the last read of <c>DevToolsActivePort</c> by the startup wait, made
    /// <paramref name="portStateAt"/> after launch; "not read yet" when the startup failed before its first read.</param>
    internal async Task<string> DescribeAsync(
        Exception failure, TimeSpan sinceLaunch, string portState, TimeSpan portStateAt)
    {
        var exit = Safely(() => _browser.HasExited
            ? $"exited with code {_browser.ExitCode.ToString(CultureInfo.InvariantCulture)}"
            : "still running");
        // A browser that has exited may still have output on its way; a running one keeps what has arrived so far.
        var drained = await DrainOutputAsync();
        var port = portState == NotReadYet
            ? portState
            : $"{portState} (the startup wait's last read, {Seconds(portStateAt)} after launch)";

        var report = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"Headless browser startup failed ({failure.GetType().Name}); its state before cleanup:")
            .AppendLine()
            .Append(CultureInfo.InvariantCulture, $"  browser: {_name}, PID {Safely(() => _browser.Id.ToString(CultureInfo.InvariantCulture))}, {exit}")
            .AppendLine()
            .Append(CultureInfo.InvariantCulture, $"  launched: {_launchedUtc:HH:mm:ss.fff} UTC; the startup failed {Seconds(sinceLaunch)} later")
            .AppendLine()
            .Append(CultureInfo.InvariantCulture, $"  {DevToolsActivePort.FileName}: {port}")
            .AppendLine();

        string[] tail;
        int stdout, stderr;
        lock (_gate)
        {
            tail = [.. _tail];
            stdout = _stdoutLines;
            stderr = _stderrLines;
        }

        var incomplete = drained ? "" : $"; the rest did not arrive within {Seconds(OutputDrainTimeout)}";
        if (tail.Length == 0)
        {
            report.Append(CultureInfo.InvariantCulture, $"  output: none on stdout or stderr{incomplete}");
            return report.ToString();
        }

        report.Append(CultureInfo.InvariantCulture,
            $"  output: {stdout} stdout and {stderr} stderr line(s){incomplete}; the last {tail.Length}, oldest first:");
        foreach (var line in tail)
            report.AppendLine().Append("    ").Append(line);
        return report.ToString();
    }

    private async Task<bool> DrainOutputAsync()
    {
        try
        {
            if (!_browser.HasExited)
                return true;
            using var limit = new CancellationTokenSource(OutputDrainTimeout);
            // With asynchronous reads, the wait for exit also waits until both streams have delivered their last line.
            await _browser.WaitForExitAsync(limit.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static void WriteToTestOutput(string report)
    {
        if (TestContext.Current.TestOutputHelper is { } output)
            output.WriteLine(report);
        else
            TestContext.Current.SendDiagnosticMessage(report);
    }

    private static string Clean(string line)
    {
        var cut = line.Length > MaxLineLength;
        var text = new StringBuilder(cut ? line[..MaxLineLength] : line);
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsControl(text[i]))
                text[i] = text[i] == '\t' ? ' ' : '?';
        }

        return cut ? text.Append(" [cut]").ToString() : text.ToString();
    }

    private static string Safely(Func<string> read)
    {
        try { return read(); }
        catch (Exception ex) { return Unknown(ex); }
    }

    private static string Unknown(Exception ex) => $"unknown ({ex.GetType().Name}: {Clean(ex.Message)})";

    private static string Seconds(TimeSpan time) =>
        time.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";
}
