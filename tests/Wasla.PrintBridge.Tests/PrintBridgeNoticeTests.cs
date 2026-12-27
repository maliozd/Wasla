using System.Collections.Concurrent;
using System.Net;
using Wasla.PrintBridge.Options;
using Wasla.PrintBridge.Services;

namespace Wasla.PrintBridge.Tests;

/// <summary>
/// WAS-364: what the real engine does with the server's notices, on the production device client over a loopback server and
/// with a recording printer. The notices come from <see cref="FakeNotices"/>; the real connection is tested against the real
/// hub in Wasla.UnitTests (<c>PrintBridgeNoticeChannelTests</c>).
/// </summary>
[Collection(PrintBridgeDataRootCollection.Name)]
public sealed class PrintBridgeNoticeTests : IDisposable
{
    private readonly IsolatedDataRoot _dataRoot = new("wasla-pb-notice-tests");
    private readonly JobContractServer _jobs = new();
    private readonly LoopbackSetupServer _server;
    private readonly FakeNotices _notices = new();
    private readonly CapturedLogs _logs = new();
    private readonly IReadOnlyList<TimeSpan> _reconnectDelays = PrintBridgeNoticeListener.ReconnectDelays;
    private readonly TimeSpan _notOfferedDelay = PrintBridgeNoticeListener.NotOfferedDelay;

