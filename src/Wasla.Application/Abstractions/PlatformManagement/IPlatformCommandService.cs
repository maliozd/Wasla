using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.PlatformManagement;

/// <summary>
/// Opens or closes a platform branch and sets a product's sale status (WAS-269), following "Rule for every write" of
/// the decision record <c>docs/integrations/platform-store-management.md</c>. Web calls it; Web never calls a provider
/// client or EF.
/// </summary>
/// <remarks>
/// <para>
/// Every request is checked before any provider call: the tenant's Orders assignment
/// (<see cref="IPlatformManagementGate"/>), the connection (this tenant's, active) and the platform's capability. The
/// caller has already applied the <c>CanManagePlatformStoreAndMenu</c> policy and antiforgery.
/// </para>
/// <para>
/// A request takes the connection's lock without waiting. While another request of the same connection holds it, branch
/// and product alike, the request is refused with <see cref="PlatformCommandAnswer.Busy"/> and nothing is recorded.
/// A recorded command sends exactly one write, which an aborted request does not stop, reads the provider back once and
/// records the result before the lock is released. Nothing is ever resent.
/// </para>
/// </remarks>
public interface IPlatformCommandService
{
    /// <summary>Opens or closes the connection's branch: <see cref="PlatformTargetStatus.Open"/> or <see cref="PlatformTargetStatus.Closed"/>.</summary>
    Task<PlatformCommandResult> SetBranchStatusAsync(PlatformBranchCommandRequest request, CancellationToken ct);

    /// <summary>Sets one product of the connection's menu <see cref="PlatformTargetStatus.Active"/> or <see cref="PlatformTargetStatus.Passive"/>.</summary>
    Task<PlatformCommandResult> SetProductSaleStatusAsync(PlatformProductCommandRequest request, CancellationToken ct);
}

/// <summary>
/// A request to open or close the branch of <paramref name="ConnectionId"/>. The store is always the connection's own;
/// no store or supplier id is taken from a request.
/// </summary>
/// <param name="TenantId">The tenant resolved on the server, never one from the request body.</param>
/// <param name="UserId">The signed-in user who asked.</param>
/// <param name="IdempotencyKey">
/// The caller's key for this one press (for example a value rendered into the form), at most
/// <see cref="PlatformCommandRequestLimits.IdempotencyKeyMaxLength"/> characters. A request repeated with the same key,
/// user, connection, target and status returns the command the first one recorded and does nothing else.
/// </param>
/// <param name="Closing">
/// The reason and duration of a close (WAS-334). Required for a close on a platform whose close takes them
/// (<see cref="PlatformBranchView.ClosingTakesDetails"/>), ignored on other platforms, and refused with an open. It is
/// sent with the write, not stored on the command.
/// </param>
public sealed record PlatformBranchCommandRequest(
    Guid TenantId,
    Guid ConnectionId,
    Guid UserId,
    PlatformTargetStatus TargetStatus,
    string IdempotencyKey,
    PlatformBranchClosingRequest? Closing = null);

/// <summary>
/// A request to set the sale status of product <paramref name="ProductId"/> (an id from the connection's menu read)
/// under <paramref name="ConnectionId"/>. The product id is sent only under the tenant's own connection.
/// </summary>
/// <param name="TenantId">The tenant resolved on the server, never one from the request body.</param>
/// <param name="UserId">The signed-in user who asked.</param>
/// <param name="IdempotencyKey">As on <see cref="PlatformBranchCommandRequest.IdempotencyKey"/>.</param>
public sealed record PlatformProductCommandRequest(
    Guid TenantId,
    Guid ConnectionId,
    Guid UserId,
    string ProductId,
    PlatformTargetStatus TargetStatus,
    string IdempotencyKey);

/// <summary>Input limits of a command request; a request outside them is <see cref="PlatformCommandAnswer.InvalidRequest"/>.</summary>
public static class PlatformCommandRequestLimits
{
    public const int IdempotencyKeyMaxLength = 128;

    /// <summary>The stored length of a provider target id (<c>PlatformTargetStates.ProviderTargetId</c>).</summary>
    public const int ProductIdMaxLength = 128;

    /// <summary>
    /// Whether <paramref name="id"/> is acceptable as a product id. It goes into a provider path, so one that could change
    /// the path is refused before anything is recorded or read: empty or too long, whitespace or control characters, a
    /// path or query separator, an escape, or a dot segment.
    /// </summary>
    public static bool IsProductId(string? id) =>
        !string.IsNullOrEmpty(id)
        && id.Length <= ProductIdMaxLength
        && id is not ("." or "..")
        && !id.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or '%' or '?' or '#');
}

/// <summary>What became of a command request.</summary>
public enum PlatformCommandAnswer
{
    /// <summary>
    /// The tenant is not an active Wasla Orders tenant, or its package does not include branch and menu management. The
    /// default value, so an unset answer refuses. Web answers it as not found; its entry has already told a Starter
    /// business about the package.
    /// </summary>
    NotAvailable = 0,

    /// <summary>No such connection for this tenant. Another tenant's connection id gets this same answer.</summary>
    ConnectionNotFound = 1,

    /// <summary>The connection is the tenant's, but it is not active.</summary>
    ConnectionInactive = 2,

    /// <summary>The connection's platform does not offer branch (or menu) management.</summary>
    CapabilityNotSupported = 3,

    /// <summary>
    /// A target status of the wrong kind, an empty or oversized key, a product id that cannot be a provider id, or a close
    /// without the reason and duration its platform needs (WAS-334).
    /// </summary>
    InvalidRequest = 4,

