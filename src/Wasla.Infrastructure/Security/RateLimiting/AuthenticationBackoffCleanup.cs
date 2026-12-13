using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.Security.RateLimiting;

/// <summary>
/// Deletes the account backoff records that have expired (WAS-99): failure counts one failure memory after their last
/// failure, once no check of them is still running, and known networks one lifetime after their last sign-in. Reads already ignore expired rows, so correctness never
/// waits for this; it only returns their space.
/// </summary>
/// <remarks>
/// Each batch is its own short transaction under the table's insert lock, the lock a check holds while it adds or
/// rewrites an expired row, so cleanup never deletes a row such a check is writing and the two never wait in a cycle.
/// A row is deleted only after <see cref="Grace"/> more, so a process whose clock runs slightly behind still sees its
/// live rows. Set-based and idempotent, so several Web instances may run it. Logs counts only.
/// </remarks>
public sealed class AuthenticationBackoffCleanup
{
    public const int BatchSize = 500;

    /// <summary>How long past its expiry a row is kept, against clock differences between processes.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a batch waits for its table's insert lock. Cleanup runs in the background, so it may wait longer than a
    /// login would; a run that still does not get the lock ends early, and the next run goes on.
    /// </summary>
    public static readonly TimeSpan InsertLockWait = TimeSpan.FromSeconds(10);

    private readonly CentralDbContext _central;
    private readonly TimeProvider _time;
    private readonly ILogger<AuthenticationBackoffCleanup> _logger;

    public AuthenticationBackoffCleanup(CentralDbContext central, TimeProvider time, ILogger<AuthenticationBackoffCleanup> logger)
    {
        _central = central;
        _time = time;
        _logger = logger;
    }

    public sealed record Result(int Failures, int KnownNetworks);

    public async Task<Result> RunOnceAsync(CancellationToken ct)
    {
        var cutoff = _time.GetUtcNow().UtcDateTime - Grace;
        var failures = await DeleteAsync(
            CentralDbAccountAuthenticationBackoff.FailureRecordsLock,
            db => db.AuthenticationFailureCounters.Where(c => c.ExpiresAtUtc <= cutoff && (c.PendingExpiresAtUtc == null || c.PendingExpiresAtUtc <= cutoff)),
            ct);
        var knownNetworks = await DeleteAsync(
            CentralDbAccountAuthenticationBackoff.KnownNetworkRecordsLock,
            db => db.AuthenticationKnownNetworks.Where(n => n.ExpiresAtUtc <= cutoff),
            ct);

        if (failures + knownNetworks > 0)
        {
            _logger.LogInformation(
                "Authentication backoff cleanup deleted expired records. Failures={Failures} KnownNetworks={KnownNetworks}",
                failures,
                knownNetworks);
        }

        return new Result(failures, knownNetworks);
    }

    private async Task<int> DeleteAsync<T>(string insertLock, Func<CentralDbContext, IQueryable<T>> expired, CancellationToken ct)
    {
        var total = 0;
        while (true)
        {
            await using var transaction = await _central.Database.BeginTransactionAsync(ct);
            if (!await CentralTransactionLock.TryAcquireAsync(_central, insertLock, InsertLockWait, ct))
                return total;

            var deleted = await expired(_central).Take(BatchSize).ExecuteDeleteAsync(ct);
            await transaction.CommitAsync(ct);
            total += deleted;
            if (deleted < BatchSize)
                return total;
        }
    }
}

/// <summary>Runs <see cref="AuthenticationBackoffCleanup"/> every <c>AuthenticationBackoff:CleanupInterval</c>, the first time one interval after start.</summary>
public sealed class AuthenticationBackoffCleanupService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly AccountAuthenticationBackoffOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<AuthenticationBackoffCleanupService> _logger;

    public AuthenticationBackoffCleanupService(
        IServiceScopeFactory scopes,
        IOptions<AccountAuthenticationBackoffOptions> options,
        TimeProvider time,
        ILogger<AuthenticationBackoffCleanupService> logger)
    {
        _scopes = scopes;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_options.CleanupInterval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await using var scope = _scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<AuthenticationBackoffCleanup>().RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The next tick tries again; a failed run deletes nothing that is still live.
                    _logger.LogWarning("Authentication backoff cleanup failed. ExceptionType={ExceptionType}", ex.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
