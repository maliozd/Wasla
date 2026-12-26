using Microsoft.EntityFrameworkCore;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.Sync;

/// <summary>
/// Gives a new order the restaurant's next own number (WAS-358). Runs in the transaction that stores the order, so a
/// refused or failed insert gives the number back with its rollback.
/// </summary>
/// <remarks>
/// Every assignment first writes the counting-on row of <see cref="OrderNumberCounter"/> and so holds its row lock until
/// the order is committed: assignments of one restaurant run one after another, whichever process makes them (Worker,
/// webhook receivers), always take their locks in the same order and never read a number another one is about to give.
/// </remarks>
internal static class OrderNumberAssigner
{
    public static async Task AssignAsync(TenantDbContext db, Order order, TimeProvider time, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("An order number is given in the transaction that stores the order.");

        await RaiseCountingOnAsync(db, atLeast: 0, ct).ConfigureAwait(false);

        // Read after the lock was granted: the day is the one in which the order is stored.
        var now = time.GetUtcNow().UtcDateTime;
        var choice = await db.TenantOperationalSettings
            .AsNoTracking()
            .Where(s => s.Id == TenantOperationalModes.SettingsId)
            .Select(s => new OrderNumberingChoice(s.OrderNumbering, s.OrderNumberingUntilChange, s.OrderNumberingChangesAtUtc))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false) ?? OrderNumberingChoice.Default;

        var sequence = OrderNumbering.SequenceAt(choice.ModeAt(now), now);
        var number = await NextAsync(db, sequence, ct).ConfigureAwait(false);
        if (sequence != OrderNumbering.CountingOnSequence)
            await RaiseCountingOnAsync(db, atLeast: number, ct).ConfigureAwait(false);

        order.WaslaOrderNumber = number;
        order.WaslaOrderNumberSequence = sequence;
    }

    /// <summary>
    /// Keeps the counting-on row at the highest number ever given, so counting on continues above the daily numbers.
    /// Writes the row even when nothing changes: the write is what takes the lock.
    /// </summary>
    private static Task RaiseCountingOnAsync(TenantDbContext db, int atLeast, CancellationToken ct) =>
        db.OrderNumberCounters
            .Where(c => c.Sequence == OrderNumbering.CountingOnSequence)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.LastNumber, c => c.LastNumber < atLeast ? atLeast : c.LastNumber), ct);

    private static async Task<int> NextAsync(TenantDbContext db, int sequence, CancellationToken ct)
    {
        var row = db.OrderNumberCounters.Where(c => c.Sequence == sequence);
        var updated = await row
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.LastNumber, c => c.LastNumber + 1), ct)
            .ConfigureAwait(false);
        if (updated > 0)
            return await row.Select(c => c.LastNumber).SingleAsync(ct).ConfigureAwait(false);

        // The first order of a numbering day. Not through the change tracker: a rolled-back row must not stay tracked.
        await db.Database
            .ExecuteSqlAsync($"INSERT INTO OrderNumberCounters (Sequence, LastNumber) VALUES ({sequence}, 1)", ct)
            .ConfigureAwait(false);
        return 1;
    }
}
