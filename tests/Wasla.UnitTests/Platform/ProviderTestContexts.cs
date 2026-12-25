using Wasla.Application.Abstractions.Platform;
using Wasla.Integrations.Platform;
using Wasla.Application.Abstractions.Security;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Infrastructure.Platform;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// Hands a test's stored connection or order to a provider client the way Orders does (WAS-231): through the host
/// adapter, from the values the entity has at the call. A test that changes the entity between calls is therefore seen
/// like a connection loaded again by the next operation.
/// <para>
/// Orders gives a Yemeksepeti connection Wasla's server-side plugin credentials, never its stored columns (WAS-328). Client
/// tests that exercise per-credential behaviour (token isolation, rotation) therefore pass their credentials here as the
/// server's plugin credentials: the entity's credential fields stand for them.
/// </para>
/// </summary>
internal static class ProviderTestContexts
{
    /// <summary>The connection with its stored credential fields used as the plaintext (<see cref="PassthroughSecrets"/>).</summary>
    internal static ProviderConnectionContext AsProviderContext(this PlatformConnection connection) =>
        connection.AsProviderContext(new PassthroughSecrets());

    internal static ProviderConnectionContext AsProviderContext(this PlatformConnection connection, ISecretManager secretManager) =>
        connection.ToProviderContext(secretManager, new FieldsAsPluginCredentials(connection.EncryptedApiKey, connection.EncryptedApiSecret));

    internal static ProviderOrderReference AsProviderReference(this Order order) =>
        new(order.ExternalOrderId, order.RawPayloadJson);
}

/// <summary>Stands for the server's Yemeksepeti plugin credentials in client tests: the values captured at the call.</summary>
internal sealed class FieldsAsPluginCredentials(string username, string password) : IProviderCredentialSource
{
    public Task<ProviderCredentials> GetCredentialsAsync(CancellationToken ct) => Task.FromResult(new ProviderCredentials(username, password));
}
