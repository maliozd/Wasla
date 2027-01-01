namespace Wasla.Web.Models.PrintBridge;

public sealed class PrintBridgeSetupViewModel
{
    public const string DefaultPackageFileName = Wasla.Web.PrintBridge.PrintBridgePackagePaths.DefaultPackageFileName;

    public string PackageDownloadUrl { get; set; } = "/print-bridge/download/package";
    public string DevicesUrl { get; set; } = "/print-bridge/devices";
    public string? ServerUrl { get; set; }
    public bool PackageAvailable { get; set; }
    public string PackageFileName { get; set; } = DefaultPackageFileName;
    public bool HasActiveDevice { get; set; }
    public Guid? ActiveDeviceId { get; set; }
    public string? ActiveDeviceName { get; set; }
    public List<PrintBridgeSetupDeviceOptionViewModel> Devices { get; set; } = [];
    public bool IsDevelopment { get; set; }

    /// <summary>Whether the user passes the device pages' policy; links to those pages are rendered only then.</summary>
    public bool CanManageDevices { get; set; }

    /// <summary>
    /// The first install: no Print Bridge device of the business was ever used, so the page offers one linear path for a
    /// new one (download, install, connect, test) instead of the setup-type choice and reconnect. A device that is offline
    /// or switched off was used; a removed one does not count, and one that only got its token leaves the setup unfinished.
    /// </summary>
    public bool IsFirstInstall { get; set; }

    /// <summary>The first install has made its device token, and nothing connected with it: the page opens at that step.</summary>
    public bool ContinuesManually { get; set; }
}

public sealed class PrintBridgeSetupDeviceOptionViewModel
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? MachineName { get; set; }
    public bool IsActive { get; set; }
    public string ConnectionStatusLabelKey { get; set; } = string.Empty;
    public DateTime? LastSeenAtUtc { get; set; }
}
