using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary><see cref="IOwnChannelSettingsService"/> (WAS-412).</summary>
internal sealed class OwnChannelSettingsService(ITenantDbContextFactory tenants, IOptionsMonitor<OwnChannelOptions> options) : IOwnChannelSettingsService
{
    public async Task<OwnChannelSettingsView> GetAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var stored = await ReadAsync(db, ct).ConfigureAwait(false) ?? new OwnChannelSettings();
        return new OwnChannelSettingsView(stored.IsPublished, ToInput(stored), await MissingAsync(db, stored, options.CurrentValue, ct).ConfigureAwait(false));
    }

    public async Task<OwnChannelSettingsResult> SaveAsync(Guid tenantId, OwnChannelSetupStep step, OwnChannelSettingsInput input, CancellationToken ct)
    {
        bool OfStep(OwnChannelProblem problem) => OwnChannelSetup.StepOf(problem) == step;
        if (Invalid(input).Where(OfStep).ToList() is { Count: > 0 } invalid)
            return new OwnChannelSettingsResult(invalid);

        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var settings = await db.OwnChannelSettings.FirstOrDefaultAsync(s => s.Id == OwnChannelSettings.SingletonId, ct).ConfigureAwait(false);
        var isFirst = settings is null;
        if (settings is null)
            db.OwnChannelSettings.Add(settings = new OwnChannelSettings { Id = OwnChannelSettings.SingletonId });

        switch (step)
        {
            case OwnChannelSetupStep.Delivery:
                settings.OffersPickup = input.OffersPickup;
                settings.OffersDelivery = input.OffersDelivery;
                settings.AcceptsCash = input.AcceptsCash;
                settings.AcceptsCard = input.AcceptsCard;
                settings.MealCards = OwnChannelMealCards.Join(input.MealCards);
                settings.PickupAddress = input.PickupAddress?.Trim() ?? string.Empty;
                settings.DeliveryFee = input.DeliveryFee;
                settings.MinimumDeliveryAmount = input.MinimumDeliveryAmount;
                settings.DeliveryAreas = OwnChannelDeliveryAreas.Join(input.DeliveryAreas);
                break;
            case OwnChannelSetupStep.Phone:
                settings.ContactPhone = input.ContactPhone?.Trim() ?? string.Empty;
                break;
            case OwnChannelSetupStep.Hours:
                settings.OpeningHours = input.OpeningHours.ToString();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(step), step, "The menu is stored by the catalog.");
        }

        // What another step or the release misses must not keep the restaurant from correcting this one.
        if (Incomplete(settings).Where(OfStep).ToList() is { Count: > 0 } missing)
            return new OwnChannelSettingsResult(missing);

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (isFirst && BillingSubscriptionStore.IsUniqueViolation(ex))
        {
            // Somebody saved another step at the same moment and made the row; this step goes into it.
            return await SaveAsync(tenantId, step, input, ct).ConfigureAwait(false);
        }

        return Done;
    }

    private static readonly OwnChannelSettingsResult Done = new([]);

    internal static Task<OwnChannelSettings?> ReadAsync(TenantDbContext db, CancellationToken ct) =>
        db.OwnChannelSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == OwnChannelSettings.SingletonId, ct);

    internal static OwnChannelSettingsInput ToInput(OwnChannelSettings s) => new(
        s.OffersPickup,
        s.OffersDelivery,
        s.AcceptsCash,
        s.AcceptsCard,
        OwnChannelMealCards.Parse(s.MealCards),
        s.ContactPhone,
        s.PickupAddress,
        s.DeliveryFee,
        s.MinimumDeliveryAmount,
        OwnChannelDeliveryAreas.Parse(s.DeliveryAreas),
        OwnChannelOpeningHours.Parse(s.OpeningHours));

    internal static Task<int> SetPublishedAsync(TenantDbContext db, bool published, CancellationToken ct) =>
        db.OwnChannelSettings
            .Where(s => s.Id == OwnChannelSettings.SingletonId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsPublished, published).SetProperty(x => x.UpdatedAt, DateTime.UtcNow), ct);

    /// <summary>What a page needs before customers may order on it.</summary>
    internal static async Task<IReadOnlyList<OwnChannelProblem>> MissingAsync(
        TenantDbContext db, OwnChannelSettings s, OwnChannelOptions options, CancellationToken ct)
    {
        var missing = new List<OwnChannelProblem>();
        if (!options.IsReleased)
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
        if (!s.AcceptsCash && !s.AcceptsCard && OwnChannelMealCards.Parse(s.MealCards).Count == 0)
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
        if (!CatalogRules.IsAmount(input.DeliveryFee) || !CatalogRules.IsAmount(input.MinimumDeliveryAmount))
            problems.Add(OwnChannelProblem.DeliveryAmountInvalid);
        return problems;
    }

    /// <summary>A number a customer can call, landlines included: 10 to 13 digits with the usual separators.</summary>
    private static bool IsPhone(string phone) =>
        phone.Length <= OwnChannelLimits.ContactPhone
        && phone.All(c => char.IsAsciiDigit(c) || c is ' ' or '+' or '(' or ')' or '-')
        && phone.Count(char.IsAsciiDigit) is >= 10 and <= 13;
}
