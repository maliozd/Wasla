using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.Contact;
using Wasla.Application.Time;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.Couriers;

/// <summary><see cref="ICourierManagementService"/> (WAS-381). Removing a courier is in <c>CourierManagementService.Removal.cs</c>.</summary>
internal sealed partial class CourierManagementService(
    CentralDbContext central,
    ICourierModuleGate module,
    ITenantDbContextFactory dbFactory,
    CourierCodes codes,
    ITenantChangeNotifier notifier,
    TimeProvider time,
    ILogger<CourierManagementService> logger) : ICourierManagementService
{
    public async Task<IReadOnlyList<CourierSummary>?> ListAsync(Guid tenantId, CancellationToken ct)
    {
        if (!await module.IsOpenAsync(tenantId, ct).ConfigureAwait(false))
            return null;

        // A delivery the platform or Wasla itself ended has no time (WAS-373); when its row last changed stands in.
        var weekStartUtc = WeekStartUtc(Now());
        await using var db = await dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var couriers = await db.Couriers.AsNoTracking()
            .Where(c => c.RemovedAt == null)
            .OrderBy(c => c.Name).ThenBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .Select(c => new
            {
                c.Id,
                c.Name,
                c.PhoneNumber,
                Delivered = db.Deliveries.Count(d => d.CourierId == c.Id && d.Status == DeliveryStatus.Delivered && (d.DeliveredAt ?? d.UpdatedAt) >= weekStartUtc),
                AtRestaurant = db.Deliveries.Count(d => d.CourierId == c.Id && d.Status == DeliveryStatus.Assigned),
                OnTheWay = db.Deliveries.Count(d => d.CourierId == c.Id && d.Status == DeliveryStatus.OnTheWay)
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var connected = (await central.CourierPhones.AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.TokenHash != null)
            .Select(p => p.CourierId)
            .ToListAsync(ct)
            .ConfigureAwait(false)).ToHashSet();

        return couriers
            .Select(c => new CourierSummary(c.Id, c.Name, c.PhoneNumber, connected.Contains(c.Id), c.Delivered, c.AtRestaurant, c.OnTheWay))
            .ToList();
    }

    public async Task<CourierCodeResult> AddAsync(Guid tenantId, string? name, string? phoneNumber, CancellationToken ct)
    {
        if (!await module.IsOpenAsync(tenantId, ct).ConfigureAwait(false))
            return new CourierCodeResult(CourierOutcome.ModuleClosed);

        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            return new CourierCodeResult(CourierOutcome.NameRequired);
        if (trimmed.Length > CourierLimits.NameLength)
            return new CourierCodeResult(CourierOutcome.NameTooLong);
        if (!ContactPhoneNumber.TryNormalize(phoneNumber, out var digits))
            return new CourierCodeResult(CourierOutcome.PhoneNumberInvalid);

        var nowUtc = Now();
        var courier = new Courier { Name = trimmed, PhoneNumber = digits, CreatedAt = nowUtc, UpdatedAt = nowUtc };
        await using (var db = await dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false))
        {
            db.Couriers.Add(courier);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        logger.LogInformation("Courier added. TenantId={TenantId} CourierId={CourierId}", tenantId, courier.Id);
        return new CourierCodeResult(CourierOutcome.Done, await NewCodeAsync(tenantId, courier.Id, courier.Name, ct).ConfigureAwait(false));
    }

    public async Task<CourierCodeResult> CreateCodeAsync(Guid tenantId, Guid courierId, CancellationToken ct)
    {
        if (!await module.IsOpenAsync(tenantId, ct).ConfigureAwait(false))
            return new CourierCodeResult(CourierOutcome.ModuleClosed);

        return await WorkingNameAsync(tenantId, courierId, ct).ConfigureAwait(false) is { } name
            ? new CourierCodeResult(CourierOutcome.Done, await NewCodeAsync(tenantId, courierId, name, ct).ConfigureAwait(false))
            : new CourierCodeResult(CourierOutcome.NotFound);
    }

    /// <summary>
    /// Writes the new code over the old one. The unique index on the digits refuses a value another courier's code already
    /// has, in any tenant; then the next random value is tried.
    /// </summary>
    private async Task<CourierConnectionCode> NewCodeAsync(Guid tenantId, Guid courierId, string courierName, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var secret = CourierCodes.NewSecret();
            var digits = CourierCodes.NewDigits();
            var nowUtc = Now();
            var row = new CourierPhone
            {
                TenantId = tenantId,
                CourierId = courierId,
                CodeId = Guid.NewGuid(),
                QrSecretHash = CourierCodes.HashSecret(secret),
                DigitsHash = codes.HashDigits(digits),
                CodeExpiresAtUtc = nowUtc + CourierLimits.CodeLifetime,
                CreatedAt = nowUtc,
                UpdatedAt = nowUtc
            };

            try
            {
                var replaced = await Phone(tenantId, courierId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(p => p.CodeId, row.CodeId)
                        .SetProperty(p => p.QrSecretHash, row.QrSecretHash)
                        .SetProperty(p => p.DigitsHash, row.DigitsHash)
                        .SetProperty(p => p.CodeExpiresAtUtc, row.CodeExpiresAtUtc)
                        .SetProperty(p => p.UpdatedAt, nowUtc), ct)
                    .ConfigureAwait(false);
                if (replaced == 0)
                {
                    var entry = central.CourierPhones.Add(row);
                    try
                    {
                        await central.SaveChangesAsync(ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        entry.State = EntityState.Detached;
                    }
                }
            }
            catch (Exception ex) when (attempt < 10 && BillingSubscriptionStore.IsUniqueViolation(ex))
            {
                // The digits are taken, or another request made this courier's row first.
                continue;
            }

            logger.LogInformation("Courier connection code made. TenantId={TenantId} CourierId={CourierId} CodeId={CodeId}", tenantId, courierId, row.CodeId);
            return new CourierConnectionCode(courierId, courierName, row.CodeId, CourierLimits.QrPrefix + secret, digits, row.CodeExpiresAtUtc);
        }
    }

    public async Task<CourierCodeState> GetCodeStateAsync(Guid tenantId, Guid courierId, Guid codeId, CancellationToken ct)
    {
        if (!await module.IsOpenAsync(tenantId, ct).ConfigureAwait(false))
            return CourierCodeState.Ended;

        var row = await Phone(tenantId, courierId).AsNoTracking()
            .Where(p => p.CodeId == codeId)
            .Select(p => new { Waits = p.QrSecretHash != null, Connected = p.TokenHash != null, p.CodeExpiresAtUtc })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return row switch
        {
            { Waits: false, Connected: true } => CourierCodeState.Used,
            { Waits: true } when row.CodeExpiresAtUtc > Now() => CourierCodeState.Waiting,
            _ => CourierCodeState.Ended
        };
    }

    public async Task<CourierOutcome> DisconnectPhoneAsync(Guid tenantId, Guid courierId, CancellationToken ct)
    {
        if (!await module.IsOpenAsync(tenantId, ct).ConfigureAwait(false))
            return CourierOutcome.ModuleClosed;
        if (await WorkingNameAsync(tenantId, courierId, ct).ConfigureAwait(false) is null)
            return CourierOutcome.NotFound;

        await EndAccessAsync(tenantId, courierId, ct).ConfigureAwait(false);
        return CourierOutcome.Done;
    }

    /// <summary>The phone's token and any waiting code are gone when this returns.</summary>
    private async Task EndAccessAsync(Guid tenantId, Guid courierId, CancellationToken ct)
    {
        var ended = await Phone(tenantId, courierId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        if (ended > 0)
            logger.LogInformation("Courier phone access ended. TenantId={TenantId} CourierId={CourierId}", tenantId, courierId);
    }

    private IQueryable<CourierPhone> Phone(Guid tenantId, Guid courierId) =>
        central.CourierPhones.Where(p => p.TenantId == tenantId && p.CourierId == courierId);

    private async Task<string?> WorkingNameAsync(Guid tenantId, Guid courierId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return await db.Couriers.AsNoTracking()
            .Where(c => c.Id == courierId && c.RemovedAt == null)
            .Select(c => c.Name)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>Monday 00:00 in the restaurant's time zone.</summary>
    internal static DateTime WeekStartUtc(DateTime nowUtc)
    {
        var zone = TimeZoneHelper.ResolveTurkeyTimeZone();
        var today = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone).Date;
        return TimeZoneInfo.ConvertTimeToUtc(today.AddDays(-(((int)today.DayOfWeek + 6) % 7)), zone);
    }

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}