    public PrintBridgeNoticeTests()
    {
        _server = new LoopbackSetupServer(_jobs);
        PrintBridgeNoticeListener.ReconnectDelays = [TimeSpan.FromMilliseconds(50)];
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private int Polls => _server.Count(DeviceApi.PendingPath);

    public void Dispose()
    {
        PrintBridgeNoticeListener.ReconnectDelays = _reconnectDelays;
        PrintBridgeNoticeListener.NotOfferedDelay = _notOfferedDelay;
        _server.Dispose();
        _dataRoot.Dispose();
    }

    [Fact]
    public async Task ConnectedIdlePolls_AreThirtySecondsApart()
    {
        using var engine = Create();
        Assert.Equal(TimeSpan.FromSeconds(30), engine.Runtime.ConnectedIdlePollInterval);
        await engine.Runtime.StopAsync();
    }

    /// <summary>The idle interval is one second here, so the pause and the end of it can both be seen.</summary>
    [Fact]
    public async Task WhileConnected_PollingRests_ANoticePrintsAtOnce_AndALostConnectionPollsAgain()
    {
        using var engine = Create();
        engine.Runtime.Start();
        var connection = await _notices.NextAsync();
        await connection.ReadyAndPolledAsync(this);

        var atRest = Polls;
        await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
        Assert.Equal(atRest, Polls);

        _jobs.Add(DeviceApi.JobId);
        connection.OnReceiptsWaiting();
        await DeviceApi.WaitUntilAsync(() => _jobs.State(DeviceApi.JobId) == "Printed");
        Assert.Single(engine.Printer.Calls);

        connection.Drop();
        var afterDrop = Polls;
        // The next attempt stays without an answer: the engine is not connected and asks every second again.
        await _notices.NextAsync();
        await DeviceApi.WaitUntilAsync(() => Polls >= afterDrop + 3);
        await engine.Runtime.StopAsync();
        Assert.DoesNotContain(DeviceApi.FakeToken, _logs.Text(), StringComparison.Ordinal);
    }

    /// <summary>A notice that arrives during a poll needs one more poll: the first may have looked before the job existed.</summary>
    [Fact]
    public async Task ANoticeDuringAPoll_IsNotLost()
    {
        using var engine = Create();
        engine.Runtime.Start();
        var connection = await _notices.NextAsync();
        await connection.ReadyAndPolledAsync(this);

        var before = Polls;
        _jobs.HoldPending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.OnReceiptsWaiting();
        await DeviceApi.WaitUntilAsync(() => Polls == before + 1);
        connection.OnReceiptsWaiting();
        connection.OnReceiptsWaiting();
        var held = _jobs.HoldPending;
        _jobs.HoldPending = null;
        held.SetResult();

        await DeviceApi.WaitUntilAsync(() => Polls == before + 2);
        await Task.Delay(TimeSpan.FromSeconds(1.5), Ct);
        Assert.Equal(before + 2, Polls);
        await engine.Runtime.StopAsync();
    }

    [Fact]
    public async Task ServerWithoutTheHub_IsAskedAgainOnlyLater_AndPollingGoesOnAsBefore()
    {
        PrintBridgeNoticeListener.NotOfferedDelay = TimeSpan.FromMinutes(5);
        _notices.Failure = new HttpRequestException("refused", null, HttpStatusCode.NotFound);
        using var engine = Create();
        engine.Runtime.Start();

        await DeviceApi.WaitUntilAsync(() => Polls >= 3);

        Assert.Equal(1, _notices.Attempts);
        await engine.Runtime.StopAsync();
    }

    [Fact]
    public async Task AFailedConnection_IsTriedAgain_AndNamedOnceInTheLog()
    {
        _notices.Failure = new HttpRequestException("answer-sentinel", null, HttpStatusCode.BadGateway);
        using var engine = Create();
        engine.Runtime.Start();
        await DeviceApi.WaitUntilAsync(() => _notices.Attempts >= 4);
        await engine.Runtime.StopAsync();

        Assert.Single(_logs.Entries, e => e.Message.Contains("HTTP 502", StringComparison.Ordinal));
        Assert.DoesNotContain("answer-sentinel", _logs.Text(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stop_ClosesTheConnection_AndStartOpensANewOne()
    {
        using var engine = Create();
        engine.Runtime.Start();
        var first = await _notices.NextAsync();
        await first.ReadyAndPolledAsync(this);

        await engine.Runtime.StopAsync();
        await first.Closed.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await Task.Delay(300, Ct);
        Assert.Equal(1, _notices.Attempts);

        engine.Runtime.Start();
        await _notices.NextAsync();
        await engine.Runtime.StopAsync();
    }

    /// <summary>The headers belong to the connection, so new settings need a new one, also when the loop goes on.</summary>
    [Fact]
    public async Task AChangedToken_OpensANewConnection_AndTheOldOneIsClosed()
    {
        using var engine = Create();
        engine.Runtime.Start();
        var first = await _notices.NextAsync();
        Assert.Equal(DeviceApi.FakeToken, first.Target.AgentToken);
        Assert.DoesNotContain(DeviceApi.FakeToken, first.Target.ToString(), StringComparison.Ordinal);

        engine.Holder.Replace(new WaslaOptions { ServerUrl = _server.Url, AgentToken = DeviceApi.CandidateToken }, engine.Holder.Bridge);
        var second = await _notices.NextAsync();

        Assert.Equal(DeviceApi.CandidateToken, second.Target.AgentToken);
        await first.Closed.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        // A late notice of the old connection changes nothing for the new one.
        first.OnReady();
        await engine.Runtime.StopAsync();
    }

    private DeviceApiEngine Create() => DeviceApiEngine.Create(_server.Url, _logs, _notices);

    /// <summary>A server's notices under the test's control: each connection waits until the test drops it.</summary>
    private sealed class FakeNotices : IPrintBridgeNoticeChannel
    {
        private readonly ConcurrentQueue<Connection> _opened = new();
        private readonly SemaphoreSlim _arrived = new(0);
        private int _attempts;

        public Exception? Failure { get; set; }

        public int Attempts => Volatile.Read(ref _attempts);

        public async Task<Connection> NextAsync()
        {
            Assert.True(await _arrived.WaitAsync(TimeSpan.FromSeconds(10), Ct), "No connection was opened.");
            Assert.True(_opened.TryDequeue(out var connection));
            return connection;
        }

        public async Task RunAsync(PrintBridgeNoticeTarget target, Action onReady, Action onReceiptsWaiting, CancellationToken ct)
        {
            Interlocked.Increment(ref _attempts);
            if (Failure is not null)
                throw Failure;

            var connection = new Connection(target, onReady, onReceiptsWaiting);
            _opened.Enqueue(connection);
            _arrived.Release();
            await connection.RunAsync(ct);
        }
    }

    private sealed class Connection(PrintBridgeNoticeTarget target, Action onReady, Action onReceiptsWaiting)
    {
        private readonly TaskCompletionSource _dropped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public PrintBridgeNoticeTarget Target { get; } = target;

        public Action OnReady { get; } = onReady;

        public Action OnReceiptsWaiting { get; } = onReceiptsWaiting;

        public Task Closed => _closed.Task;

        public void Drop() => _dropped.TrySetResult();

        /// <summary>Reports ready and waits for the poll it asks for, after which the engine rests.</summary>
        public async Task ReadyAndPolledAsync(PrintBridgeNoticeTests test)
        {
            var before = test.Polls;
            OnReady();
            await DeviceApi.WaitUntilAsync(() => test.Polls > before);
            await Task.Delay(300, Ct);
        }

        public async Task RunAsync(CancellationToken ct)
        {
            try
            {
                await _dropped.Task.WaitAsync(ct);
            }
            finally
            {
                _closed.TrySetResult();
            }
        }
    }
}
