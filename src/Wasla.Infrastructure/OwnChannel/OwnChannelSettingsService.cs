using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary><see cref="IOwnChannelSettingsService"/> (WAS-412).</summary>
internal sealed class OwnChannelSettingsService(ITenantDbContextFactory tenants, IOptionsMonitor<OwnChannelOptions> options) : IOwnChannelSettingsService
{
    public async Task<OwnChannelSettingsView> GetAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var stored = await ReadAsync(db, ct).ConfigureAwait(false) ?? new OwnChannelSettings();
        return new OwnChannelSettingsView(stored.IsPublished, ToInput(stored), await MissingAsync(db, stored, ct).ConfigureAwait(false));
    }

    public async Task<OwnChannelSettingsResult> SaveAsync(Guid tenantId, OwnChannelSettingsInput input, CancellationToken ct)
    {
        var invalid = Invalid(input);
        if (invalid.Count > 0)
            return new OwnChannelSettingsResult(invalid);

        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var settings = await db.OwnChannelSettings.FirstOrDefaultAsync(s => s.Id == OwnChannelSettings.SingletonId, ct).ConfigureAwait(false);
        if (settings is null)
            db.OwnChannelSettings.Add(settings = new OwnChannelSettings { Id = OwnChannelSettings.SingletonId });

        settings.OffersPickup = input.OffersPickup;
        settings.OffersDelivery = input.OffersDelivery;
        settings.AcceptsCash = input.AcceptsCash;
        settings.AcceptsCard = input.AcceptsCard;
        settings.ContactPhone = input.ContactPhone?.Trim() ?? string.Empty;
        settings.PickupAddress = input.PickupAddress?.Trim() ?? string.Empty;
        settings.DeliveryFee = input.DeliveryFee;
        settings.MinimumDeliveryAmount = input.MinimumDeliveryAmount;
        settings.DeliveryAreas = OwnChannelDeliveryAreas.Join(input.DeliveryAreas);
        settings.OpeningHours = input.OpeningHours.ToString();

        // Only what this form holds can refuse it. The release and the menu are missing for other reasons, and must not
        // keep the restaurant from correcting its phone number.
        if (settings.IsPublished && Incomplete(settings) is { Count: > 0 } missing)
            return new OwnChannelSettingsResult(missing);

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Done;
    }

    public async Task<OwnChannelSettingsResult> PublishAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var stored = await ReadAsync(db, ct).ConfigureAwait(false) ?? new OwnChannelSettings();
        if (await MissingAsync(db, stored, ct).ConfigureAwait(false) is { Count: > 0 } missing)
            return new OwnChannelSettingsResult(missing);

        await SetPublishedAsync(db, true, ct).ConfigureAwait(false);
        return Done;
    }

    public async Task StopAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        await SetPublishedAsync(db, false, ct).ConfigureAwait(false);
    }

    private static readonly OwnChannelSettingsResult Done = new([]);

    internal static Task<OwnChannelSettings?> ReadAsync(TenantDbContext db, CancellationToken ct) =>
        db.OwnChannelSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == OwnChannelSettings.SingletonId, ct);

    internal static OwnChannelSettingsInput ToInput(OwnChannelSettings s) => new(
        s.OffersPickup,
        s.OffersDelivery,
        s.AcceptsCash,
        s.AcceptsCard,
        s.ContactPhone,
        s.PickupAddress,
        s.DeliveryFee,
        s.MinimumDeliveryAmount,
        OwnChannelDeliveryAreas.Parse(s.DeliveryAreas),
        OwnChannelOpeningHours.Parse(s.OpeningHours));

    private static Task<int> SetPublishedAsync(TenantDbContext db, bool published, CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        return db.OwnChannelSettings
            .Where(s => s.Id == OwnChannelSettings.SingletonId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.IsPublished, published)
                .SetProperty(x => x.FirstPublishedAtUtc, x => x.FirstPublishedAtUtc ?? (published ? nowUtc : null))
                .SetProperty(x => x.UpdatedAt, nowUtc), ct);
    }

    /// <summary>What a page needs before customers may order on it.</summary>
    private async Task<IReadOnlyList<OwnChannelProblem>> MissingAsync(TenantDbContext db, OwnChannelSettings s, CancellationToken ct)
    {
        var missing = new List<OwnChannelProblem>();
        if (!options.CurrentValue.IsReleased)
            missing.Add(OwnChannelProblem.NotReleased);
        if (!await db.CatalogProducts.AnyAsync(p => !p.IsHidden, ct).ConfigureAwait(false))
            missing.Add(OwnChannelProblem.NoProduct);
        missing.AddRange(Incomplete(s));
        return missing;
    }

    /// <summary>What the settings themselves lack.</summary>
    private static List<OwnChannelProblem> Incomplete(OwnChannelSettings s)
    {
        var missing = new List<OwnChannelProblem>();
        if (!s.OffersPickup && !s.OffersDelivery)
            missing.Add(OwnChannelProblem.NoFulfillment);
        if (!s.AcceptsCash && !s.AcceptsCard)
            missing.Add(OwnChannelProblem.NoPayment);
        if (s.ContactPhone.Length == 0)
            missing.Add(OwnChannelProblem.NoContactPhone);
        if (s.OffersPickup && s.PickupAddress.Length == 0)
            missing.Add(OwnChannelProblem.NoPickupAddress);
        if (s.OffersDelivery && OwnChannelDeliveryAreas.Parse(s.DeliveryAreas).Count == 0)
            missing.Add(OwnChannelProblem.NoDeliveryArea);
        if (OwnChannelOpeningHours.Parse(s.OpeningHours).IsEmpty)
            missing.Add(OwnChannelProblem.NoOpeningHours);
        return missing;
    }

    /// <summary>What cannot be stored at all, published or not.</summary>
    private static List<OwnChannelProblem> Invalid(OwnChannelSettingsInput input)
    {
        var problems = new List<OwnChannelProblem>();
        if (!string.IsNullOrWhiteSpace(input.ContactPhone) && !IsPhone(input.ContactPhone.Trim()))
            problems.Add(OwnChannelProblem.ContactPhoneInvalid);
        if (input.PickupAddress?.Trim().Length > OwnChannelLimits.PickupAddress)
            problems.Add(OwnChannelProblem.PickupAddressTooLong);
        if (input.DeliveryAreas.Count > OwnChannelLimits.DeliveryAreas || input.DeliveryAreas.Any(a => a.Length > OwnChannelLimits.DeliveryAreaName))
            problems.Add(OwnChannelProblem.DeliveryAreasTooMany);
        if (!IsAmount(input.DeliveryFee) || !IsAmount(input.MinimumDeliveryAmount))
            problems.Add(OwnChannelProblem.DeliveryAmountInvalid);
        return problems;
    }

    /// <summary>A number a customer can call, landlines included: 10 to 13 digits with the usual separators.</summary>
    private static bool IsPhone(string phone) =>
        phone.Length <= OwnChannelLimits.ContactPhone
        && phone.All(c => char.IsAsciiDigit(c) || c is ' ' or '+' or '(' or ')' or '-')
        && phone.Count(char.IsAsciiDigit) is >= 10 and <= 13;

    internal static bool IsAmount(decimal amount) =>
        amount is >= 0m and <= OwnChannelLimits.MaxPrice && decimal.Round(amount, 2) == amount;
}
