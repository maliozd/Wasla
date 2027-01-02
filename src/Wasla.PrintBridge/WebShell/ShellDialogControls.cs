using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace Wasla.PrintBridge.WebShell;

internal enum ShellButtonKind
{
    Secondary,
    Primary,
    Danger,

    /// <summary>Words only, inside a field.</summary>
    Link
}

/// <summary>
/// A button drawn like the app's <c>.pb-button</c>: rounded, border first, the accent only for the main action, and a
/// visible focus ring. It stays a real Windows button, so its name, role, keyboard and Enter/Escape behaviour are the
/// standard ones. <see cref="Inactive"/> makes it look and act unavailable while keeping keyboard focus, like
/// <c>aria-disabled</c> in the page.
/// </summary>
internal sealed class ShellDialogButton : Button
{
    private readonly ShellButtonKind _kind;
    private ShellPalette _palette;
    private bool _hover;
    private bool _inactive;

    public ShellDialogButton(ShellButtonKind kind, ShellPalette palette)
    {
        _kind = kind;
        _palette = palette;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseVisualStyleBackColor = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(14, 4, 14, 4);
        MinimumSize = new Size(96, 34);
        Margin = new Padding(0, 0, 8, 0);
        Font = ShellWindowTheme.StrongFont();
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
    }

    /// <summary>Unavailable but still focusable. Clicks are ignored by the dialog while this is set.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Inactive
    {
        get => _inactive;
        set
        {
            if (_inactive == value)
                return;

            _inactive = value;
            Cursor = value ? Cursors.Default : Cursors.Hand;
            Invalidate();
        }
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnGotFocus(EventArgs e)
    {
        Invalidate();
        base.OnGotFocus(e);
    }

    protected override void OnLostFocus(EventArgs e)
    {
        Invalidate();
        base.OnLostFocus(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? _palette.Surface);

        var (fill, border, text) = Colors();
        var scale = DeviceDpi / 96F;
        var radius = 6 * scale;
        var ring = Focused ? 2 * scale : 0;
        var bounds = new RectangleF(ring + 0.5F, ring + 0.5F, Width - 2 * ring - 1, Height - 2 * ring - 1);

        using (var path = ShellDialogPaint.RoundedRectangle(bounds, radius))
        {
            using var brush = new SolidBrush(fill);
            g.FillPath(brush, path);
            using var pen = new Pen(border, 1 * scale);
            g.DrawPath(pen, path);
        }

        if (Focused)
        {
            // Matches :focus-visible in the page: a 2 px accent ring outside the control.
            var focus = new RectangleF(1, 1, Width - 2.5F, Height - 2.5F);
            using var path = ShellDialogPaint.RoundedRectangle(focus, radius + ring);
            using var pen = new Pen(_palette.Accent, 2 * scale);
            g.DrawPath(pen, path);
        }

        TextRenderer.DrawText(
            g,
            Text,
            Font,
            Rectangle.Round(bounds),
            text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine
            | (RightToLeft == RightToLeft.Yes ? TextFormatFlags.RightToLeft : TextFormatFlags.Default));
    }

    public void ApplyPalette(ShellPalette palette)
    {
        _palette = palette;
        Invalidate();
    }

    private (Color Fill, Color Border, Color Text) Colors()
    {
        var hover = _hover && !_inactive;
        var colors = _kind switch
        {
            ShellButtonKind.Primary => (hover ? _palette.ActionHover : _palette.Action, hover ? _palette.ActionHover : _palette.Action, _palette.AccentText),
            ShellButtonKind.Link => (hover ? _palette.SurfaceMuted : _palette.Surface, hover ? _palette.SurfaceMuted : _palette.Surface, _palette.AccentHover),
            ShellButtonKind.Danger => (hover ? _palette.DangerSoft : _palette.Surface, _palette.Danger, _palette.Danger),
            _ => (hover ? _palette.SurfaceMuted : _palette.Surface, hover ? _palette.Accent : _palette.BorderStrong, _palette.Text)
        };

        return _inactive
            ? (Blend(colors.Item1, _palette.Surface), Blend(colors.Item2, _palette.Surface), Blend(colors.Item3, _palette.Surface))
            : colors;
    }

    // Half-transparent look of aria-disabled buttons in the page.
    private static Color Blend(Color color, Color background) => Color.FromArgb(
        (color.R + background.R) / 2,
        (color.G + background.G) / 2,
        (color.B + background.B) / 2);
}

/// <summary>
/// The frame of an app-style text input: a rounded border that turns accent while the field has focus and danger
/// while it holds an error. The hosted <see cref="TextBox"/> has no border of its own. A button that belongs to the field
/// (show or hide the token) stands inside the frame, at its end.
/// </summary>
internal sealed class ShellInputFrame : Panel
{
    private readonly ShellDialogButton? _button;
    private ShellPalette _palette;
    private bool _invalid;

