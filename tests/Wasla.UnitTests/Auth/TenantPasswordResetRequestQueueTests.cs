using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Auth;
using Wasla.Infrastructure.Services;

namespace Wasla.UnitTests.Auth;

/// <summary>
/// Each tenant's share of the forgot-password queue (WAS-298), on the queue itself. The full path, from the page through
/// the background sender, is in <see cref="ForgotPasswordRateLimitTests"/>.
/// </summary>
public sealed class TenantPasswordResetRequestQueueTests
{
    private static readonly Guid Alpha = Guid.NewGuid();
    private static readonly Guid Beta = Guid.NewGuid();

    [Fact]
    public void Defaults_GiveEachTenantAFifthOfTheQueue()
    {
        Assert.Equal(100, TenantPasswordResetRequestQueue.DefaultCapacity);
        Assert.Equal(20, TenantPasswordResetRequestQueue.DefaultTenantShare);
    }

    [Fact]
    public void AFullTenantShare_RefusesThatTenantOnly_AndReadingARequestFreesItsPlace()
    {
        var queue = Queue(capacity: 10, tenantShare: 2);

        Assert.True(queue.TryEnqueue(Request(Alpha)));
        Assert.True(queue.TryEnqueue(Request(Alpha)));
        Assert.False(queue.TryEnqueue(Request(Alpha)));
        Assert.True(queue.TryEnqueue(Request(Beta)));
        Assert.Equal((2, 1, 3), (queue.WaitingFor(Alpha), queue.WaitingFor(Beta), queue.Count));

        // The sender takes Alpha's first request: Alpha has room again.
        Assert.True(queue.TryRead(out var first));
        Assert.Equal(Alpha, first.TenantId);
        Assert.Equal(1, queue.WaitingFor(Alpha));
        Assert.True(queue.TryEnqueue(Request(Alpha)));
        Assert.False(queue.TryEnqueue(Request(Alpha)));
    }

    [Fact]
    public void AFullQueue_StillRefusesEveryTenant_AndARefusedRequestTakesNoPlace()
    {
        var queue = Queue(capacity: 2, tenantShare: 2);
        Assert.True(queue.TryEnqueue(Request(Alpha)));
        Assert.True(queue.TryEnqueue(Request(Beta)));

        Assert.False(queue.TryEnqueue(Request(Beta)));

        Assert.Equal((1, 1), (queue.WaitingFor(Alpha), queue.WaitingFor(Beta)));
    }

    [Fact]
    public void ReadingEveryRequest_LeavesNoTenantCounted()
    {
        var queue = Queue(capacity: 10, tenantShare: 3);
        foreach (var tenant in new[] { Alpha, Beta, Alpha })
            Assert.True(queue.TryEnqueue(Request(tenant)));

        var read = new List<Guid>();
        while (queue.TryRead(out var request))
            read.Add(request.TenantId);

        Assert.Equal([Alpha, Beta, Alpha], read);
        Assert.Equal((0, 0, 0), (queue.WaitingFor(Alpha), queue.WaitingFor(Beta), queue.Count));
    }

    private static TenantPasswordResetRequestQueue Queue(int capacity, int tenantShare) =>
        new(NullLogger<TenantPasswordResetRequestQueue>.Instance, capacity, tenantShare);

    private static TenantPasswordResetRequest Request(Guid tenantId) =>
        new(tenantId, "owner@example.test", token => "https://tenant.example.test/auth/reset-password?token=" + token);
}
