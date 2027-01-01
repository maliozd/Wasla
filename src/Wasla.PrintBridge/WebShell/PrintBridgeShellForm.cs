using System.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;
using Wasla.PrintBridge.Localization;
using Wasla.PrintBridge.Options;
using Wasla.PrintBridge.Services;
using Wasla.PrintBridge.UI;
using Wasla.PrintBridge.Updates;

namespace Wasla.PrintBridge.WebShell;

/// <summary>
/// Window hosting the WebView2 Print Bridge app. It applies <see cref="ShellSecurityProfile"/>, maps only the
/// packaged asset folder to the synthetic shell origin, denies every navigation, popup, permission,
/// download and external request outside that origin, and forwards page messages to <see cref="ShellBridge"/>.
/// It also owns the privileged native actions the page may request (<see cref="IShellNativeActions"/>): the
/// connection dialog and the confirmations are host windows in the app's design, never page content.
/// It is the only Print Bridge window. Closing it hides it to the tray.
/// </summary>
internal sealed class PrintBridgeShellForm : Form, IShellHost, IShellNativeActions
{
    private const int RefreshIntervalMilliseconds = 2000;

    private readonly WebView2 _webView;
    private readonly ShellBridge _bridge;
    private readonly ShellUpdates _updates;
    private readonly ShellConnectionSetup _connectionSetup;
    private readonly PrintBridgeLocalizer _localizer;
    private readonly PrintBridgeCultureService _cultureService;
    private readonly ShellSecurityProfile _profile;
    private readonly ILogger _logger;
    private readonly System.Windows.Forms.Timer _refreshTimer;
    private readonly IPrintBridgeEngine _engine;
    private readonly IPrintBridgeSettingsView _settings;
    private bool _useDarkPalette;
    private string _theme;
    private bool _windowActive;
    private Form? _openDialog;

    private CoreWebView2Environment? _environment;
    private Task? _initialization;
    private bool _unavailableRaised;

    /// <param name="updates">The service's update state and commands (WAS-63); <see cref="ShellUpdates.None"/> when there are none.</param>
    /// <param name="setupLauncher">Starts the verified setup; tests replace it.</param>
    /// <param name="setupVerifier">Checks the staged setup before it starts; tests replace it.</param>
    public PrintBridgeShellForm(
        IPrintBridgeEngine engine,
        IPrintBridgeSettingsView settings,
        IPrinterCatalog printers,
        IShellPrinterSettings printerSettings,
        IShellOperationalSettings operationalSettings,
        ShellConnectionSetup connectionSetup,
        PrintBridgeLocalizer localizer,
        PrintBridgeCultureService cultureService,
        IShellLanguageSwitcher languageSwitcher,
        string? webView2Version,
        ILogger logger,
        IPrintBridgeUpdates updates,
        IShellSetupLauncher? setupLauncher = null,
        IShellSetupVerifier? setupVerifier = null)
    {
        _connectionSetup = connectionSetup;
        _localizer = localizer;
        _cultureService = cultureService;
        _logger = logger;
        _profile = ShellSecurityProfile.ForCurrentBuild;
        _engine = engine;
        _settings = settings;
        _theme = UiThemes.Normalize(settings.Ui.Theme);
        _useDarkPalette = ShellWindowTheme.IsDark(_theme);

        var canvas = ShellPalette.For(_useDarkPalette).Canvas;
        Text = _localizer["Common.AppTitle"];
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        // Tall enough for a usual receipt without scrolling; a smaller screen gets less (OnLoad).
        ClientSize = new Size(760, 840);
        MinimumSize = new Size(420, 420);
        BackColor = canvas;
        ShowInTaskbar = true;
        if (WaslaAppIcon.Instance is { } icon)
            Icon = icon;

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = canvas,
            AllowExternalDrop = _profile.AllowExternalDrop
        };
        Controls.Add(_webView);

