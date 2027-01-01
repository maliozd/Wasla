using System.Buffers.Binary;
using System.Text;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>Product photos for tests (WAS-427): complete JPEG files by structure, with no real picture in them.</summary>
internal static class ProductPhotoTestKit
{
    /// <summary>Stands in every kind of metadata of <see cref="Jpeg"/>, as a phone writes the place into a photo.</summary>
    public const string Place = "GPS 41.0082 N 28.9784 E";

    /// <param name="mark">Makes photos of one size differ.</param>
    /// <param name="withPlace">With Exif, XMP, a colour profile, a comment and trailing bytes that name <see cref="Place"/>.</param>
    public static byte[] Jpeg(int width, int height, byte mark = 1, bool withPlace = true, byte frame = 0xC0)
    {
        using var file = new MemoryStream();
        file.Write([0xFF, 0xD8]);
        Segment(file, 0xE0, [.. "JFIF\0"u8, 1, 1, 0, 0, 1, 0, 1, 0, 0]);
        if (withPlace)
        {
            Segment(file, 0xE1, [.. "Exif\0\0"u8, .. Encoding.ASCII.GetBytes(Place)]);
            Segment(file, 0xE1, [.. "http://ns.adobe.com/xap/1.0/\0"u8, .. Encoding.ASCII.GetBytes(Place)]);
            Segment(file, 0xE2, [.. "ICC_PROFILE\0"u8, .. Encoding.ASCII.GetBytes(Place)]);
            Segment(file, 0xFE, Encoding.ASCII.GetBytes(Place));
        }

        Segment(file, 0xDB, [0, .. Enumerable.Repeat(mark, 64)]);
        var size = new byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(size, (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(size.AsSpan(2), (ushort)width);
        Segment(file, frame, [8, .. size, 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1]);
        Segment(file, 0xC4, [0, .. new byte[16]]);
        Segment(file, 0xDA, [3, 1, 0, 2, 0x11, 3, 0x11, 0, 0x3F, 0]);
        // Compressed data with a stuffed byte and a restart marker, neither of which ends it.
        file.Write([mark, 0xFF, 0x00, 0x12, 0xFF, 0xD0, 0x34]);
        file.Write([0xFF, 0xD9]);
        if (withPlace)
            file.Write(Encoding.ASCII.GetBytes(Place));
        return file.ToArray();
    }

    public static ProductPhotoInput Photo(byte mark = 1, bool withPlace = true) => new(
        Jpeg(ProductPhotoRules.SmallSide, ProductPhotoRules.SmallSide, mark, withPlace),
        Jpeg(ProductPhotoRules.LargeSide, ProductPhotoRules.LargeSide, mark, withPlace),
        Jpeg(1600, 1200, mark, withPlace),
        new ProductPhotoCrop(4674, 5000, 120));

    /// <summary>The photo's fields in the product form, as the browser sends them.</summary>
    public static IEnumerable<KeyValuePair<string, string>> Fields(ProductPhotoInput photo) =>
    [
        new("Photo.Small", Convert.ToBase64String(photo.Small)), new("Photo.Large", Convert.ToBase64String(photo.Large)), new("Photo.Source", Convert.ToBase64String(photo.Source)),
        new("Photo.CenterX", $"{photo.Crop.CenterX}"), new("Photo.CenterY", $"{photo.Crop.CenterY}"), new("Photo.Zoom", $"{photo.Crop.Zoom}"), new("Photo.Remove", "false")
    ];

    public static bool NamesThePlace(byte[] content) => content.AsSpan().IndexOf(Encoding.ASCII.GetBytes(Place)) >= 0;

    private static void Segment(MemoryStream file, byte marker, ReadOnlySpan<byte> body)
    {
        var length = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)(body.Length + 2));
        file.Write([0xFF, marker]);
        file.Write(length);
        file.Write(body);
    }
}
