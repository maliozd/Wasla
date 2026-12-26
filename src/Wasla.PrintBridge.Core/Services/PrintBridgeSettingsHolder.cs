using Wasla.PrintBridge.Options;

namespace Wasla.PrintBridge.Services;

public sealed class PrintBridgeSettingsHolder : IPrintBridgeSettingsView
{
    private readonly object _sync = new();
    private WaslaOptions _connection = new();
    private PrintBridgeOptions _bridge = new();
    private UiOptions _ui = new();

    /// <summary>
    /// Held by whoever reads the settings, changes them and saves them, from the read until the file and this holder have the
    /// new values. The restaurant's and device's names arrive while the user changes settings; without one lock for all of
    /// them, the later save would silently bring the other's old values back (a Stop, a printer, a new connection).
    /// </summary>
    internal object ChangeLock { get; } = new();

    public WaslaOptions Connection
    {
        get { lock (_sync) return _connection; }
    }

    public PrintBridgeOptions Bridge
    {
        get { lock (_sync) return _bridge; }
    }

    public UiOptions Ui
    {
        get { lock (_sync) return _ui; }
    }

    string IPrintBridgeSettingsView.ServerUrl => Connection.ServerUrl;

    public bool HasSavedToken => !string.IsNullOrWhiteSpace(Connection.AgentToken);

    /// <summary>Asks Windows whether the saved printer is installed; call it off the UI thread when it matters.</summary>
    public bool IsPrinterUsable =>
        OperatingSystem.IsWindows() && PrintBridgeSettingsValidator.TryValidatePrinterAvailability(Bridge.Clone(), out _);

    public void Replace(WaslaOptions connection, PrintBridgeOptions bridge, UiOptions? ui = null)
    {
        lock (_sync)
        {
            _connection = connection;
            _bridge = bridge;
            if (ui is not null)
                _ui = ui;
        }
    }

    public void ReplaceUi(UiOptions ui)
    {
        lock (_sync)
            _ui = ui;
    }

    public (WaslaOptions Connection, PrintBridgeOptions Bridge, UiOptions Ui) Snapshot()
    {
        lock (_sync)
            return (_connection, _bridge, _ui);
    }
}
