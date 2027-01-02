using System.Globalization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Enums;
using Wasla.Web.OwnChannel;

namespace Wasla.Web.Models.OwnChannel;

/// <summary>/own-channel: the state of the order page, its address and its settings.</summary>
/// <param name="Missing">What the saved settings still need; the form may show other values that were refused.</param>
/// <param name="MayRequest">The user is an Owner, who asks for the first publishing.</param>
public sealed record OwnChannelPageViewModel(
    bool IsPublished,
    IReadOnlyList<OwnChannelProblem> Missing,
    OwnChannelPublishing Publishing,
    bool MayRequest,
    string OrderPageUrl,
    string QrImage,
    OwnChannelSettingsForm Form)
{
    /// <summary>Whether something is missing, which only a published page is refused for, and not typed wrongly.</summary>
    public static bool IsMissing(OwnChannelProblem problem) => problem is not (OwnChannelProblem.ContactPhoneInvalid
        or OwnChannelProblem.PickupAddressTooLong or OwnChannelProblem.DeliveryAreasTooMany or OwnChannelProblem.DeliveryAmountInvalid);

    /// <summary>The form's field a problem is about; null for one that no field of the page can solve.</summary>
    public static string? FieldOf(OwnChannelProblem problem) => problem switch
    {
        OwnChannelProblem.NoFulfillment => nameof(OwnChannelSettingsForm.OffersPickup),
        OwnChannelProblem.NoPayment => nameof(OwnChannelSettingsForm.AcceptsCash),
        OwnChannelProblem.NoContactPhone or OwnChannelProblem.ContactPhoneInvalid => nameof(OwnChannelSettingsForm.ContactPhone),
        OwnChannelProblem.NoPickupAddress or OwnChannelProblem.PickupAddressTooLong => nameof(OwnChannelSettingsForm.PickupAddress),
        OwnChannelProblem.NoDeliveryArea or OwnChannelProblem.DeliveryAreasTooMany => nameof(OwnChannelSettingsForm.DeliveryAreas),
        OwnChannelProblem.DeliveryAmountInvalid => nameof(OwnChannelSettingsForm.DeliveryFee),
        OwnChannelProblem.NoOpeningHours => nameof(OwnChannelSettingsForm.Days),
        _ => null
    };
}

/// <summary>The settings as they are typed. Amounts and times stay text, so a refused form shows them again as they were.</summary>
public sealed class OwnChannelSettingsForm
{
    private const string SuggestedOpens = "10:00";
    private const string SuggestedCloses = "22:00";

    public bool OffersPickup { get; set; }
    public bool OffersDelivery { get; set; }
    public bool AcceptsCash { get; set; }
    public bool AcceptsCard { get; set; }
    public List<MealCardBrand> MealCards { get; set; } = [];
    public string? ContactPhone { get; set; }
    public string? PickupAddress { get; set; }
    public string? DeliveryFee { get; set; }
    public string? MinimumDeliveryAmount { get; set; }
    public string? DeliveryAreas { get; set; }

    /// <summary>One entry for each day of <see cref="OwnChannelOpeningHours.Week"/>, in that order.</summary>
    public List<OwnChannelDayForm> Days { get; set; } = [];

    public static OwnChannelSettingsForm From(OwnChannelSettingsInput s)
    {
        // A closed day's times are hidden. Opening it offers the hours of another open day, or usual ones.
        var model = OwnChannelOpeningHours.Week.Select(s.OpeningHours.On).FirstOrDefault(h => h is not null);
        return new OwnChannelSettingsForm
        {
            OffersPickup = s.OffersPickup,
            OffersDelivery = s.OffersDelivery,
            AcceptsCash = s.AcceptsCash,
            AcceptsCard = s.AcceptsCard,
            MealCards = s.MealCards.ToList(),
            ContactPhone = s.ContactPhone,
            PickupAddress = s.PickupAddress,
            DeliveryFee = OwnChannelAmount.Format(s.DeliveryFee),
            MinimumDeliveryAmount = OwnChannelAmount.Format(s.MinimumDeliveryAmount),
            DeliveryAreas = OwnChannelDeliveryAreas.Join(s.DeliveryAreas),
            Days = OwnChannelOpeningHours.Week.Select(day => new OwnChannelDayForm
            {
                IsClosed = s.OpeningHours.On(day) is null,
                Opens = Time((s.OpeningHours.On(day) ?? model)?.Opens) ?? SuggestedOpens,
                Closes = Time((s.OpeningHours.On(day) ?? model)?.Closes) ?? SuggestedCloses
            }).ToList()
        };
    }

    private static string? Time(TimeOnly? time) => time?.ToString("HH:mm", CultureInfo.InvariantCulture);
}

public sealed class OwnChannelDayForm
{
    public bool IsClosed { get; set; }
    public string? Opens { get; set; }
    public string? Closes { get; set; }
}
