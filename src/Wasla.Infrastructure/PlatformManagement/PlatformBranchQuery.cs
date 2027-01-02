using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Security;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;
using Wasla.Infrastructure.Services;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// <see cref="IPlatformBranchQuery"/>: the branch card's reads (WAS-273). It reads the provider through the tenant's own
/// connection and the store client registered for its platform, hands what it saw to
/// <see cref="IPlatformTargetObservationRecorder"/> (WAS-272), and reads <c>PlatformTargetStates</c> and
/// <c>PlatformCommands</c> for the current store. It writes nothing itself: no command, no
/// <see cref="IntegrationError"/>, and order sync state is never touched.
/// </summary>
public sealed class PlatformBranchQuery : IPlatformBranchQuery
{
    private readonly IPlatformManagementGate _gate;
    private readonly ITenantDbContextFactory _dbFactory;
    private readonly PlatformTargetReader _reader;
    private readonly IPlatformTargetObservationRecorder _recorder;
    private readonly ISecretManager _secretManager;
    private readonly TimeProvider _time;
    private readonly ILogger<PlatformBranchQuery> _logger;

    public PlatformBranchQuery(
        IPlatformManagementGate gate,
        ITenantDbContextFactory dbFactory,
        IEnumerable<IPlatformStoreClient> storeClients,
        IEnumerable<IPlatformMenuClient> menuClients,
        IPlatformTargetObservationRecorder recorder,
        ISecretManager secretManager,
        TimeProvider time,
        ILogger<PlatformBranchQuery> logger)
    {
        _gate = gate;
        _dbFactory = dbFactory;
        _reader = new PlatformTargetReader(storeClients, menuClients);
        _recorder = recorder;
        _secretManager = secretManager;
        _time = time;
        _logger = logger;
    }

    public async Task<PlatformManagedConnectionList> ListConnectionsAsync(Guid tenantId, CancellationToken ct)
    {
        if (!await IsAllowedAsync(tenantId, ct).ConfigureAwait(false))
            return PlatformManagedConnectionList.NotAvailable;

        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var connections = await db.PlatformConnections
            .AsNoTracking()
            .OrderBy(c => c.Platform)
            .ThenBy(c => c.CreatedAt)
            .Select(c => new { c.Id, c.Platform, c.IsActive })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return new PlatformManagedConnectionList(
            true,
            connections
                .Select(c => new PlatformManagedConnection(
                    c.Id,
                    c.Platform,
                    c.IsActive,
                    _reader.StoreClient(c.Platform.ToProviderPlatform()) is not null,
                    _reader.MenuClient(c.Platform.ToProviderPlatform()) is not null))
                .ToList());
    }

    public Task<PlatformBranchReadResult> ReadAsync(Guid tenantId, Guid connectionId, CancellationToken ct) =>
        ReadCoreAsync(tenantId, connectionId, readProvider: true, ct);

    public Task<PlatformBranchReadResult> ReadStoredAsync(Guid tenantId, Guid connectionId, CancellationToken ct) =>
        ReadCoreAsync(tenantId, connectionId, readProvider: false, ct);

    private async Task<PlatformBranchReadResult> ReadCoreAsync(Guid tenantId, Guid connectionId, bool readProvider, CancellationToken ct)
    {
        // The gate first, with the Orders assignment (WAS-268) and the package, before the tenant database and any provider call.
        if (!await IsAllowedAsync(tenantId, ct).ConfigureAwait(false))
            return new PlatformBranchReadResult(PlatformBranchReadAnswer.NotAvailable);

        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        // The tenant database holds only this tenant's connections: another tenant's id is simply not found.
        var connection = await db.PlatformConnections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == connectionId, ct).ConfigureAwait(false);
        if (connection is null)
            return new PlatformBranchReadResult(PlatformBranchReadAnswer.ConnectionNotFound);
        if (!connection.IsActive)
            return new PlatformBranchReadResult(PlatformBranchReadAnswer.ConnectionInactive);

        var client = _reader.StoreClient(connection.Platform.ToProviderPlatform());
        if (client is null)
            return new PlatformBranchReadResult(PlatformBranchReadAnswer.CapabilityNotSupported);

