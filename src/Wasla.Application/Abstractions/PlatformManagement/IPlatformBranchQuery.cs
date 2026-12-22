using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.PlatformManagement;

/// <summary>
/// Reads what the branch card shows (WAS-273): the tenant's platform connections, the provider's current branch state and
/// what Wasla has stored about the requests for it (decision record <c>docs/integrations/platform-store-management.md</c>,
/// "Screens and live updates"). It sends no write to the provider: those go through
/// <see cref="IPlatformCommandService"/> only. What <see cref="ReadAsync"/> sees is recorded by
/// <see cref="IPlatformTargetObservationRecorder"/>.
/// </summary>
/// <remarks>
/// Every call checks the rollout gate and the tenant's Orders assignment first (<see cref="IPlatformManagementGate"/>),
/// then the connection (this tenant's, active) and the platform's capability, before any provider call. Another tenant's
/// connection id gets the answer of an unknown one. No store or supplier id is taken from the caller: the read uses the
/// tenant's own connection.
/// </remarks>
public interface IPlatformBranchQuery
{
    /// <summary>The tenant's platform connections and what each offers. No provider call.</summary>
    Task<PlatformManagedConnectionList> ListConnectionsAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// Reads the connection's branch from the provider now (one branch lookup), records the observation, and returns it
    /// with the stored request state of the current store, drift included. A recording that fails does not fail the read.
    /// Cancelling <paramref name="ct"/> stops the read.
    /// </summary>
    Task<PlatformBranchReadResult> ReadAsync(Guid tenantId, Guid connectionId, CancellationToken ct);

    /// <summary>
    /// The stored state only, without a provider call: after a command, whose request has just read the provider back,
    /// the card shows what was recorded.
    /// </summary>
    Task<PlatformBranchReadResult> ReadStoredAsync(Guid tenantId, Guid connectionId, CancellationToken ct);
}

/// <summary>The tenant's connections, or <see cref="Available"/> false when the tenant is outside the gate or not on Orders.</summary>
public sealed record PlatformManagedConnectionList(bool Available, IReadOnlyList<PlatformManagedConnection> Connections)
{
    public static PlatformManagedConnectionList NotAvailable { get; } = new(false, []);
}

/// <summary>One platform connection of the tenant and the management its platform offers in Wasla.</summary>
/// <param name="SupportsBranch">A branch client is registered for the platform.</param>
/// <param name="SupportsMenu">A menu client is registered for the platform.</param>
public sealed record PlatformManagedConnection(
    Guid ConnectionId,
    FoodPlatform Platform,
    bool IsActive,
    bool SupportsBranch,
    bool SupportsMenu);

/// <summary>What became of a branch read.</summary>
public enum PlatformBranchReadAnswer
{
    /// <summary>Outside the rollout gate or not an active Wasla Orders tenant. The default value; Web answers 404.</summary>
    NotAvailable = 0,

    /// <summary>No such connection for this tenant; another tenant's connection id gets this same answer.</summary>
    ConnectionNotFound = 1,

    /// <summary>The connection is the tenant's, but it is not active. Nothing was read.</summary>
    ConnectionInactive = 2,

    /// <summary>Wasla offers no branch management for the connection's platform. Nothing was read.</summary>
    CapabilityNotSupported = 3,

    /// <summary><see cref="PlatformBranchReadResult.Branch"/> holds the branch.</summary>
    Read = 4
}

/// <summary>The answer to a branch read; <see cref="Branch"/> is set exactly when the answer is <see cref="PlatformBranchReadAnswer.Read"/>.</summary>
public sealed record PlatformBranchReadResult(PlatformBranchReadAnswer Answer, PlatformBranchView? Branch = null);

/// <summary>
/// The branch as the card shows it. <see cref="ProviderRead"/> is the provider read of this call (null for
/// <see cref="IPlatformBranchQuery.ReadStoredAsync"/>); <see cref="LastObservation"/> is the last observation Wasla stored
/// for the current store, which can be older, or newer when a command finished during the read. <see cref="Request"/> is the user's last request and the latest command,
/// never the provider's state.
/// </summary>
/// <param name="ClosingTakesDetails">
/// The platform's close takes a reason and a duration from its read (WAS-334): a close is offered only with a successful
/// <see cref="ProviderRead"/> whose <see cref="PlatformBranchProviderRead.Availability"/> offers them.
/// </param>
public sealed record PlatformBranchView(
    Guid ConnectionId,
    FoodPlatform Platform,
    PlatformBranchProviderRead? ProviderRead,
    PlatformTargetObservation? LastObservation,
    PlatformTargetRequestView Request,
    bool ClosingTakesDetails = false);

/// <summary>
/// One read of the branch from the provider. When <see cref="Outcome"/> is <see cref="PlatformBranchReadOutcome.Succeeded"/>,
/// <see cref="Observed"/> holds the reported status (<see cref="PlatformTargetStatus.Unrecognized"/> for a value Wasla does
/// not recognize) and the time the read started; otherwise it is null.
/// </summary>
/// <param name="BranchName">The name the platform shows for the branch, or null.</param>
/// <param name="WorkingHours">The weekly working hours as the platform reports them, read only; null when it reports none.</param>
/// <param name="Availability">
/// The closure details a platform such as Yemeksepeti reports with the state (WAS-334); null when it reports none or the
/// read failed.
/// </param>
public sealed record PlatformBranchProviderRead(
    PlatformBranchReadOutcome Outcome,
    PlatformTargetObservation? Observed,
    string? BranchName,
    IReadOnlyList<PlatformWorkingPeriodView>? WorkingHours,
    PlatformBranchAvailabilityView? Availability = null);

/// <summary>How a provider read of the branch ended. The default value is a read that gave no usable answer.</summary>
public enum PlatformBranchReadOutcome
{
    /// <summary>No usable answer: a timeout, a dropped connection, a 5xx or an answer that could not be read.</summary>
    Unavailable = 0,

    Succeeded,

    /// <summary>The branch lookup ended without the connection's store.</summary>
    StoreNotFound,

    /// <summary>The provider refused the credentials (401 or 403).</summary>
    AuthFailed,

    /// <summary>The platform does not offer the read for this store (a plain-text 404).</summary>
    NotSupported,

    /// <summary>The provider throttled the read (429).</summary>
    Throttled,

    /// <summary>The provider refused the read (400 or another 4xx).</summary>
    Rejected,

    /// <summary>The connection lacks what the platform's branch calls need (for example a supplier id). Nothing was sent.</summary>
    NotConfigured
}

/// <summary>
/// One opening period on one day of the week, in the branch's local time as the platform reports it.
/// <paramref name="Closes"/> at or before <paramref name="Opens"/> means the period ends on the next day.
/// </summary>
public sealed record PlatformWorkingPeriodView(DayOfWeek Day, TimeOnly Opens, TimeOnly Closes);
