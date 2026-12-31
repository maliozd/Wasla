using Wasla.PrintBridge.Localization;
using Wasla.PrintBridge.Configuration;
using Wasla.PrintBridge.Setup;

namespace Wasla.PrintBridge.WebShell;

/// <summary>
/// One labelled value of a confirmation; <see cref="LeftToRight"/> keeps versions unmirrored. <see cref="Address"/> is a
/// second, quieter line under the value and always reads left to right.
/// </summary>
internal readonly record struct ShellConfirmDetail(string Label, string Value, bool LeftToRight = false, string? Address = null);

/// <summary>
/// A native confirmation in the app's design, for actions the page must not be able to confirm by itself
/// (resetting the connection, turning test mode on, moving to another restaurant from a setup link, starting an update).
/// Cancel has the initial focus and answers Escape, and closing the window cancels too, so an accidental Enter never
/// confirms a harmful action.
/// </summary>
internal sealed class ShellConfirmDialog : Form
{
    private const int ContentWidth = 420;
    private readonly bool _dark;

    private ShellConfirmDialog(
        string title,
        string message,
        string confirmText,
        string cancelText,
        bool rightToLeft,
        bool dark,
        IReadOnlyList<ShellConfirmDetail>? details = null,
        ShellButtonKind confirmKind = ShellButtonKind.Danger,
        bool messageLast = false)
    {
        _dark = dark;
        var palette = ShellPalette.For(dark);
        Text = PrintBridgePaths.ProductDisplayName;
        AccessibleName = title;
        AccessibleDescription = message;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        ShowIcon = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = palette.Surface;
        ForeColor = palette.Text;
        Font = ShellWindowTheme.BodyFont();
        if (rightToLeft)
        {
            RightToLeft = RightToLeft.Yes;
            RightToLeftLayout = true;
        }

        var layout = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Padding = new Padding(22, 20, 22, 18),
            BackColor = palette.Surface
        };

        layout.Controls.Add(ShellDialogPaint.Heading(title, ContentWidth, palette));
        Message = new Label
        {
            Text = message,
            AutoSize = true,
            UseMnemonic = false,
            MaximumSize = new Size(ContentWidth, 0),
            ForeColor = palette.Text,
            Margin = new Padding(0, 0, 0, 16)
        };
        if (!messageLast)
            layout.Controls.Add(Message);
        if (details is { Count: > 0 })
            layout.Controls.Add(BuildDetails(details, palette));
        if (messageLast)
            layout.Controls.Add(Message);

        Confirm = new ShellDialogButton(confirmKind, palette) { Text = confirmText, DialogResult = DialogResult.OK, Margin = Padding.Empty };
        Cancel = new ShellDialogButton(ShellButtonKind.Secondary, palette) { Text = cancelText, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            WrapContents = false,
            Dock = DockStyle.Fill,
            Margin = Padding.Empty
        };
        // The right-to-left flow puts the way on at the trailing edge, as the page does.
        buttons.Controls.Add(Confirm);
        buttons.Controls.Add(Cancel);
        Cancel.TabIndex = 0;
        Confirm.TabIndex = 1;
        layout.Controls.Add(buttons);

