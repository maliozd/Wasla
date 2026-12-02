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
/// time. The products' stored requests come from <c>PlatformTargetStates</c> and <c>PlatformCommands</c>, one query each
/// per read. Nothing is written:
/// observations and drift are recorded by C5 (WAS-272), not here.
/// </summary>
public sealed class PlatformMenuQuery : IPlatformMenuQuery
{
    private readonly IPlatformManagementGate _gate;
    private readonly ITenantDbContextFactory _dbFactory;
    private readonly IEnumerable<IPlatformMenuClient> _menuClients;
    private readonly ISecretManager _secretManager;
    private readonly PlatformMenuReadCache _cache;
    private readonly TimeProvider _time;
    private readonly ILogger<PlatformMenuQuery> _logger;

    public PlatformMenuQuery(
        IPlatformManagementGate gate,
        ITenantDbContextFactory dbFactory,
        IEnumerable<IPlatformMenuClient> menuClients,
        ISecretManager secretManager,
        PlatformMenuReadCache cache,
        TimeProvider time,
        ILogger<PlatformMenuQuery> logger)
    {
        _gate = gate;
        _dbFactory = dbFactory;
        _menuClients = menuClients;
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
            var outcome = await ReadProviderAsync(client, connection, ct).ConfigureAwait(false);
            if (outcome.Menu is null)
                return new PlatformMenuReadResult(PlatformMenuReadAnswer.ReadFailed, connection.Platform, Failure: outcome.Failure);

            var now = _time.GetUtcNow().UtcDateTime;
            read = new CachedMenuRead(outcome.Menu, now, now, connection.StoreId, connection.SupplierId);
            _cache.TryStore(request.TenantId, connection.Id, generation, read);
        }

        var requests = await LoadRequestsAsync(db, connection, ct).ConfigureAwait(false);
        return new PlatformMenuReadResult(
            PlatformMenuReadAnswer.Read,
            connection.Platform,
            PlatformMenuOverviewBuilder.Build(read.Menu, read.ReadAt, fromCache, requests));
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
    /// What Wasla stored about the products' requests, for the products whose row has something to show: Pending,
    /// Unknown, Failed or Drifted, written under the connection's current store. Two queries for the whole connection,
    /// never one per product: the rows, then the commands of those targets, of which the newest of the current store is
    /// kept. Keyed by the canonical provider id.
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, PlatformTargetRequestView>> LoadRequestsAsync(
        TenantDbContext db,
        PlatformConnection connection,
        CancellationToken ct)
    {
        var rows = (await db.PlatformTargetStates
                .AsNoTracking()
                .Where(s => s.ConnectionId == connection.Id
                            && s.TargetKind == PlatformTargetKind.Product
                            && (s.Reconciliation == PlatformTargetReconciliation.Pending
                                || s.Reconciliation == PlatformTargetReconciliation.Unknown
                                || s.Reconciliation == PlatformTargetReconciliation.Failed
                                || s.Reconciliation == PlatformTargetReconciliation.Drifted))
                .Select(s => new { s.ProviderTargetId, s.StoreIdSnapshot, s.Reconciliation, s.DesiredStatus, s.DesiredAt })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            // A row of an earlier store is never the current store's state.
            .Where(row => ProviderIdentifier.Same(row.StoreIdSnapshot, connection.StoreId))
            .ToList();
        if (rows.Count == 0)
            return new Dictionary<string, PlatformTargetRequestView>(StringComparer.Ordinal);

        var targetIds = rows.Select(row => row.ProviderTargetId).Distinct(StringComparer.Ordinal).ToList();
        var latest = (await db.PlatformCommands
                .AsNoTracking()
                .Where(c => c.ConnectionId == connection.Id
                            && c.TargetKind == PlatformTargetKind.Product
                            && targetIds.Contains(c.ProviderTargetId))
                .Select(c => new { c.Id, c.ProviderTargetId, c.StoreIdSnapshot, c.TargetStatus, c.Status, c.Outcome, c.CreatedAt, c.ReadBackAt })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Where(c => ProviderIdentifier.Same(c.StoreIdSnapshot, connection.StoreId))
            .GroupBy(c => ProviderIdentifier.Canonical(c.ProviderTargetId), StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id).First(),
                StringComparer.Ordinal);

        var requests = new Dictionary<string, PlatformTargetRequestView>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var key = ProviderIdentifier.Canonical(row.ProviderTargetId);
            var command = latest.GetValueOrDefault(key);
            requests[key] = new PlatformTargetRequestView(
                row.Reconciliation,
                row.DesiredStatus,
                row.DesiredAt,
                command is null
                    ? null
                    : new PlatformLatestCommandView(command.Id, command.TargetStatus, command.Status, command.Outcome, command.CreatedAt, command.ReadBackAt));
        }

        return requests;
    }
}

/// <summary>Turns one provider read into the screen's overview. Pure, so the grouping and the warning rule are testable alone.</summary>
internal static class PlatformMenuOverviewBuilder
{
    internal static PlatformMenuOverview Build(
        PlatformMenu menu,
        DateTime readAt,
        bool fromCache,
        IReadOnlyDictionary<string, PlatformTargetRequestView> requests)
    {
        var warnings = RequiredFreeOptionGroups(menu);
        var products = new Dictionary<string, PlatformMenuProductOverview>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var product in menu.Products)
        {
            var key = ProviderIdentifier.Canonical(product.Id);
            if (key.Length == 0 || products.ContainsKey(key))
                continue;

            products[key] = new PlatformMenuProductOverview(
                product.Id,
                product.Name,
                string.IsNullOrWhiteSpace(product.Description) ? null : product.Description,
                product.Price,
                ToTargetStatus(product.Status),
                warnings.TryGetValue(key, out var groups) ? groups : [],
                requests.GetValueOrDefault(key));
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

    private static PlatformTargetStatus ToTargetStatus(PlatformSaleStatus status) => status switch
    {
        PlatformSaleStatus.Active => PlatformTargetStatus.Active,
        PlatformSaleStatus.Passive => PlatformTargetStatus.Passive,
        _ => PlatformTargetStatus.Unrecognized
    };
}
