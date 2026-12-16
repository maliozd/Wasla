using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Platform;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// The short in-memory cache of menu reads (WAS-274), one entry per tenant and connection. It keeps only what a
/// provider read returned and when, for <see cref="Lifetime"/>, so an operator who opens the menu again does not read
/// the provider again. It is not a catalog: nothing is stored in a database, and an entry ends with its lifetime or the
/// process. It also decides when the provider is read at all (WAS-297, <see cref="ReadAsync"/>): one read at a time per
/// tenant and connection, and at most one read attempt per <see cref="RefreshInterval"/>, failed attempts included.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Scope.</b> The key is the tenant and the connection, so one tenant's entry is never another's, whatever the
/// connection id.</item>
/// <item><b>Store.</b> An entry keeps the connection's store and supplier of its read. A connection whose store changed
/// since gets no entry: an earlier store's menu is never shown as the current store's.</item>
/// <item><b>Invalidation.</b> <see cref="Invalidate"/> runs after every branch or product command on the connection
/// (<see cref="MenuCacheClearingPlatformCommandService"/>). A read that started before it is not stored afterwards: each
/// invalidation advances the key's generation, and a read is stored only under the generation it started with. It also
/// ends the wait after a failed attempt, so the next read after a command asks the provider.</item>
/// <item><b>One read at a time.</b> A read that comes while a provider read of the same key, generation and store is under
/// way waits for that read instead of sending its own. A read after an invalidation or a store change sends its own. The
/// shared read goes on when every caller waiting for it has left, so its answer is stored, unless it is still under way a
/// refresh interval later: then it is cancelled.</item>
/// <item><b>Refresh interval.</b> A Refresh reads the provider only when the key's last attempt started at least
/// <see cref="RefreshInterval"/> ago; before that it gets the stored read. After a failed attempt every read waits the
/// interval too and gets that failure. So a user who keeps refreshing, or a stuck tab, sends at most one menu read per
/// interval, from the budget every tenant shares, also while the provider fails. The decision and the start of a read
/// are taken under one lock.</item>
/// <item><b>Overlapping reads.</b> A read is not stored once a read of the same connection that started later was, even
/// after that newer entry ended.</item>
/// <item><b>One process.</b> Each Web process has its own cache, and a command in one process does not clear another's.
/// Wasla runs one Web instance for live notifications (docs/architecture/realtime-scale-out.md); with more, an entry
/// can outlive a command by at most <see cref="Lifetime"/>, and each instance reads at most once per interval.</item>
/// </list>
/// </remarks>
public sealed class PlatformMenuReadCache
{
    /// <summary>How long a read is served again.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    /// <summary>At most this many entries are kept; storing one more drops the oldest first.</summary>
    public const int MaxEntries = 256;

    private readonly object _gate = new();
    private readonly Dictionary<CacheKey, CachedMenuRead> _entries = new();

    // Never removed: dropping one would restart its generation at 0 and could let a read that started before an
    // invalidation match again. One small value per connection read in this process.
    private readonly Dictionary<CacheKey, KeyHistory> _history = new();

    // The provider read under way for each key, if any. Removed when it ends or when its last caller leaves.
    private readonly Dictionary<CacheKey, Flight> _flights = new();

    // The last failed attempt of each key, until a later attempt succeeds. One small value per connection.
    private readonly Dictionary<CacheKey, FailedAttempt> _failures = new();
    private readonly TimeProvider _time;

    public PlatformMenuReadCache(TimeProvider time, IOptions<PlatformManagementOptions>? options = null)
    {
        _time = time;
        RefreshInterval = options?.Value.MenuRefreshInterval ?? PlatformManagementOptions.MaxMenuRefreshInterval;
    }

    /// <summary>
    /// How long after an attempt started the provider is not read again for the key
    /// (<see cref="PlatformManagementOptions.MenuRefreshInterval"/>).
    /// </summary>
    public TimeSpan RefreshInterval { get; }

