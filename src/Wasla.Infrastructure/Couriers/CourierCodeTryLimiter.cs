using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Domain.Entities.Central;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.Couriers;

/// <summary>
/// The limit on wrong typed courier codes (WAS-381), counted in CentralDb so every process shares it. A try is counted
/// before its code is looked up and given back when the code was right, so tries sent at the same moment cannot pass the
/// limit together.
/// </summary>
internal sealed class CourierCodeTryLimiter(CentralDbContext central, CourierCodes codes, TimeProvider time)
{
    /// <summary>Null when the try may run; otherwise how long to wait.</summary>
    public async Task<TimeSpan?> TakeAsync(string clientNetwork, CancellationToken ct)
    {
        // The network first: one that is over its own limit must not use up everybody's.
        var network = codes.TriesKey(clientNetwork);
        if (await TakeAsync(network, CourierLimits.TriesPerNetwork, ct).ConfigureAwait(false) is { } networkWait)
            return networkWait;

        if (await TakeAsync(codes.TriesKey(null), CourierLimits.TriesOfAllNetworks, ct).ConfigureAwait(false) is not { } wait)
            return null;

        await GiveBackAsync(network).ConfigureAwait(false);
        return wait;
    }

    /// <summary>The code was right. Also deletes the counters whose window has ended.</summary>
    public async Task GiveBackAsync(string clientNetwork)
    {
        await GiveBackAsync(codes.TriesKey(clientNetwork)).ConfigureAwait(false);
        await GiveBackAsync(codes.TriesKey(null)).ConfigureAwait(false);

        var nowUtc = time.GetUtcNow().UtcDateTime;
        await central.CourierCodeTries
            .Where(t => t.EndsAtUtc <= nowUtc)
            .ExecuteDeleteAsync(CancellationToken.None)
            .ConfigureAwait(false);
    }

    private async Task<TimeSpan?> TakeAsync(byte[] key, int limit, CancellationToken ct)
    {
        while (true)
        {
            var nowUtc = time.GetUtcNow().UtcDateTime;
            var endsAtUtc = nowUtc + CourierLimits.TriesWindow;

            // One statement decides, so of simultaneous tries only as many pass as the limit has left.
            var counted = await central.CourierCodeTries
                .Where(t => t.KeyHash == key && (t.EndsAtUtc <= nowUtc || t.Count < limit))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.Count, t => t.EndsAtUtc <= nowUtc ? 1 : t.Count + 1)
                    .SetProperty(t => t.EndsAtUtc, t => t.EndsAtUtc <= nowUtc ? endsAtUtc : t.EndsAtUtc), ct)
                .ConfigureAwait(false);
            if (counted > 0)
                return null;

            var counter = await central.CourierCodeTries.AsNoTracking()
                .FirstOrDefaultAsync(t => t.KeyHash == key, ct)
                .ConfigureAwait(false);
            if (counter is not null)
            {
                // Read after the write above: the counter may have been made, given back or ended in between. Only one that
                // is full now refuses the try; otherwise it is counted again.
                if (counter.Count >= limit && counter.EndsAtUtc > nowUtc)
                    return counter.EndsAtUtc - nowUtc;
                continue;
            }

            var first = central.CourierCodeTries.Add(new CourierCodeTries { KeyHash = key, Count = 1, EndsAtUtc = endsAtUtc });
            try
            {
                await central.SaveChangesAsync(ct).ConfigureAwait(false);
                return null;
            }
            catch (DbUpdateException ex) when (BillingSubscriptionStore.IsUniqueViolation(ex))
            {
                // Another try made the counter first: count on it instead.
            }
            finally
            {
                first.State = EntityState.Detached;
            }
        }
    }

    private Task GiveBackAsync(byte[] key) =>
        central.CourierCodeTries
            .Where(t => t.KeyHash == key && t.Count > 0)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Count, t => t.Count - 1), CancellationToken.None);
}
