namespace Wasla.Application.Abstractions.Onboarding.PilotInvitations;

/// <summary>
/// Free pilot invitations for Wasla Orders. An operator creates one for a named restaurant with its fixed panel address
/// and prefilled details (<c>create-pilot-invitation</c>); the operator then prepares the restaurant's tenant with the
/// existing provisioning command, which creates its database without an owner account. The invited owner opens the
/// link, which starts a signup draft bound to the invitation, and completing that draft activates the first owner
/// account (<c>IRegistrationDraftService.SubmitAsync</c>). No payment is taken or recorded and no SMS is sent.
/// </summary>
/// <remarks>
/// The token is 32 random bytes, shown once; only its SHA-256 hash is stored. Opening the link or a refused submit never
/// uses the invitation; only a completed submit does, once.
/// </remarks>
public interface IPilotInvitationService
{
    /// <summary>
    /// Creates the invitation and the pilot registration that holds its panel address and prefilled details. Refuses,
    /// writing nothing, when the address is invalid, reserved or already used by a tenant or another registration.
    /// </summary>
    Task<PilotInvitationCreateResult> CreateAsync(PilotInvitationRequest request, CancellationToken ct);

    /// <summary>
    /// Replaces the token of an invitation that was not completed and sets a new validity from now. The previous link stops
    /// working at once. Refuses a completed invitation.
    /// </summary>
    Task<PilotInvitationCreateResult> RenewAsync(Guid registrationId, TimeSpan validity, CancellationToken ct);

    /// <summary>
    /// Opens the invitation link: a valid, unexpired, unused invitation whose tenant is prepared yields a signup draft
    /// bound to it, prefilled from the invitation. <paramref name="currentDraftId"/> is the browser's current draft; it
    /// is reused when it already belongs to this invitation and is not submitted. Nothing about the invitation changes.
    /// </summary>
    Task<PilotInvitationOpenResult> OpenAsync(string? token, Guid? currentDraftId, CancellationToken ct);

    /// <summary>
    /// Whether the draft belongs to a pilot invitation that is still open (not completed, not expired). While public
    /// signup is closed, only such a draft reaches the signup page and its draft API.
    /// </summary>
    Task<bool> AdmitsDraftAsync(Guid draftId, CancellationToken ct);
}

/// <summary>
/// The operator's input for a new pilot invitation. City and district are Türkiye names from the reference catalog;
/// the neighbourhood, street, postal code and note are optional prefill values the owner may change. A pilot is always Pro
/// (owner, 2027-01-02), so there is no plan to name.
/// </summary>
public sealed record PilotInvitationRequest(
    string Slug,
    string BusinessName,
    string OwnerFullName,
    string City,
    string District,
    string? Neighborhood,
    string? StreetAddress,
    string? PostalCode,
    string? AddressNote,
    TimeSpan Validity);

public enum PilotInvitationCreateOutcome
{
    Created = 0,

    /// <summary>The panel address is taken by a tenant or held by another registration.</summary>
    SlugUnavailable = 1,

    /// <summary>An input is invalid; <see cref="PilotInvitationCreateResult.Message"/> says which.</summary>
    Invalid = 2,

    /// <summary>Renewal only: no pilot invitation for that registration.</summary>
    NotFound = 3,

    /// <summary>Renewal only: the invitation was already completed.</summary>
    AlreadyCompleted = 4
}

/// <summary>
/// The result of creating or renewing an invitation. <see cref="Token"/> is the only copy of the token: the caller shows
/// it once and never logs it.
/// </summary>
public sealed record PilotInvitationCreateResult(
    PilotInvitationCreateOutcome Outcome,
    string? Message,
    Guid? RegistrationId,
    string? Token,
    string? PrimaryDomain,
    DateTime? ExpiresAtUtc)
{
    public bool Succeeded => Outcome == PilotInvitationCreateOutcome.Created;

    public static PilotInvitationCreateResult Refused(PilotInvitationCreateOutcome outcome, string message) =>
        new(outcome, message, null, null, null, null);

    public override string ToString() => $"{nameof(PilotInvitationCreateResult)} {{ Outcome = {Outcome} }}";
}

public enum PilotInvitationOpenOutcome
{
    Opened = 0,
    Invalid = 1,
    Expired = 2,
    Used = 3,
    NotReady = 4
}

/// <summary>On <see cref="PilotInvitationOpenOutcome.Opened"/>, the draft to continue and its expiry (for its cookie).</summary>
public sealed record PilotInvitationOpenResult(PilotInvitationOpenOutcome Outcome, Guid? DraftId, DateTime? DraftExpiresAtUtc)
{
    public static PilotInvitationOpenResult Refused(PilotInvitationOpenOutcome outcome) => new(outcome, null, null);
}
