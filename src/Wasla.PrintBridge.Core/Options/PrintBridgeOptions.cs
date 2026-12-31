namespace Wasla.PrintBridge.Options;

public sealed class PrintBridgeOptions
{
    public const string SectionName = "PrintBridge";

    private const int MaxOtherReceiptForms = 20;

    public string PrinterMode { get; set; } = "WindowsPrinter";

    public string PrinterName { get; set; } = string.Empty;

    /// <summary>
    /// The Windows printer queue for which the user turned on automatic cutting, or empty (the default: off). The choice
    /// belongs to that queue: it applies only while <see cref="PrinterName"/> names the same queue, so selecting another
    /// printer never carries it over. See <see cref="CutsAfterEachCopy"/>.
    /// </summary>
    public string AutoCutPrinterName { get; set; } = string.Empty;

    /// <summary>The Windows printer queue <see cref="ReceiptForm"/> was chosen for, or empty. Like the cut, it is that queue's own choice.</summary>
    public string ReceiptFormPrinterName { get; set; } = string.Empty;

    /// <summary>One of <see cref="ReceiptForms"/>, or empty while nobody chose: see <see cref="ReceiptFormFor"/>.</summary>
    public string ReceiptForm { get; set; } = string.Empty;

    /// <summary>The forms of the queues used before, newest last, so the user's choice is still there on going back to one.</summary>
    public IReadOnlyList<PrinterReceiptForm> OtherReceiptForms { get; set; } = [];

    public int IdlePollIntervalSeconds { get; set; } = 5;

    public int BusyPollIntervalSeconds { get; set; } = 1;

    public int ErrorPollIntervalSeconds { get; set; } = 15;

    public int MaxJobsPerPoll { get; set; } = 3;

    public bool DryRun { get; set; } = true;

    /// <summary>Stable local installation identity. Generated once and sent to Wasla for device binding.</summary>
    public string InstallationId { get; set; } = string.Empty;

    /// <summary>User-facing device label (e.g. Kasadaki POS). Synced from the Wasla Web panel.</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>Whether <see cref="DisplayName"/> was resolved from the server for the current token.</summary>
    public bool ServerDeviceNameResolved { get; set; }

    /// <summary>
    /// The connected restaurant's name as the server last reported it, or empty until it is known. It belongs to the saved
    /// token: every change or removal of the token clears it, so the name of another restaurant is never shown.
    /// </summary>
    public string TenantName { get; set; } = string.Empty;

    /// <summary>Windows machine name for diagnostics and server last-seen tracking.</summary>
    public string MachineName { get; set; } = string.Empty;

    /// <summary>
    /// Set by an explicit Stop in the app and cleared by any start (WAS-61): the service does not start printing on its
    /// own while it is set, so a service restart, a crash recovery or a reboot never undoes the user's Stop. Closing the
    /// app does not set it.
    /// </summary>
    public bool PrintingStoppedByUser { get; set; }

    /// <summary>Legacy setting migrated to <see cref="DisplayName"/> on load; not used as a separate alias.</summary>
    public string BridgeName { get; set; } = string.Empty;

    /// <summary>
    /// A separate copy to change and then publish with <see cref="Services.PrintBridgeSettingsHolder.Replace"/>,
    /// so code that captured the current object never sees a half-applied change. Every property is a value,
    /// or a list that is only ever replaced.
    /// </summary>
    public PrintBridgeOptions Clone() => (PrintBridgeOptions)MemberwiseClone();

    /// <summary>
    /// Whether every copy sent to <paramref name="printerName"/> ends with the feed-and-cut command: only when automatic
    /// cutting was turned on for that very queue (Windows compares printer names without regard to case).
    /// </summary>
    public bool CutsAfterEachCopy(string? printerName) =>
        IsSameQueue(AutoCutPrinterName, printerName);

    /// <summary>
    /// How receipts are sent to <paramref name="printerName"/>, or null when it was never chosen for that queue. They are
    /// printed as text then: a picture wider than the paper would lose the amounts at its edge, so the paper is never
    /// guessed here.
    /// </summary>
    public string? ReceiptFormFor(string? printerName) =>
        KnownReceiptForms().LastOrDefault(known => IsSameQueue(known.PrinterName, printerName))?.Form;

    /// <summary>
    /// Saves how receipts go to <paramref name="printerName"/> and keeps what is known about other queues; without a
    /// <paramref name="form"/> the queue keeps its own.
    /// </summary>
    public void SaveReceiptForm(string printerName, string? form)
    {
        form ??= ReceiptFormFor(printerName);
        OtherReceiptForms = KnownReceiptForms().Where(known => !IsSameQueue(known.PrinterName, printerName)).TakeLast(MaxOtherReceiptForms).ToArray();
        (ReceiptForm, ReceiptFormPrinterName) = form is null ? (string.Empty, string.Empty) : (form, printerName);
    }

    /// <summary>The settings file can be edited by hand, so nothing in it is taken for granted.</summary>
    private IEnumerable<PrinterReceiptForm> KnownReceiptForms() =>
        (OtherReceiptForms ?? []).Append(new PrinterReceiptForm(ReceiptFormPrinterName, ReceiptForm)).Where(known => ReceiptForms.IsKnown(known?.Form));

    private static bool IsSameQueue(string? one, string? other) =>
        !string.IsNullOrWhiteSpace(one)
        && !string.IsNullOrWhiteSpace(other)
        && string.Equals(one.Trim(), other.Trim(), StringComparison.OrdinalIgnoreCase);
}
