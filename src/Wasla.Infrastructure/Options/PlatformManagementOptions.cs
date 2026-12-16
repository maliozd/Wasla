using Microsoft.Extensions.Options;

namespace Wasla.Infrastructure.Options;

/// <summary>
/// The rollout gate of platform branch and menu management (WAS-268): a tenant is inside it only when
/// <see cref="Enabled"/> is true and its tenant id is in <see cref="TenantIds"/>. A missing section means off. Web and
/// Worker bind the same section, as they do <c>Platforms:ProviderMode</c>, and read it once at startup.
/// </summary>
public sealed class PlatformManagementOptions
{
    public const string SectionName = "Wasla:PlatformManagement";

    /// <summary>Off by default. While false, no tenant is inside the gate, whatever <see cref="TenantIds"/> lists.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The allowlist: CentralDb tenant ids (GUIDs). An entry that is not a tenant id stops startup, enabled or not
    /// (<see cref="PlatformManagementOptionsValidator"/>).
    /// </summary>
    public List<string> TenantIds { get; set; } = [];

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

    /// <summary>The tenants inside the gate: the parsed allowlist while <see cref="Enabled"/>, otherwise none.</summary>
    /// <exception cref="InvalidOperationException">An entry is not a tenant id (only without startup validation).</exception>
    public IReadOnlySet<Guid> OpenTenantIds()
    {
        if (!Enabled)
            return new HashSet<Guid>();

        var entries = TenantIds ?? [];
        var ids = new HashSet<Guid>();
        for (var i = 0; i < entries.Count; i++)
        {
            if (!TryParseTenantId(entries[i], out var id))
                throw new InvalidOperationException($"{SectionName}:TenantIds:{i} is not a tenant id.");
            ids.Add(id);
        }

        return ids;
    }

    internal static bool TryParseTenantId(string? value, out Guid id) =>
        Guid.TryParse(value?.Trim(), out id) && id != Guid.Empty;
}

/// <summary>
/// Stops startup when an allowlist entry is not a tenant id: empty, not a GUID, or the empty GUID. The message names
/// the entry's position, not its value. Also when <see cref="PlatformManagementOptions.MenuRefreshInterval"/> is outside
/// its range.
/// </summary>
public sealed class PlatformManagementOptionsValidator : IValidateOptions<PlatformManagementOptions>
{
    public ValidateOptionsResult Validate(string? name, PlatformManagementOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        var ids = options.TenantIds ?? [];
        for (var i = 0; i < ids.Count; i++)
        {
            if (!PlatformManagementOptions.TryParseTenantId(ids[i], out _))
                failures.Add($"{PlatformManagementOptions.SectionName}:TenantIds:{i} must be a tenant id (a GUID other than the empty one).");
        }

        if (options.MenuRefreshInterval < PlatformManagementOptions.MinMenuRefreshInterval
            || options.MenuRefreshInterval > PlatformManagementOptions.MaxMenuRefreshInterval)
        {
            failures.Add(
                $"{PlatformManagementOptions.SectionName}:MenuRefreshInterval must be from {PlatformManagementOptions.MinMenuRefreshInterval} to {PlatformManagementOptions.MaxMenuRefreshInterval}.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
