namespace Wasla.Integrations.Platform.Dtos;

public sealed record ExternalOrderItemDto(
    string ExternalItemId,
    string ProductName,
    int Quantity,
    decimal UnitPrice,
    decimal TotalPrice,
    string? Notes,
    IReadOnlyCollection<ExternalOrderItemOptionDto> Options)
{
    /// <summary>
    /// What the customer wants when the item is not available (Yemeksepeti <c>itemUnavailabilityHandling</c>), when the
    /// payload states a value the client knows. Null never counts as a change of a stored item.
    /// </summary>
    public ProviderItemUnavailabilityHandling? UnavailabilityHandling { get; init; }
}

