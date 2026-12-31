namespace Wasla.PrintBridge.Printing.Imaging;

/// <summary>
/// A black and white picture, one bit for each printer dot, in the order ESC/POS takes it: rows from the top, the left dot
/// of eight in the highest bit, 1 for black.
/// </summary>
public sealed class ReceiptImage
{
    private readonly byte[] _bits;

    public ReceiptImage(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        Width = width;
        Height = height;
        BytesPerRow = (width + 7) / 8;
        _bits = new byte[BytesPerRow * height];
    }

    public int Width { get; }

    public int Height { get; }

    public int BytesPerRow { get; }

    public ReadOnlySpan<byte> Rows(int first, int count) => _bits.AsSpan(first * BytesPerRow, count * BytesPerRow);

    public bool IsBlack(int x, int y) => (_bits[y * BytesPerRow + (x >> 3)] & (0x80 >> (x & 7))) != 0;

    /// <summary>Blackens a dot; one outside the picture is ignored.</summary>
    public void Blacken(int x, int y)
    {
        if (x >= 0 && x < Width && y >= 0 && y < Height)
            _bits[y * BytesPerRow + (x >> 3)] |= (byte)(0x80 >> (x & 7));
    }

    public void BlackenRectangle(int x, int y, int width, int height)
    {
        for (var row = y; row < y + height; row++)
        {
            for (var column = x; column < x + width; column++)
                Blacken(column, row);
        }
    }
}
