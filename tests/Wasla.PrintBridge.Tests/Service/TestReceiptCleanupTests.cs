using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.PrintBridge.Configuration;
using Wasla.PrintBridge.Hosting;
using Wasla.PrintBridge.Ipc;
using Wasla.PrintBridge.Services;
using Wasla.PrintBridge.Tests.Updates;

namespace Wasla.PrintBridge.Tests.Service;

/// <summary>
/// WAS-369: the receipt files of test mode are deleted 30 days after they were written, by the service, at its start and
/// then once a day. The clock is the test's own and the folder is inside the test's data root.
/// </summary>
[Collection(PrintBridgeDataRootCollection.Name)]
public sealed class TestReceiptCleanupTests : IDisposable
{
    private const string Content = "Müşteri: Ayşe Örnek";
    private static readonly DateTimeOffset Now = new(2027, 3, 10, 9, 0, 0, TimeSpan.Zero);

    private readonly IsolatedDataRoot _dataRoot = new("wasla-pb-test-receipts");
    private readonly ManualClock _clock = new(Now);
    private readonly RecordingLogger _log = new();

    public void Dispose() => _dataRoot.Dispose();

    [Fact]
    public async Task AFile_IsDeletedThirtyDaysAfterItWasWritten_AndNotBefore()
    {
        var days29 = Receipt(age: TimeSpan.FromDays(29));
        var almost30 = Receipt(age: TimeSpan.FromDays(30) - TimeSpan.FromSeconds(1));
        var days30 = Receipt(age: TimeSpan.FromDays(30));
        var days31 = Receipt(age: TimeSpan.FromDays(31));

        await CleanOnceAsync();

        Assert.True(File.Exists(days29));
        Assert.True(File.Exists(almost30));
        Assert.False(File.Exists(days30));
        Assert.False(File.Exists(days31));
        Assert.Equal("Information: Deleted 2 test mode receipt files older than 30 days.", Assert.Single(_log.Entries));
    }

    [Fact]
    public async Task OnlyFilesWithTheNameTestModeGivesThem_DirectlyInTheFolder_AreDeleted()
    {
        var folder = PrintBridgePaths.TestReceiptDirectory;
        var id = Guid.NewGuid();
        string[] foreign =
        [
            Path.Combine(folder, "notes.txt"),
            Path.Combine(folder, $"receipt-{id:D}.txt"),
            Path.Combine(folder, $"receipt-{id:N}.txt.bak"),
            Path.Combine(folder, $"receipt-{id:N}.log"),
            Path.Combine(folder, $"receipt-{id:N}0.txt"),
            Path.Combine(folder, $"receipt-{new string('g', 32)}.txt"),
            Path.Combine(folder, $"copy-receipt-{id:N}.txt"),
            Path.Combine(folder, "older", TestReceiptCleanup.FileName(id)),
            Path.Combine(PrintBridgePaths.ProgramDataLogDirectory, TestReceiptCleanup.FileName(id)),
            Path.Combine(PrintBridgePaths.ProgramDataLogDirectory, "wasla-print-bridge-20260101.log")
        ];
        foreach (var path in foreign)
            Write(path, TimeSpan.FromDays(400));
        var receipt = Receipt(TimeSpan.FromDays(400));

        await CleanOnceAsync();

        Assert.False(File.Exists(receipt));
        Assert.All(foreign, path => Assert.True(File.Exists(path), path));
    }

    [Fact]
    public async Task AFileInUse_StaysWithALogLineWithoutItsContent_TheOthersGo_AndTheNextDayDeletesIt()
    {
        var held = Receipt(TimeSpan.FromDays(31));
        var free = Receipt(TimeSpan.FromDays(31));
        using var stop = new CancellationTokenSource();
        Task run;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            run = StartAsync(stop.Token);
            await _clock.WaitForTimerAsync();

            Assert.True(File.Exists(held));
            Assert.False(File.Exists(free));
            var warning = Assert.Single(_log.Entries, e => e.StartsWith("Warning", StringComparison.Ordinal));
            Assert.Contains(Path.GetFileName(held), warning, StringComparison.Ordinal);
            Assert.DoesNotContain("Ayşe", string.Join('\n', _log.Entries), StringComparison.Ordinal);
        }

        _clock.Advance(TimeSpan.FromDays(1));
        await _clock.WaitForTimerAsync();

