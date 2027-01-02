using Microsoft.Extensions.Options;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.Security.RateLimiting;

/// <summary>
/// Names of the credential-entry and anonymous onboarding rate-limit policies (Wasla.Web logins and signup, Wasla.Api
/// credential check).
/// </summary>
public static class AuthenticationRateLimitPolicies
{
    /// <summary>Tenant Web login, <c>POST /auth/login</c>. Partitioned by resolved tenant and client network.</summary>
    public const string TenantLogin = "auth-tenant-login";

    /// <summary>Central Admin login, <c>POST /admin/login</c>. Partitioned by client network.</summary>
    public const string CentralAdminLogin = "auth-central-admin-login";

    /// <summary>Api credential check, <c>POST /api/auth/validate</c>. Partitioned by resolved tenant and client network.</summary>
    public const string ApiCredentialValidation = "auth-api-credential-validation";

    /// <summary>
    /// The signed-in user's own password change, <c>POST /settings/account/password</c> (WAS-301), which checks the
    /// current password. Partitioned by resolved tenant and client network; its own allowance, so mistyped current
    /// passwords do not refuse the restaurant's logins. The account backoff it shares with the login, because both check
    /// the same password.
    /// </summary>
    public const string TenantPasswordChange = "auth-tenant-password-change";

    /// <summary>
    /// Tenant forgot-password request, <c>POST /auth/forgot-password</c> (WAS-298). Partitioned by resolved tenant and
    /// client network. The emails one account gets are limited separately
    /// (<see cref="AuthenticationRateLimitOptions.TenantPasswordResetEmails"/>).
    /// </summary>
    public const string TenantForgotPassword = "auth-tenant-forgot-password";

    /// <summary>
    /// Tenant new-password submission with an emailed reset token, <c>POST /auth/reset-password</c> (WAS-296). Partitioned
    /// by resolved tenant and client network.
    /// </summary>
    public const string TenantResetPassword = "auth-tenant-reset-password";

    /// <summary>
    /// The registration draft submit, <c>POST /signup/draft/submit</c>, which creates a pending registration (WAS-192).
    /// Partitioned by client network.
    /// </summary>
    public const string SignupSubmission = "signup-submission";

    /// <summary>
    /// The checkout POSTs that change a pending registration (<c>/checkout/cancel</c> and the Development payment
    /// simulator). Partitioned by client network.
    /// </summary>
    public const string SignupCheckout = "signup-checkout";

    /// <summary>
    /// The anonymous public contact form, <c>POST /contact</c>, which stores a message and sends an email. Partitioned
    /// by client network.
    /// </summary>
    public const string ContactSubmission = "contact-submission";

    /// <summary>
    /// Every post of the anonymous pilot restaurant application form, <c>POST /pilot</c> (WAS-217), valid or not.
    /// Generous, so a visitor correcting validation errors, or several restaurants behind one carrier-grade NAT, is not
    /// locked out; it bounds automated posting. Partitioned by client network.
    /// </summary>
    public const string PilotApplication = "pilot-application";

    /// <summary>
    /// Valid pilot applications about to be stored and emailed (WAS-217), taken only after the form passed validation
    /// and the honeypot. It bounds the rows and team emails one client network can create. Partitioned by client network.
    /// </summary>
    public const string PilotApplicationStore = "pilot-application-store";

    /// <summary>
    /// Registration draft writes (WAS-192): the section saves under <c>/signup/draft</c> and the owner phone change.
    /// Partitioned by client network.
    /// </summary>
    public const string SignupDraftSave = "signup-draft-save";

    /// <summary>
    /// A draft write that creates a new registration draft (the request has no live draft cookie), counted on top of
    /// <see cref="SignupDraftSave"/>. Partitioned by client network.
    /// </summary>
    public const string SignupDraftCreation = "signup-draft-creation";

    /// <summary>Owner phone verification code sends and resends, <c>POST /signup/draft/phone/send</c>. Partitioned by client network.</summary>
    public const string SignupPhoneSend = "signup-phone-send";

    /// <summary>Owner phone verification code checks, <c>POST /signup/draft/phone/verify</c>. Partitioned by client network.</summary>
    public const string SignupPhoneVerify = "signup-phone-verify";

