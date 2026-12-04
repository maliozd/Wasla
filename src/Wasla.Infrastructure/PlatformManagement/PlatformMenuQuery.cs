using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Security;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// <see cref="IPlatformMenuQuery"/>: the connection's menu as the provider reports it, through the tenant's own connection
/// and its platform's <see cref="IPlatformMenuClient"/>, served again from <see cref="PlatformMenuReadCache"/> for a short
/// time. A fresh read is handed to <see cref="IPlatformTargetObservationRecorder"/> (WAS-272), and the products' stored
/// requests come from <c>PlatformTargetStates</c> and <c>PlatformCommands</c> in one query. It writes nothing itself: no
/// observation, no drift and no command.
/// </summary>
public sealed class PlatformMenuQuery : IPlatformMenuQuery
{
    private readonly IPlatformManagementGate _gate;
    private readonly ITenantDbContextFactory _dbFactory;
    private readonly IEnumerable<IPlatformMenuClient> _menuClients;
    private readonly IPlatformTargetObservationRecorder _recorder;
    private readonly ISecretManager _secretManager;
    private readonly PlatformMenuReadCache _cache;
    private readonly TimeProvider _time;
    private readonly ILogger<PlatformMenuQuery> _logger;

    public PlatformMenuQuery(
        IPlatformManagementGate gate,
        ITenantDbContextFactory dbFactory,
        IEnumerable<IPlatformMenuClient> menuClients,
        IPlatformTargetObservationRecorder recorder,
        ISecretManager secretManager,
        PlatformMenuReadCache cache,
        TimeProvider time,
        ILogger<PlatformMenuQuery> logger)
    {
        _gate = gate;
        _dbFactory = dbFactory;
        _menuClients = menuClients;
        _recorder = recorder;
        _secretManager = secretManager;
        _cache = cache;
        _time = time;
        _logger = logger;
    }

    public async Task<PlatformMenuReadResult> ReadMenuAsync(PlatformMenuReadRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The gate and the Orders assignment first, before the database and any provider call (WAS-268).
        var access = await _gate.CheckTenantAsync(request.TenantId, ct).ConfigureAwait(false);
        if (access != PlatformManagementTenantAccess.Allowed)
        {
            _logger.LogInformation(
                "Platform menu read refused: {Access}. TenantId={TenantId} ConnectionId={ConnectionId}",
                access,
                request.TenantId,
                request.ConnectionId);
            return new PlatformMenuReadResult(PlatformMenuReadAnswer.NotAvailable);
        }

        if (request.ConnectionId == Guid.Empty)
            return new PlatformMenuReadResult(PlatformMenuReadAnswer.ConnectionNotFound);

        await using var db = await _dbFactory.CreateAsync(request.TenantId, ct).ConfigureAwait(false);

        // The tenant's own connection only: the tenant database holds no other tenant's, so another tenant's id gets the
        // answer of an unknown one.
        var connection = await db.PlatformConnections.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == request.ConnectionId, ct)
            .ConfigureAwait(false);
        if (connection is null)
            return new PlatformMenuReadResult(PlatformMenuReadAnswer.ConnectionNotFound);
        if (!connection.IsActive)
            return new PlatformMenuReadResult(PlatformMenuReadAnswer.ConnectionInactive, connection.Platform);

        var client = _menuClients.FirstOrDefault(c => c.Platform == connection.Platform.ToProviderPlatform());
        if (client is null)
            return new PlatformMenuReadResult(PlatformMenuReadAnswer.CapabilityNotSupported, connection.Platform);

        var read = request.Refresh ? null : _cache.TryGet(request.TenantId, connection);
        var fromCache = read is not null;
        if (read is null)
        {
            var generation = _cache.Generation(request.TenantId, connection.Id);

            // The time the read starts, not the time it ends: the platform's answer is at least this recent. A command
            // verified while a slow read was under way is then newer than the read, which cannot undo it or look like drift.
            var readAt = _time.GetUtcNow().UtcDateTime;
            var outcome = await ReadProviderAsync(client, connection, ct).ConfigureAwait(false);
            if (outcome.Menu is null)
                return new PlatformMenuReadResult(PlatformMenuReadAnswer.ReadFailed, connection.Platform, Failure: outcome.Failure);

            read = new CachedMenuRead(outcome.Menu, readAt, _time.GetUtcNow().UtcDateTime, connection.StoreId, connection.SupplierId);
            _cache.TryStore(request.TenantId, connection.Id, generation, read);
        }

        // Loaded after the provider read, and again after a recording, so the screen shows drift that this read found and
        // the result of a command that finished meanwhile.
        var stored = await LoadStoredProductsAsync(db, connection, ct).ConfigureAwait(false);
        if (!fromCache && await RecordAsync(request.TenantId, connection, read, stored, ct).ConfigureAwait(false))
            stored = await LoadStoredProductsAsync(db, connection, ct).ConfigureAwait(false);