        var history = new ShellHistory(engine, localizer, cultureService);
        _updates = new ShellUpdates(
            updates,
            engine,
            this,
            setupLauncher ?? ShellSetupLauncher.Instance,
            setupVerifier ?? ShellSetupVerifier.Instance,
            localizer,
            cultureService,
            logger);
        var operations = new ShellOperations(
            engine, printers, printerSettings, operationalSettings, this, history, settings, localizer, logger, updates: _updates);
        _bridge = new ShellBridge(
            engine,
            new ShellSnapshotFactory(
                localizer,
                cultureService,
                history.Receipts,
                settings,
                printers,
                () => operations.Busy,
                webView2Version,
                UserPrinterProbe.IsInstalledForThisUser,
                operations.UpdateView),
            this,
            languageSwitcher,
            cultureService,
            operations,
            history,
            new ShellReceiptCommands(engine, history, localizer),
            logger);

        _refreshTimer = new System.Windows.Forms.Timer { Interval = RefreshIntervalMilliseconds };
        _refreshTimer.Tick += (_, _) => _bridge.Refresh();

        _engine.StatusChanged += OnEngineStateChanged;
        _cultureService.CultureChanged += OnCultureChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    /// <summary>Raised once when the shell cannot run; the tray then shows the WebView2 Runtime recovery notice.</summary>
    public event EventHandler? ShellUnavailable;

    /// <summary>
    /// True while the page can receive messages. A window hidden to the tray still receives them, so the result
    /// of an operation that finishes after the window was closed is never lost.
    /// </summary>
    public bool IsAvailable =>
        !IsDisposed && _webView.CoreWebView2 is not null && !_unavailableRaised;

    /// <summary>For the real-runtime integration tests only.</summary>
    internal CoreWebView2? CoreWebView2ForTests => _webView.CoreWebView2;

    internal ShellBridge BridgeForTests => _bridge;

    internal ShellUpdates UpdatesForTests => _updates;

    internal Task? InitializationForTests => _initialization;

    /// <summary>
    /// For tests: startup fails before any browser process is launched, through the same path as a broken runtime.
    /// (A real broken profile makes the browser show a blocking error dialog on the desktop.)
    /// </summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool FailStartupForTests { get; set; }

    /// <summary>
    /// Shows this window (there is only ever one) and brings it forward. <paramref name="tab"/> selects one of
    /// <see cref="ShellMessageContract.Tabs"/>; while the page is still loading the request waits for it.
    /// An open dialog of this window keeps the focus.
    /// </summary>
    public void ShowShell(string? tab = null)
    {
        Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        Activate();
        _openDialog?.Activate();

        _initialization ??= InitializeAsync();
        _bridge.Resend();
        if (tab is not null)
            _bridge.Navigate(tab);
    }

    /// <summary>Shows the result of an automatic setup (setup link) in the page.</summary>
    public void ShowConnectionResult(ShellOperationOutcome outcome, string message, string? navigateTo = null) =>
        _bridge.NotifyConnectionResult(outcome, message, navigateTo);

    public void Post(Action action)
    {
        if (IsDisposed || !IsHandleCreated)
            return;

        try
        {
            BeginInvoke(() =>
            {
                if (!IsDisposed)
                    action();
            });
        }
        catch (InvalidOperationException)
        {
            // The window handle was destroyed between the check and the call; nothing to update.
        }
    }

    public void PostWebMessageAsJson(string json) => _webView.CoreWebView2?.PostWebMessageAsJson(json);

    public Task<ShellConnectionSetupResult> RunConnectionSetupAsync() =>
        ShowModalAsync(
            () =>
            {
                using var dialog = new ShellConnectionDialog(_connectionSetup, _localizer, _cultureService.IsRightToLeft, _useDarkPalette);
                return RunDialog(dialog, () => dialog.Result) ?? _connectionSetup.Cancelled();
            },
            whenUnavailable: _connectionSetup.Cancelled());

    public Task<bool> ConfirmConnectionResetAsync() =>
        ShowModalAsync(
            () => Confirm(
                _localizer["Message.ResetConnectionConfirmTitle"],
                _localizer["Message.ResetConnectionConfirm"],
                _localizer["Button.ResetConnectionConfirm"],
                _localizer["Button.ResetConnectionCancel"]),
            whenUnavailable: false);