    /// <summary>The advisory panel-address check, <c>GET /signup/address-availability</c>. Partitioned by client network.</summary>
    public const string SignupAddressAvailability = "signup-address-availability";

    /// <summary>
    /// Print Bridge device tokens, <c>/api/print-bridge/*</c> of Web and Api and the device hub of Web (WAS-299).
    /// Partitioned by client network. Only requests whose token is not known to belong to a registered device take part
    /// (<see cref="PrintBridgeDeviceAttempts"/>), so a working device is never limited by its address.
    /// </summary>
    public const string PrintBridgeDevice = "auth-print-bridge-device";

    /// <summary>
    /// A courier's connection code, scanned or typed, shown with <c>POST /courier/v1/connection/preview</c> of Wasla.Api and
    /// used with <c>POST /courier/v1/connection</c> (WAS-428), in one count. Partitioned by client network. Wrong
    /// typed codes are also counted in CentralDb, far more strictly
    /// (<see cref="Wasla.Application.Abstractions.Couriers.CourierLimits.TriesPerNetwork"/>).
    /// </summary>
    public const string CourierConnect = "auth-courier-connect";

    /// <summary>
    /// The other addresses of the courier app's API (WAS-428). Partitioned by client network. Only requests whose token is
    /// not known to work take part (<see cref="CourierPhoneAttempts"/>).
    /// </summary>
    public const string CourierPhone = "auth-courier-phone";

    /// <summary>Whether the policy's partitions are per tenant (the tenant resolved from the host, never from the request body).</summary>
    public static bool IsTenantScoped(string policy) =>
        policy is TenantLogin or ApiCredentialValidation or TenantForgotPassword or TenantPasswordChange or TenantResetPassword;

    /// <summary>
    /// Whether the policy limits password or device-token checks, with a separate limit for failed ones (<see cref="CredentialAttemptRule"/>,
    /// <see cref="CredentialAttemptLimiter"/>).
    /// </summary>
    public static bool IsCredentialCheck(string policy) =>
        policy is TenantLogin or CentralAdminLogin or ApiCredentialValidation or TenantPasswordChange or PrintBridgeDevice
            or CourierConnect or CourierPhone;
}

/// <summary>
/// Limits for the credential-entry and signup endpoints, bound from <c>AuthenticationRateLimiting</c>. Each policy is a fixed window:
/// at most <see cref="AuthenticationRateLimitRule.PermitLimit"/> attempts per partition per
/// <see cref="AuthenticationRateLimitRule.Window"/>, successful or not. The three password-check policies also allow at most
/// <see cref="CredentialAttemptRule.FailureLimit"/> failed attempts per window (WAS-99). Counters live in process memory.
/// </summary>
public sealed class AuthenticationRateLimitOptions
{
    public const string SectionName = "AuthenticationRateLimiting";

    public CredentialAttemptRule TenantLogin { get; set; } = new() { PermitLimit = 60, FailureLimit = 10, Window = TimeSpan.FromMinutes(5) };

    public CredentialAttemptRule CentralAdminLogin { get; set; } = new() { PermitLimit = 20, FailureLimit = 5, Window = TimeSpan.FromMinutes(5) };

    public CredentialAttemptRule ApiCredentialValidation { get; set; } = new() { PermitLimit = 60, FailureLimit = 10, Window = TimeSpan.FromMinutes(5) };

    /// <summary>
    /// A user changes their own password rarely; a few mistyped current passwords pass, and the account backoff limits a
    /// guess spread over many networks.
    /// </summary>
    public CredentialAttemptRule TenantPasswordChange { get; set; } = new() { PermitLimit = 20, FailureLimit = 5, Window = TimeSpan.FromMinutes(5) };

    /// <summary>
    /// Print Bridge requests with a missing or wrong device token (WAS-299). <see cref="CredentialAttemptRule.FailureLimit"/>
    /// is the limit that matters; <see cref="AuthenticationRateLimitRule.PermitLimit"/> bounds the checks of unknown tokens
    /// that end in no failure, such as requests cancelled by the client or made while CentralDb is unavailable.
    /// </summary>
    public CredentialAttemptRule PrintBridgeDevice { get; set; } = new() { PermitLimit = 600, FailureLimit = 30, Window = TimeSpan.FromMinutes(5) };

