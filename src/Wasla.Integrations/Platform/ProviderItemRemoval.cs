namespace Wasla.Integrations.Platform;

/// <summary>
/// Units of one order line to take out (WAS-375). <paramref name="Line"/> is the zero-based position among the lines the
/// client returned for the order (<see cref="Dtos.ExternalOrderDto.Items"/>); the product name and the quantity the host
/// has stored for it let the client refuse a choice that was made on other lines.
/// </summary>
public sealed record ProviderItemRemoval(int Line, string ProductName, int CurrentQuantity, int Quantity);