    public ShellInputFrame(TextBox input, ShellPalette palette, ShellDialogButton? button = null)
    {
        Input = input;
        _palette = palette;
        // The one-line text box keeps its own height; the padding puts it in the middle.
        Padding = new Padding(12, 10, 12, 10);
        Margin = new Padding(0, 2, 0, 2);
        Height = 40;
        BackColor = palette.Surface;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);

        input.BorderStyle = BorderStyle.None;
        input.BackColor = palette.Surface;
        input.ForeColor = palette.Text;
        input.Dock = DockStyle.Fill;
        input.GotFocus += (_, _) => Invalidate();
        input.LostFocus += (_, _) => Invalidate();
        Controls.Add(input);
        if (button is not null)
        {
            // Drawn over the frame's end, not docked: docking would push it down to the text's line.
            // As high as the inside of the frame, so the border around it stays whole.
            button.MinimumSize = new Size(0, 30);
            button.MaximumSize = new Size(200, 30);
            button.Padding = new Padding(8, 2, 8, 2);
            button.Margin = Padding.Empty;
            Controls.Add(button);
            button.BringToFront();
            _button = button;
        }

        // Clicking the padding focuses the field, as clicking anywhere in an <input> does.
        Click += (_, _) => input.Focus();
    }

    public TextBox Input { get; }

    /// <summary>What assistive technology reads with the field; an error is put before it.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Help { get; set; } = string.Empty;

    protected override void OnLayout(LayoutEventArgs levent)
    {
        if (_button is { } button)
        {
            var edge = (int)Math.Round(4 * DeviceDpi / 96F);
            // The text ends where the button starts; the button's width follows its words.
            var end = button.Width + 2 * edge;
            if (Padding.Right != end)
                Padding = Padding with { Right = end };
            button.Location = new Point(ClientSize.Width - button.Width - edge, (ClientSize.Height - button.Height) / 2);
        }

        base.OnLayout(levent);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Invalid
    {
        get => _invalid;
        set
        {
            if (_invalid == value)
                return;

            _invalid = value;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? _palette.Surface);

        var scale = DeviceDpi / 96F;
        var focused = Input.Focused;
        var width = (focused || _invalid ? 2 : 1) * scale;
        var bounds = new RectangleF(width / 2 + 0.5F, width / 2 + 0.5F, Width - width - 1, Height - width - 1);
        using var path = ShellDialogPaint.RoundedRectangle(bounds, 6 * scale);
        using var fill = new SolidBrush(_palette.Surface);
        g.FillPath(fill, path);
        using var pen = new Pen(_invalid ? _palette.Danger : focused ? _palette.Accent : _palette.BorderStrong, width);
        g.DrawPath(pen, path);
    }
}

internal static class ShellDialogPaint
{
    public static GraphicsPath RoundedRectangle(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        var diameter = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        if (diameter <= 0)
        {
            path.AddRectangle(bounds);
            return path;
        }

        path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>A window's heading. Its title bar only names the app.</summary>
    public static Label Heading(string text, int width, ShellPalette palette) => new()
    {
        Text = text,
        AutoSize = true,
        UseMnemonic = false,
        MaximumSize = new Size(width, 0),
        Font = ShellWindowTheme.StrongFont(13F),
        ForeColor = palette.Text,
        Margin = new Padding(0, 0, 0, 6)
    };
}
