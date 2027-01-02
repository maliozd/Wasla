using Wasla.Application.OwnChannel;

namespace Wasla.Application.Abstractions.OwnChannel;

/// <summary>
/// Asks the public registry of an ending whether a domain name is taken (WAS-424). Nothing but the name leaves the server, and
/// only the registries' own addresses are called. Every restaurant has a limit, and an answer is kept for a short time.
/// </summary>
public interface IDomainNameLookup
{
    /// <summary>Never fails: without an answer it is <see cref="DomainNameAvailability.Unknown"/>.</summary>
    Task<DomainNameAvailability> LookUpAsync(Guid tenantId, OwnDomainName name, CancellationToken ct);
}

public enum DomainNameAvailability
{
    /// <summary>The registry did not answer, its ending cannot be asked for, or the restaurant asked too often.</summary>
    Unknown = 0,

    /// <summary>The registry does not know the name. That is no promise: a name can be reserved, or taken a moment later.</summary>
    LooksFree = 1,

    Taken = 2
}
