using System.Drawing.Drawing2D;
using Wasla.PrintBridge.WebShell;

namespace Wasla.PrintBridge.UI;

/// <summary>The first line of the tray menu: a dot and what the printer is doing. It is read, not clicked.</summary>
internal sealed class TrayStatusMenuItem : ToolStripMenuItem
{
    private const int ImageSize = 32;
    private const int DotSize = 18;

    public TrayStatusMenuItem() => Enabled = false;

    /// <summary>The dot of a <see cref="ShellPrintingTones"/> value, in the colours of the app window. The text always says the same.</summary>
    public static Bitmap CreateDot(string tone)
    {
        var palette = ShellPalette.Light;
        var color = tone switch
        {
            ShellPrintingTones.Ok => palette.Success,
            ShellPrintingTones.Attention => Color.FromArgb(0x8A, 0x5A, 0x12),
            _ => palette.TextSecondary
        };

        var bitmap = new Bitmap(ImageSize, ImageSize);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var brush = new SolidBrush(color);
        graphics.FillEllipse(brush, (ImageSize - DotSize) / 2f, (ImageSize - DotSize) / 2f, DotSize, DotSize);
        return bitmap;
    }
}

/// <summary>The standard menu look, except that the status line keeps the colour of its dot although it cannot be clicked.</summary>
internal sealed class TrayMenuRenderer : ToolStripProfessionalRenderer
{
    protected override void OnRenderItemImage(ToolStripItemImageRenderEventArgs e)
    {
        if (e.Item is TrayStatusMenuItem && e.Image is { } dot)
            e.Graphics.DrawImage(dot, e.ImageRectangle);
        else
            base.OnRenderItemImage(e);
    }
}