    /// <summary>The number of entries held now, expired ones included until the next store.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
                return _entries.Count;
        }
    }

    /// <summary>
    /// The connection's cached read, when one exists, is younger than <see cref="Lifetime"/> and was read under the
    /// connection's current store and supplier. Otherwise null, and a stale entry is dropped.
    /// </summary>
    internal CachedMenuRead? TryGet(Guid tenantId, PlatformConnection connection)
    {
        lock (_gate)
            return CurrentEntry(new CacheKey(tenantId, connection.Id), connection);
    }

    /// <summary>
    /// Stores <paramref name="read"/> unless the key was invalidated since <paramref name="generation"/> was taken (the
    /// key's generation when the read started), or a read that started later was stored. Returns whether it was stored.
    /// </summary>
    internal bool TryStore(Guid tenantId, Guid connectionId, long generation, CachedMenuRead read)
    {
        ArgumentNullException.ThrowIfNull(read);
        lock (_gate)
            return Store(new CacheKey(tenantId, connectionId), generation, read);
    }

    /// <summary>
    /// The connection's menu for one open (<paramref name="refresh"/> false) or one Refresh, reading the provider through
    /// <paramref name="read"/> only when no stored read or recent attempt answers it (WAS-297):
    /// <list type="number">
    /// <item>An open gets the stored read for its lifetime. A Refresh gets it while it started less than
    /// <see cref="RefreshInterval"/> ago, with when the provider is read again.</item>
    /// <item>Otherwise a provider read of the key under way, under the same generation and store, is waited for.</item>
    /// <item>Otherwise, after a failed attempt that started less than the interval ago under the same generation and store,
    /// nothing is sent: the stored read, if any, or that failure is answered, with when the provider is read again.</item>
    /// <item>Otherwise a provider read starts, which later callers can wait for.</item>
    /// </list>
    /// Each caller waits with its own <paramref name="ct"/>; the read gets its own token, cancelled only when nobody has
    /// waited for it for <see cref="RefreshInterval"/>. The read must not use the caller's request services: it can outlive
    /// the request that started it.
    /// </summary>
    internal async Task<MenuReadOutcome> ReadAsync(
        Guid tenantId,
        PlatformConnection connection,
        bool refresh,
        Func<CancellationToken, Task<(PlatformMenu? Menu, PlatformMenuReadFailure Failure)>> read,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(read);
        var key = new CacheKey(tenantId, connection.Id);
        for (var attempt = 0; ; attempt++)
        {
            Flight flight;
            var start = false;
            lock (_gate)
            {
                var now = Now();
                var entry = CurrentEntry(key, connection);
                if (entry is not null && !refresh)
                    return MenuReadOutcome.Stored(entry, nextReadAt: null);
                if (entry is not null && now - entry.ReadAt < RefreshInterval)
                    return MenuReadOutcome.Stored(entry, entry.ReadAt + RefreshInterval);

                var generation = _history.GetValueOrDefault(key).Generation;
                if (!_flights.TryGetValue(key, out flight!) || !flight.Matches(generation, connection) || !flight.TryKeep())
                {
                    if (_failures.TryGetValue(key, out var failed)
                        && failed.Generation == generation
                        && OrderStoreIdentity.SameStore(failed.StoreId, failed.SupplierId, connection)
                        && now - failed.StartedAt < RefreshInterval)
                    {
                        var next = failed.StartedAt + RefreshInterval;
                        return entry is not null ? MenuReadOutcome.Stored(entry, next) : MenuReadOutcome.Held(failed.Failure, next);
                    }

                    // A read under an earlier generation or store keeps its own callers; it is no longer joined. Nor is a
                    // read that nobody waited for and that was cancelled.
                    flight = new Flight(generation, connection.StoreId, connection.SupplierId, _time);
                    _flights[key] = flight;
                    start = true;
                }

                flight.Waiters++;
            }

            if (start)
                _ = RunAsync(key, flight, read);

            try
            {
                var shared = await flight.Done.Task.WaitAsync(ct).ConfigureAwait(false);
                return MenuReadOutcome.Fresh(shared);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && attempt == 0)
            {
                // The read nobody waited for was cancelled just as this caller joined it: this caller reads again.
            }
            finally
            {
                Leave(key, flight);
            }
        }
    }

    /// <summary>How many callers wait for the key's provider read under way now; 0 when none is under way.</summary>
    internal int Waiting(Guid tenantId, Guid connectionId)
    {
        lock (_gate)
            return _flights.TryGetValue(new CacheKey(tenantId, connectionId), out var flight) ? flight.Waiters : 0;
    }

    /// <summary>
    /// Drops the connection's entry, makes a read that is still running not store its result, and ends the wait after a
    /// failed attempt.
    /// </summary>
    public void Invalidate(Guid tenantId, Guid connectionId)
    {
        var key = new CacheKey(tenantId, connectionId);
        lock (_gate)
        {
            var history = _history.GetValueOrDefault(key);
            _history[key] = history with { Generation = history.Generation + 1 };
            _entries.Remove(key);
        }
    }

    private async Task RunAsync(
        CacheKey key,
        Flight flight,
        Func<CancellationToken, Task<(PlatformMenu? Menu, PlatformMenuReadFailure Failure)>> read)
    {
        try
        {
            // The time the read starts, not the time it ends: the platform's answer is at least this recent. A command
            // verified while a slow read was under way is then newer than the read, which cannot undo it or look like drift.
            var startedAt = Now();
            var (menu, failure) = await read(flight.Cancellation.Token).ConfigureAwait(false);
            SharedMenuRead result;
            lock (_gate)
            {
                if (menu is null)
                {
                    if (!_failures.TryGetValue(key, out var earlier) || earlier.StartedAt <= startedAt)
                        _failures[key] = new FailedAttempt(flight.Generation, flight.StoreId, flight.SupplierId, startedAt, failure);
                    result = new SharedMenuRead(null, failure);
                }
                else
                {
                    // A read that ends with nobody waiting for it, its requests having left, was shown to nobody: the
                    // first request that gets it shows it as a new read, and records it (CachedMenuRead.Recording).
                    var cached = new CachedMenuRead(menu, startedAt, Now(), flight.StoreId, flight.SupplierId)
                    {
                        Delivered = flight.Waiters > 0
                    };
                    Store(key, flight.Generation, cached);
                    if (_failures.TryGetValue(key, out var earlier) && earlier.StartedAt <= startedAt)
                        _failures.Remove(key);
                    result = new SharedMenuRead(cached, default);
                }

                EndUnderGate(key, flight);
            }

            flight.Done.TrySetResult(result);
        }
        catch (OperationCanceledException ex)
        {
            End(key, flight);
            flight.Done.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            End(key, flight);
            flight.Done.TrySetException(ex);
        }
    }

    // Under _gate.
    private CachedMenuRead? CurrentEntry(CacheKey key, PlatformConnection connection)
    {
        if (!_entries.TryGetValue(key, out var entry))
            return null;

        if (IsExpired(entry) || !OrderStoreIdentity.SameStore(entry.StoreId, entry.SupplierId, connection))
        {
            _entries.Remove(key);
            return null;
        }

        return entry;
    }

    // Under _gate.
    private bool Store(CacheKey key, long generation, CachedMenuRead read)
    {
        var history = _history.GetValueOrDefault(key);
        if (history.Generation != generation || history.NewestReadAt > read.ReadAt)
            return false;

        _history[key] = history with { NewestReadAt = read.ReadAt };
        _entries[key] = read;
        Trim();
        return true;
    }

    private void End(CacheKey key, Flight flight)
    {
        lock (_gate)
            EndUnderGate(key, flight);
    }

    // Under _gate.
    private void EndUnderGate(CacheKey key, Flight flight)
    {
        flight.Ended = true;
        if (_flights.TryGetValue(key, out var current) && ReferenceEquals(current, flight))
            _flights.Remove(key);

        // Its token is touched only under _gate while the read is under way, so nothing uses it after this.
        flight.Cancellation.Dispose();
    }

    private void Leave(CacheKey key, Flight flight)
    {
        lock (_gate)
        {
            flight.Waiters--;

            // Nobody waits for the read any more. It goes on, so that its answer is stored and the next open or Refresh,
            // which would otherwise send a read of its own, joins it or gets it; a user who keeps pressing Refresh, each
            // press leaving before the answer, sends one read. A read still under way one refresh interval later, such as
            // one queued behind the provider's pause after a 429, is cancelled before it is sent: by then nobody waits
            // for it, and the next read may send its own.
            if (flight.Waiters == 0 && !flight.Ended)
                flight.Cancellation.CancelAfter(RefreshInterval);
        }
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    private bool IsExpired(CachedMenuRead entry) => Now() - entry.CachedAt >= Lifetime;

    // Under _gate.
    private void Trim()
    {
        foreach (var expired in _entries.Where(e => IsExpired(e.Value)).Select(e => e.Key).ToList())
            _entries.Remove(expired);

        while (_entries.Count > MaxEntries)
            _entries.Remove(_entries.MinBy(e => e.Value.CachedAt).Key);
    }

    private readonly record struct CacheKey(Guid TenantId, Guid ConnectionId);

    private readonly record struct KeyHistory(long Generation, DateTime NewestReadAt);

    private sealed record FailedAttempt(long Generation, string StoreId, string? SupplierId, DateTime StartedAt, PlatformMenuReadFailure Failure);

    /// <summary>
    /// A provider read under way. <see cref="Waiters"/>, <see cref="Ended"/> and the token source's timer change under
    /// <c>_gate</c>; the token source is disposed when the read ends.
    /// </summary>
    private sealed class Flight(long generation, string storeId, string? supplierId, TimeProvider time)
    {
        public long Generation { get; } = generation;

        public string StoreId { get; } = storeId;

        public string? SupplierId { get; } = supplierId;

        public TaskCompletionSource<SharedMenuRead> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Cancels the read once nobody has waited for it for a refresh interval (<see cref="Leave"/>).</summary>
        public CancellationTokenSource Cancellation { get; } = new(Timeout.InfiniteTimeSpan, time);

        public int Waiters { get; set; }

        public bool Ended { get; set; }

        public bool Matches(long generation, PlatformConnection connection) =>
            Generation == generation && OrderStoreIdentity.SameStore(StoreId, SupplierId, connection);

        /// <summary>
        /// Under <c>_gate</c>, before a caller joins: stops the timer of a read nobody waits for. False when the read was
        /// cancelled already, and is not to be joined.
        /// </summary>
        public bool TryKeep()
        {
            if (Ended || Cancellation.IsCancellationRequested)
                return false;

            if (Waiters == 0)
                Cancellation.CancelAfter(Timeout.InfiniteTimeSpan);

            // A timer callback already under way may still cancel it after this; ReadAsync then reads again.
            return !Cancellation.IsCancellationRequested;
        }
    }
}