    /// <summary>Another operation is running on this connection. Nothing was recorded or queued.</summary>
    Busy = 5,

    /// <summary>
    /// The stored state already matched the target and one fresh provider read confirmed it: no command was recorded and
    /// nothing was sent. <see cref="PlatformCommandResult.Observed"/> holds that read.
    /// </summary>
    AlreadyInTarget = 6,

    /// <summary>A command exists for the request: <see cref="PlatformCommandResult.Command"/> says how it ended.</summary>
    CommandRecorded = 7,

    /// <summary>
    /// Price requests (WAS-295): the connection's branch could not be confirmed at the provider (no store id, or the
    /// branch lookup failed or did not find it). Nothing was recorded or sent.
    /// </summary>
    BranchNotVerified = 8,

    /// <summary>Price requests: the fresh menu read before the write does not list the product. Nothing was recorded or sent.</summary>
    ProductNotFound = 9,

    /// <summary>Price requests: the fresh menu read before the write failed. Nothing was recorded or sent.</summary>
    TargetReadFailed = 10,

    /// <summary>
    /// Price requests: an earlier price request of the same product still awaits verification and asks for another price.
    /// Nothing was recorded or sent; a request for the same price gets that earlier command instead.
    /// </summary>
    TargetCommandUnderWay = 11,

    /// <summary>
    /// Price requests: the product's earlier price request ended Wasla's verification window without a result, and its
    /// report, read once, shows it still in progress or could not be read now. It may still be applied, so nothing was
    /// recorded or sent; a later request reads the report again.
    /// </summary>
    PreviousRequestUnresolved = 12,

    /// <summary>
    /// Price requests: the product's earlier price request has no result Wasla can read: it has no request id, or the
    /// provider no longer answers for it. Nothing was recorded or sent; the operator checks the seller panel.
    /// </summary>
    PreviousRequestNeedsReview = 13
}

/// <summary>
/// The answer to a command request. <see cref="Observed"/> is the target's last observed state, never the desired one:
/// for an <see cref="PlatformCommandStatus.Unknown"/> command it is what the screen shows next to "result uncertain".
/// </summary>
public sealed record PlatformCommandResult(
    PlatformCommandAnswer Answer,
    PlatformCommandSummary? Command = null,
    PlatformTargetObservation? Observed = null,
    bool IsRepeat = false)
{
    /// <summary>True when the command may have been applied but no read confirmed it ("Sonuç belirsiz").</summary>
    public bool IsResultUncertain => Command?.Status == PlatformCommandStatus.Unknown;
}

/// <summary>One recorded command as a request sees it. <see cref="Outcome"/> is a dotted key (<see cref="PlatformCommandOutcomes"/>).</summary>
/// <param name="NextReadAt">When its next verification read is due (UTC), or null when none remains (WAS-280).</param>
public sealed record PlatformCommandSummary(
    Guid Id,
    Guid ConnectionId,
    PlatformTargetKind TargetKind,
    string ProviderTargetId,
    PlatformTargetStatus TargetStatus,
    PlatformCommandStatus Status,
    string? Outcome,
    PlatformTargetStatus? ReadBackStatus,
    DateTime? ReadBackAt,
    DateTime CreatedAt,
    DateTime? NextReadAt = null);

/// <summary>A status read from the provider and when it was read.</summary>
public sealed record PlatformTargetObservation(PlatformTargetStatus Status, DateTime ObservedAt);

/// <summary>
/// The dotted keys stored in <c>PlatformCommand.Outcome</c> and as <c>IntegrationError.ErrorType</c>. They are never
/// provider text; Web maps them to localized text.
/// </summary>
public static class PlatformCommandOutcomes
{
    /// <summary>A provider read showed the target status.</summary>
    public const string Verified = "PlatformCommand.Verified";

    /// <summary>The write may have been applied, but no read confirmed it.</summary>
    public const string Unconfirmed = "PlatformCommand.Unconfirmed";

    /// <summary>429: the provider throttled the write.</summary>
    public const string Throttled = "PlatformCommand.Throttled";

    /// <summary>409 and the read-back showed another state.</summary>
    public const string Conflict = "PlatformCommand.Conflict";

    /// <summary>A plain-text 404: the platform does not offer the call for this store.</summary>
    public const string NotSupported = "PlatformCommand.NotSupported";

    /// <summary>400 or another 4xx not listed here.</summary>
    public const string Rejected = "PlatformCommand.Rejected";

    /// <summary>401 or 403.</summary>
    public const string AuthFailed = "PlatformCommand.AuthFailed";

    /// <summary>A newer command for the same target replaced it.</summary>
    public const string Superseded = "PlatformCommand.Superseded";

    /// <summary>The connection's store or supplier changed: nothing more is sent to or read from the old store.</summary>
    public const string StoreChanged = "PlatformCommand.StoreChanged";

    /// <summary>The connection was removed before the write.</summary>
    public const string ConnectionRemoved = "PlatformCommand.ConnectionRemoved";

    /// <summary>The connection was deactivated before the write.</summary>
    public const string ConnectionInactive = "PlatformCommand.ConnectionInactive";

    /// <summary>The client refused the write before sending anything (for example unusable credentials).</summary>
    public const string NotSent = "PlatformCommand.NotSent";

    /// <summary>
    /// Price commands (WAS-295): the provider reported the product's item of the accepted request as failed. Nothing was
    /// applied.
    /// </summary>
    public const string ItemRejected = "PlatformCommand.ItemRejected";

    /// <summary>A Pending command whose request stopped before sending, cancelled by the takeover.</summary>
    public const string RequestStopped = "PlatformCommand.RequestStopped";
}
