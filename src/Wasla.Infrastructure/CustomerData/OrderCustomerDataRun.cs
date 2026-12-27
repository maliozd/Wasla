using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Tenant;

namespace Wasla.Infrastructure.CustomerData;

/// <summary>One restaurant's part of a run. <typeparamref name="T"/> is null when its database could not be handled.</summary>
/// <param name="Problem">Why the restaurant was not handled or not finished, without any stored text; null when all went well.</param>
public sealed record OrderCustomerDataTenant<T>(Guid TenantId, string Slug, bool IsActive, T? Result, string? Problem)
    where T : class;

/// <summary>
/// Counts or removes the due customer data of every restaurant on Wasla Orders, one after another (WAS-369). An inactive
/// restaurant is included, because its orders hold the same data (owner's decision of 2026-12-27). A restaurant that is
/// assigned to another product is left alone, like everywhere in Orders. One restaurant's failure is reported and never
/// stops the others.
/// </summary>
public sealed class OrderCustomerDataRun(
    CentralDbContext central,
    ITenantDbContextFactory tenants,
    TimeProvider time,
    ILogger<OrderCustomerDataRun> logger)
{
    internal const string NotMigrated = "its database misses a column or table of this version (migrate-tenant)";

    /// <summary>The rest between two batches of orders.</summary>
    internal TimeSpan Pause { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Reads only.</summary>
    public Task<IReadOnlyList<OrderCustomerDataTenant<OrderCustomerDataDue>>> CountAsync(CancellationToken ct) =>
        ForEachTenantAsync(
            (tenant, db, nowUtc) => OrderCustomerDataRemover.CountAsync(db, nowUtc, ct),
            _ => null,
            () => true,
            ct);

    /// <param name="budget">No new order is started after this much time; what is left stays due for the next run.</param>
    public async Task<IReadOnlyList<OrderCustomerDataTenant<OrderCustomerDataRemoved>>> RemoveAsync(TimeSpan budget, CancellationToken ct)
    {
        var stopAt = time.GetUtcNow() + budget;
        bool MayContinue() => time.GetUtcNow() < stopAt;

        var results = await ForEachTenantAsync(
                (tenant, db, nowUtc) => OrderCustomerDataRemover.RemoveDueAsync(db, nowUtc, MayContinue, Pause, logger, ct),
                removed => removed switch
                {
                    { Failed: > 0 } => $"{removed.Failed} order(s) failed",
                    { Finished: false } => "stopped at the end of the run's time",
                    _ => null
                },
                MayContinue,
                ct)
            .ConfigureAwait(false);

        foreach (var tenant in results)
        {
            if (tenant.Result is { } removed && (removed.Orders > 0 || removed.Notices > 0))
            {
                logger.LogInformation(
                    "Order customer data removed. TenantId={TenantId} Orders={Orders} Receipts={Receipts} Notices={Notices} Finished={Finished}",
                    tenant.TenantId,
                    removed.Orders,
                    removed.Receipts,
                    removed.Notices,
                    removed.Finished);
            }
        }

        return results;
    }

    private async Task<IReadOnlyList<OrderCustomerDataTenant<T>>> ForEachTenantAsync<T>(
        Func<Guid, TenantDbContext, DateTime, Task<T>> handleAsync,
        Func<T, string?> problemOf,
        Func<bool> mayContinue,
        CancellationToken ct)
        where T : class
    {
        // One instant for the whole run, so what is due does not drift while it runs.
        var nowUtc = time.GetUtcNow().UtcDateTime;
        var list = await central.Tenants.AsNoTracking()
            .OrdersTenants()
            .OrderBy(t => t.Slug)
            .Select(t => new { t.Id, t.Slug, t.IsActive })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var results = new List<OrderCustomerDataTenant<T>>(list.Count);
        foreach (var tenant in list)
        {
            ct.ThrowIfCancellationRequested();
            if (!mayContinue())
                break;

            try
            {
                // A run can take a while: the assignment is read again right before the restaurant's database is opened.
                if (!await central.Tenants.AsNoTracking().OrdersTenants().AnyAsync(t => t.Id == tenant.Id, ct).ConfigureAwait(false))
                    continue;

                await using var db = await tenants.CreateAsync(tenant.Id, ct).ConfigureAwait(false);
                var result = await handleAsync(tenant.Id, db, nowUtc).ConfigureAwait(false);
                results.Add(new OrderCustomerDataTenant<T>(tenant.Id, tenant.Slug, tenant.IsActive, result, problemOf(result)));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var number = OrderCustomerDataRemover.SqlErrorNumber(ex);
                // 207: invalid column name, 208: invalid object name.
                var problem = number is 207 or 208
                    ? NotMigrated
                    : ex.GetType().Name + (number is null ? string.Empty : $" (SQL Server error {number})");
                logger.LogError(
                    "Order customer data was not handled for a tenant; the others go on. TenantId={TenantId} ExceptionType={ExceptionType} SqlErrorNumber={SqlErrorNumber}",
                    tenant.Id,
                    ex.GetType().Name,
                    number);
                results.Add(new OrderCustomerDataTenant<T>(tenant.Id, tenant.Slug, tenant.IsActive, null, problem));
            }
        }

        return results;
    }
}