/// <summary>
/// One provider read of a menu, with the store it was read under and when (UTC). <see cref="Delivered"/> changes under the
/// cache's lock; <see cref="Recording"/> records the read once, whichever request gets it first.
/// </summary>
internal sealed record CachedMenuRead(PlatformMenu Menu, DateTime ReadAt, DateTime CachedAt, string StoreId, string? SupplierId)
{
    /// <summary>
    /// Whether a request got this read. False for a read that ended after every request waiting for it had left: the first
    /// request that gets it shows it as a new read, not as a recent one shown again.
    /// </summary>
    public bool Delivered { get; set; } = true;

    /// <summary>This read's recording, run once for every request that gets the read, stored or fresh.</summary>
    public MenuReadRecording Recording { get; } = new();
}

/// <summary>
/// What <see cref="PlatformMenuReadCache.ReadAsync"/> answered: a read (stored, or fresh from the provider), or no read
/// and why the last attempt failed. <see cref="NextReadAt"/> is set when the provider was not read because of the refresh
/// interval: when it is read again (UTC).
/// </summary>
internal sealed record MenuReadOutcome(
    CachedMenuRead? Read,
    PlatformMenuReadFailure Failure,
    bool FromCache,
    DateTime? NextReadAt)
{
    /// <summary>
    /// A stored read, under the cache's lock. One that no request got yet is shown as a new read, once
    /// (<see cref="CachedMenuRead.Delivered"/>).
    /// </summary>
    public static MenuReadOutcome Stored(CachedMenuRead read, DateTime? nextReadAt)
    {
        var fromCache = read.Delivered;
        read.Delivered = true;
        return new(read, default, fromCache, nextReadAt);
    }

    public static MenuReadOutcome Held(PlatformMenuReadFailure failure, DateTime nextReadAt) => new(null, failure, false, nextReadAt);

    public static MenuReadOutcome Fresh(SharedMenuRead shared) => new(shared.Read, shared.Failure, false, null);
}

