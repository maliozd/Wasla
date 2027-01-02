using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;

namespace Wasla.Web.Models.OwnChannel;

/// <summary>The row under the order page's address for a domain of the restaurant's own (WAS-424).</summary>
/// <param name="Request">What was asked for before; null when nothing was.</param>
/// <param name="Form">The open row; null while it is closed.</param>
public sealed record OwnChannelDomainViewModel(OwnChannelDomainRequest? Request, OwnChannelDomainForm? Form)
{
    /// <summary>The team has the request or spoke about it, so there is nothing to ask for.</summary>
    public bool IsSent => Request is { State: not OwnChannelDomainRequestState.Declined };
}

/// <param name="Owns">The restaurant has a domain and writes it, instead of choosing a name.</param>
/// <param name="Name">As it was typed.</param>
public sealed record OwnChannelDomainForm(bool Owns, string? Name = null)
{
    public string? Error { get; init; }

    /// <summary>The name that was looked up, with <see cref="Answer"/>.</summary>
    public OwnDomainName? Asked { get; init; }
    public DomainNameAvailability Answer { get; init; }
}