    /// <summary>
    /// Phones connecting (WAS-428): a restaurant connects all its couriers from one network in a few minutes, and a mobile
    /// operator's address is shared by many restaurants. Each phone uses two, to see whose the code is and to connect. A
    /// scanned code cannot be guessed, so this bounds the requests.
    /// </summary>
    public CredentialAttemptRule CourierConnect { get; set; } = new() { PermitLimit = 60, FailureLimit = 20, Window = TimeSpan.FromMinutes(10) };

    /// <summary>Courier app requests with a missing or wrong token (WAS-428). A short window: see <see cref="CourierPhoneAttempts"/>.</summary>
    public CredentialAttemptRule CourierPhone { get; set; } = new() { PermitLimit = 600, FailureLimit = 60, Window = TimeSpan.FromMinutes(1) };

    /// <summary>
    /// Not a network policy: all requests of one connected courier phone (WAS-428), counted by its token in
    /// <see cref="CourierPhoneAttempts"/>. The app needs about ten a minute; this stops one that repeats in a loop.
    /// </summary>
    public AuthenticationRateLimitRule CourierPhoneRequests { get; set; } = new() { PermitLimit = 120, Window = TimeSpan.FromMinutes(1) };

    public AuthenticationRateLimitRule TenantForgotPassword { get; set; } = new() { PermitLimit = 5, Window = TimeSpan.FromMinutes(10) };

    /// <summary>
    /// Not a network policy: the reset emails one tenant user gets (WAS-298). The background sender sends no further
    /// email, and writes no token, while the user already got <see cref="AuthenticationRateLimitRule.PermitLimit"/> reset
    /// links in the last <see cref="AuthenticationRateLimitRule.Window"/>; the latest of them keeps working, which is why
    /// the window may be no longer than a link's lifetime. Counted from the user's own reset tokens in the tenant
    /// database, so it holds across restarts and stores nothing for an email that belongs to no user; a job that deleted
    /// tokens younger than the window would weaken it.
    /// </summary>
    public AuthenticationRateLimitRule TenantPasswordResetEmails { get; set; } = new() { PermitLimit = 3, Window = TimeSpan.FromHours(1) };

    /// <summary>
    /// New-password submissions (WAS-296), valid or not: room for a few corrected passwords from several people of one
    /// restaurant, while each rejected submission costs no tenant database read.
    /// </summary>
    public AuthenticationRateLimitRule TenantResetPassword { get; set; } = new() { PermitLimit = 10, Window = TimeSpan.FromMinutes(10) };

    public AuthenticationRateLimitRule SignupSubmission { get; set; } = new() { PermitLimit = 10, Window = TimeSpan.FromHours(1) };

    public AuthenticationRateLimitRule SignupCheckout { get; set; } = new() { PermitLimit = 20, Window = TimeSpan.FromMinutes(10) };

    public AuthenticationRateLimitRule ContactSubmission { get; set; } = new() { PermitLimit = 5, Window = TimeSpan.FromHours(1) };

    public AuthenticationRateLimitRule PilotApplication { get; set; } = new() { PermitLimit = 30, Window = TimeSpan.FromHours(1) };

    public AuthenticationRateLimitRule PilotApplicationStore { get; set; } = new() { PermitLimit = 10, Window = TimeSpan.FromHours(1) };

    public AuthenticationRateLimitRule SignupDraftSave { get; set; } = new() { PermitLimit = 60, Window = TimeSpan.FromMinutes(10) };

    public AuthenticationRateLimitRule SignupDraftCreation { get; set; } = new() { PermitLimit = 20, Window = TimeSpan.FromHours(1) };

    public AuthenticationRateLimitRule SignupPhoneSend { get; set; } = new() { PermitLimit = 10, Window = TimeSpan.FromHours(1) };

    public AuthenticationRateLimitRule SignupPhoneVerify { get; set; } = new() { PermitLimit = 30, Window = TimeSpan.FromMinutes(10) };

    public AuthenticationRateLimitRule SignupAddressAvailability { get; set; } = new() { PermitLimit = 60, Window = TimeSpan.FromMinutes(5) };

