using Wasla.Domain.Entities.TenantDb;
using Wasla.Infrastructure.Platform;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// The short in-memory cache of menu reads (WAS-274), one entry per tenant and connection. It keeps only what a
/// provider read returned and when, for <see cref="Lifetime"/>, so an operator who opens the menu again does not read
/// the provider again. It is not a catalog: nothing is stored in a database, and an entry ends with its lifetime or the
/// process.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Scope.</b> The key is the tenant and the connection, so one tenant's entry is never another's, whatever the
/// connection id.</item>
/// <item><b>Store.</b> An entry keeps the connection's store and supplier of its read. A connection whose store changed
/// since gets no entry: an earlier store's menu is never shown as the current store's.</item>
/// <item><b>Invalidation.</b> <see cref="Invalidate"/> runs after every branch or product command on the connection
/// (<see cref="MenuCacheClearingPlatformCommandService"/>). A read that started before it is not stored afterwards: each
/// invalidation advances the key's generation, and a read is stored only under the generation it started with.</item>
/// <item><b>Overlapping reads.</b> A read is not stored once a read of the same connection that started later was, even
/// after that newer entry ended.</item>
/// <item><b>One process.</b> Each Web process has its own cache, and a command in one process does not clear another's.
/// Wasla runs one Web instance for live notifications (docs/architecture/realtime-scale-out.md); with more, an entry
/// can outlive a command by at most <see cref="Lifetime"/>.</item>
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
    private readonly TimeProvider _time;

    public PlatformMenuReadCache(TimeProvider time) => _time = time;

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
        var key = new CacheKey(tenantId, connection.Id);
        lock (_gate)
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
    }

    /// <summary>The key's generation now. A read takes it before it starts and passes it to <see cref="TryStore"/>.</summary>
    internal long Generation(Guid tenantId, Guid connectionId)
    {
        lock (_gate)
            return _history.GetValueOrDefault(new CacheKey(tenantId, connectionId)).Generation;
    }

    /// <summary>
    /// Stores <paramref name="read"/> unless the key was invalidated since <paramref name="generation"/> was taken, or a
    /// read that started later was stored. Returns whether it was stored.
    /// </summary>
    internal bool TryStore(Guid tenantId, Guid connectionId, long generation, CachedMenuRead read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var key = new CacheKey(tenantId, connectionId);
        lock (_gate)
        {
            var history = _history.GetValueOrDefault(key);
            if (history.Generation != generation || history.NewestReadAt > read.ReadAt)
                return false;

            _history[key] = history with { NewestReadAt = read.ReadAt };
            _entries[key] = read;
            Trim();
            return true;
        }
    }

    /// <summary>Drops the connection's entry, and makes a read that is still running not store its result.</summary>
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

    private bool IsExpired(CachedMenuRead entry) => _time.GetUtcNow().UtcDateTime - entry.CachedAt >= Lifetime;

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
}

/// <summary>One provider read of a menu, with the store it was read under and when (UTC).</summary>
internal sealed record CachedMenuRead(PlatformMenu Menu, DateTime ReadAt, DateTime CachedAt, string StoreId, string? SupplierId);
