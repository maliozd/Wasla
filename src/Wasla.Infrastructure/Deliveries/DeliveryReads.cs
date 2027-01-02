using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Deliveries;

/// <summary>
/// Runs a read of the delivery screens. Such a statement reads orders, couriers and deliveries together, against the order
/// in which the steps lock them. In a database without row versioning the two can deadlock. The read then always gives way,
/// never the step, which may already have told a platform, and is read again.
/// </summary>
internal static class DeliveryReads
{
    private const int DeadlockVictim = 1205;
    private const int MaxAttempts = 4;

    public static async Task<T> RunAsync<T>(
        ITenantDbContextFactory dbFactory, Guid tenantId, Func<TenantDbContext, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var db = await dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
            try
            {
                if (db.Database.IsSqlServer())
                {
                    // For this session only: the pool resets it before the connection is used again.
                    await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
                    await db.Database.ExecuteSqlRawAsync("SET DEADLOCK_PRIORITY LOW;", ct).ConfigureAwait(false);
                }

                return await read(db, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < MaxAttempts && (ex as SqlException ?? ex.InnerException as SqlException)?.Number == DeadlockVictim)
            {
            }
        }
    }
}
