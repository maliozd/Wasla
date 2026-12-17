using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Auth;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// The forgot-password queue of one Web process (WAS-99): a bounded in-memory channel that
/// <see cref="TenantPasswordResetEmailService"/> reads. Queueing never waits: a full queue, or a tenant whose share of
/// it is full (WAS-298), refuses the request.
/// </summary>
/// <remarks>
/// The queue is in memory only. Requests still in it when the process stops or restarts are lost; their visitors have
/// to ask again. Nothing of them was written yet: the account lookup and the token come only when the sender takes a
/// request.
/// </remarks>
public sealed class TenantPasswordResetRequestQueue : ITenantPasswordResetRequestQueue
{
    /// <summary>The most requests waiting at once. One request takes one account lookup, one token write and one email.</summary>
    public const int DefaultCapacity = 100;

    /// <summary>
    /// The most requests of one tenant waiting at once (WAS-298), so that a flood of one tenant's forgot-password page
    /// leaves room for the others.
    /// </summary>
    public const int DefaultTenantShare = 20;

    private readonly Channel<TenantPasswordResetRequest> _channel;
    private readonly ILogger<TenantPasswordResetRequestQueue> _logger;
    private readonly int _capacity;
    private readonly int _tenantShare;

    // Requests waiting per tenant; an entry is removed when its count reaches zero, so it holds at most Capacity tenants.
    private readonly Dictionary<Guid, int> _waitingPerTenant = new();
    private readonly object _waitingLock = new();

    public TenantPasswordResetRequestQueue(ILogger<TenantPasswordResetRequestQueue> logger)
        : this(logger, DefaultCapacity, DefaultTenantShare)
    {
    }

    internal TenantPasswordResetRequestQueue(ILogger<TenantPasswordResetRequestQueue> logger, int capacity, int tenantShare)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(tenantShare, 1);
        _logger = logger;
        _capacity = capacity;
        _tenantShare = tenantShare;
        _channel = Channel.CreateBounded<TenantPasswordResetRequest>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    }

    /// <summary>The number of requests waiting.</summary>
    public int Count => _channel.Reader.Count;

    /// <summary>The number of requests of <paramref name="tenantId"/> waiting.</summary>
    internal int WaitingFor(Guid tenantId)
    {
        lock (_waitingLock)
            return _waitingPerTenant.GetValueOrDefault(tenantId);
    }

    public bool TryEnqueue(TenantPasswordResetRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The tenant's place is taken before the write, so concurrent requests of one tenant never exceed its share.
        if (!TryTakeTenantPlace(request.TenantId))
        {
            _logger.LogWarning(
                "Password reset request not queued: the tenant's share of the queue is full. TenantId={TenantId} TenantShare={TenantShare}",
                request.TenantId,
                _tenantShare);
            return false;
        }

        if (_channel.Writer.TryWrite(request))
            return true;

        ReleaseTenantPlace(request.TenantId);
        _logger.LogWarning(
            "Password reset request not queued: the queue is full or stopped. TenantId={TenantId} Capacity={Capacity}",
            request.TenantId,
            _capacity);
        return false;
    }

    /// <summary>Waits until a request can be read, or the queue is closed and empty (false).</summary>
    internal ValueTask<bool> WaitToReadAsync(CancellationToken ct) => _channel.Reader.WaitToReadAsync(ct);

    /// <summary>Takes the next waiting request, which frees its place in its tenant's share.</summary>
    internal bool TryRead([MaybeNullWhen(false)] out TenantPasswordResetRequest request)
    {
        if (!_channel.Reader.TryRead(out request))
            return false;

        ReleaseTenantPlace(request.TenantId);
        return true;
    }

    private bool TryTakeTenantPlace(Guid tenantId)
    {
        lock (_waitingLock)
        {
            var waiting = _waitingPerTenant.GetValueOrDefault(tenantId);
            if (waiting >= _tenantShare)
                return false;

            _waitingPerTenant[tenantId] = waiting + 1;
            return true;
        }
    }

    private void ReleaseTenantPlace(Guid tenantId)
    {
        lock (_waitingLock)
        {
            if (!_waitingPerTenant.TryGetValue(tenantId, out var waiting))
                return;

            if (waiting <= 1)
                _waitingPerTenant.Remove(tenantId);
            else
                _waitingPerTenant[tenantId] = waiting - 1;
        }
    }

    /// <summary>Takes no more requests; the ones waiting can still be read.</summary>
    internal void Close() => _channel.Writer.TryComplete();
}

/// <summary>
/// Handles the forgot-password requests of <see cref="TenantPasswordResetRequestQueue"/> one at a time (WAS-99), each in
/// its own DI scope through <see cref="ITenantPasswordResetService.RequestResetAsync"/>: the account lookup in the
/// request's tenant, the eligibility check, the token and the email.
/// </summary>
/// <remarks>
/// <para>
/// A failed request never stops the next: the service records a failed delivery (its token is marked used) and logs it,
/// and anything it throws is logged here with the exception type only. Each request has
/// <see cref="RequestTimeLimit"/>, so an SMTP server that hangs holds the queue for at most that long.
/// </para>
/// <para>
/// When the application stops, the request being handled is cancelled and its token write rolled back. The requests
/// still waiting are dropped and counted in one Warning: the queue is in memory, so a restart loses them.
/// </para>
/// </remarks>
public sealed class TenantPasswordResetEmailService : BackgroundService
{
    /// <summary>The longest one request may take, its SMTP exchange included.</summary>
    internal static readonly TimeSpan RequestTimeLimit = TimeSpan.FromSeconds(60);

    private readonly TenantPasswordResetRequestQueue _queue;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<TenantPasswordResetEmailService> _logger;

    public TenantPasswordResetEmailService(
        TenantPasswordResetRequestQueue queue,
        IServiceScopeFactory scopes,
        ILogger<TenantPasswordResetEmailService> logger)
    {
        _queue = queue;
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (await _queue.WaitToReadAsync(stoppingToken))
            {
                // Once the application stops, no further request is taken: the ones waiting are counted below.
                while (!stoppingToken.IsCancellationRequested && _queue.TryRead(out var request))
                    await HandleAsync(request, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            _queue.Close();
            var dropped = _queue.Count;
            if (dropped > 0)
            {
                _logger.LogWarning(
                    "Password reset queue stopped with {Count} requests not handled; they are lost and their visitors must ask again.",
                    dropped);
            }
        }
    }

    private async Task HandleAsync(TenantPasswordResetRequest request, CancellationToken stoppingToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        limit.CancelAfter(RequestTimeLimit);
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ITenantPasswordResetService>().RequestResetAsync(
                request.TenantId,
                request.Email,
                request.ResetUrlFactory,
                limit.Token);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Never the email, the token or the link.
            _logger.LogWarning(
                "Password reset request could not be handled. TenantId={TenantId} ExceptionType={ExceptionType}",
                request.TenantId,
                ex.GetType().Name);
        }
    }
}
