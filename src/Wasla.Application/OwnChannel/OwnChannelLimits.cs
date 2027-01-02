namespace Wasla.Application.OwnChannel;

/// <summary>The lengths, counts and amounts of the own channel. The text lengths are those of the columns.</summary>
public static class OwnChannelLimits
{
    public const int CategoryName = 100;
    public const int ProductName = 200;
    public const int ProductDescription = 1000;
    public const int OptionName = 100;
    public const int Categories = 50;
    public const int Products = 500;
    public const int OptionGroups = 20;
    public const int OptionsPerGroup = 50;
    public const decimal MaxPrice = 100_000m;

    public const int ContactPhone = 20;
    public const int PickupAddress = 500;
    public const int DeliveryAreaName = 80;
    public const int DeliveryAreas = 100;

    public const int OrderLines = 50;
    public const int QuantityPerLine = 50;
    public const int LineNote = 200;
    public const int CustomerName = 100;
    public const int OrderNote = 500;
    public const int Address = 400;
    public const int AddressDirections = 300;

    /// <summary>The most cash a customer can say they will hand over.</summary>
    public const decimal CashGiven = MaxPrice;

    /// <summary>Orders one phone number may have waiting for the restaurant's answer.</summary>
    public const int WaitingOrdersPerPhone = 2;

    /// <summary>Orders a restaurant may have waiting for its answer; more would not be answered in time anyway.</summary>
    public const int WaitingOrders = 60;

    /// <summary>How long after it was placed an order's status page can be read.</summary>
    public static readonly TimeSpan StatusPageLifetime = TimeSpan.FromDays(3);
}
