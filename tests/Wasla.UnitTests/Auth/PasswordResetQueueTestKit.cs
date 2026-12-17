using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Auth;
using Wasla.Application.Abstractions.Email;
using Wasla.Infrastructure.Services;

namespace Wasla.UnitTests.Auth;

/// <summary>
/// The forgot-password background path of <see cref="TenantSessionWebHost"/> made observable (WAS-99): a fake email
/// sender the test can hold, and an observer of every request the background sender has handled, so a test waits for
/// work to finish instead of for a fixed time. The real queue, background service and password reset service run.
/// </summary>
internal static class PasswordResetQueueTestKit
{
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Replaces the email sender and observes the reset service; <paramref name="capacity"/> and
    /// <paramref name="tenantShare"/> resize the queue.
    /// </summary>
    public static void Use(
        IServiceCollection services,
        HoldableEmailSender email,
        PasswordResetRequestObserver observer,
        int? capacity = null,
        int? tenantShare = null)
    {
        services.RemoveAll<IEmailSender>();
        services.AddSingleton<IEmailSender>(email);

        services.RemoveAll<ITenantPasswordResetService>();
        services.AddScoped<TenantPasswordResetService>();
        services.AddScoped<ITenantPasswordResetService>(sp =>
            new ObservedPasswordResetService(sp.GetRequiredService<TenantPasswordResetService>(), observer));

        if (capacity is not null || tenantShare is not null)
        {
            services.RemoveAll<TenantPasswordResetRequestQueue>();
            services.AddSingleton(sp => new TenantPasswordResetRequestQueue(
                sp.GetRequiredService<ILogger<TenantPasswordResetRequestQueue>>(),
                capacity ?? TenantPasswordResetRequestQueue.DefaultCapacity,
                tenantShare ?? TenantPasswordResetRequestQueue.DefaultTenantShare));
        }
    }

    private sealed class ObservedPasswordResetService(ITenantPasswordResetService inner, PasswordResetRequestObserver observer)
        : ITenantPasswordResetService
    {
        public async Task<TenantPasswordResetRequestResult> RequestResetAsync(
            Guid tenantId,
            string email,
            TenantPasswordResetUrlFactory resetUrlFactory,
            CancellationToken ct = default)
        {
            var result = await inner.RequestResetAsync(tenantId, email, resetUrlFactory, ct);
            observer.Handled(result.Status);
            return result;
        }

        public Task<TenantPasswordResetResult> ResetPasswordAsync(Guid tenantId, string rawToken, string newPassword, CancellationToken ct = default) =>
            inner.ResetPasswordAsync(tenantId, rawToken, newPassword, ct);
    }
}

/// <summary>The outcomes of the forgot-password requests the background sender has handled, in order.</summary>
internal sealed class PasswordResetRequestObserver
{
    private readonly Channel<TenantPasswordResetRequestStatus> _handled = Channel.CreateUnbounded<TenantPasswordResetRequestStatus>();

    public void Handled(TenantPasswordResetRequestStatus status) => _handled.Writer.TryWrite(status);

    /// <summary>Waits until <paramref name="count"/> more requests have been handled and returns their outcomes.</summary>
    public async Task<IReadOnlyList<TenantPasswordResetRequestStatus>> NextAsync(int count)
    {
        var outcomes = new List<TenantPasswordResetRequestStatus>();
        while (outcomes.Count < count)
        {
            outcomes.Add(await _handled.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(PasswordResetQueueTestKit.Deadline, TestContext.Current.CancellationToken));
        }

        return outcomes;
    }
}

/// <summary>
/// An <see cref="IEmailSender"/> the test can hold: while held, every send waits (or ends when its token is cancelled).
/// <see cref="FailFor"/> makes the sends to one address fail as an SMTP error would.
/// </summary>
internal sealed class HoldableEmailSender : IEmailSender
{
    private readonly ConcurrentQueue<EmailMessage> _sent = new();
    private readonly Channel<string> _started = Channel.CreateUnbounded<string>();
    private volatile TaskCompletionSource _gate = Open();

    public string? FailFor { get; set; }

    public IReadOnlyList<EmailMessage> Sent => _sent.ToArray();

    public void Hold() => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Release() => _gate.TrySetResult();

    /// <summary>Waits until the next send has started and returns its recipient.</summary>
    public async Task<string> NextStartedAsync() =>
        await _started.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(PasswordResetQueueTestKit.Deadline, TestContext.Current.CancellationToken);

    public async Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        _started.Writer.TryWrite(message.ToEmail);
        await _gate.Task.WaitAsync(ct);
        if (string.Equals(message.ToEmail, FailFor, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Simulated SMTP failure (test).");
        _sent.Enqueue(message);
    }

    private static TaskCompletionSource Open()
    {
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        open.SetResult();
        return open;
    }
}
