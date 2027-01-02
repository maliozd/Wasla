using System.Globalization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Enums;
using Wasla.Web.OwnChannel;

namespace Wasla.Web.Models.OwnChannel;

/// <summary>
/// The settings of the steps "delivery and payment", "phone" and "hours" as they are typed; each step sends its own part.
/// Amounts and times stay text, so a refused form shows them again as they were.
/// </summary>
public sealed class OwnChannelSettingsForm
{
    private const string SuggestedOpens = "11:00";
    private const string SuggestedCloses = "23:00";

    public bool OffersPickup { get; set; }
    public bool OffersDelivery { get; set; }
    public bool AcceptsCash { get; set; }
    public bool AcceptsCard { get; set; }

    /// <summary>"Meal card" is ticked, whether or not a brand is chosen yet.</summary>
    public bool TakesMealCards { get; set; }
    public List<MealCardBrand> MealCards { get; set; } = [];
    public string? ContactPhone { get; set; }
    public string? PickupAddress { get; set; }
    public string? DeliveryFee { get; set; }
    public string? MinimumDeliveryAmount { get; set; }
    public string? DeliveryAreas { get; set; }

    /// <summary><see cref="Opens"/> and <see cref="Closes"/> hold every day; <see cref="Days"/> keeps what was typed per day.</summary>
    public bool SameEveryDay { get; set; }
    public string? Opens { get; set; }
    public string? Closes { get; set; }

    /// <summary>One entry for each day of <see cref="OwnChannelOpeningHours.Week"/>, in that order.</summary>
    public List<OwnChannelDayForm> Days { get; set; } = [];

    /// <summary>The sentence for each field that was refused, by its name.</summary>
    public IReadOnlyDictionary<string, string> Errors { get; set; } = new Dictionary<string, string>();

    public string? ErrorOf(string field) => Errors.GetValueOrDefault(field);

    public static OwnChannelSettingsForm From(OwnChannelSettingsInput s)
    {
        var week = OwnChannelOpeningHours.Week.Select(s.OpeningHours.On).ToList();
        // A closed day's times are hidden. Opening it offers the hours of another open day, or usual ones.
        var model = week.FirstOrDefault(h => h is not null);
        return new OwnChannelSettingsForm
        {
            OffersPickup = s.OffersPickup,
            OffersDelivery = s.OffersDelivery,
            AcceptsCash = s.AcceptsCash,
            AcceptsCard = s.AcceptsCard,
            TakesMealCards = s.MealCards.Count > 0,
            MealCards = s.MealCards.ToList(),
            ContactPhone = s.ContactPhone,
            PickupAddress = s.PickupAddress,
            DeliveryFee = OwnChannelAmount.Format(s.DeliveryFee),
            MinimumDeliveryAmount = OwnChannelAmount.Format(s.MinimumDeliveryAmount),
            DeliveryAreas = OwnChannelDeliveryAreas.Join(s.DeliveryAreas),
            SameEveryDay = week.Distinct().Count() == 1,
            Opens = Time(model?.Opens) ?? SuggestedOpens,
            Closes = Time(model?.Closes) ?? SuggestedCloses,
            Days = week.Select(day => new OwnChannelDayForm
            {
                IsClosed = day is null && model is not null,
                Opens = Time((day ?? model)?.Opens) ?? SuggestedOpens,
                Closes = Time((day ?? model)?.Closes) ?? SuggestedCloses
            }).ToList()
        };
    }

    /// <summary>The form's field a problem is about; null for one that no field can solve.</summary>
    public static string? FieldOf(OwnChannelProblem problem) => problem switch
    {
        OwnChannelProblem.NoFulfillment => nameof(OffersPickup),
        OwnChannelProblem.NoPayment => nameof(AcceptsCash),
        OwnChannelProblem.NoContactPhone or OwnChannelProblem.ContactPhoneInvalid => nameof(ContactPhone),
        OwnChannelProblem.NoPickupAddress or OwnChannelProblem.PickupAddressTooLong => nameof(PickupAddress),
        OwnChannelProblem.NoDeliveryArea or OwnChannelProblem.DeliveryAreasTooMany => nameof(DeliveryAreas),
        OwnChannelProblem.DeliveryAmountInvalid => nameof(DeliveryFee),
        OwnChannelProblem.NoOpeningHours => nameof(Days),
        _ => null
    };

    private static string? Time(TimeOnly? time) => time?.ToString("HH:mm", CultureInfo.InvariantCulture);
}

public sealed class OwnChannelDayForm
{
    public bool IsClosed { get; set; }
    public string? Opens { get; set; }
    public string? Closes { get; set; }
}
