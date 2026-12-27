using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Logging;

namespace Wasla.PrintBridge.Services;

/// <summary>
/// Keeps one notice connection open for a polling loop (WAS-364) and asks for a poll whenever one may find a receipt: when
/// the connection becomes ready, on every notice, and when a ready connection is lost. It never prints, never decides that
/// a device is refused and never stops polling; the device API's answers do that.
/// </summary>
internal sealed class PrintBridgeNoticeListener(IPrintBridgeNoticeChannel channel, Action pollNow, ILogger logger) : IDisposable
{
    private readonly object _sync = new();
    private Session? _session;
    private bool _disposed;

    /// <summary>Waits before connecting again, the last one repeated; up to half of each is added at random.</summary>
    internal static IReadOnlyList<TimeSpan> ReconnectDelays { get; set; } =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    /// <summary>The wait after an answer that says this server has no device hub (404 or a redirect).</summary>
    internal static TimeSpan NotOfferedDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>A connection that was ready this long starts the waits from the first one again.</summary>
    internal static TimeSpan StableAfter { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Whether the server announces new receipts to this device now.</summary>
    public bool IsReady
    {
        get { lock (_sync) return _session is { Ready: true }; }
    }

    /// <summary>
    /// Connects for <paramref name="target"/> in the background, or does nothing when that is already under way. Another
    /// target ends the connection of the earlier one.
    /// </summary>
    public void Follow(PrintBridgeNoticeTarget target)
    {
        lock (_sync)
        {
            if (_disposed || _session?.Target == target)
                return;

            EndSession();
            var session = new Session(target);
            _session = session;
            _ = Task.Run(() => RunAsync(session));
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            EndSession();
        }
    }

    // Under _sync. The session ends in the background: closing a connection to a server that is gone can take seconds.
    private void EndSession()
    {
        var session = _session;
        _session = null;
        if (session is not null)
            _ = session.Cancellation.CancelAsync();
    }

    private async Task RunAsync(Session session)
    {
        var ct = session.Cancellation.Token;
        var failures = 0;
        string? lastProblem = null;
        while (!ct.IsCancellationRequested)
        {
            long? readySince = null;
            Exception? failure = null;
            try
            {
                await channel.RunAsync(
                    session.Target,
                    () =>
                    {
                        if (!SetReady(session, true))
                            return;

                        readySince = Stopwatch.GetTimestamp();
                        lastProblem = null;
                        logger.LogInformation("Live notices connected: new receipts are announced.");
                        pollNow();
                    },
                    () =>
                    {
                        if (IsCurrent(session))
                            pollNow();
                    },
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            var wasReady = SetReady(session, false);
            if (ct.IsCancellationRequested)
                return;

            if (wasReady && readySince is { } since)
            {
                logger.LogInformation("Live notices disconnected; receipts are found by polling until they connect again.");
                if (Stopwatch.GetElapsedTime(since) >= StableAfter)
                    failures = 0;
                // The pause may be the long one of a connected device; the next one is chosen without the connection.
                pollNow();
            }

            var status = (failure as HttpRequestException)?.StatusCode;
            // Type and status only: an exception's text may repeat what the server answered.
            var problem = failure is null ? null : status is { } code ? $"HTTP {(int)code}" : failure.GetType().Name;
            if (problem is not null && problem != lastProblem)
            {
                logger.LogInformation("Live notices are not available; receipts are found by polling. Reason={Reason}", problem);
                lastProblem = problem;
            }

            var delay = IsNotOffered(status) ? NotOfferedDelay : ReconnectDelays[Math.Min(failures++, ReconnectDelays.Count - 1)];
            try
            {
                // The random part keeps devices dropped together by a Web restart from returning in the same second.
                await Task.Delay(delay * (1 + Random.Shared.NextDouble() / 2), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static bool IsNotOffered(HttpStatusCode? status) =>
        status is HttpStatusCode.NotFound or (>= HttpStatusCode.Ambiguous and < HttpStatusCode.BadRequest);

    private bool IsCurrent(Session session)
    {
        lock (_sync)
            return _session == session;
    }

    /// <summary>Sets a session's state while it is the current one; returns whether that changed it.</summary>
    private bool SetReady(Session session, bool ready)
    {
        lock (_sync)
        {
            if (_session != session || session.Ready == ready)
                return false;

            session.Ready = ready;
            return true;
        }
    }

    private sealed class Session(PrintBridgeNoticeTarget target)
    {
        public PrintBridgeNoticeTarget Target { get; } = target;

        /// <summary>Not disposed: it has no timer, and the session's own work may still read its token.</summary>
        public CancellationTokenSource Cancellation { get; } = new();

        public bool Ready { get; set; }
    }
}
