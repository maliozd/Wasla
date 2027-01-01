using System.Buffers.Binary;

namespace Wasla.Application.OwnChannel;

/// <summary>
/// Reads a product photo the browser prepared and writes it again without anything but the picture (WAS-427). Only JPEG is
/// taken, because every browser can write it. The segments a decoder needs are copied one by one and nothing else is:
/// Exif (where a phone keeps the place and time), XMP, comments, colour profiles, previews and whatever follows the end of
/// the picture stay behind, whoever sent the file. The pixels are not decoded, so a file whose compressed data is damaged
/// can pass and shows as a broken picture; only the restaurant's own Owner or Manager can store one.
/// </summary>
public static class ProductPhotoImage
{
    public const string ContentType = "image/jpeg";

    /// <summary>More passes than any encoder writes; each costs the customer's phone a full decode.</summary>
    private const int MaxScans = 20;

    private const int JfifSegmentLength = 16;
    private const int AdobeSegmentLength = 14;

    /// <summary>The photo without its metadata, or null when the content is not a complete JPEG photo.</summary>
    public static CleanPhoto? Clean(ReadOnlySpan<byte> jpeg)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
            return null;

        using var clean = new MemoryStream(jpeg.Length);
        clean.Write(jpeg[..2]);
        (int Width, int Height)? size = null;
        var scans = 0;
        var at = 2;
        while (at + 2 <= jpeg.Length && jpeg[at] == 0xFF)
        {
            var marker = jpeg[at + 1];
            if (marker == 0xFF)
            {
                at++;
                continue;
            }

            if (marker == 0xD9)
            {
                clean.Write(jpeg.Slice(at, 2));
                return size is { Width: > 0, Height: > 0 } found && scans > 0 ? new CleanPhoto(clean.ToArray(), found.Width, found.Height) : null;
            }

            if (at + 4 > jpeg.Length)
                return null;
            var length = BinaryPrimitives.ReadUInt16BigEndian(jpeg[(at + 2)..]);
            if (length < 2 || at + 2 + length > jpeg.Length)
                return null;
            var segment = jpeg.Slice(at, 2 + length);
            at += segment.Length;

            switch (marker)
            {
                // The frame header: baseline, extended or progressive, 8 bits, grey or colour. A photo has one.
                case 0xC0 or 0xC1 or 0xC2:
                    if (size is not null || length < 8 || segment[4] != 8 || segment[9] is not (1 or 3))
                        return null;
                    size = (BinaryPrimitives.ReadUInt16BigEndian(segment[7..]), BinaryPrimitives.ReadUInt16BigEndian(segment[5..]));
                    clean.Write(segment);
                    break;

                // Huffman tables, quantization tables, restart interval.
                case 0xC4 or 0xDB or 0xDD:
                    clean.Write(segment);
                    break;

                case 0xDA:
                    if (size is null || ++scans > MaxScans)
                        return null;
                    clean.Write(segment);
                    var data = ScanLength(jpeg[at..]);
                    clean.Write(jpeg.Slice(at, data));
                    at += data;
                    break;

                // The two headers that say how the colours are stored, in the one form that has room for nothing else.
                case 0xE0 when length == JfifSegmentLength && segment.Slice(4, 5).SequenceEqual("JFIF\0"u8):
                case 0xEE when length == AdobeSegmentLength && segment.Slice(4, 5).SequenceEqual("Adobe"u8):
                    clean.Write(segment);
                    break;

                // Every other application segment and comment is left out.
                case >= 0xE0 and <= 0xEF or 0xFE:
                    break;

                default:
                    return null;
            }
        }

        return null;
    }

    /// <summary>The compressed data after a scan header: up to the next marker that is neither a stuffed byte nor a restart.</summary>
    private static int ScanLength(ReadOnlySpan<byte> rest)
    {
        for (var i = 0; i + 1 < rest.Length; i++)
        {
            if (rest[i] == 0xFF && rest[i + 1] is not (0x00 or 0xFF or >= 0xD0 and <= 0xD7))
                return i;
        }

        return rest.Length;
    }
}

public sealed record CleanPhoto(byte[] Content, int Width, int Height);
