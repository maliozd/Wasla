using Microsoft.Extensions.Options;

namespace Wasla.Infrastructure.Options;

/// <summary>
/// The address and the oldest version of the couriers' phone app (WAS-428), configuration section <c>CourierApp</c> of
/// Wasla.Api. It opens nothing by itself: a phone connects only to a business whose courier package is open.
/// </summary>
public sealed class CourierAppOptions
{
    public const string SectionName = "CourierApp";

    /// <summary>
    /// The hosts on which the courier's addresses answer, without scheme or port (<c>api.wasla.tr</c>; Development also
    /// <c>localhost</c>). A courier types six digits and nothing else, so no host names their restaurant. On any other host,
    /// a restaurant's own included, and with an empty list, every courier address is 404.
    /// </summary>
    public string[] Hosts { get; set; } = [];

    /// <summary>The lowest version of the app that is answered, for example <c>1.0.0</c>. An older one is told to update.</summary>
    public string MinimumVersion { get; set; } = "1.0.0";

    public bool Serves(string? host) => Hosts.Contains(host?.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the app's own version text is at least <see cref="MinimumVersion"/>. Anything that is no version is not.</summary>
    public bool Accepts(string? version) => TryParse(version, out var sent) && TryParse(MinimumVersion, out var lowest) && sent >= lowest;

    /// <summary>Two to four numbers with points. A missing third or fourth number counts as zero.</summary>
    internal static bool TryParse(string? text, out Version version)
    {
        version = new Version(0, 0);
        if (text is not { Length: > 0 and <= 40 } || text.Any(c => !char.IsAsciiDigit(c) && c != '.') || !Version.TryParse(text, out var parsed))
            return false;

        version = new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0), Math.Max(parsed.Revision, 0));
        return true;
    }
}

/// <summary>Refuses to start with a host that is no host name, or a lowest version that is no version.</summary>
public sealed class CourierAppOptionsValidator : IValidateOptions<CourierAppOptions>
{
    public ValidateOptionsResult Validate(string? name, CourierAppOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (options.Hosts.Any(host => Uri.CheckHostName(host) == UriHostNameType.Unknown))
            failures.Add($"{CourierAppOptions.SectionName}:{nameof(CourierAppOptions.Hosts)} must be host names without a scheme, port or path.");
        if (!CourierAppOptions.TryParse(options.MinimumVersion, out _))
            failures.Add($"{CourierAppOptions.SectionName}:{nameof(CourierAppOptions.MinimumVersion)} must be a version such as 1.0.0.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
