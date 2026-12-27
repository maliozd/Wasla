namespace Wasla.Integrations.Platform.Dtos;

/// <summary>
/// Units of a product that the provider took out of the order and still lists as cancelled (WAS-375). They are not part of
/// <see cref="ExternalOrderDto.Items"/>, whose quantities hold only what is left.
/// </summary>
/// <param name="Line">
/// Where the product stood, as a position in <see cref="ExternalOrderDto.Items"/>: with <paramref name="IsWholeLine"/> the
/// removed line stood before that item (after the last one when it equals their count), otherwise that item is what is left.
/// </param>
public sealed record ExternalRemovedItemDto(string ProductName, int Quantity, decimal UnitPrice, int Line, bool IsWholeLine);
