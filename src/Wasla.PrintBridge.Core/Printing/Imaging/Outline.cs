using System.Numerics;

namespace Wasla.PrintBridge.Printing.Imaging;

/// <summary>
/// A filled shape as straight lines, y downwards. Curves are flattened when they are added, so painting only walks lines.
/// It uses no Windows graphics call: the receipt is drawn by the service, and System.Drawing is not supported in one.
/// </summary>
internal sealed class Outline
{
    /// <summary>Lines in place of one curve. Enough for the largest figures of the receipt, 84 dots high.</summary>
    private const int CurveSteps = 8;

    /// <summary>
    /// How much of a dot the shape must cover to be printed. The approved drawing's own limit: its dots are black below a
    /// brightness of 140 of 255.
    /// </summary>
    private const float BlackFrom = 115f / 255f;

    private readonly List<(Vector2 From, Vector2 To)> _lines = [];
    private Vector2 _start;
    private Vector2 _current;

    public void MoveTo(Vector2 point)
    {
        Close();
        _start = _current = point;
    }

    public void LineTo(Vector2 point)
    {
        _lines.Add((_current, point));
        _current = point;
    }

    public void QuadraticTo(Vector2 control, Vector2 end)
    {
        var start = _current;
        for (var step = 1; step <= CurveSteps; step++)
        {
            var t = step / (float)CurveSteps;
            LineTo(Vector2.Lerp(Vector2.Lerp(start, control, t), Vector2.Lerp(control, end, t), t));
        }
    }

    public void CubicTo(Vector2 first, Vector2 second, Vector2 end)
    {
        var start = _current;
        for (var step = 1; step <= CurveSteps; step++)
        {
            var t = step / (float)CurveSteps;
            var middle = Vector2.Lerp(first, second, t);
            LineTo(Vector2.Lerp(
                Vector2.Lerp(Vector2.Lerp(start, first, t), middle, t),
                Vector2.Lerp(middle, Vector2.Lerp(second, end, t), t),
                t));
        }
    }

    public void Close()
    {
        if (_current != _start)
            LineTo(_start);
    }

    /// <summary>An empty box with walls of <paramref name="wall"/>.</summary>
    public void AddBox(Vector2 corner, Vector2 opposite, float wall)
    {
        var (min, max) = (Vector2.Min(corner, opposite), Vector2.Max(corner, opposite));
        AddRectangle(min, max);
        // The other way round, so it takes the inside out again.
        AddRectangle(new Vector2(max.X - wall, min.Y + wall), new Vector2(min.X + wall, max.Y - wall));
    }

    private void AddRectangle(Vector2 first, Vector2 opposite)
    {
        MoveTo(first);
        LineTo(new Vector2(opposite.X, first.Y));
        LineTo(opposite);
        LineTo(new Vector2(first.X, opposite.Y));
        Close();
    }

    /// <summary>One shape of all <paramref name="parts"/>, moved by <paramref name="shift"/>.</summary>
    public static Outline Join(IEnumerable<Outline> parts, Vector2 shift)
    {
        var joined = new Outline();
        foreach (var part in parts)
            joined._lines.AddRange(part._lines.Select(line => (line.From + shift, line.To + shift)));
        return joined;
    }

    /// <summary>The highest and lowest point, or (0, 0) for an empty shape.</summary>
    public (float Top, float Bottom) VerticalExtent() =>
        _lines.Count == 0
            ? (0, 0)
            : (_lines.Min(l => Math.Min(l.From.Y, l.To.Y)), _lines.Max(l => Math.Max(l.From.Y, l.To.Y)));

    /// <summary>
    /// Blackens the dots the shape covers, after scaling it and moving its origin to <paramref name="origin"/>. Each dot's
    /// covered area is summed exactly from the lines (a signed area accumulated along the row), then compared once.
    /// </summary>
    /// <param name="thicker">Makes every stroke one dot thicker: to the right, or inwards where the paper ends.</param>
    public void Paint(ReceiptImage image, Vector2 origin, float scale, bool thicker = false)
    {
        if (_lines.Count == 0)
            return;

        var min = new Vector2(float.MaxValue);
        var max = new Vector2(float.MinValue);
        foreach (var (from, to) in _lines)
        {
            min = Vector2.Min(min, Vector2.Min(from, to));
            max = Vector2.Max(max, Vector2.Max(from, to));
        }

        var left = (int)MathF.Floor(origin.X + min.X * scale);
        var top = (int)MathF.Floor(origin.Y + min.Y * scale);
        var width = (int)MathF.Ceiling(origin.X + max.X * scale) - left + 1;
        var height = (int)MathF.Ceiling(origin.Y + max.Y * scale) - top + 1;
        var stride = width + 2;
        var area = new float[stride * height];
        var shift = origin - new Vector2(left, top);
        foreach (var (from, to) in _lines)
            AddLine(area, stride, from * scale + shift, to * scale + shift);

        for (var y = 0; y < height; y++)
        {
            var covered = 0f;
            var stroke = -1;
            for (var x = 0; x <= width; x++)
            {
                covered += area[y * stride + x];
                if (x < width && MathF.Abs(covered) >= BlackFrom)
                {
                    image.Blacken(left + x, top + y);
                    stroke = stroke < 0 ? x : stroke;
                }
                else if (stroke >= 0)
                {
                    if (thicker)
                        image.Blacken(left + x < image.Width ? left + x : left + stroke - 1, top + y);
                    stroke = -1;
                }
            }
        }
    }

    /// <summary>
    /// Adds a line's effect on the covered area: for each row it crosses, the change at the dots it passes and at the dot
    /// after them, so that a running sum along the row gives every dot's area.
    /// </summary>
    private static void AddLine(float[] area, int stride, Vector2 from, Vector2 to)
    {
        if (from.Y == to.Y)
            return;

        var direction = from.Y < to.Y ? 1f : -1f;
        var (upper, lower) = from.Y < to.Y ? (from, to) : (to, from);
        var slope = (lower.X - upper.X) / (lower.Y - upper.Y);
        var x = upper.X;
        for (var row = (int)upper.Y; row < (int)MathF.Ceiling(lower.Y); row++)
        {
            var drop = Math.Min(row + 1, lower.Y) - Math.Max(row, upper.Y);
            var next = x + slope * drop;
            var height = drop * direction;
            var (start, end) = x < next ? (x, next) : (next, x);
            var first = (int)start;
            var last = (int)MathF.Ceiling(end);
            var at = row * stride;
            if (last <= first + 1)
            {
                var middle = 0.5f * (x + next) - first;
                area[at + first] += height - height * middle;
                area[at + first + 1] += height * middle;
            }
            else
            {
                var perDot = 1f / (end - start);
                var startIn = start - first;
                var endIn = end - last + 1f;
                var inFirst = 0.5f * perDot * (1f - startIn) * (1f - startIn);
                var inLast = 0.5f * perDot * endIn * endIn;
                area[at + first] += height * inFirst;
                if (last == first + 2)
                {
                    area[at + first + 1] += height * (1f - inFirst - inLast);
                }
                else
                {
                    var second = perDot * (1.5f - startIn);
                    area[at + first + 1] += height * (second - inFirst);
                    for (var dot = first + 2; dot < last - 1; dot++)
                        area[at + dot] += height * perDot;
                    var before = second + (last - first - 3) * perDot;
                    area[at + last - 1] += height * (1f - before - inLast);
                }

                area[at + last] += height * inLast;
            }

            x = next;
        }
    }
}