    public AuthenticationRateLimitRule For(string policy) => policy switch
    {
        AuthenticationRateLimitPolicies.TenantLogin => TenantLogin,
        AuthenticationRateLimitPolicies.CentralAdminLogin => CentralAdminLogin,
        AuthenticationRateLimitPolicies.ApiCredentialValidation => ApiCredentialValidation,
        AuthenticationRateLimitPolicies.TenantPasswordChange => TenantPasswordChange,
        AuthenticationRateLimitPolicies.PrintBridgeDevice => PrintBridgeDevice,
        AuthenticationRateLimitPolicies.CourierConnect => CourierConnect,
        AuthenticationRateLimitPolicies.CourierPhone => CourierPhone,
        AuthenticationRateLimitPolicies.TenantForgotPassword => TenantForgotPassword,
        AuthenticationRateLimitPolicies.TenantResetPassword => TenantResetPassword,
        AuthenticationRateLimitPolicies.SignupSubmission => SignupSubmission,
        AuthenticationRateLimitPolicies.SignupCheckout => SignupCheckout,
        AuthenticationRateLimitPolicies.ContactSubmission => ContactSubmission,
        AuthenticationRateLimitPolicies.PilotApplication => PilotApplication,
        AuthenticationRateLimitPolicies.PilotApplicationStore => PilotApplicationStore,
        AuthenticationRateLimitPolicies.SignupDraftSave => SignupDraftSave,
        AuthenticationRateLimitPolicies.SignupDraftCreation => SignupDraftCreation,
        AuthenticationRateLimitPolicies.SignupPhoneSend => SignupPhoneSend,
        AuthenticationRateLimitPolicies.SignupPhoneVerify => SignupPhoneVerify,
        AuthenticationRateLimitPolicies.SignupAddressAvailability => SignupAddressAvailability,
        _ => throw new ArgumentOutOfRangeException(nameof(policy), policy, "Unknown authentication rate-limit policy.")
    };

    /// <summary>The rule of a password-check policy (<see cref="AuthenticationRateLimitPolicies.IsCredentialCheck"/>).</summary>
    public CredentialAttemptRule CredentialRule(string policy) => policy switch
    {
        AuthenticationRateLimitPolicies.TenantLogin => TenantLogin,
        AuthenticationRateLimitPolicies.CentralAdminLogin => CentralAdminLogin,
        AuthenticationRateLimitPolicies.ApiCredentialValidation => ApiCredentialValidation,
        AuthenticationRateLimitPolicies.TenantPasswordChange => TenantPasswordChange,
        AuthenticationRateLimitPolicies.PrintBridgeDevice => PrintBridgeDevice,
        AuthenticationRateLimitPolicies.CourierConnect => CourierConnect,
        AuthenticationRateLimitPolicies.CourierPhone => CourierPhone,
        _ => throw new ArgumentOutOfRangeException(nameof(policy), policy, "Not a password-check policy.")
    };
}

public class AuthenticationRateLimitRule
{
    /// <summary>Attempts per partition per window, successful or not.</summary>
    public int PermitLimit { get; set; }

    public TimeSpan Window { get; set; }
}

/// <summary>A password-check limit: <see cref="AuthenticationRateLimitRule.PermitLimit"/> attempts, of which at most <see cref="FailureLimit"/> may fail.</summary>
public sealed class CredentialAttemptRule : AuthenticationRateLimitRule
{
    /// <summary>Failed attempts per partition per window. A successful login does not use one.</summary>
    public int FailureLimit { get; set; }
}

/// <summary>
/// Rejects limits that would disable or break the limiter: no permits, a non-positive or sub-second window, or values
/// beyond what a login limit could reasonably mean. The host does not start with an invalid value.
/// </summary>
public sealed class AuthenticationRateLimitOptionsValidator : IValidateOptions<AuthenticationRateLimitOptions>
{
    public const int MaxPermitLimit = 10_000;
    public static readonly TimeSpan MinWindow = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(1);

