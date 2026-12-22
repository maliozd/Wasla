using Microsoft.Extensions.Options;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Yemeksepeti;

namespace Wasla.Infrastructure.Platform.Yemeksepeti;

/// <summary>
/// The credentials of every Yemeksepeti connection (WAS-328): the plugin username and password Yemeksepeti issued to Wasla
/// as the integrator, read from the server's configuration (<see cref="YemeksepetiOptions.PluginUsername"/>,
/// <see cref="YemeksepetiOptions.PluginPassword"/>; secrets in production). A restaurant's connection stores none, and
/// its stored credential columns are never read for Yemeksepeti. Assumes, until WAS-70 confirms it, that one set of plugin
/// credentials serves all restaurants. Unset values resolve as empty, which the middleware client refuses before any
/// request; the mock client does not use them.
/// </summary>
public sealed class YemeksepetiPluginCredentialSource(IOptions<YemeksepetiOptions> options) : IProviderCredentialSource
{
    /// <summary>For a host that has no configuration to read: always empty, so a real call fails before any request.</summary>
    internal static IProviderCredentialSource NotConfigured { get; } =
        new YemeksepetiPluginCredentialSource(Microsoft.Extensions.Options.Options.Create(new YemeksepetiOptions()));

    public Task<ProviderCredentials> GetCredentialsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var value = options.Value;
        return Task.FromResult(new ProviderCredentials(value.PluginUsername ?? string.Empty, value.PluginPassword ?? string.Empty));
    }

    public override string ToString() => "YemeksepetiPluginCredentialSource { [redacted] }";
}
