namespace Wasla.Application.Abstractions.Onboarding.RegistrationDrafts;

/// <summary>
/// The versions a submit was made with (WAS-314): the terms of use the visitor accepted, and the privacy notice shown
/// with them. Stored as a <c>TermsAcceptance</c> in the transaction of the submit.
/// </summary>
public sealed record AcceptedLegalTexts(string TermsVersion, string PrivacyNoticeVersion);
