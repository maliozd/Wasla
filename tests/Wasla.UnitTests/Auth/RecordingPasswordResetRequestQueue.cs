using System.Collections.Concurrent;
using Wasla.Application.Abstractions.Auth;

namespace Wasla.UnitTests.Auth;

/// <summary>
/// A forgot-password queue for controller tests (WAS-99): records what the page queued and handles nothing.
/// <see cref="Refuse"/> makes it answer as a full queue.
/// </summary>
internal sealed class RecordingPasswordResetRequestQueue : ITenantPasswordResetRequestQueue
{
    private readonly ConcurrentQueue<TenantPasswordResetRequest> _queued = new();

    public bool Refuse { get; set; }

    public IReadOnlyList<TenantPasswordResetRequest> Queued => _queued.ToArray();

    public bool TryEnqueue(TenantPasswordResetRequest request)
    {
        if (Refuse)
            return false;
        _queued.Enqueue(request);
        return true;
    }
}
