using Microsoft.Extensions.Options;

namespace Wasla.Infrastructure.Options;

/// <summary>
/// Settings of platform branch and menu management, section <c>Wasla:PlatformManagement</c>. Every active Wasla Orders
/// tenant may use it (<see cref="Wasla.Application.Abstractions.PlatformManagement.IPlatformManagementGate"/>); no
/// setting turns it on or off. A missing section keeps the defaults.
/// </summary>
public sealed class PlatformManagementOptions
{
    public const string SectionName = "Wasla:PlatformManagement";

    /// <summary>The default and largest <see cref="MenuRefreshInterval"/>: the menu read cache's lifetime.</summary>
    public static readonly TimeSpan MaxMenuRefreshInterval = PlatformManagement.PlatformMenuReadCache.Lifetime;

    /// <summary>The smallest <see cref="MenuRefreshInterval"/> startup accepts.</summary>
    public static readonly TimeSpan MinMenuRefreshInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The menu screen's Refresh reads the provider again only once the connection's last menu read attempt in this process
    /// started at least this long ago (WAS-297); before that it shows that read again. After a failed attempt every read
    /// waits this long. From <see cref="MinMenuRefreshInterval"/> to
    /// <see cref="MaxMenuRefreshInterval"/>, the cache's lifetime: a read is not kept longer than that.
    /// </summary>
    public TimeSpan MenuRefreshInterval { get; set; } = MaxMenuRefreshInterval;
}

/// <summary>Stops startup when <see cref="PlatformManagementOptions.MenuRefreshInterval"/> is outside its range.</summary>
public sealed class PlatformManagementOptionsValidator : IValidateOptions<PlatformManagementOptions>
{
    public ValidateOptionsResult Validate(string? name, PlatformManagementOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.MenuRefreshInterval < PlatformManagementOptions.MinMenuRefreshInterval
            || options.MenuRefreshInterval > PlatformManagementOptions.MaxMenuRefreshInterval)
        {
            return ValidateOptionsResult.Fail(
                $"{PlatformManagementOptions.SectionName}:MenuRefreshInterval must be from {PlatformManagementOptions.MinMenuRefreshInterval} to {PlatformManagementOptions.MaxMenuRefreshInterval}.");
        }

        return ValidateOptionsResult.Success;
    }
}
