namespace Wasla.Application.Abstractions.Onboarding.PendingRegistrations;

public enum PendingRegistrationError
{
    None = 0,
    InvalidSlug,
    DuplicateSlug,
    DuplicateDomain,
    DuplicateDatabaseName,
    InvalidPlan,
    SaveFailed,

    /// <summary>The owner email already has the maximum number of active (unexpired, unfinished) registrations.</summary>
    TooManyActiveRegistrations,

    /// <summary>
    /// Another submit for the owner email held its lock for the whole wait (WAS-99); nothing was counted or written, and
    /// the submit can be tried again.
    /// </summary>
    OwnerEmailBusy
}