    /// <summary>The longest window of <see cref="AuthenticationRateLimitOptions.TenantPasswordResetEmails"/>: a reset link's lifetime.</summary>
    public static readonly TimeSpan MaxPasswordResetEmailWindow = TimeSpan.FromMinutes(TenantPasswordResetService.TokenExpiryMinutes);

    public ValidateOptionsResult Validate(string? name, AuthenticationRateLimitOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        Check(options.TenantLogin, nameof(AuthenticationRateLimitOptions.TenantLogin), failures);
        Check(options.CentralAdminLogin, nameof(AuthenticationRateLimitOptions.CentralAdminLogin), failures);
        Check(options.ApiCredentialValidation, nameof(AuthenticationRateLimitOptions.ApiCredentialValidation), failures);
        Check(options.TenantPasswordChange, nameof(AuthenticationRateLimitOptions.TenantPasswordChange), failures);
        Check(options.PrintBridgeDevice, nameof(AuthenticationRateLimitOptions.PrintBridgeDevice), failures);
        Check(options.CourierConnect, nameof(AuthenticationRateLimitOptions.CourierConnect), failures);
        Check(options.CourierPhone, nameof(AuthenticationRateLimitOptions.CourierPhone), failures);
        Check(options.CourierPhoneRequests, nameof(AuthenticationRateLimitOptions.CourierPhoneRequests), failures);
        Check(options.TenantForgotPassword, nameof(AuthenticationRateLimitOptions.TenantForgotPassword), failures);
        Check(options.TenantPasswordResetEmails, nameof(AuthenticationRateLimitOptions.TenantPasswordResetEmails), failures);
        // A longer window would let someone use up a user's emails and leave the user without a working link once the
        // latest one expires, for the rest of the window.
        if (options.TenantPasswordResetEmails is { } resetEmails && resetEmails.Window > MaxPasswordResetEmailWindow)
        {
            failures.Add(
                $"{AuthenticationRateLimitOptions.SectionName}:{nameof(AuthenticationRateLimitOptions.TenantPasswordResetEmails)}:Window must not exceed the reset link's lifetime, {MaxPasswordResetEmailWindow:c}.");
        }
        Check(options.TenantResetPassword, nameof(AuthenticationRateLimitOptions.TenantResetPassword), failures);
        Check(options.SignupSubmission, nameof(AuthenticationRateLimitOptions.SignupSubmission), failures);
        Check(options.SignupCheckout, nameof(AuthenticationRateLimitOptions.SignupCheckout), failures);
        Check(options.ContactSubmission, nameof(AuthenticationRateLimitOptions.ContactSubmission), failures);
        Check(options.PilotApplication, nameof(AuthenticationRateLimitOptions.PilotApplication), failures);
        Check(options.PilotApplicationStore, nameof(AuthenticationRateLimitOptions.PilotApplicationStore), failures);
        Check(options.SignupDraftSave, nameof(AuthenticationRateLimitOptions.SignupDraftSave), failures);
        Check(options.SignupDraftCreation, nameof(AuthenticationRateLimitOptions.SignupDraftCreation), failures);
        Check(options.SignupPhoneSend, nameof(AuthenticationRateLimitOptions.SignupPhoneSend), failures);
        Check(options.SignupPhoneVerify, nameof(AuthenticationRateLimitOptions.SignupPhoneVerify), failures);
        Check(options.SignupAddressAvailability, nameof(AuthenticationRateLimitOptions.SignupAddressAvailability), failures);

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void Check(AuthenticationRateLimitRule? rule, string policy, ICollection<string> failures)
    {
        var key = $"{AuthenticationRateLimitOptions.SectionName}:{policy}";
        if (rule is null)
        {
            failures.Add($"{key} is required.");
            return;
        }

        if (rule.PermitLimit is < 1 or > MaxPermitLimit)
            failures.Add($"{key}:PermitLimit must be between 1 and {MaxPermitLimit}.");

        if (rule.Window < MinWindow || rule.Window > MaxWindow)
            failures.Add($"{key}:Window must be between {MinWindow:c} and {MaxWindow:c}.");

        if (rule is CredentialAttemptRule credential && credential.FailureLimit is < 1 or > MaxPermitLimit)
            failures.Add($"{key}:FailureLimit must be between 1 and {MaxPermitLimit}.");
    }
}
