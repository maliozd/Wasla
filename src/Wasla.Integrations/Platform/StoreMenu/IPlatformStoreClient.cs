namespace Wasla.Integrations.Platform.StoreMenu;

/// <summary>
/// A platform's branch (store) calls (WAS-266): read a branch's state and weekly working hours, and open or close it.
/// An optional capability, separate from <see cref="IFoodPlatformClient"/>: a platform supports it when a client for it
/// is registered. Every call gets the connection as a <see cref="ProviderConnectionContext"/>, like the order calls, and
/// works only on the connection's own store.
/// </summary>
/// <remarks>
/// A client classifies every provider answer (<see cref="PlatformCallResult"/>) and never throws for one. It throws only
/// before anything is sent: for a connection it cannot call (missing supplier or executor, a refused API route), when
/// credentials cannot be resolved, or when <c>ct</c> is cancelled before sending.
/// </remarks>
public interface IPlatformStoreClient
{
    ProviderPlatform Platform { get; }

    /// <summary>
    /// Reads the connection's branch. A lookup that does not find the connection's store fails with
    /// <see cref="PlatformCallFailure.StoreNotFound"/> (outcome <see cref="PlatformCallOutcome.Unknown"/>): it never
    /// reports the branch as open or closed. Cancelling <paramref name="ct"/> stops the read with an
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    Task<PlatformCallResult<PlatformBranch>> ReadBranchAsync(ProviderConnectionContext connection, CancellationToken ct);

    /// <summary>
    /// Sends one request that sets the branch to <paramref name="status"/> (<see cref="PlatformBranchStatus.Open"/> or
    /// <see cref="PlatformBranchStatus.Closed"/>; anything else throws). Never repeated. Success means only that the
    /// provider accepted the request: the caller reads the branch back to verify it. <paramref name="ct"/> stops only
    /// the wait before sending; once sent, the request runs until the provider answers or the client's request timeout,
    /// so an aborted caller cannot leave it half-sent.
    /// </summary>
    Task<PlatformCallResult> SetBranchStatusAsync(ProviderConnectionContext connection, PlatformBranchStatus status, CancellationToken ct);

    /// <summary>
    /// Whether a close takes a reason and a duration from the platform's read (WAS-334, Yemeksepeti). Such a platform's
    /// reads carry <see cref="PlatformBranch.Availability"/>, and a close goes through <see cref="CloseBranchAsync"/>.
    /// </summary>
    bool ClosingTakesDetails => false;

    /// <summary>
    /// Sends one request that closes the branch with <paramref name="close"/>'s reason and duration, under the same rules
    /// as <see cref="SetBranchStatusAsync"/>. A platform whose close takes neither (<see cref="ClosingTakesDetails"/>
    /// false) sends its plain close and ignores them.
    /// </summary>
    Task<PlatformCallResult> CloseBranchAsync(ProviderConnectionContext connection, PlatformBranchClose close, CancellationToken ct) =>
        SetBranchStatusAsync(connection, PlatformBranchStatus.Closed, ct);
}
