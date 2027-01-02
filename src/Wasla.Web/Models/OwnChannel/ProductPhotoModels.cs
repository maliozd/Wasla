using System.Buffers.Text;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;

namespace Wasla.Web.Models.OwnChannel;

/// <summary>
/// The photo in the product form (WAS-427). The browser draws the pictures and sends them as text (Base64), so that a refused
/// form shows the chosen photo again like every other value; a file field would come back empty.
/// </summary>
public sealed class ProductPhotoForm
{
    public string? Small { get; set; }
    public string? Large { get; set; }
    public string? Source { get; set; }
    public int CenterX { get; set; } = ProductPhotoRules.Whole / 2;
    public int CenterY { get; set; } = ProductPhotoRules.Whole / 2;
    public int Zoom { get; set; } = ProductPhotoRules.MinZoom;

    /// <summary>The stored photo is to be removed.</summary>
    public bool Remove { get; set; }

    public bool HasPhoto => !string.IsNullOrEmpty(Small) || !string.IsNullOrEmpty(Large) || !string.IsNullOrEmpty(Source);

    /// <summary>The sent photo; text that is no picture becomes an empty one, which the service refuses.</summary>
    public ProductPhotoInput ToInput() => new(Bytes(Small), Bytes(Large), Bytes(Source), new ProductPhotoCrop(CenterX, CenterY, Zoom));

    private static byte[] Bytes(string? text)
    {
        var bytes = new byte[Base64.GetMaxDecodedFromUtf8Length(text?.Length ?? 0)];
        return Convert.TryFromBase64String(text ?? string.Empty, bytes, out var written) ? bytes[..written] : [];
    }
}

/// <summary>The photo field of the product form.</summary>
/// <param name="ProductId">Null for a new product.</param>
/// <param name="Stored">The product's photo as it is stored.</param>
public sealed record ProductPhotoFieldModel(Guid? ProductId, ProductPhotoView? Stored, ProductPhotoForm Form, string? Error);
