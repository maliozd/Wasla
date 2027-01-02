using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Web.Models.OwnChannel;

namespace Wasla.Web.OwnChannel;

/// <summary>
/// The typed values of one step over the stored settings, for saving and for the preview alike. What cannot be read keeps its
/// stored value and becomes an error at its field.
/// </summary>
public static class OwnChannelSettingsReader
{
    public static OwnChannelSettingsInput Read(
        OwnChannelSetupStep step, OwnChannelSettingsForm form, OwnChannelSettingsInput stored, IDictionary<string, string> errors, IStringLocalizer localizer) => step switch
    {
        OwnChannelSetupStep.Delivery => Delivery(form, stored, errors, localizer),
        OwnChannelSetupStep.Phone => stored with { ContactPhone = form.ContactPhone },
        OwnChannelSetupStep.Hours => stored with { OpeningHours = Hours(form, errors, localizer) },
        _ => stored
    };

    private static OwnChannelSettingsInput Delivery(OwnChannelSettingsForm form, OwnChannelSettingsInput stored, IDictionary<string, string> errors, IStringLocalizer localizer)
    {
        var (fee, minimum, areas) = (stored.DeliveryFee, stored.MinimumDeliveryAmount, stored.DeliveryAreas);

        // Without delivery its fields are not on the screen, so they keep their stored values and cannot refuse the form.
        if (form.OffersDelivery)
        {
            areas = OwnChannelDeliveryAreas.Parse(form.DeliveryAreas);
            if (!OwnChannelAmount.TryParseOrZero(form.DeliveryFee, out fee))
                errors[nameof(form.DeliveryFee)] = localizer.Text(OwnChannelProblem.DeliveryAmountInvalid);
            if (!OwnChannelAmount.TryParseOrZero(form.MinimumDeliveryAmount, out minimum))
                errors[nameof(form.MinimumDeliveryAmount)] = localizer.Text(OwnChannelProblem.DeliveryAmountInvalid);
        }

        if (form is { TakesMealCards: true, MealCards.Count: 0 })
            errors[nameof(form.MealCards)] = localizer["OwnChannel.Payment.MealCards.None"].Value;

        return stored with
        {
            OffersPickup = form.OffersPickup,
            OffersDelivery = form.OffersDelivery,
            AcceptsCash = form.AcceptsCash,
            AcceptsCard = form.AcceptsCard,
            MealCards = form.TakesMealCards ? form.MealCards : [],
            PickupAddress = form.OffersPickup ? form.PickupAddress : stored.PickupAddress,
            DeliveryFee = fee,
            MinimumDeliveryAmount = minimum,
            DeliveryAreas = areas
        };
    }

    private static OwnChannelOpeningHours Hours(OwnChannelSettingsForm form, IDictionary<string, string> errors, IStringLocalizer localizer)
    {
        OwnChannelDayHours? Read(string? opensText, string? closesText, string field)
        {
            if (OwnChannelOpeningHours.TryTime(opensText, out var opens) && OwnChannelOpeningHours.TryTime(closesText, out var closes))
                return new OwnChannelDayHours(opens, closes);
            errors[field] = localizer["OwnChannel.Hours.Invalid"].Value;
            return null;
        }

        var week = new List<KeyValuePair<DayOfWeek, OwnChannelDayHours>>();
        if (form.SameEveryDay)
        {
            if (Read(form.Opens, form.Closes, nameof(form.Opens)) is { } every)
                week.AddRange(OwnChannelOpeningHours.Week.Select(day => KeyValuePair.Create(day, every)));
            return new OwnChannelOpeningHours(week);
        }

        for (var i = 0; i < form.Days.Count && i < OwnChannelOpeningHours.Week.Count; i++)
        {
            var day = form.Days[i];
            if (!day.IsClosed && Read(day.Opens, day.Closes, $"{nameof(form.Days)}[{i}].{nameof(day.Opens)}") is { } hours)
                week.Add(KeyValuePair.Create(OwnChannelOpeningHours.Week[i], hours));
        }

        return new OwnChannelOpeningHours(week);
    }
}