        return new PlatformMenuReadResult(
            PlatformMenuReadAnswer.Read,
            connection.Platform,
            PlatformMenuOverviewBuilder.Build(read.Menu, read.ReadAt, fromCache, stored));
    }

    /// <summary>
    /// Hands a fresh read to the one recorder of observations and drift, for the products that have a state row and of
    /// which the read shows something the row does not hold yet. The recorder takes one product at a time, with queries of
    /// its own, so a product whose status only repeats is left out: a long menu that did not change costs none. The screen
    /// does not depend on the recording: a failure is logged and ends it, and the next read finds the same news again.
    /// Returns whether a product was recorded.
    /// </summary>
    private async Task<bool> RecordAsync(
        Guid tenantId,
        PlatformConnection connection,
        CachedMenuRead read,
        IReadOnlyDictionary<string, StoredMenuProduct> stored,
        CancellationToken ct)
    {
        var recorded = 0;
        try
        {
            foreach (var product in read.Menu.Products)
            {
                var observed = PlatformTargetReader.ToTargetStatus(product.Status);
                if (!stored.TryGetValue(ProviderIdentifier.Canonical(product.Id), out var row) || !row.IsNews(observed, read.ReadAt))
                    continue;

                await _recorder.RecordAsync(
                        tenantId,
                        new PlatformTargetObservationReport(
                            connection.Id,
                            PlatformTargetKind.Product,
                            row.ProviderTargetId,
                            read.StoreId,
                            read.SupplierId,
                            observed,
                            read.ReadAt),
                        ct)
                    .ConfigureAwait(false);
                recorded++;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Platform menu observations not recorded; the screen shows the read without them. ConnectionId={ConnectionId} Platform={Platform} RecordedBefore={Recorded}",
                connection.Id,
                connection.Platform,
                recorded);
        }

        return recorded > 0;
    }

    private async Task<(PlatformMenu? Menu, PlatformMenuReadFailure Failure)> ReadProviderAsync(
        IPlatformMenuClient client,
        PlatformConnection connection,
        CancellationToken ct)
    {
        PlatformCallResult<PlatformMenu> result;
        try
        {
            result = await client.ReadMenuAsync(connection.ToProviderContext(_secretManager), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // A client throws only before sending: a connection it cannot call or credentials it cannot use. The
            // exception's type is logged, never its message, which can name configuration.
            _logger.LogWarning(
                "Platform menu read not sent: the client refused the connection ({ExceptionType}). ConnectionId={ConnectionId} Platform={Platform}",
                ex.GetType().Name,
                connection.Id,
                connection.Platform);
            return (null, PlatformMenuReadFailure.Unknown);
        }

        if (result.IsSuccess)
            return (result.Value, default);

        _logger.LogWarning(
            "Platform menu read failed. ConnectionId={ConnectionId} Platform={Platform} Outcome={Outcome} Failure={Failure} StatusCode={StatusCode}",
            connection.Id,
            connection.Platform,
            result.Outcome,
            result.Failure,
            result.StatusCode);
        return (null, result.Outcome switch
        {
            PlatformCallOutcome.Throttled => PlatformMenuReadFailure.Throttled,
            PlatformCallOutcome.AuthFailed => PlatformMenuReadFailure.AuthFailed,
            PlatformCallOutcome.NotSupported => PlatformMenuReadFailure.NotSupported,
            PlatformCallOutcome.Rejected => PlatformMenuReadFailure.Rejected,
            _ => PlatformMenuReadFailure.Unknown
        });
    }

    /// <summary>
    /// What Wasla stored about the connection's products: the last observation and request of every state row written under
    /// the current store, each with its latest command. One query for the whole connection, never one per product: a row's
    /// latest command is the one that holds the row's desired version. A command of an earlier store or supplier is never
    /// shown as the current store's (WAS-241). Keyed by the canonical provider id.
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, StoredMenuProduct>> LoadStoredProductsAsync(
        TenantDbContext db,
        PlatformConnection connection,
        CancellationToken ct)
    {
        var rows = await (
                from state in db.PlatformTargetStates.AsNoTracking()
                where state.ConnectionId == connection.Id && state.TargetKind == PlatformTargetKind.Product
                join command in db.PlatformCommands.AsNoTracking()
                    on new { state.ConnectionId, state.TargetKind, state.ProviderTargetId, state.DesiredVersion }
                    equals new { command.ConnectionId, command.TargetKind, command.ProviderTargetId, command.DesiredVersion }
                    into commands
                from command in commands.DefaultIfEmpty()
                select new
                {
                    state.ProviderTargetId,
                    state.StoreIdSnapshot,
                    state.Reconciliation,
                    state.DesiredStatus,
                    state.DesiredAt,
                    state.ObservedStatus,
                    state.ObservedAt,
                    Latest = command == null
                        ? null
                        : new
                        {
                            command.Id,
                            command.StoreIdSnapshot,
                            command.SupplierIdSnapshot,
                            command.TargetStatus,
                            command.Status,
                            command.Outcome,
                            command.CreatedAt,
                            command.ReadBackAt
                        }
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var stored = new Dictionary<string, StoredMenuProduct>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!ProviderIdentifier.Same(row.StoreIdSnapshot, connection.StoreId))
                continue;

            var latest = row.Latest is { } command && OrderStoreIdentity.SameStore(command.StoreIdSnapshot, command.SupplierIdSnapshot, connection)
                ? new PlatformLatestCommandView(command.Id, command.TargetStatus, command.Status, command.Outcome, command.CreatedAt, command.ReadBackAt)
                : null;
            stored[ProviderIdentifier.Canonical(row.ProviderTargetId)] = new StoredMenuProduct(
                row.ProviderTargetId,
                row is { ObservedStatus: { } status, ObservedAt: { } at } ? new PlatformTargetObservation(status, at) : null,
                new PlatformTargetRequestView(row.Reconciliation, row.DesiredStatus, row.DesiredAt, latest));
        }

        return stored;
    }
}