    public Task<bool> ConfirmEnableTestModeAsync() =>
        ShowModalAsync(
            () => Confirm(
                _localizer["Shell.TestMode.ConfirmTitle"],
                _localizer["Shell.TestMode.ConfirmMessage"],
                _localizer["Shell.TestMode.Confirm"],
                _localizer["Shell.Action.Cancel"]),
            whenUnavailable: false);

    /// <summary>
    /// Asks before a setup link moves Print Bridge to another restaurant (WAS-91). Tracked like the connection dialog,
    /// so exiting the app closes it as cancelled.
    /// </summary>
    public Task<bool> ConfirmConnectionTransferAsync(Wasla.PrintBridge.Setup.PrintBridgeConnectionTransferConsentRequest request) =>
        ShowModalAsync(
            () =>
            {
                using var dialog = ShellConfirmDialog.ForConnectionTransfer(
                    request,
                    _localizer,
                    _cultureService.IsRightToLeft,
                    _useDarkPalette);
                return RunDialog(dialog, () => dialog.DialogResult == DialogResult.OK);
            },
            whenUnavailable: false);

    /// <summary>Asks before an update starts (WAS-63). Tracked like the connection dialog, so exiting the app cancels it.</summary>
    public Task<bool> ConfirmUpdateAsync(string installedVersion, string newVersion) =>
        ShowModalAsync(
            () =>
            {
                using var dialog = ShellConfirmDialog.ForUpdate(installedVersion, newVersion, _localizer, _cultureService.IsRightToLeft, _useDarkPalette);
                return RunDialog(dialog, () => dialog.DialogResult == DialogResult.OK);
            },
            whenUnavailable: false);

