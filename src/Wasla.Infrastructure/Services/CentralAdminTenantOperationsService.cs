using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Abstractions.Plans;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Admin;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using CentralTenant = Wasla.Domain.Entities.Central.Tenant;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// CentralDb-only reads for the Admin Tenant Operations Center. Nothing here opens a tenant database: the overview
/// runs a fixed number of aggregate queries and a list page runs at most four, whatever the page size or tenant count.
/// Every query projects the columns it shows, so encrypted connection strings, token hashes and password hashes are
/// never read into memory.
/// </summary>
public sealed class CentralAdminTenantOperationsService : ICentralAdminTenantOperationsService
{
    private const int RecentTenantCount = 5;

    /// <summary>The query tags of the tenant detail's two device statements, to find them in the server's query statistics.</summary>
    internal const string DeviceCountsTag = "Central Admin tenant detail: Print Bridge device counts";
    internal const string DevicePageTag = "Central Admin tenant detail: Print Bridge device page";

    private readonly CentralDbContext _db;
    private readonly TimeProvider _time;

    public CentralAdminTenantOperationsService(CentralDbContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public async Task<TenantOperationsOverview> GetOverviewAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;

        var tenantCountRows = await _db.Tenants
            .AsNoTracking()
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Count(),
                Active = g.Count(t => t.IsActive),
                MigrationFailed = g.Count(t => t.LastMigrationResult != null
                    && t.LastMigrationResult.StartsWith(TenantMigrationRecords.FailedPrefix)),
                OldestMigrationFailure = g.Min(t => t.LastMigrationResult != null
                    && t.LastMigrationResult.StartsWith(TenantMigrationRecords.FailedPrefix)
                        ? t.LastMigrationAt
                        : null),
                MigrationNotRecorded = g.Count(t => t.LastMigrationResult == null || t.LastMigrationResult == "")
            })
            // A constant-key group returns at most one row; ToList avoids an unordered-row-limit (TOP 1) query.
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var tenantCounts = tenantCountRows.SingleOrDefault();

        var registrationGroups = await _db.PendingRegistrations
            .AsNoTracking()
            .GroupBy(r => r.Status)
            .Select(g => new { Status = g.Key, Count = g.Count(), OldestPayment = g.Min(r => r.PaymentSucceededAtUtc) })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var onlineSince = now - PrintBridgeConnectionStatusCalculator.ConnectedThreshold;
        var staleSince = now - PrintBridgeConnectionStatusCalculator.RecentlySeenThreshold;
        var deviceRows = await _db.PrintBridgeDevices
            .AsNoTracking()
            .Where(d => d.RemovedAtUtc == null)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Disabled = g.Count(d => !d.IsActive),
                NeverConnected = g.Count(d => d.IsActive && d.LastSeenAt == null),
                Online = g.Count(d => d.IsActive && d.LastSeenAt >= onlineSince),
                Stale = g.Count(d => d.IsActive && d.LastSeenAt < onlineSince && d.LastSeenAt >= staleSince),
                Offline = g.Count(d => d.IsActive && d.LastSeenAt < staleSince)
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var devices = deviceRows.SingleOrDefault();

        var recent = await _db.Tenants
            .AsNoTracking()
            .OrderByDescending(t => t.CreatedAt)
            .ThenBy(t => t.Slug)
            .Take(RecentTenantCount)
            .Select(t => new RecentTenantItem(t.Id, t.Name, t.Slug, t.IsActive, t.CreatedAt))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        int Registrations(params PendingRegistrationStatus[] statuses) =>
            registrationGroups.Where(g => statuses.Contains(g.Status)).Sum(g => g.Count);

        var total = tenantCounts?.Total ?? 0;
        var active = tenantCounts?.Active ?? 0;

        return new TenantOperationsOverview(
            new TenantRegistryCounts(
                total,
                active,
                total - active,
                tenantCounts?.MigrationFailed ?? 0,
                tenantCounts?.OldestMigrationFailure,
                tenantCounts?.MigrationNotRecorded ?? 0),
            new RegistrationPipelineCounts(
                Registrations(PendingRegistrationStatus.AwaitingPayment),
                Registrations(PendingRegistrationStatus.PaymentSucceeded),
                registrationGroups.FirstOrDefault(g => g.Status == PendingRegistrationStatus.PaymentSucceeded)?.OldestPayment,
                Registrations(PendingRegistrationStatus.PaymentFailed),
                Registrations(PendingRegistrationStatus.Expired, PendingRegistrationStatus.Cancelled),
                Registrations(PendingRegistrationStatus.Provisioned)),
            new PrintBridgeFleetCounts(
                devices?.Online ?? 0,
                devices?.Stale ?? 0,
                devices?.Offline ?? 0,
                devices?.NeverConnected ?? 0,
                devices?.Disabled ?? 0),
            recent,
            now);
    }

    public async Task<TenantListPage> GetTenantListAsync(TenantListQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var now = _time.GetUtcNow().UtcDateTime;

        var rows =
            from tenant in _db.Tenants.AsNoTracking()
            join membership in _db.TenantMemberships.AsNoTracking() on tenant.Id equals membership.TenantId into memberships
            from membership in memberships.DefaultIfEmpty()
            select new TenantRow
            {
                Tenant = tenant,
                MembershipStatus = membership != null ? (MembershipStatus?)membership.Status : null
            };

        rows = ApplyFilters(rows, query);

        var totalCount = await rows.CountAsync(ct).ConfigureAwait(false);
        var totalPages = totalCount == 0 ? 1 : (int)Math.Ceiling(totalCount / (double)query.PageSize);
        var applied = query with { Page = Math.Min(query.Page, totalPages) };

        var pageRows = await ApplySort(rows, applied)
            .Skip((applied.Page - 1) * applied.PageSize)
            .Take(applied.PageSize)
            .Select(row => new
            {
                row.Tenant.Id,
                row.Tenant.Name,
                row.Tenant.Slug,
                row.Tenant.PrimaryDomain,
                row.Tenant.IsActive,
                row.Tenant.Product,
                row.Tenant.Package,
                row.MembershipStatus,
                MigrationSucceeded = row.Tenant.LastMigrationResult == TenantMigrationRecords.SuccessValue,
                MigrationFailed = row.Tenant.LastMigrationResult != null
                    && row.Tenant.LastMigrationResult.StartsWith(TenantMigrationRecords.FailedPrefix),
                MigrationRecorded = row.Tenant.LastMigrationResult != null && row.Tenant.LastMigrationResult != "",
                row.Tenant.CreatedAt,
                row.Tenant.UpdatedAt
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var deviceCounts = new Dictionary<Guid, (int Active, int Online)>();
        if (pageRows.Count > 0)
        {
            var ids = pageRows.Select(row => row.Id).ToList();
            var onlineSince = now - PrintBridgeConnectionStatusCalculator.ConnectedThreshold;
            // The ids from an index, then the rows by key (WAS-205): see PrintBridgeDeviceRowReads.
            var deviceIds = await PrintBridgeDeviceRowReads.ManageableIdsAsync(_db, ids, ct).ConfigureAwait(false);
            var deviceRows = deviceIds.Count == 0
                ? []
                : await PrintBridgeDeviceRowReads.ByIds(_db, deviceIds)
                    .AsNoTracking()
                    .Select(d => new { d.TenantId, d.RemovedAtUtc, d.IsActive, d.LastSeenAt })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
            var pageTenants = ids.ToHashSet();
            foreach (var group in deviceRows
                         .Where(d => pageTenants.Contains(d.TenantId) && d.RemovedAtUtc is null && d.IsActive)
                         .GroupBy(d => d.TenantId))
                deviceCounts[group.Key] = (group.Count(), group.Count(d => d.LastSeenAt >= onlineSince));
        }

        var items = pageRows
            .Select(row =>
            {
                deviceCounts.TryGetValue(row.Id, out var devices);
                return new TenantListItem(
                    row.Id,
                    row.Name,
                    row.Slug,
                    row.PrimaryDomain,
                    row.IsActive,
                    row.Product,
                    row.Package,
                    row.MembershipStatus,
                    ToMigrationRecord(row.MigrationRecorded, row.MigrationSucceeded, row.MigrationFailed),
                    row.CreatedAt,
                    row.UpdatedAt,
                    devices.Active,
                    devices.Online);
            })
            .ToList();

        var registryIsEmpty = totalCount == 0
            && (!query.HasFilters || !await _db.Tenants.AsNoTracking().AnyAsync(ct).ConfigureAwait(false));

        return new TenantListPage(applied, items, totalCount, registryIsEmpty);
    }

    public async Task<TenantOperationsDetail?> GetTenantDetailAsync(Guid tenantId, int devicePage, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;

        var tenant = await _db.Tenants
            .AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => new
            {
                t.Id,
                t.Name,
                t.Slug,
                t.PrimaryDomain,
                t.DatabaseName,
                t.IsActive,
                t.Product,
                t.Package,
                t.CourierPackage,
                t.HasOwnChannel,
                t.CreatedAt,
                t.UpdatedAt,
                t.LastMigrationAt,
                // Only whether connection details exist; the encrypted value itself never leaves the database.
                DatabaseConfigured = t.EncryptedConnectionString != null && t.EncryptedConnectionString != "",
                MigrationSucceeded = t.LastMigrationResult == TenantMigrationRecords.SuccessValue,
                MigrationFailed = t.LastMigrationResult != null
                    && t.LastMigrationResult.StartsWith(TenantMigrationRecords.FailedPrefix),
                MigrationRecorded = t.LastMigrationResult != null && t.LastMigrationResult != ""
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (tenant is null)
            return null;

        var membership = await _db.TenantMemberships
            .AsNoTracking()
            .Where(m => m.TenantId == tenant.Id)
            .Select(m => new TenantMembershipSummary(
                m.PlanCode,
                m.Status,
                m.BillingPeriod,
                m.StartedAt,
                m.TrialEndsAt,
                m.CurrentPeriodEndsAt))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var packageChange = await _db.TenantPackageChanges
            .AsNoTracking()
            .Where(c => c.TenantId == tenant.Id)
            .OrderByDescending(c => c.Id)
            .Select(c => new TenantPackageChangeSummary(c.Before, c.After, c.ChangedAtUtc))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var registration = await _db.PendingRegistrations
            .AsNoTracking()
            .Where(r => r.TenantId == tenant.Id)
            .OrderByDescending(r => r.ProvisionedAtUtc)
            .ThenByDescending(r => r.CreatedAtUtc)
            .Select(r => new TenantRegistrationSummary(
                r.Id,
                r.Status,
                r.CreatedAtUtc,
                r.PaymentSucceededAtUtc,
                r.PaymentFailedAtUtc,
                r.ProvisionedAtUtc))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var (devicePageResult, deviceCounts) = await ReadPrintBridgeDevicesAsync(tenant.Id, devicePage, now, ct)
            .ConfigureAwait(false);

        return new TenantOperationsDetail(
            tenant.Id,
            tenant.Name,
            tenant.Slug,
            tenant.PrimaryDomain,
            tenant.DatabaseName,
            tenant.IsActive,
            tenant.Product,
            new TenantPackageSummary(tenant.Package, packageChange),
            tenant.CourierPackage,
            await ReadOwnChannelAsync(tenant.Id, tenant.HasOwnChannel, membership, ct).ConfigureAwait(false),
            tenant.CreatedAt,
            tenant.UpdatedAt,
            tenant.DatabaseConfigured,
            ToMigrationRecord(tenant.MigrationRecorded, tenant.MigrationSucceeded, tenant.MigrationFailed),
            tenant.LastMigrationAt,
            membership,
            registration,
            devicePageResult,
            deviceCounts,
            now);
    }

    private async Task<TenantOwnChannelSummary> ReadOwnChannelAsync(
        Guid tenantId, bool hasRight, TenantMembershipSummary? membership, CancellationToken ct)
    {
        var change = await _db.OwnChannelRightChanges.AsNoTracking()
            .Where(c => c.TenantId == tenantId)
            .OrderByDescending(c => c.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        var requests = await _db.OwnChannelRequests.AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.Kind == OwnChannelRequestKind.Publish
                && (r.Status == OwnChannelRequestStatus.Open || r.Status == OwnChannelRequestStatus.Approved))
            .Select(r => new { r.Id, r.Status, r.RequestedAtUtc, r.DecidedAtUtc })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var open = hasRight ? requests.FirstOrDefault(r => r.Status == OwnChannelRequestStatus.Open) : null;
        var published = requests.FirstOrDefault(r => r.Status == OwnChannelRequestStatus.Approved)?.DecidedAtUtc;
        var paysYearly = membership?.BillingPeriod == BillingSubscription.YearlyPeriod;
        return new TenantOwnChannelSummary(
            hasRight,
            change is null
                ? null
                : new OwnChannelRightRecord(
                    change.Granted,
                    change.AdminUserId is not null ? OwnChannelRightSource.Team : change.UserId is not null ? OwnChannelRightSource.Owner : OwnChannelRightSource.Signup,
                    change.ChangedAtUtc),
            open?.Id,
            open?.RequestedAtUtc,
            published,
            paysYearly,
            published is { } day
                ? OwnChannelCharge.StartsAt(day, paysYearly, paysYearly ? null : await PaymentDayAsync(tenantId, membership, ct).ConfigureAwait(false))
                : null);
    }

    /// <summary>A day on which the business's monthly payment falls due: the end of its last paid period; null when none is recorded.</summary>
    private async Task<DateTime?> PaymentDayAsync(Guid tenantId, TenantMembershipSummary? membership, CancellationToken ct) =>
        await _db.BillingPayments.AsNoTracking()
            .Where(p => _db.BillingSubscriptions.Any(s => s.Id == p.SubscriptionId && s.TenantId == tenantId && s.BillingPeriod == BillingSubscription.MonthlyPeriod))
            .MaxAsync(p => (DateTime?)p.PeriodEndUtc, ct)
            .ConfigureAwait(false)
        ?? membership?.CurrentPeriodEndsAtUtc;

    /// <summary>
    /// One page of the tenant's devices and the counts over all of them, in two statements that return at most one page of
    /// rows and one aggregate row: no list of device ids is read or sent, whatever the number of devices. Both read the
    /// clustered index alone (<see cref="PrintBridgeDeviceRowReads.ByTenant"/>), so no statement holds a secondary index key
    /// while it waits for a row (WAS-203, WAS-205) and the tenant and removal are checked on the row itself. The counts are
    /// read first and bound the page; a device removed between the two statements leaves the page one row shorter.
    /// </summary>
    private async Task<(TenantPrintBridgeDevicePage Page, TenantPrintBridgeDeviceCounts Counts)> ReadPrintBridgeDevicesAsync(
        Guid tenantId,
        int requestedPage,
        DateTime now,
        CancellationToken ct)
    {
        // Online is the calculator's Connected: active and seen within the threshold, as of the same moment as the page.
        var onlineSince = now - PrintBridgeConnectionStatusCalculator.ConnectedThreshold;
        var counts = await PrintBridgeDeviceRowReads.ByTenant(_db, tenantId)
            .TagWith(DeviceCountsTag)
            .AsNoTracking()
            .Where(d => d.TenantId == tenantId && d.RemovedAtUtc == null)
            .GroupBy(_ => 1)
            .Select(g => new TenantPrintBridgeDeviceCounts(
                g.Count(),
                g.Count(d => d.IsActive),
                g.Count(d => d.IsActive && d.LastSeenAt != null && d.LastSeenAt >= onlineSince),
                g.Count(d => d.IsActive && d.LastSeenAt == null)))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (counts is null || counts.Total == 0)
            return (TenantPrintBridgeDevicePage.Empty, TenantPrintBridgeDeviceCounts.None);

        var page = TenantPrintBridgeDevicePage.Clamp(requestedPage, counts.Total);
        var pageRows = await PrintBridgeDeviceRowReads.ByTenant(_db, tenantId)
            .TagWith(DevicePageTag)
            .AsNoTracking()
            .Where(d => d.TenantId == tenantId && d.RemovedAtUtc == null)
            .OrderByDescending(d => d.IsActive)
            .ThenBy(d => d.Name)
            .ThenBy(d => d.Id)
            .Skip((page - 1) * TenantPrintBridgeDevicePage.PageSize)
            .Take(TenantPrintBridgeDevicePage.PageSize)
            .Select(d => new { d.Name, d.IsActive, d.LastSeenAt, d.AppVersion })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var items = pageRows
            .Select(d => new TenantPrintBridgeDeviceSummary(
                d.Name,
                d.IsActive,
                d.LastSeenAt,
                d.AppVersion,
                PrintBridgeConnectionStatusCalculator.Calculate(d.IsActive, d.LastSeenAt, now)))
            .ToList();

        return (new TenantPrintBridgeDevicePage(items, page, counts.Total), counts);
    }

    private static IQueryable<TenantRow> ApplyFilters(IQueryable<TenantRow> rows, TenantListQuery query)
    {
        if (query.Search is { } search)
        {
            var term = search.ToLowerInvariant();
            rows = rows.Where(row =>
                row.Tenant.Name.ToLower().Contains(term)
                || row.Tenant.Slug.ToLower().Contains(term)
                || row.Tenant.PrimaryDomain.ToLower().Contains(term));
        }

        rows = query.Status switch
        {
            TenantListStatusFilter.Active => rows.Where(row => row.Tenant.IsActive),
            TenantListStatusFilter.Inactive => rows.Where(row => !row.Tenant.IsActive),
            _ => rows
        };

        rows = query.Migration switch
        {
            TenantMigrationRecordFilter.Succeeded => rows.Where(row =>
                row.Tenant.LastMigrationResult == TenantMigrationRecords.SuccessValue),
            TenantMigrationRecordFilter.Failed => rows.Where(row =>
                row.Tenant.LastMigrationResult != null
                && row.Tenant.LastMigrationResult.StartsWith(TenantMigrationRecords.FailedPrefix)),
            TenantMigrationRecordFilter.NotRecorded => rows.Where(row =>
                row.Tenant.LastMigrationResult == null || row.Tenant.LastMigrationResult == ""),
            _ => rows
        };

        if (TenantPackages.FromPlanCode(query.Plan) is { } package)
            rows = rows.Where(row => row.Tenant.Package == package);

        return rows;
    }

    /// <summary>
    /// Sorts only by allowlisted columns. Slug is unique, so the secondary order (slug, then id) makes every page
    /// deterministic even when the primary values tie.
    /// </summary>
    private static IQueryable<TenantRow> ApplySort(IQueryable<TenantRow> rows, TenantListQuery query)
    {
        var ascending = query.Direction == TenantListSortDirection.Ascending;
        IOrderedQueryable<TenantRow> ordered = query.Sort switch
        {
            TenantListSortField.Name => ascending
                ? rows.OrderBy(row => row.Tenant.Name)
                : rows.OrderByDescending(row => row.Tenant.Name),
            TenantListSortField.Slug => ascending
                ? rows.OrderBy(row => row.Tenant.Slug)
                : rows.OrderByDescending(row => row.Tenant.Slug),
            TenantListSortField.UpdatedAt => ascending
                ? rows.OrderBy(row => row.Tenant.UpdatedAt)
                : rows.OrderByDescending(row => row.Tenant.UpdatedAt),
            // Ascending status lists active tenants first.
            TenantListSortField.Status => ascending
                ? rows.OrderByDescending(row => row.Tenant.IsActive)
                : rows.OrderBy(row => row.Tenant.IsActive),
            _ => ascending
                ? rows.OrderBy(row => row.Tenant.CreatedAt)
                : rows.OrderByDescending(row => row.Tenant.CreatedAt)
        };

        return ordered
            .ThenBy(row => row.Tenant.Slug)
            .ThenBy(row => row.Tenant.Id);
    }

    private static TenantMigrationRecord ToMigrationRecord(bool recorded, bool succeeded, bool failed) =>
        !recorded
            ? TenantMigrationRecord.NotRecorded
            : failed
                ? TenantMigrationRecord.Failed
                : succeeded ? TenantMigrationRecord.Succeeded : TenantMigrationRecord.Unknown;

    private sealed class TenantRow
    {
        public CentralTenant Tenant { get; init; } = null!;
        public MembershipStatus? MembershipStatus { get; init; }
    }
}