/// <summary>The outcome of one provider read that every caller waiting for it gets: the read, or null and why it failed.</summary>
internal sealed record SharedMenuRead(CachedMenuRead? Read, PlatformMenuReadFailure Failure);

/// <summary>
/// The recording of one read (<see cref="CachedMenuRead.Recording"/>). It belongs to the read, not to a request: every
/// request that gets the read, fresh or stored, waits for it, and the first one starts it. A read that ended with nobody
/// waiting for it is so recorded by the first request that gets it from the cache.
/// </summary>
internal sealed class MenuReadRecording
{
    private TaskCompletionSource? _recorded;

    /// <summary>
    /// Waits, with <paramref name="ct"/>, until the read is recorded. The first caller starts <paramref name="record"/>,
    /// with a token no request ends, so a caller that leaves does not take the recording away from the others; every
    /// caller then loads the stored rows after it. A read already recorded returns at once. <paramref name="record"/> must
    /// log its own failures. It can outlive the request of the caller that started it, so it may use that request's
    /// services only while they hold nothing that ends with the request.
    /// </summary>
    public async Task RecordOnceAsync(Func<CancellationToken, Task> record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        var recording = Volatile.Read(ref _recorded);
        if (recording is null)
        {
            var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            recording = Interlocked.CompareExchange(ref _recorded, mine, null);
            if (recording is null)
            {
                recording = mine;
                _ = RunRecordingAsync(record, mine);
            }
        }

        await recording.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    private static async Task RunRecordingAsync(Func<CancellationToken, Task> record, TaskCompletionSource done)
    {
        try
        {
            await record(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // The recorder logs its own failures; the screen never depends on the recording.
        }
        finally
        {
            done.TrySetResult();
        }
    }
}