    public bool OpenLogFolder() => ShellLogFolder.TryOpen();

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyTitleBarTheme();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        _windowActive = true;
        ApplyTitleBarTheme();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        _windowActive = false;
        ApplyTitleBarTheme();
    }

    /// <summary>
    /// Runs a modal dialog from a posted callback, never inside the WebView2 message handler that asked for it,
    /// and completes with <paramref name="whenUnavailable"/> when the window is gone before or while it runs.
    /// </summary>
    private Task<T> ShowModalAsync<T>(Func<T> show, T whenUnavailable)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (IsDisposed || !IsHandleCreated)
        {
            completion.SetResult(whenUnavailable);
            return completion.Task;
        }

        try
        {
            BeginInvoke(() =>
            {
                try
                {
                    completion.TrySetResult(IsDisposed ? whenUnavailable : show());
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Print Bridge shell dialog could not be shown.");
                    completion.TrySetResult(whenUnavailable);
                }
            });
        }
        catch (InvalidOperationException)
        {
            completion.TrySetResult(whenUnavailable);
        }

        return completion.Task;
    }

    private TResult RunDialog<TResult>(Form dialog, Func<TResult> result)
    {
        // A dialog needs its owner on screen; the page may have asked while the window was being hidden.
        if (!Visible)
            ShowShell();

        _openDialog = dialog;
        try
        {
            dialog.ShowDialog(this);
            return result();
        }
        finally
        {
            _openDialog = null;
        }
    }

    private bool Confirm(string title, string message, string confirmText, string cancelText)
    {
        if (!Visible)
            ShowShell();

        return ShellConfirmDialog.Ask(this, title, message, confirmText, cancelText, _cultureService.IsRightToLeft, _useDarkPalette);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (StartPosition != FormStartPosition.CenterScreen)
            return;

        var screen = Screen.FromControl(this).WorkingArea;
        Size = FitTo(Size, screen.Size);
        Location = new Point(screen.X + (screen.Width - Width) / 2, screen.Y + (screen.Height - Height) / 2);
    }

    /// <summary>The window's first size on a screen: as designed, but with some of the desktop left around it.</summary>
    internal static Size FitTo(Size window, Size workingArea) =>
        new(Math.Min(window.Width, workingArea.Width * 95 / 100), Math.Min(window.Height, workingArea.Height * 95 / 100));

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // An open connection dialog closes as cancelled; nothing it held is saved.
            _openDialog?.Close();
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _engine.StatusChanged -= OnEngineStateChanged;
            _cultureService.CultureChanged -= OnCultureChanged;
            _refreshTimer.Stop();
            _refreshTimer.Dispose();
            _bridge.Dispose();
            _updates.Dispose();
            _webView.Dispose();
        }

        base.Dispose(disposing);
    }

    private async Task InitializeAsync()
    {
        try
        {
            if (FailStartupForTests)
                throw new InvalidOperationException("Simulated WebView2 startup failure.");

            var options = new CoreWebView2EnvironmentOptions
            {
                AllowSingleSignOnUsingOSPrimaryAccount = false,
                AreBrowserExtensionsEnabled = false,
                Language = _cultureService.CurrentCulture.Name
            };
            _environment = await CoreWebView2Environment
                .CreateAsync(browserExecutableFolder: null, userDataFolder: ShellPaths.UserDataDirectory, options)
                .ConfigureAwait(true);
            await _webView.EnsureCoreWebView2Async(_environment).ConfigureAwait(true);
            if (IsDisposed)
                return;

            var core = _webView.CoreWebView2;
            ApplySettings(core.Settings);
            AttachGuards(core);
            ApplyThemeToPage();

            core.SetVirtualHostNameToFolderMapping(
                ShellNavigationPolicy.HostName,
                ShellPaths.AssetDirectory,
                CoreWebView2HostResourceAccessKind.Deny);
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);

            core.Navigate(ShellNavigationPolicy.StartUri.AbsoluteUri);
            _refreshTimer.Start();
        }
        catch (Exception ex)
        {
            // Any startup failure (missing or broken runtime, locked profile folder, missing page files)
            // must leave the user with the runtime recovery notice rather than an empty window.
            _logger.LogWarning(ex, "Print Bridge WebView2 shell could not start.");
            RaiseUnavailable();
        }
    }

    private void ApplySettings(CoreWebView2Settings settings)
    {
        settings.AreDevToolsEnabled = _profile.AreDevToolsEnabled;
        settings.AreBrowserAcceleratorKeysEnabled = _profile.AreBrowserAcceleratorKeysEnabled;
        settings.AreDefaultContextMenusEnabled = _profile.AreDefaultContextMenusEnabled;
        settings.AreHostObjectsAllowed = _profile.AreHostObjectsAllowed;
        settings.IsPasswordAutosaveEnabled = _profile.IsPasswordAutosaveEnabled;
        settings.IsGeneralAutofillEnabled = _profile.IsGeneralAutofillEnabled;
        settings.IsStatusBarEnabled = _profile.IsStatusBarEnabled;
        settings.AreDefaultScriptDialogsEnabled = _profile.AreDefaultScriptDialogsEnabled;
        settings.IsSwipeNavigationEnabled = _profile.IsSwipeNavigationEnabled;
        settings.IsWebMessageEnabled = _profile.IsWebMessageEnabled;
        settings.IsScriptEnabled = true;
        // Local files only: SmartScreen reputation lookups would be needless network traffic.
        settings.IsReputationCheckingRequired = false;
    }

    private void AttachGuards(CoreWebView2 core)
    {
        core.NavigationStarting += (_, e) =>
        {
            if (ShellNavigationPolicy.IsAllowedNavigation(e.Uri))
                return;

            e.Cancel = true;
            _logger.LogWarning("Print Bridge shell blocked a navigation outside the packaged page.");
        };
        core.FrameNavigationStarting += (_, e) =>
        {
            if (!ShellRequestPolicy.AllowFrameNavigation(e.Uri))
                e.Cancel = true;
        };
        core.NewWindowRequested += (_, e) =>
        {
            if (ShellRequestPolicy.AllowNewWindow(e.Uri))
                return;

            // Handled without a NewWindow means no popup and no external browser is opened.
            e.Handled = true;
            _logger.LogWarning("Print Bridge shell blocked a new-window request.");
        };
        core.PermissionRequested += (_, e) =>
        {
            if (ShellRequestPolicy.AllowPermission(e.PermissionKind.ToString()))
                return;

            e.State = CoreWebView2PermissionState.Deny;
            e.Handled = true;
        };
        core.DownloadStarting += (_, e) =>
        {
            if (ShellRequestPolicy.AllowDownload(e.DownloadOperation?.Uri))
                return;

            e.Cancel = true;
            e.Handled = true;
        };
        core.LaunchingExternalUriScheme += (_, e) =>
        {
            if (!ShellRequestPolicy.AllowExternalUriScheme(e.Uri))
                e.Cancel = true;
        };
        core.BasicAuthenticationRequested += (_, e) => e.Cancel = true;
        core.ServerCertificateErrorDetected += (_, e) =>
            e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
        core.ContextMenuRequested += (_, e) =>
        {
            if (!_profile.AreDefaultContextMenusEnabled)
                e.Handled = true;
        };
        core.WebResourceRequested += (_, e) =>
        {
            if (ShellNavigationPolicy.IsAllowedResourceRequest(e.Request.Uri) || _environment is null)
                return;

            e.Response = _environment.CreateWebResourceResponse(null, 403, "Forbidden", string.Empty);
        };
        core.WebMessageReceived += (_, e) =>
        {
            string? raw;
            try
            {
                raw = e.TryGetWebMessageAsString();
            }
            catch (ArgumentException)
            {
                raw = null;
            }

            _bridge.HandleWebMessage(e.Source, raw);
        };
        core.NavigationCompleted += (_, e) =>
        {
            // A navigation this window cancelled (see NavigationStarting) also completes unsuccessfully.
            if (e.IsSuccess || e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled)
                return;

            _logger.LogWarning(
                "Print Bridge shell page failed to load. WebErrorStatus={WebErrorStatus}",
                e.WebErrorStatus);
            RaiseUnavailable();
        };
        core.ProcessFailed += (_, e) =>
        {
            _logger.LogWarning("Print Bridge shell WebView2 process failed. Kind={Kind}", e.ProcessFailedKind);
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
                RaiseUnavailable();
            else if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited
                     or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                core.Reload();
        };
    }

    private void OnCultureChanged(object? sender, EventArgs e) =>
        Post(() => Text = _localizer["Common.AppTitle"]);

    /// <summary>
    /// Follows the Windows app theme while that is the user's choice (WAS-361). The page updates through
    /// <c>prefers-color-scheme</c>; this keeps the title bar and the pre-paint background in step.
    /// </summary>
    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle))
            return;

        // Applied even when light or dark is unchanged: the accent-colour and high-contrast settings also decide the
        // title bar.
        Post(ApplyTheme);
    }

    /// <summary>The choice saved in the service is the app's: one made here comes back with its next state.</summary>
    private void OnEngineStateChanged(object? sender, EventArgs e)
    {
        if (UiThemes.Normalize(_settings.Ui.Theme) == Volatile.Read(ref _theme))
            return;

        Post(() =>
        {
            Volatile.Write(ref _theme, UiThemes.Normalize(_settings.Ui.Theme));
            ApplyTheme();
            ApplyThemeToPage();
        });
    }

    private void ApplyTheme()
    {
        var dark = ShellWindowTheme.IsDark(_theme);
        if (dark != _useDarkPalette)
        {
            _useDarkPalette = dark;
            var canvas = ShellPalette.For(dark).Canvas;
            BackColor = canvas;
            _webView.DefaultBackgroundColor = canvas;
        }

        ApplyTitleBarTheme();
    }

    /// <summary>What the page's <c>prefers-color-scheme</c> answers. High contrast still wins (<c>forced-colors</c>).</summary>
    private void ApplyThemeToPage()
    {
        if (_webView.CoreWebView2 is { } core)
        {
            core.Profile.PreferredColorScheme = _theme switch
            {
                UiThemes.Light => CoreWebView2PreferredColorScheme.Light,
                UiThemes.Dark => CoreWebView2PreferredColorScheme.Dark,
                _ => CoreWebView2PreferredColorScheme.Auto
            };
        }
    }

    private void ApplyTitleBarTheme()
    {
        if (IsHandleCreated)
            ShellWindowTheme.TryApplyTitleBar(Handle, _useDarkPalette, _windowActive, appWindow: true);
    }

    private void RaiseUnavailable()
    {
        if (_unavailableRaised)
            return;

        _unavailableRaised = true;
        _refreshTimer.Stop();
        Hide();
        ShellUnavailable?.Invoke(this, EventArgs.Empty);
    }
}
