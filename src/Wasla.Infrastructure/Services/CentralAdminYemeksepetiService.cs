using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Admin;
using Wasla.Application.PlatformConnections.Yemeksepeti;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// The operator's Yemeksepeti setups and unknown-Remote-ID orders (WAS-328), all in CentralDb. Each step is one conditional
/// update on the states <see cref="YemeksepetiLinkRules"/> allows it from, so two operators acting at once, or an
/// operator and the restaurant, never both succeed from the same state; the loser is told the setup moved on.
/// </summary>
public sealed class CentralAdminYemeksepetiService(
    CentralDbContext central,
    TimeProvider time,
    ILogger<CentralAdminYemeksepetiService> logger) : ICentralAdminYemeksepetiService
{
    /// <summary>The most setups the list shows.</summary>
    public const int MaxListed = 500;

    public async Task<IReadOnlyList<AdminYemeksepetiSetupRow>> ListAsync(CancellationToken ct)
    {
        var rows = await Rows(central.YemeksepetiRestaurantLinks.AsNoTracking()
                .Where(l => l.RetiredAtUtc == null)
                .OrderByDescending(l => l.RequestedAtUtc)
                .Take(MaxListed))
            .ToListAsync(ct);
        return rows
            .Select(AsUtc)
            .OrderBy(r => AttentionRank(r.Status))
            .ThenByDescending(r => r.RequestedAtUtc)
            .ToList();
    }

    public async Task<AdminYemeksepetiSetupRow?> GetAsync(Guid setupId, CancellationToken ct)
    {
        var row = await Rows(central.YemeksepetiRestaurantLinks.AsNoTracking().Where(l => l.Id == setupId))
            .SingleOrDefaultAsync(ct);
        return row is null ? null : AsUtc(row);
    }

    public Task<AdminYemeksepetiActionResult> MarkSentAsync(Guid setupId, CancellationToken ct)
    {
        var now = Now();
        return ApplyAsync(
            setupId,
            // YemeksepetiLinkRules.MarkSentFrom
            l => l.Status == YemeksepetiLinkStatus.Requested
                 || l.Status == YemeksepetiLinkStatus.SentToProvider
                 || l.Status == YemeksepetiLinkStatus.Problem,
            s => s
                .SetProperty(l => l.Status, YemeksepetiLinkStatus.SentToProvider)
                .SetProperty(l => l.SentAtUtc, now)
                .SetProperty(l => l.MappedAtUtc, (DateTime?)null)
                .SetProperty(l => l.Problem, (YemeksepetiLinkProblem?)null)
                .SetProperty(l => l.ProblemAtUtc, (DateTime?)null)
                .SetProperty(l => l.UpdatedAtUtc, now),
            "sent",
            ct);
    }

    public Task<AdminYemeksepetiActionResult> MarkMappedAsync(Guid setupId, CancellationToken ct)
    {
        var now = Now();
        return ApplyAsync(
            setupId,
            // YemeksepetiLinkRules.MarkMappedFrom
            l => l.Status == YemeksepetiLinkStatus.Requested || l.Status == YemeksepetiLinkStatus.SentToProvider,
            s => s
                .SetProperty(l => l.Status, YemeksepetiLinkStatus.AwaitingFirstOrder)
                .SetProperty(l => l.SentAtUtc, l => l.SentAtUtc ?? now)
                .SetProperty(l => l.MappedAtUtc, now)
                .SetProperty(l => l.UpdatedAtUtc, now),
            "mapped",
            ct);
    }

    public async Task<AdminYemeksepetiActionResult> ReportProblemAsync(Guid setupId, CancellationToken ct)
    {
        var now = Now();

        // The problem depends on the step, so each step is its own conditional update.
        var beforeMapping = await ApplyAsync(
            setupId,
            l => l.Status == YemeksepetiLinkStatus.Requested || l.Status == YemeksepetiLinkStatus.SentToProvider,
            s => s
                .SetProperty(l => l.Status, YemeksepetiLinkStatus.Problem)
                .SetProperty(l => l.Problem, YemeksepetiLinkProblem.RestaurantNotFound)
                .SetProperty(l => l.ProblemAtUtc, now)
                .SetProperty(l => l.UpdatedAtUtc, now),
            "problem-before-mapping",
            ct);
        if (beforeMapping != AdminYemeksepetiActionResult.NotAllowed)
            return beforeMapping;

        return await ApplyAsync(
            setupId,
            l => l.Status == YemeksepetiLinkStatus.AwaitingFirstOrder,
            s => s
                .SetProperty(l => l.Status, YemeksepetiLinkStatus.Problem)
                .SetProperty(l => l.Problem, YemeksepetiLinkProblem.FirstOrderNotRouted)
                .SetProperty(l => l.ProblemAtUtc, now)
                .SetProperty(l => l.UpdatedAtUtc, now),
            "problem-after-mapping",
            ct);
    }

    public async Task<IReadOnlyList<AdminYemeksepetiUnroutedOrderRow>> ListUnroutedOrdersAsync(int max, CancellationToken ct)
    {
        var take = Math.Clamp(max, 1, 500);
        var orders = await central.YemeksepetiUnroutedOrders.AsNoTracking()
            .OrderByDescending(o => o.LastReceivedAtUtc)
            .Take(take)
            .ToListAsync(ct);

        var codes = orders.Select(o => o.VendorCode).Where(c => !string.IsNullOrEmpty(c)).Distinct().ToList();
        var names = codes.Count == 0
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : (await (from link in central.YemeksepetiRestaurantLinks.AsNoTracking()
                      join tenant in central.Tenants.AsNoTracking() on link.TenantId equals tenant.Id
                      where link.RetiredAtUtc == null && codes.Contains(link.VendorCode)
                      select new { link.VendorCode, tenant.Name })
                    .ToListAsync(ct))
                .GroupBy(x => x.VendorCode, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => string.Join(", ", g.Select(x => x.Name).Distinct()), StringComparer.OrdinalIgnoreCase);

        return orders
            .Select(o => new AdminYemeksepetiUnroutedOrderRow(
                o.RemoteId,
                o.ExternalOrderId,
                o.OrderCode,
                o.VendorCode,
                o.IsTest,
                DateTime.SpecifyKind(o.FirstReceivedAtUtc, DateTimeKind.Utc),
                DateTime.SpecifyKind(o.LastReceivedAtUtc, DateTimeKind.Utc),
                o.Attempts,
                o.VendorCode is { Length: > 0 } code && names.TryGetValue(code, out var name) ? name : null))
            .ToList();
    }

    private async Task<AdminYemeksepetiActionResult> ApplyAsync(
        Guid setupId,
        Expression<Func<YemeksepetiRestaurantLink, bool>> allowedFrom,
        Expression<Func<SetPropertyCalls<YemeksepetiRestaurantLink>, SetPropertyCalls<YemeksepetiRestaurantLink>>> update,
        string step,
        CancellationToken ct)
    {
        var changed = await central.YemeksepetiRestaurantLinks
            .Where(l => l.Id == setupId && l.RetiredAtUtc == null)
            .Where(allowedFrom)
            .ExecuteUpdateAsync(update, ct);
        if (changed > 0)
        {
            logger.LogInformation("Yemeksepeti setup step recorded by an operator. SetupId={SetupId} Step={Step}", setupId, step);
            return AdminYemeksepetiActionResult.Done;
        }

        var exists = await central.YemeksepetiRestaurantLinks.AnyAsync(l => l.Id == setupId && l.RetiredAtUtc == null, ct);
        return exists ? AdminYemeksepetiActionResult.NotAllowed : AdminYemeksepetiActionResult.NotFound;
    }

    private IQueryable<AdminYemeksepetiSetupRow> Rows(IQueryable<YemeksepetiRestaurantLink> links) =>
        from link in links
        join tenant in central.Tenants.AsNoTracking() on link.TenantId equals tenant.Id into owners
        from tenant in owners.DefaultIfEmpty()
        select new AdminYemeksepetiSetupRow(
            link.Id,
            link.TenantId,
            tenant != null ? tenant.Name : string.Empty,
            tenant != null ? tenant.Slug : string.Empty,
            link.RemoteId,
            link.VendorCode,
            link.CountryCode,
            link.RestaurantReference,
            link.Status,
            link.Problem,
            link.RequestedAtUtc,
            link.SentAtUtc,
            link.MappedAtUtc,
            link.FirstOrderAtUtc,
            link.ProblemAtUtc,
            link.RetiredAtUtc);

    /// <summary>The setups an operator must act on first: a new request, a problem, then those waiting on others.</summary>
    private static int AttentionRank(YemeksepetiLinkStatus status) => status switch
    {
        YemeksepetiLinkStatus.Requested => 0,
        YemeksepetiLinkStatus.Problem => 1,
        YemeksepetiLinkStatus.SentToProvider => 2,
        YemeksepetiLinkStatus.AwaitingFirstOrder => 3,
        _ => 4
    };

    private DateTime Now() => time.GetUtcNow().UtcDateTime;

    private static AdminYemeksepetiSetupRow AsUtc(AdminYemeksepetiSetupRow row) => row with
    {
        RequestedAtUtc = DateTime.SpecifyKind(row.RequestedAtUtc, DateTimeKind.Utc),
        SentAtUtc = Utc(row.SentAtUtc),
        MappedAtUtc = Utc(row.MappedAtUtc),
        FirstOrderAtUtc = Utc(row.FirstOrderAtUtc),
        ProblemAtUtc = Utc(row.ProblemAtUtc),
        RetiredAtUtc = Utc(row.RetiredAtUtc)
    };

    private static DateTime? Utc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;
}