        var providerRead = readProvider ? await ReadProviderAsync(client, connection, ct).ConfigureAwait(false) : null;
        if (providerRead?.Observed is { } observed)
            await RecordAsync(tenantId, connection, observed, providerRead.WorkingHours, ct).ConfigureAwait(false);

        // Read after the provider call and the recording, so the card shows drift that this read found and the result of a
        // command that finished meanwhile.
        var (observation, request) = await ReadStoredStateAsync(db, connection, ct).ConfigureAwait(false);
        return new PlatformBranchReadResult(
            PlatformBranchReadAnswer.Read,
            new PlatformBranchView(connection.Id, connection.Platform, providerRead, observation, request, client.ClosingTakesDetails));
    }

    private async Task<bool> IsAllowedAsync(Guid tenantId, CancellationToken ct)
    {
        var access = await _gate.CheckUseAsync(tenantId, ct).ConfigureAwait(false);
        if (access == PlatformManagementTenantAccess.Allowed)
            return true;

        _logger.LogInformation("Platform branch read refused: {Access}. TenantId={TenantId}", access, tenantId);
        return false;
    }

    /// <summary>
    /// Hands the read to the one recorder of observations and drift. The card does not depend on it: a recording that
    /// fails is logged, and the card still shows what the platform showed.
    /// </summary>
    private async Task RecordAsync(
        Guid tenantId,
        PlatformConnection connection,
        PlatformTargetObservation observed,
        IReadOnlyList<PlatformWorkingPeriodView>? workingHours,
        CancellationToken ct)
    {
        try
        {
            await _recorder.RecordAsync(
                    tenantId,
                    new PlatformTargetObservationReport(
                        connection.Id,
                        PlatformTargetKind.Store,
                        connection.StoreId,
                        connection.StoreId,
                        connection.SupplierId,
                        observed.Status,
                        observed.ObservedAt,
                        workingHours),
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Platform branch observation not recorded; the card shows the read without it. ConnectionId={ConnectionId} Platform={Platform}",
                connection.Id,
                connection.Platform);
        }
    }

    private async Task<PlatformBranchProviderRead> ReadProviderAsync(IPlatformStoreClient client, PlatformConnection connection, CancellationToken ct)
    {
        // The time the read starts, not the time it ends: the platform's answer is at least this recent. A command verified
        // while a slow read was under way is then newer than the read, which cannot undo it or look like drift.
        var readAt = _time.GetUtcNow().UtcDateTime;
        PlatformCallResult<PlatformBranch> read;
        try
        {
            read = await client.ReadBranchAsync(connection.ToProviderContext(_secretManager), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (OrderAutoApprovePolicy.CertainlyNotSent(ex))
        {
            // The client refused before sending: a connection it cannot call, such as one without a supplier id.
            _logger.LogWarning(
                "Platform branch read not sent: the client cannot call this connection ({ExceptionType}). ConnectionId={ConnectionId} Platform={Platform}",
                ex.GetType().Name,
                connection.Id,
                connection.Platform);
            return new PlatformBranchProviderRead(PlatformBranchReadOutcome.NotConfigured, null, null, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Platform branch read failed. ConnectionId={ConnectionId} Platform={Platform}",
                connection.Id,
                connection.Platform);
            return new PlatformBranchProviderRead(PlatformBranchReadOutcome.Unavailable, null, null, null);
        }

        if (!read.IsSuccess)
        {
            // The client has logged its own classification; nothing of the answer is kept here.
            return new PlatformBranchProviderRead(OutcomeOf(read.Call), null, null, null);
        }

        var branch = read.Value;
        var hours = PlatformTargetReader.HoursOf(branch);

        return new PlatformBranchProviderRead(
            PlatformBranchReadOutcome.Succeeded,
            new PlatformTargetObservation(PlatformTargetReader.ToTargetStatus(branch.Status), readAt),
            string.IsNullOrWhiteSpace(branch.Name) ? null : branch.Name.Trim(),
            hours,
            AvailabilityOf(branch.Availability));
    }

    /// <summary>The closure details of a read (WAS-334), as the card shows them; null when the platform reports none.</summary>
    private static PlatformBranchAvailabilityView? AvailabilityOf(PlatformBranchAvailability? availability) =>
        availability is null
            ? null
            : new PlatformBranchAvailabilityView(
                availability.Changeable,
                availability.ClosedReason?.ToAppCloseReason(),
                availability.ClosedUntil?.UtcDateTime,
                availability.CloseReasons.Select(r => r.ToAppCloseReason()).ToList(),
                availability.Closings
                    .Select(c => new PlatformBranchClosingOption(c.Kind.ToAppClosingKind(), c.Minutes))
                    .ToList());

    private static PlatformBranchReadOutcome OutcomeOf(PlatformCallResult call) => call switch
    {
        { Failure: PlatformCallFailure.StoreNotFound } => PlatformBranchReadOutcome.StoreNotFound,
        { Outcome: PlatformCallOutcome.AuthFailed } => PlatformBranchReadOutcome.AuthFailed,
        { Outcome: PlatformCallOutcome.NotSupported } => PlatformBranchReadOutcome.NotSupported,
        { Outcome: PlatformCallOutcome.Throttled } => PlatformBranchReadOutcome.Throttled,
        { Outcome: PlatformCallOutcome.Rejected } => PlatformBranchReadOutcome.Rejected,
        _ => PlatformBranchReadOutcome.Unavailable
    };

    /// <summary>
    /// The stored observation and request state of the connection's current store. A target row written under an earlier
    /// store, and commands of an earlier store or supplier, are never shown as the current store's (WAS-241).
    /// </summary>
    /// <remarks>
    /// Two statements, the latest command first. Whatever ends a command (the request's read-back, the Worker's
    /// verification, a takeover) writes the command and its target row in one transaction, and a commit can fall between
    /// the two reads. Read in this order, such a commit gives a command still under way with the newer target row: the
    /// card keeps following, and its next check reads both final. The other order would give a finished command with the
    /// row from before it, and the card would stop following on the old state.
    /// </remarks>
    private static async Task<(PlatformTargetObservation? Observation, PlatformTargetRequestView Request)> ReadStoredStateAsync(
        TenantDbContext db,
        PlatformConnection connection,
        CancellationToken ct)
    {
        // The newest command of the branch target. One recorded under another supplier belongs to an earlier store, so the
        // current store then has no latest command to show.
        var latest = await db.PlatformCommands
            .AsNoTracking()
            .Where(c => c.ConnectionId == connection.Id && c.TargetKind == PlatformTargetKind.Store && c.ProviderTargetId == connection.StoreId)
            .OrderByDescending(c => c.CreatedAt)
            .ThenByDescending(c => c.DesiredVersion)
            .Select(c => new
            {
                c.Id,
                c.TargetStatus,
                c.Status,
                c.Outcome,
                c.CreatedAt,
                c.ReadBackAt,
                c.NextReadAt,
                c.StoreIdSnapshot,
                c.SupplierIdSnapshot
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (latest is not null && !OrderStoreIdentity.SameStore(latest.StoreIdSnapshot, latest.SupplierIdSnapshot, connection))
            latest = null;

        var state = await db.PlatformTargetStates
            .AsNoTracking()
            .Where(s => s.ConnectionId == connection.Id && s.TargetKind == PlatformTargetKind.Store && s.ProviderTargetId == connection.StoreId)
            .Select(s => new { s.StoreIdSnapshot, s.Reconciliation, s.DesiredStatus, s.DesiredAt, s.ObservedStatus, s.ObservedAt })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (state is not null && !ProviderIdentifier.Same(state.StoreIdSnapshot, connection.StoreId))
            state = null;

        var observation = state is { ObservedStatus: { } observed, ObservedAt: { } at }
            ? new PlatformTargetObservation(observed, at)
            : null;
        var request = new PlatformTargetRequestView(
            state?.Reconciliation,
            state?.DesiredStatus,
            state?.DesiredAt,
            latest is null
                ? null
                : new PlatformLatestCommandView(latest.Id, latest.TargetStatus!.Value, latest.Status, latest.Outcome, latest.CreatedAt, latest.ReadBackAt, latest.NextReadAt));
        return (observation, request);
    }
}