        Assert.False(File.Exists(held));
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ItRunsAgainEveryDay_AndDeletesWhatBecameOldMeanwhile()
    {
        var file = Receipt(TimeSpan.FromDays(28));
        using var stop = new CancellationTokenSource();
        var run = StartAsync(stop.Token);

        await _clock.WaitForTimerAsync();
        Assert.Equal(TimeSpan.FromDays(1), _clock.LastDelay);
        _clock.Advance(TimeSpan.FromDays(1));
        await _clock.WaitForTimerAsync();
        Assert.True(File.Exists(file));

        _clock.Advance(TimeSpan.FromDays(1));
        await _clock.WaitForTimerAsync();
        Assert.False(File.Exists(file));

        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task WithoutTheFolder_NothingHappens_AndNoFolderIsMade()
    {
        await CleanOnceAsync();

        Assert.False(Directory.Exists(PrintBridgePaths.TestReceiptDirectory));
        Assert.Empty(_log.Entries);
    }

    [Fact]
    public async Task AFolderThatIsALink_IsNotFollowed()
    {
        var elsewhere = Path.Combine(_dataRoot.Path, "elsewhere");
        var target = Path.Combine(elsewhere, TestReceiptCleanup.FileName(Guid.NewGuid()));
        Write(target, TimeSpan.FromDays(400));
        Directory.CreateDirectory(PrintBridgePaths.ProgramDataLogDirectory);
        CreateJunction(PrintBridgePaths.TestReceiptDirectory, elsewhere);
        // The link itself works: only the cleanup's own check keeps the file.
        Assert.True(File.Exists(Path.Combine(PrintBridgePaths.TestReceiptDirectory, Path.GetFileName(target))));

        await CleanOnceAsync();

        Assert.True(File.Exists(target));
        Assert.StartsWith("Warning", Assert.Single(_log.Entries), StringComparison.Ordinal);
        Directory.Delete(PrintBridgePaths.TestReceiptDirectory);
    }

    [Fact]
    public async Task AFileThatIsALink_AndItsTarget_Stay()
    {
        var target = Path.Combine(_dataRoot.Path, "target.txt");
        Write(target, TimeSpan.FromDays(400));
        Directory.CreateDirectory(PrintBridgePaths.TestReceiptDirectory);
        var link = new FileInfo(Path.Combine(PrintBridgePaths.TestReceiptDirectory, TestReceiptCleanup.FileName(Guid.NewGuid())));
        try
        {
            link.CreateAsSymbolicLink(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("This account may not create symbolic links.");
        }

        _clock.Advance(TimeSpan.FromDays(3650));
        await CleanOnceAsync();

        Assert.True(link.Exists);
        Assert.True(File.Exists(target));
        Assert.Empty(_log.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheService_CleansAtItsStart_WithTestModeOnOrOff(bool testMode)
    {
        var store = new PrintBridgeSettingsStore();
        var settings = store.Load();
        settings.PrintBridge.DryRun = testMode;
        store.Save(settings);
        var old = ReceiptWritten(DateTime.UtcNow.AddDays(-31));
        var recent = ReceiptWritten(DateTime.UtcNow.AddDays(-29));

        using var service = new TestService(PrintBridgeAppServices.Build);
        await service.Worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => service.Backend.Engine is not null && !File.Exists(old));
        var usedTestMode = service.Backend.Engine!.Settings.Bridge.DryRun;
        await service.Worker.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(testMode, usedTestMode);
        Assert.True(File.Exists(recent));
    }

    [Fact]
    public async Task ACleanupThatHangs_DoesNotKeepTheEngineFromStarting()
    {
        ReceiptWritten(DateTime.UtcNow.AddDays(-31));
        using var release = new ManualResetEventSlim();
        using var hangs = new ManualResetEventSlim();
        using var service = new TestService(PrintBridgeAppServices.Build, new RecordingLogger(entry =>
        {
            if (!entry.Contains("test mode receipt", StringComparison.Ordinal))
                return;
            hangs.Set();
            release.Wait(TimeSpan.FromSeconds(60));
        }));
        try
        {
            await service.Worker.StartAsync(TestContext.Current.CancellationToken);
            await WaitUntilAsync(() => hangs.IsSet && service.Backend.Engine is not null);
            Assert.False(release.IsSet);
        }
        finally
        {
            release.Set();
        }

        await service.Worker.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AnEngineThatCannotBeBuilt_StillEndsTheService()
    {
        var exitCode = Environment.ExitCode;
        try
        {
            using var service = new TestService(() => throw new IOException("settings in use"));
            await service.Worker.StartAsync(TestContext.Current.CancellationToken);

            // The daily cleanup waits a day at that point; it must not keep the failed service alive.
            await Assert.ThrowsAsync<IOException>(() => service.Worker.ExecuteTask!
                .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
        finally
        {
            Environment.ExitCode = exitCode;
        }
    }

    private Task StartAsync(CancellationToken ct) =>
        Task.Run(() => new TestReceiptCleanup(_log, _clock).RunAsync(ct), TestContext.Current.CancellationToken);

    /// <summary>The cleanup of a service start: ends when it begins to wait for the next day.</summary>
    private async Task CleanOnceAsync()
    {
        using var stop = new CancellationTokenSource();
        var run = StartAsync(stop.Token);
        await _clock.WaitForTimerAsync();
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    private string Receipt(TimeSpan age)
    {
        var path = Path.Combine(PrintBridgePaths.TestReceiptDirectory, TestReceiptCleanup.FileName(Guid.NewGuid()));
        Write(path, age);
        return path;
    }

    private static string ReceiptWritten(DateTime utc)
    {
        var path = Path.Combine(PrintBridgePaths.TestReceiptDirectory, TestReceiptCleanup.FileName(Guid.NewGuid()));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Content);
        File.SetLastWriteTimeUtc(path, utc);
        return path;
    }

    private void Write(string path, TimeSpan age)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Content);
        File.SetLastWriteTimeUtc(path, (_clock.GetUtcNow() - age).UtcDateTime);
    }

    /// <summary>A junction, which needs no administrator, unlike a symbolic link.</summary>
    private static void CreateJunction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        Assert.True(process.WaitForExit(TimeSpan.FromSeconds(30)));
        Assert.Equal(0, process.ExitCode);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(30), "The expected state was not reached.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>The service's worker as <c>Program</c> builds it, on the test's data root and so with a pipe and lock of its own.</summary>
    private sealed class TestService : IDisposable
    {
        public TestService(Func<ServiceProvider> buildEngine, RecordingLogger? logger = null)
        {
            var options = new PrintBridgeServiceOptions(SecureDataOnly: false, "WaslaPbTest", DataRoot: null);
            Backend = new PrintBridgeServiceBackend(TestUpdates.Coordinator());
            Worker = new PrintBridgeServiceWorker(
                options,
                Backend,
                new PrintBridgeIpcServer(options.Endpoint.PipeName, Backend, new WindowsTokenClientAuthorizer(), NullLoggerFactory.Instance, "v-test"),
                logger ?? new RecordingLogger(),
                verifyDataFolder: false,
                buildEngine);
        }

        public PrintBridgeServiceBackend Backend { get; }

        public PrintBridgeServiceWorker Worker { get; }

        public void Dispose() => Worker.Dispose();
    }

    private sealed class RecordingLogger(Action<string>? onEntry = null) : ILogger<PrintBridgeServiceWorker>
    {
        private readonly ConcurrentQueue<string> _entries = new();

        public IReadOnlyCollection<string> Entries => _entries;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var entry = $"{logLevel}: {formatter(state, exception)}{exception}";
            _entries.Enqueue(entry);
            onEntry?.Invoke(entry);
        }
    }

    /// <summary>A clock that moves, and whose one timer fires, only when the test says so.</summary>
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private readonly SemaphoreSlim _timerStarted = new(0);
        private readonly object _sync = new();
        private DateTimeOffset _now = start;
        private Action? _fire;
        private DateTimeOffset _due;

        public TimeSpan LastDelay { get; private set; }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_sync)
                return _now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_sync)
            {
                LastDelay = dueTime;
                _due = _now + dueTime;
                _fire = () => callback(state);
            }

            _timerStarted.Release();
            return new Timer();
        }

        public async Task WaitForTimerAsync() =>
            Assert.True(
                await _timerStarted.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken),
                "The cleanup did not begin to wait for the next day.");

        public void Advance(TimeSpan by)
        {
            Action? fire = null;
            lock (_sync)
            {
                _now += by;
                if (_fire is not null && _now >= _due)
                    (fire, _fire) = (_fire, null);
            }

            fire?.Invoke();
        }

        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