/// <summary>A product's state row of the current store: what the platform last showed and what a user last asked for.</summary>
internal sealed record StoredMenuProduct(string ProviderTargetId, PlatformTargetObservation? Observed, PlatformTargetRequestView Request)
{
    /// <summary>
    /// Whether a read that showed <paramref name="status"/> at <paramref name="readAt"/> changes the row: another status, or
    /// the same one with another reconciliation by the recorder's own rule. An older read than the stored one is never news.
    /// </summary>
    internal bool IsNews(PlatformTargetStatus status, DateTime readAt)
    {
        if (Observed is null)
            return true;
        if (Observed.ObservedAt >= readAt)
            return false;
        if (Observed.Status != status || Request.Reconciliation is not { } reconciliation)
            return true;

        var row = new PlatformTargetState { DesiredStatus = Request.DesiredStatus, Reconciliation = reconciliation };
        return PlatformTargetObservationRecorder.Reconcile(row, status, commandOpen: false) != reconciliation;
    }
}

/// <summary>Turns one provider read into the screen's overview. Pure, so the grouping and the warning rule are testable alone.</summary>
internal static class PlatformMenuOverviewBuilder
{
    internal static PlatformMenuOverview Build(
        PlatformMenu menu,
        DateTime readAt,
        bool fromCache,
        IReadOnlyDictionary<string, StoredMenuProduct> stored)
    {
        var warnings = RequiredFreeOptionGroups(menu);
        var products = new Dictionary<string, PlatformMenuProductOverview>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var product in menu.Products)
        {
            var key = ProviderIdentifier.Canonical(product.Id);
            if (key.Length == 0 || products.ContainsKey(key))
                continue;

            // The newest provider read gives the status. The stored one is newer only when a command was read back after this
            // menu read started.
            var row = stored.GetValueOrDefault(key);
            var newer = row?.Observed is { } observed && observed.ObservedAt > readAt ? observed : null;
            products[key] = new PlatformMenuProductOverview(
                product.Id,
                product.Name,
                string.IsNullOrWhiteSpace(product.Description) ? null : product.Description,
                product.Price,
                newer?.Status ?? PlatformTargetReader.ToTargetStatus(product.Status),
                warnings.TryGetValue(key, out var groups) ? groups : [],
                row?.Request)
            {
                StatusReadAt = newer?.ObservedAt
            };
            order.Add(key);
        }

        var listed = new HashSet<string>(StringComparer.Ordinal);
        var sections = new List<PlatformMenuSectionOverview>();
        foreach (var section in menu.Sections)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var sectionProducts = new List<PlatformMenuProductOverview>();
            foreach (var id in section.ProductIds)
            {
                var key = ProviderIdentifier.Canonical(id);
                if (seen.Add(key) && products.TryGetValue(key, out var product))
                {
                    sectionProducts.Add(product);
                    listed.Add(key);
                }
            }

            if (sectionProducts.Count > 0)
                sections.Add(new PlatformMenuSectionOverview(section.Id, section.Name, sectionProducts));
        }

        var unsectioned = order.Where(key => !listed.Contains(key)).Select(key => products[key]).ToList();
        return new PlatformMenuOverview(readAt, fromCache, sections, unsectioned) { ProductCount = products.Count };
    }

    /// <summary>
    /// The platform's rule that a modifier group with a minimum of at least one keeps one active option priced 0
    /// (Trendyol GO, "Ürünleri Satışa Açma/Kapama İşlemleri"): for each product, the names of the groups in which it is
    /// an option priced exactly 0 and no other option priced exactly 0 is active. A null price or minimum is not
    /// reported, never 0. Keyed by the canonical product id.
    /// </summary>
    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> RequiredFreeOptionGroups(PlatformMenu menu)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var group in menu.ModifierGroups)
        {
            if (group.Min is not >= 1)
                continue;

            var free = group.Options.Where(o => o.Price == 0m).ToList();
            foreach (var option in free)
            {
                var key = ProviderIdentifier.Canonical(option.Id);
                var anotherActive = free.Any(o => o.Status == PlatformSaleStatus.Active && ProviderIdentifier.Canonical(o.Id) != key);
                if (anotherActive)
                    continue;

                if (!result.TryGetValue(key, out var names))
                    result[key] = names = [];
                if (!names.Contains(group.Name, StringComparer.Ordinal))
                    names.Add(group.Name);
            }
        }

        return result.ToDictionary(e => e.Key, e => (IReadOnlyList<string>)e.Value, StringComparer.Ordinal);
    }
}
