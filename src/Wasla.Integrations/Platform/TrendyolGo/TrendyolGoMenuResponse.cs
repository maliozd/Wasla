using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wasla.Integrations.Platform.TrendyolGo;

/// <summary>
/// The answer of <c>GET /integrator/product/meal/suppliers/{supplierId}/stores/{storeId}/products</c>, as the Trendyol GO
/// documentation shows it ("Menülerin Alınması", read 2026-12-01; WAS-271). Fields Wasla does not use are not modelled:
/// <c>originalPrice</c> (always null on stores moved by the Uber Eats migration), <c>storePrice</c> and the image.
/// </summary>
internal sealed class TrendyolGoMenuResponse
{
    public List<TrendyolGoMenuSection?>? Sections { get; set; }

    public List<TrendyolGoMenuProduct?>? Products { get; set; }

    public List<TrendyolGoMenuIngredient?>? Ingredients { get; set; }

    public List<TrendyolGoMenuModifierGroup?>? ModifierGroups { get; set; }
}

internal sealed class TrendyolGoMenuSection
{
    public TrendyolGoId? Id { get; set; }

    public string? Name { get; set; }

    public int? Position { get; set; }

    public string? Status { get; set; }

    /// <summary>References to <see cref="TrendyolGoMenuResponse.Products"/>: an id and a position, no status.</summary>
    public List<TrendyolGoMenuReference?>? Products { get; set; }
}

internal sealed class TrendyolGoMenuProduct
{
    public TrendyolGoId? Id { get; set; }

    public string? Name { get; set; }

    public string? Description { get; set; }

    /// <summary>The current price. On a store moved by the Uber Eats migration it is 0 when no price is set.</summary>
    public decimal? SellingPrice { get; set; }

    public string? Status { get; set; }

    public List<TrendyolGoId?>? Ingredients { get; set; }

    public List<TrendyolGoId?>? ExtraIngredients { get; set; }

    /// <summary>References to <see cref="TrendyolGoMenuResponse.ModifierGroups"/>: an id and a position.</summary>
    public List<TrendyolGoMenuReference?>? ModifierGroups { get; set; }
}

internal sealed class TrendyolGoMenuIngredient
{
    public TrendyolGoId? Id { get; set; }

    public string? Name { get; set; }

    public string? Status { get; set; }
}

internal sealed class TrendyolGoMenuModifierGroup
{
    public TrendyolGoId? Id { get; set; }

    public string? Name { get; set; }

    /// <summary>Not documented for modifier groups; read when present.</summary>
    public string? Status { get; set; }

    public int? Min { get; set; }

    public int? Max { get; set; }

    public List<TrendyolGoModifierProduct?>? ModifierProducts { get; set; }
}

/// <summary>An option of a modifier group: a product id, its position and its price inside the group. No name or status.</summary>
internal sealed class TrendyolGoModifierProduct
{
    public TrendyolGoId? Id { get; set; }

    public int? Position { get; set; }

    public decimal? Price { get; set; }
}

internal sealed class TrendyolGoMenuReference
{
    public TrendyolGoId? Id { get; set; }

    public int? Position { get; set; }
}

/// <summary>
/// A Trendyol GO id, which the documentation shows as a JSON number. A whole number is kept as its exact digits (no
/// rounding through a floating-point type) and a string as it is; any other JSON value makes the answer unreadable.
/// </summary>
[JsonConverter(typeof(TrendyolGoIdJsonConverter))]
internal readonly record struct TrendyolGoId(string Value);

internal sealed class TrendyolGoIdJsonConverter : JsonConverter<TrendyolGoId>
{
    private const int MaxDigits = 64;

    public override TrendyolGoId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                return new TrendyolGoId(reader.GetString() ?? string.Empty);
            case JsonTokenType.Number:
                var raw = reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan.ToArray();
                if (raw.Length is > 0 and <= MaxDigits && raw.All(b => b is >= (byte)'0' and <= (byte)'9'))
                    return new TrendyolGoId(Encoding.ASCII.GetString(raw));
                throw new JsonException("A Trendyol GO id must be a whole number or a string.");
            default:
                throw new JsonException("A Trendyol GO id must be a whole number or a string.");
        }
    }

    public override void Write(Utf8JsonWriter writer, TrendyolGoId value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Value);
}
