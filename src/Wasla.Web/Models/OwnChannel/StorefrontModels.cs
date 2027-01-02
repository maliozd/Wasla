using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Orders;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Enums;
using Wasla.Web.OwnChannel;

namespace Wasla.Web.Models.OwnChannel;

/// <summary>What every page of the restaurant's own order page shows at the top.</summary>
/// <param name="Hours">Today's opening hours in words; only the menu shows them.</param>
public sealed record StorefrontHeaderModel(string RestaurantName, string? LogoUrl, string? Hours = null);

/// <summary>
/// The restaurant looks at its own page beside the setup (WAS-410): no order leaves it, its basket is the preview's own, and its
/// photos come from the panel.
/// </summary>
public sealed record StorefrontPreview
{
    /// <summary>The products customers do not see yet.</summary>
    public IReadOnlySet<Guid> Pale { get; init; } = new HashSet<Guid>();

    /// <summary>The pale products only hold the places of the restaurant's first ones.</summary>
    public bool AreFirst { get; init; }

    /// <summary>The product that is being edited; the page scrolls to it.</summary>
    public Guid? Target { get; init; }

    /// <summary>The product whose price is not typed yet.</summary>
    public Guid? Priceless { get; init; }

    public bool HasPrice(Guid product) => Priceless != product && (!AreFirst || Target == product);
}

/// <summary>What the closed page shows: the page was stopped, or it was never there.</summary>
/// <param name="Phone">The restaurant's number while it is a page the restaurant stopped.</param>
public sealed record StorefrontClosedModel(StorefrontHeaderModel Header, string? Phone, bool IsPreview = false);

/// <summary>An order from the preview, as its status page shows it. Nothing of it is stored.</summary>
public sealed class StorefrontPreviewOrder
{
    public string? Mode { get; init; }
    public string? Payment { get; init; }
    public string? Brand { get; init; }
    public string? CashGiven { get; init; }
    public decimal DeliveryFee { get; init; }
    public IReadOnlyList<Line> Lines { get; init; } = [];

    public sealed class Line
    {
        public string? Name { get; init; }
        public int Quantity { get; init; }
        public decimal Total { get; init; }
        public IReadOnlyList<string> Options { get; init; } = [];
    }
}

/// <param name="Preview">Null on the customers' page.</param>
public sealed record StorefrontPageModel(StorefrontHeaderModel Header, StorefrontView Page, StorefrontPreview? Preview = null)
{
    public bool IsPreview => Preview is not null;

    private readonly Dictionary<Guid, StorefrontPhoto> _photos = Page.Photos.ToDictionary(p => p.ProductId);

    public StorefrontPhoto? PhotoOf(Guid productId) => _photos.GetValueOrDefault(productId);

    /// <summary>
    /// The menu and the rules for the page's script (<c>storefront-cart.js</c>). It only shows prices and totals; the server
    /// works them out again for the order.
    /// </summary>
    /// <param name="photoUrl">The address of a product's photo, large or small.</param>
    public object ScriptData(Func<StorefrontPhoto, bool, string> photoUrl) => new
    {
        isOpen = Page.IsOpen,
        deliveryFee = Page.Settings.DeliveryFee,
        minimumDeliveryAmount = Page.Settings.MinimumDeliveryAmount,
        maxLines = OwnChannelLimits.OrderLines,
        maxQuantity = OwnChannelLimits.QuantityPerLine,
        products = Page.Menu.SelectMany(c => c.Products).Where(p => !p.IsSoldOut).Select(p => new
        {
            id = p.Id,
            name = p.Name,
            description = p.Description,
            price = p.Price,
            photo = PhotoOf(p.Id) is { } photo ? new { large = photoUrl(photo, true), small = photoUrl(photo, false) } : null,
            groups = p.OptionGroups.Select(g => new
            {
                id = g.Id,
                name = g.Name,
                min = g.MinChoices,
                max = g.MaxChoices,
                options = g.Options.Select(o => new { id = o.Id, name = o.Name, price = o.ExtraPrice })
            })
        })
    };
}

/// <summary>A product's row on the order page (_StorefrontProduct.cshtml).</summary>
/// <param name="PhotoUrl">Null for a product without a photo.</param>
/// <param name="IsPale">In a preview: customers do not see it yet.</param>
/// <param name="HasPrice">In a preview: false while the price is not typed.</param>
public sealed record StorefrontProductRow(CatalogProductView Product, string? PhotoUrl, bool IsOpen, bool IsPale = false, bool HasPrice = true);

/// <summary>An order as the page's script sends it. The words for the choices are the page's own, not enum names.</summary>
public sealed class StorefrontOrderInput
{
    public const string Pickup = "pickup";
    public const string Delivery = "delivery";
    public const string Cash = "cash";
    public const string Card = "card";
    public const string MealCard = "mealcard";

    public string? Key { get; init; }
    public string? Mode { get; init; }
    public string? Payment { get; init; }

    /// <summary>The meal card's name as the page writes it (<see cref="MealCardNames"/>).</summary>
    public string? Brand { get; init; }

    /// <summary>As the customer typed it.</summary>
    public string? CashGiven { get; init; }
    public string? CustomerName { get; init; }
    public string? CustomerPhone { get; init; }
    public string? Area { get; init; }
    public string? Address { get; init; }
    public string? Directions { get; init; }
    public string? Note { get; init; }
    public decimal? Total { get; init; }
    public IReadOnlyList<Line?>? Lines { get; init; }

    public sealed class Line
    {
        public Guid ProductId { get; init; }
        public int Quantity { get; init; }
        public IReadOnlyList<Guid>? OptionIds { get; init; }
        public string? Note { get; init; }
    }

    public StorefrontOrderRequest ToRequest() => new(
        Key,
        Mode switch { Pickup => OrderFulfillmentMode.CustomerPickup, Delivery => OrderFulfillmentMode.RestaurantCourier, _ => null },
        Payment switch { Cash => PaymentMethod.Cash, Card => PaymentMethod.CreditCard, MealCard => PaymentMethod.MealCard, _ => null },
        OwnChannelMealCards.Brands.Where(b => MealCardNames.Get(b) == Brand).Select(b => (MealCardBrand?)b).FirstOrDefault(),
        // What is no amount goes on as one below every total, so the order is refused at this field.
        string.IsNullOrWhiteSpace(CashGiven) ? null : OwnChannelAmount.TryParse(CashGiven, out var given) ? given : decimal.MinusOne,
        CustomerName,
        CustomerPhone,
        Area,
        Address,
        Directions,
        Note,
        Total,
        // A line that is not one stays in the list, so the order is refused instead of placed without it.
        Lines?.Select(l => l is null
            ? new OwnChannelCartLine(Guid.Empty, 0, null, null)
            : new OwnChannelCartLine(l.ProductId, l.Quantity, l.OptionIds, l.Note)).ToList());
}

/// <summary>Why no order was placed.</summary>
/// <param name="Fields">The fields to correct with their messages, by <see cref="StorefrontField"/> name.</param>
public sealed record StorefrontRefusal(string Code, string Message, IReadOnlyDictionary<string, string>? Fields = null);