        Controls.Add(layout);
        CancelButton = Cancel;
        ActiveControl = Cancel;
    }

    internal Button Confirm { get; }

    internal Button Cancel { get; }

    internal Label Message { get; }

    /// <summary>The value labels of the details, in order (for tests).</summary>
    internal List<Label> DetailValues { get; } = [];

    public static bool Ask(
        IWin32Window owner,
        string title,
        string message,
        string confirmText,
        string cancelText,
        bool rightToLeft,
        bool dark)
    {
        using var dialog = new ShellConfirmDialog(title, message, confirmText, cancelText, rightToLeft, dark);
        return dialog.ShowDialog(owner) == DialogResult.OK;
    }

    /// <summary>
    /// The confirmation before a setup link moves Print Bridge to another restaurant (WAS-91): the restaurants as the
    /// server verified them and both servers, nothing secret. It defaults to Cancel; only the confirm button approves.
    /// </summary>
    public static ShellConfirmDialog ForConnectionTransfer(
        PrintBridgeConnectionTransferConsentRequest request,
        PrintBridgeLocalizer localizer,
        bool rightToLeft,
        bool dark)
    {
        var current = NameOrUnknown(request.CurrentTenantName, localizer);
        var target = NameOrUnknown(request.TargetTenantName, localizer);
        return new ShellConfirmDialog(
            localizer["Auto.Transfer.Title"],
            localizer.GetString("Auto.Transfer.Message", current, target),
            localizer["Auto.Transfer.Confirm"],
            localizer["Shell.Action.Cancel"],
            rightToLeft,
            dark,
            [
                new(localizer["Auto.Transfer.CurrentRestaurant"], current, Address: request.CurrentServer),
                new(localizer["Auto.Transfer.NewRestaurant"], target, Address: request.TargetServer)
            ],
            ShellButtonKind.Primary,
            messageLast: true);
    }

    /// <summary>
    /// The confirmation before an update (WAS-63): the installed and the new version, and what happens next. It defaults to
    /// Cancel like every confirmation; the confirm button is the primary action, since nothing is lost by updating.
    /// </summary>
    public static ShellConfirmDialog ForUpdate(
        string installedVersion,
        string newVersion,
        PrintBridgeLocalizer localizer,
        bool rightToLeft,
        bool dark) =>
        new(
            localizer["Shell.Update.ConfirmTitle"],
            localizer["Shell.Update.ConfirmMessage"],
            localizer["Shell.Update.Confirm"],
            localizer["Shell.Action.Cancel"],
            rightToLeft,
            dark,
            [
                new(localizer["Shell.Update.Installed"], installedVersion, LeftToRight: true),
                new(localizer["Shell.Update.NewVersion"], newVersion, LeftToRight: true)
            ],
            ShellButtonKind.Primary);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ShellWindowTheme.TryApplyTitleBar(Handle, _dark);
    }

    private TableLayoutPanel BuildDetails(IReadOnlyList<ShellConfirmDetail> details, ShellPalette palette)
    {
        var table = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            BackColor = palette.SurfaceMuted,
            MinimumSize = new Size(ContentWidth, 0),
            Padding = new Padding(12, 10, 12, 10),
            Margin = new Padding(0, 0, 0, 18)
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        foreach (var detail in details)
        {
            var label = new Label
            {
                Text = detail.Label,
                AutoSize = true,
                ForeColor = palette.TextSecondary,
                BackColor = palette.SurfaceMuted,
                Margin = new Padding(0, 3, 14, 3)
            };
            var value = new Label
            {
                Text = detail.Value,
                AutoSize = true,
                UseMnemonic = false,
                MaximumSize = new Size(ContentWidth - 170, 0),
                Font = ShellWindowTheme.StrongFont(),
                ForeColor = palette.Text,
                BackColor = palette.SurfaceMuted,
                Margin = new Padding(0, 3, 0, 3),
                AccessibleName = detail.Label,
                AccessibleDescription = detail.Value
            };

            // An address reads left to right in every language, also inside a mirrored dialog.
            if (detail.LeftToRight)
                value.RightToLeft = RightToLeft.No;

            table.Controls.Add(label);
            table.Controls.Add(value);
            DetailValues.Add(value);
            if (detail.Address is not { } address)
                continue;

            value.Margin = new Padding(0, 3, 0, 0);
            var line = new Label
            {
                Text = address,
                AutoSize = true,
                UseMnemonic = false,
                MaximumSize = value.MaximumSize,
                ForeColor = palette.TextSecondary,
                BackColor = palette.SurfaceMuted,
                Margin = new Padding(0, 0, 0, 6),
                RightToLeft = RightToLeft.No,
                AccessibleName = detail.Label,
                AccessibleDescription = address
            };
            table.Controls.Add(new Label { AutoSize = true, Margin = Padding.Empty, BackColor = palette.SurfaceMuted });
            table.Controls.Add(line);
            DetailValues.Add(line);
        }

        return table;
    }

    private static string NameOrUnknown(string name, PrintBridgeLocalizer localizer) =>
        string.IsNullOrWhiteSpace(name) ? localizer["Auto.Transfer.UnknownRestaurant"] : name;
}
