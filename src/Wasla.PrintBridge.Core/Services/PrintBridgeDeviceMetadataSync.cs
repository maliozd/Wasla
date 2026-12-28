using Microsoft.Extensions.Logging;
using Wasla.PrintBridge.Options;

namespace Wasla.PrintBridge.Services;

public sealed class PrintBridgeDeviceMetadataSync
{
    private readonly PrintBridgeSettingsStore _store;
    private readonly PrintBridgeSettingsHolder _holder;
    private readonly ILogger<PrintBridgeDeviceMetadataSync> _logger;

    public PrintBridgeDeviceMetadataSync(
        PrintBridgeSettingsStore store,
        PrintBridgeSettingsHolder holder,
        ILogger<PrintBridgeDeviceMetadataSync> logger)
    {
        _store = store;
        _holder = holder;
        _logger = logger;
    }

    public bool ApplyFromHealth(WaslaPrintBridgeClient.PrintBridgeHealthResult health)
    {
        _logger.LogInformation(
            "Device metadata received. TenantName={TenantName}, DeviceName={DeviceName}, ServerTimeUtc={ServerTimeUtc}",
            string.IsNullOrWhiteSpace(health.TenantName) ? "(empty)" : health.TenantName,
            string.IsNullOrWhiteSpace(health.DeviceName) ? "(empty)" : health.DeviceName,
            health.ServerTimeUtc);

        // An answer without a name says nothing about it: the name already known stays.
        var deviceName = health.DeviceName?.Trim() ?? string.Empty;
        var tenantName = health.TenantName?.Trim() ?? string.Empty;
        if (deviceName.Length == 0 && tenantName.Length == 0)
            return false;

        lock (_holder.ChangeLock)
        {
            var (connection, bridge, ui) = _holder.Snapshot();
            var deviceChanged = deviceName.Length > 0
                && (!string.Equals(bridge.DisplayName, deviceName, StringComparison.Ordinal)
                    || !bridge.ServerDeviceNameResolved);
            var tenantChanged = tenantName.Length > 0
                && !string.Equals(bridge.TenantName, tenantName, StringComparison.Ordinal);

            if (deviceName.Length > 0)
            {
                bridge.DisplayName = deviceName;
                bridge.ServerDeviceNameResolved = true;
            }

            if (tenantName.Length > 0)
                bridge.TenantName = tenantName;

            _holder.Replace(connection, bridge, ui);

            if (deviceChanged || tenantChanged)
                Persist(connection, bridge, ui);

            if (deviceChanged)
                _logger.LogInformation("Device display name updated: {DisplayName}", deviceName);

            return deviceChanged || tenantChanged;
        }
    }

    public void MarkUnresolved()
    {
        lock (_holder.ChangeLock)
        {
            var (connection, bridge, ui) = _holder.Snapshot();
            if (!bridge.ServerDeviceNameResolved)
                return;

            bridge.ServerDeviceNameResolved = false;
            _holder.Replace(connection, bridge, ui);
            Persist(connection, bridge, ui);
            _logger.LogInformation("Device display name marked unresolved after authentication failure.");
        }
    }

    public void ClearOnTokenChange()
    {
        lock (_holder.ChangeLock)
        {
            var (connection, bridge, ui) = _holder.Snapshot();
            if (string.IsNullOrWhiteSpace(bridge.DisplayName)
                && string.IsNullOrWhiteSpace(bridge.TenantName)
                && !bridge.ServerDeviceNameResolved)
                return;

            bridge.DisplayName = string.Empty;
            bridge.TenantName = string.Empty;
            bridge.ServerDeviceNameResolved = false;
            _holder.Replace(connection, bridge, ui);
            Persist(connection, bridge, ui);
            _logger.LogInformation("Device display name cleared after token change.");
        }
    }

    private void Persist(WaslaOptions connection, PrintBridgeOptions bridge, UiOptions ui)
    {
        try
        {
            _store.Save(new PrintBridgeSettingsStore.AppSettingsDocument
            {
                Wasla = connection,
                PrintBridge = bridge,
                Ui = ui
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist the device and restaurant names to settings.");
        }
    }
}
