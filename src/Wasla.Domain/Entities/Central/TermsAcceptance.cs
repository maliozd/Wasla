namespace Wasla.Domain.Entities.Central;

/// <summary>
/// The record that a business accepted the terms of use (WAS-314): who, for which business, when and which versions. It
/// is written with the submit of a signup or a pilot invitation and is the evidence of the contract, so it has no link
/// that a deletion of the business, its registration or its database would follow. The privacy notice asks for its
/// retention: ten years after the business leaves.
/// </summary>
public sealed class TermsAcceptance
{
    private TermsAcceptance()
    {
    }

    public Guid Id { get; private set; }

    /// <summary>The registration the acceptance was given with. The registration itself may be deleted.</summary>
    public Guid PendingRegistrationId { get; private set; }

    public string BusinessName { get; private set; } = string.Empty;

    /// <summary>The panel address of the business, unique at the time of the acceptance.</summary>
    public string PrimaryDomain { get; private set; } = string.Empty;

    public string AcceptedByName { get; private set; } = string.Empty;

    public string AcceptedByEmail { get; private set; } = string.Empty;

    public DateTime AcceptedAtUtc { get; private set; }

    /// <summary>The accepted version of the terms of use with their annex.</summary>
    public string TermsVersion { get; private set; } = string.Empty;

    /// <summary>The version of the privacy notice shown with them. A notice is read, not accepted.</summary>
    public string PrivacyNoticeVersion { get; private set; } = string.Empty;

    public static TermsAcceptance Create(
        Guid pendingRegistrationId,
        string businessName,
        string primaryDomain,
        string acceptedByName,
        string acceptedByEmail,
        string termsVersion,
        string privacyNoticeVersion,
        DateTime nowUtc)
    {
        if (pendingRegistrationId == Guid.Empty)
            throw new ArgumentException("An acceptance names its registration.", nameof(pendingRegistrationId));
        ArgumentException.ThrowIfNullOrWhiteSpace(businessName);
        ArgumentException.ThrowIfNullOrWhiteSpace(primaryDomain);
        ArgumentException.ThrowIfNullOrWhiteSpace(acceptedByName);
        ArgumentException.ThrowIfNullOrWhiteSpace(acceptedByEmail);
        ArgumentException.ThrowIfNullOrWhiteSpace(termsVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(privacyNoticeVersion);
        if (nowUtc.Kind == DateTimeKind.Local)
            throw new ArgumentException("Acceptance times are UTC.", nameof(nowUtc));

        return new TermsAcceptance
        {
            Id = Guid.NewGuid(),
            PendingRegistrationId = pendingRegistrationId,
            BusinessName = businessName.Trim(),
            PrimaryDomain = primaryDomain.Trim(),
            AcceptedByName = acceptedByName.Trim(),
            AcceptedByEmail = acceptedByEmail.Trim(),
            AcceptedAtUtc = nowUtc,
            TermsVersion = termsVersion,
            PrivacyNoticeVersion = privacyNoticeVersion
        };
    }
}
