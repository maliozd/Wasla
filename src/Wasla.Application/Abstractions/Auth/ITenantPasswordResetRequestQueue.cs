namespace Wasla.Application.Abstractions.Auth;

/// <summary>
/// A forgot-password request the tenant page accepted (WAS-99), handled later in the background by
/// <see cref="ITenantPasswordResetService.RequestResetAsync"/>. <see cref="TenantId"/> is the tenant the server resolved
/// for the request; <see cref="ResetUrlFactory"/> builds the link from values taken when the request was accepted, never
/// from a request that has ended. The email's language comes from the account it goes to (WAS-300), not from the page.
/// </summary>
public sealed record TenantPasswordResetRequest(
    Guid TenantId,
    string Email,
    TenantPasswordResetUrlFactory ResetUrlFactory)
{
    /// <summary>Leaves the email out, so a logged request never shows it.</summary>
    public override string ToString() => $"{nameof(TenantPasswordResetRequest)} {{ TenantId = {TenantId} }}";
}

/// <summary>
/// The bounded queue between the forgot-password page and the background sender (WAS-99). The page answers without
/// waiting for the account lookup, the token or the email.
/// </summary>
public interface ITenantPasswordResetRequestQueue
{
    /// <summary>
    /// Queues <paramref name="request"/> without waiting. False when the queue is full, its tenant already has its share
    /// of the queue waiting (WAS-298), or the queue no longer takes requests (the application is stopping): nothing was
    /// looked up or sent, and the visitor should try again.
    /// </summary>
    bool TryEnqueue(TenantPasswordResetRequest request);
}
