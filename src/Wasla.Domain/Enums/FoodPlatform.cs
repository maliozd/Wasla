namespace Wasla.Domain.Enums;

/// <summary>
/// Where an order comes from, stored on <c>Order.Platform</c>: a food platform Wasla is connected to through a provider,
/// or the restaurant's own order page. <see cref="FoodPlatforms"/> says which is which. Numbers are stored and never
/// reused.
/// </summary>
public enum FoodPlatform
{
    Yemeksepeti = 1,
    TrendyolYemek = 3,

    /// <summary>
    /// The restaurant's own order page ("Kendi Kanalı", WAS-410). No provider stands behind it: it has no
    /// <c>PlatformConnection</c>, no provider client and nobody outside Wasla to tell about an order's steps.
    /// </summary>
    OwnChannel = 4
}
