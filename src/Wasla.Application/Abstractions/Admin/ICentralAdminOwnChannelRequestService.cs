using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Admin;

/// <summary>
/// The Wasla team's side of what restaurants ask for in their own order channel, in Central Admin: publishing the order page
/// (WAS-410) or a domain of its own for it (WAS-424). The team approves a request or turns it down with a note the restaurant
/// sees. The caller authorizes.
/// </summary>
public interface ICentralAdminOwnChannelRequestService
{
    /// <summary>The requests the team can decide, the oldest first, at most <paramref name="max"/>.</summary>
    Task<IReadOnlyList<AdminOwnChannelRequest>> ListWaitingAsync(int max, CancellationToken ct);

    /// <summary>One request, also a decided one; null when there is none with this id.</summary>
    Task<AdminOwnChannelRequest?> GetAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// To publish: checks the page's conditions again, publishes it and then tells the restaurant by e-mail, best effort. When
    /// something is missing it publishes nothing and the request stays open. For a domain it only says that the team spoke with
    /// the restaurant: nothing is bought or connected, and no e-mail is sent.
    /// </summary>
    Task<AdminOwnChannelDecision> ApproveAsync(Guid id, Guid adminUserId, CancellationToken ct);

    /// <summary>Turns an open request down. The restaurant reads the note on its page and may ask again.</summary>
    Task<AdminOwnChannelDecision> DeclineAsync(Guid id, Guid adminUserId, string? note, CancellationToken ct);
}

public sealed record AdminOwnChannelRequest(
    Guid Id,
    Guid TenantId,
    string TenantName,
    string TenantSlug,
    OwnChannelRequestKind Kind,
    OwnChannelRequestStatus Status,
    OwnChannelPaymentState Payment,
    DateTime RequestedAtUtc,
    DateTime? DecidedAtUtc,
    string? DecisionNote,
    bool PaysYearly,
    AdminOwnChannelDomain? Domain);

/// <summary>What a domain request is about.</summary>
/// <param name="Name">As people read it.</param>
/// <param name="Ascii">As the registries write it.</param>
/// <param name="IsOwned">The restaurant says it has the domain already.</param>
public sealed record AdminOwnChannelDomain(string Name, string Ascii, bool IsOwned);

/// <param name="Missing">What the page still needs, with <see cref="AdminOwnChannelOutcome.Incomplete"/>.</param>
public sealed record AdminOwnChannelDecision(AdminOwnChannelOutcome Outcome, IReadOnlyList<OwnChannelProblem> Missing)
{
    public AdminOwnChannelDecision(AdminOwnChannelOutcome outcome) : this(outcome, [])
    {
    }
}

public enum AdminOwnChannelOutcome
{
    Done = 1,
    NotFound = 2,

    /// <summary>Decided meanwhile, or the business's right ended.</summary>
    NotOpen = 3,

    Incomplete = 4,

    /// <summary>Turning down needs a note.</summary>
    NoteRequired = 5,
    NoteTooLong = 6
}
