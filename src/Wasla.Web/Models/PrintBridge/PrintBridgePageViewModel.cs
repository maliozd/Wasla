using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;

namespace Wasla.Web.Models.PrintBridge;

public sealed class PrintBridgePageViewModel
{
    public string SetupUrl { get; set; } = "/print-bridge/setup";
    public string DevicesUrl { get; set; } = "/print-bridge/devices";

    public IReadOnlyList<PrintBridgeDeviceRowViewModel> Devices { get; set; } =
        Array.Empty<PrintBridgeDeviceRowViewModel>();

    public int ActiveDeviceCount { get; set; }

    /// <summary>Active devices that are online now (the connection status calculator's "Connected").</summary>
    public int ConnectedDeviceCount { get; set; }

    public int PrintJobsTodayCount { get; set; }

    public string? LastConnectedDeviceName { get; set; }

    public DateTime? LastConnectedAtUtc { get; set; }

    public string ReceiptPrinterSettingsUrl { get; set; } = "/settings/receipt-printer";

    public string PackageDownloadUrl { get; set; } = "/print-bridge/download/package";

    /// <summary>Tenant web base URL for Print Bridge desktop Server URL field (trailing slash).</summary>
    public string? ServerUrl { get; set; }

    public IReadOnlyList<PrintJobHistoryRowViewModel> PrintJobs { get; set; } =
        Array.Empty<PrintJobHistoryRowViewModel>();

    /// <summary>Set only while the connected Print Bridge section's device guide applies to the user.</summary>
    public Wasla.Web.Models.GuidedSetup.GuidedDeviceGuideViewModel? GuidedDeviceGuide { get; set; }

    /// <summary>The page's initial device state, in the same contract as the device list endpoint.</summary>
    public PrintBridgeDeviceSnapshot? DeviceSnapshot { get; set; }
}

public sealed class PrintJobHistoryRowViewModel
{
    public Guid Id { get; set; }
    public Guid OrderId { get; set; }
    /// <summary>The code people read: the restaurant's own number, otherwise the platform's order number.</summary>
    public string OrderDisplay { get; set; } = string.Empty;
    /// <summary>The restaurant's own number and the platform's codes below it (WAS-358); no codes without an own number.</summary>
    public OrderCodeDisplay? Codes { get; set; }
    public string? ExternalOrderId { get; set; }
    public string Platform { get; set; } = string.Empty;
    public string PlatformDisplayName { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string StatusLabelKey { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? LastAttemptAtUtc { get; set; }
    public DateTime? PrintedAtUtc { get; set; }
    public int AttemptCount { get; set; }
    public string? ErrorMessage { get; set; }
    public string? LockedBy { get; set; }
    public string? OrderCustomerName { get; set; }
    public decimal? TotalAmount { get; set; }
    public bool CanReprint { get; set; }
}

public sealed class PrintBridgeDeviceRowViewModel
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public PrintBridgeConnectionStatus ConnectionStatus { get; set; }
    public string ConnectionStatusLabelKey { get; set; } = string.Empty;
    public DateTime? LastSeenAtUtc { get; set; }
    public string? MachineName { get; set; }
    public string? LocalAlias { get; set; }
    public string? PrinterName { get; set; }
    public string? AppVersion { get; set; }

    public bool IsConnected => ConnectionStatus == PrintBridgeConnectionStatus.Connected;
}

public sealed class PrintBridgeDeviceDetailsViewModel
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public PrintBridgeConnectionStatus ConnectionStatus { get; set; }
    public string ConnectionStatusLabelKey { get; set; } = string.Empty;
    public bool IsConnected => ConnectionStatus == PrintBridgeConnectionStatus.Connected;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? LastSeenAtUtc { get; set; }
    public string? MachineName { get; set; }
    public string? LocalAlias { get; set; }
    public string? PrinterName { get; set; }
    public string? AppVersion { get; set; }
    public bool HasToken { get; set; }
    public string DevicesUrl { get; set; } = "/print-bridge/devices";
    public string SetupUrl { get; set; } = "/print-bridge/setup";
    public string PrintJobsUrl { get; set; } = "/print-bridge/devices#recent-print-activity";

    /// <summary>Set only while the connected Print Bridge section's device guide applies to the user.</summary>
    public Wasla.Web.Models.GuidedSetup.GuidedDeviceGuideViewModel? GuidedDeviceGuide { get; set; }
}
