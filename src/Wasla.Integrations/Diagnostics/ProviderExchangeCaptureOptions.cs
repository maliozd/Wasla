namespace Wasla.Integrations.Diagnostics;

/// <summary>
/// A temporary, owner-requested record of every real provider HTTP exchange as one JSON file each, for looking at what
/// the providers really answer. Off unless both <see cref="Directory"/> and <see cref="Until"/> are set; it stops by itself
/// at <see cref="Until"/>. Bound from <c>ProviderCapture</c> in Real mode only. See
/// <see cref="ProviderExchangeCaptureHandler"/> for what a file holds and what is never written.
/// </summary>
public sealed class ProviderExchangeCaptureOptions
{
    public const string SectionName = "ProviderCapture";

    /// <summary>The longest time a capture may run, counted from the host's start.</summary>
    public static readonly TimeSpan MaximumDuration = TimeSpan.FromDays(31);

    /// <summary>
    /// The folder for the files. A relative path is taken from the process's working directory, so each host writes into
    /// its own folder (on the VDS each service's log folder, the only place it may write).
    /// </summary>
    public string Directory { get; set; } = string.Empty;

    /// <summary>The moment the capture stops. Required with <see cref="Directory"/>; at most <see cref="MaximumDuration"/> ahead.</summary>
    public DateTimeOffset? Until { get; set; }

    internal bool IsActiveAt(DateTimeOffset now) =>
        !string.IsNullOrWhiteSpace(Directory) && Until is { } until && now < until;

    /// <summary>Why the settings cannot start, or null.</summary>
    internal static string? Problem(ProviderExchangeCaptureOptions options, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(options.Directory))
            return null;
        if (options.Until is not { } until)
            return "ProviderCapture:Until is required when ProviderCapture:Directory is set.";
        if (until > now + MaximumDuration)
            return $"ProviderCapture:Until may be at most {MaximumDuration.TotalDays:0} days ahead.";
        if (options.Directory.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return "ProviderCapture:Directory is not a valid path.";
        return null;
    }
}
