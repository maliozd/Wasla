namespace Wasla.Application.Abstractions.Printing;

/// <summary>
/// What a Print Bridge device may read and change about receipts besides its jobs: the content of a receipt (WAS-362) and
/// the restaurant's receipt settings (WAS-363). The settings are the ones of the web panel; there is no second copy.
/// The tenant always comes from the device's token.
/// </summary>
public interface IPrintBridgeReceiptService
{
    /// <summary>
    /// The stored payload of one receipt job of the tenant: what a device was given to print. Null for a job that is not
    /// the tenant's.
    /// </summary>
    Task<string?> GetPayloadAsync(Guid tenantId, Guid printJobId, CancellationToken ct);

    Task<PrintBridgeReceiptSettings> GetSettingsAsync(Guid tenantId, string? tenantDisplayName, CancellationToken ct);

    /// <summary>
    /// Saves <paramref name="change"/> when the settings are still the ones it started from; otherwise nothing is saved and
    /// the result carries the current settings, so a newer change made in the web panel is not undone unseen.
    /// </summary>
    Task<PrintBridgeReceiptSettingsUpdate> UpdateSettingsAsync(
        Guid tenantId,
        string? tenantDisplayName,
        PrintBridgeReceiptSettingsChange change,
        CancellationToken ct);
}

/// <param name="Version">Stands for exactly these settings; a change names the version it started from.</param>
/// <param name="Fields">Whether each of <see cref="ReceiptFieldNames.All"/> is printed.</param>
/// <param name="TextSize">One of <see cref="ReceiptTextSizes"/>; Normal, which it prints, for a server that does not know it.</param>
/// <param name="TextWeight">One of <see cref="ReceiptTextWeights"/>, likewise.</param>
public sealed record PrintBridgeReceiptSettings(
    string Version,
    IReadOnlyDictionary<string, bool> Fields,
    string Language,
    string? HeaderText,
    string? FooterText,
    string TextSize = ReceiptTextSizes.Normal,
    string TextWeight = ReceiptTextWeights.Normal);

/// <param name="Fields">A field that is missing keeps its value: an older Print Bridge does not know newer fields.</param>
/// <param name="TextSize">Null, from an older Print Bridge, and an unknown value keep the saved one.</param>
/// <param name="TextWeight">Likewise.</param>
public sealed record PrintBridgeReceiptSettingsChange(
    string? Version,
    IReadOnlyDictionary<string, bool>? Fields,
    string? Language,
    string? HeaderText,
    string? FooterText,
    string? TextSize = null,
    string? TextWeight = null);

/// <param name="Saved">False when the settings had changed meanwhile; <paramref name="Settings"/> are then the current ones.</param>
public sealed record PrintBridgeReceiptSettingsUpdate(bool Saved, PrintBridgeReceiptSettings Settings);

/// <summary>The names Print Bridge and the server use for the optional parts of a receipt.</summary>
public static class ReceiptFieldNames
{
    /// <summary>The small Wasla logo at the top of the receipt Print Bridge draws (WAS-80).</summary>
    public const string WaslaLogo = "waslaLogo";
    public const string RestaurantName = "restaurantName";
    public const string PlatformName = "platformName";
    public const string ReceivedTime = "receivedTime";
    public const string PaymentMethod = "paymentMethod";
    public const string CustomerName = "customerName";
    public const string CustomerPhone = "customerPhone";
    public const string DeliveryAddress = "deliveryAddress";
    public const string ProductNotes = "productNotes";
    public const string ProductOptions = "productOptions";
    public const string Subtotal = "subtotal";
    public const string Discount = "discount";
    public const string DeliveryFee = "deliveryFee";
    public const string FooterMessage = "footerMessage";

    public static readonly IReadOnlyList<string> All =
    [
        WaslaLogo, RestaurantName, PlatformName, ReceivedTime, PaymentMethod,
        CustomerName, CustomerPhone, DeliveryAddress,
        ProductNotes, ProductOptions,
        Subtotal, Discount, DeliveryFee,
        FooterMessage
    ];
}
