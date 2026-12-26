namespace Wasla.Integrations.Diagnostics;

/// <summary>
/// The owner-requested record of every real provider exchange as one JSON file each, kept like a log: the requests
/// Wasla sends to a provider and the provider webhooks Wasla receives. On while <see cref="Directory"/> is set; each
/// day's files are deleted by themselves after <see cref="RetentionDays"/>. Bound from <c>ProviderCapture</c> in Real
/// mode only. See <see cref="ProviderCaptureFileWriter"/> for what a file holds and what is never written.
/// </summary>
public sealed class ProviderExchangeCaptureOptions
{
    public const string SectionName = "ProviderCapture";

    /// <summary>The owner's choice (2026-12-24): files are kept for 30 days.</summary>
    public const int DefaultRetentionDays = 30;

    /// <summary>
    /// The longest a file may be kept. The files hold order customers' names, phones and addresses, so they are never
    /// kept longer than the owner's choice.
    /// </summary>
    public const int MaximumRetentionDays = 30;

    /// <summary>
    /// The folder for the files, one subfolder per UTC day. A relative path is taken from the process's working
    /// directory, so each host writes into its own folder (on the VDS each service's log folder, the only place it may
    /// write).
    /// </summary>
    public string Directory { get; set; } = string.Empty;

    /// <summary>How many UTC days of files are kept, today included: from 1 to <see cref="MaximumRetentionDays"/>.</summary>
    public int RetentionDays { get; set; } = DefaultRetentionDays;

    internal bool IsActive => !string.IsNullOrWhiteSpace(Directory);

    /// <summary>Why the settings cannot start, or null.</summary>
    internal static string? Problem(ProviderExchangeCaptureOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Directory))
            return null;
        if (options.RetentionDays is < 1 or > MaximumRetentionDays)
            return $"ProviderCapture:RetentionDays must be from 1 to {MaximumRetentionDays}.";
        if (options.Directory.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return "ProviderCapture:Directory is not a valid path.";
        return null;
    }
}
