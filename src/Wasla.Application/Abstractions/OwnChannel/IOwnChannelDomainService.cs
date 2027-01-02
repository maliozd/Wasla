using Wasla.Application.OwnChannel;

namespace Wasla.Application.Abstractions.OwnChannel;

/// <summary>
/// The restaurant's request for a domain of its own for its order page (WAS-424). It goes to the Wasla team in Central Admin
/// (<see cref="Admin.ICentralAdminOwnChannelRequestService"/>), which sets the domain up together with the restaurant. Nothing is
/// bought, connected or charged here. The caller checks the right and the role; the tenant comes from the server's tenant context.
/// </summary>
public interface IOwnChannelDomainService
{
    /// <summary>The last request that still says something: one that waits, was spoken about or was turned down. Null otherwise.</summary>
    Task<OwnChannelDomainRequest?> GetAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// Stores the request and tells the team by e-mail, best effort. While one waits or was spoken about, another one changes
    /// nothing.
    /// </summary>
    /// <param name="owns">The restaurant says the domain is its own already.</param>
    Task RequestAsync(Guid tenantId, Guid userId, OwnDomainName name, bool owns, CancellationToken ct);
}

/// <param name="Name">The domain as people read it.</param>
/// <param name="DeclineNote">Why the team turned it down.</param>
public sealed record OwnChannelDomainRequest(string Name, OwnChannelDomainRequestState State, string? DeclineNote);

public enum OwnChannelDomainRequestState
{
    Waiting = 1,

    /// <summary>The team spoke with the restaurant and took the request off its list.</summary>
    Spoken = 2,

    /// <summary>The restaurant may ask again.</summary>
    Declined = 3
}
