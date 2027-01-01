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
/// requests come from <c>PlatformTargetStates</c> and <c>PlatformCommands</c> in two queries. It writes nothing itself: no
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
    private readonly ILogger<PlatformMenuQuery> _logger;
    private readonly IEnumerable<IPlatformProductPriceClient> _priceClients;

    public PlatformMenuQuery(
        IPlatformManagementGate gate,
        ITenantDbContextFactory dbFactory,
        IEnumerable<IPlatformMenuClient> menuClients,
        IPlatformTargetObservationRecorder recorder,
        ISecretManager secretManager,
        PlatformMenuReadCache cache,
        ILogger<PlatformMenuQuery> logger,
        IEnumerable<IPlatformProductPriceClient>? priceClients = null)
    {
        _priceClients = priceClients ?? [];
        _gate = gate;
        _dbFactory = dbFactory;
        _menuClients = menuClients;
        _recorder = recorder;
        _secretManager = secretManager;
        _cache = cache;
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

        // The cache decides whether the provider is read (WAS-297): an open uses the stored read for its lifetime; a Refresh,
        // and every read after a failed attempt, reads the provider at most once per refresh interval; a read under way is
        // waited for, not repeated. The provider read uses only singletons (the client, the secret manager, the logger): it
        // can outlive this request.
        var outcome = await _cache.ReadAsync(
                request.TenantId,
                connection,
                request.Refresh,
                token => ReadProviderAsync(client, connection, token),
                ct)
            .ConfigureAwait(false);
        if (outcome.Read is not { } read)
        {
            return new PlatformMenuReadResult(PlatformMenuReadAnswer.ReadFailed, connection.Platform, Failure: outcome.Failure)
            {
                NextRefreshAt = outcome.NextReadAt
            };
        }

        // A read is recorded once, by the first request that gets it, fresh or stored, and every request that gets it waits
        // for the recording; one already recorded returns at once. So a read that ended after its requests had left is
        // recorded by the first request that gets it from the cache.
        // The recording can outlive this request. It uses this request's recorder, which is scoped but holds only
        // singletons (the tenant database factory, the clock, the logger) and opens its own database contexts; a recorder
        // that came to hold something that ends with the request would have to record in a scope of its own.
        await read.Recording.RecordOnceAsync(token => RecordAsync(request.TenantId, connection, read, token), ct)
            .ConfigureAwait(false);

        // Loaded after the recording, so the screen shows drift that this read found, and what a newer read or a command
        // stored meanwhile.
        var stored = await LoadStoredProductsAsync(db, connection, productId: null, ct).ConfigureAwait(false);
        var supportsPrice = SupportsPrice(connection);
        var prices = supportsPrice
            ? await LoadPriceCommandsAsync(db, connection, productId: null, ct).ConfigureAwait(false)
            : new Dictionary<string, PlatformPriceCommandSummary>(StringComparer.Ordinal);

        return new PlatformMenuReadResult(
            PlatformMenuReadAnswer.Read,
            connection.Platform,
            PlatformMenuOverviewBuilder.Build(read.Menu, read.ReadAt, outcome.FromCache, stored, prices))
        {
            SupportsPrice = supportsPrice,
            NextRefreshAt = outcome.NextReadAt
        };
    }

    public async Task<PlatformStoredPriceResult> ReadStoredPriceAsync(PlatformStoredProductRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The checks of a menu read, in the same order; the price capability too. Not logged: the screen asks every few
        // seconds while a price request is under way.
        var access = await _gate.CheckTenantAsync(request.TenantId, ct).ConfigureAwait(false);
        if (access != PlatformManagementTenantAccess.Allowed)
            return new PlatformStoredPriceResult(PlatformMenuReadAnswer.NotAvailable);
        if (request.ConnectionId == Guid.Empty)
            return new PlatformStoredPriceResult(PlatformMenuReadAnswer.ConnectionNotFound);

        await using var db = await _dbFactory.CreateAsync(request.TenantId, ct).ConfigureAwait(false);
        var connection = await db.PlatformConnections.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == request.ConnectionId, ct)
            .ConfigureAwait(false);
        if (connection is null)
            return new PlatformStoredPriceResult(PlatformMenuReadAnswer.ConnectionNotFound);
        if (!connection.IsActive)
            return new PlatformStoredPriceResult(PlatformMenuReadAnswer.ConnectionInactive);
        if (!_menuClients.Any(c => c.Platform == connection.Platform.ToProviderPlatform()) || !SupportsPrice(connection))
            return new PlatformStoredPriceResult(PlatformMenuReadAnswer.CapabilityNotSupported);

        // The database only: no provider call and no cache. The command first, then its row, as the status check reads them.
        var latest = (await LoadPriceCommandsAsync(db, connection, request.ProductId, ct).ConfigureAwait(false))
            .GetValueOrDefault(ProviderIdentifier.Canonical(request.ProductId));
        var row = await db.PlatformTargetStates
            .AsNoTracking()
            .Where(s => s.ConnectionId == connection.Id
                        && s.TargetKind == PlatformTargetKind.ProductPrice
                        && s.ProviderTargetId == request.ProductId)
            .Select(s => new { s.StoreIdSnapshot, s.ObservedPrice, s.ObservedAt })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        var observed = row is { ObservedPrice: { } price, ObservedAt: { } at } && ProviderIdentifier.Same(row.StoreIdSnapshot, connection.StoreId)
            ? new PlatformPriceObservation(price, at)
            : null;
        return new PlatformStoredPriceResult(PlatformMenuReadAnswer.Read, observed, latest);
    }

    private bool SupportsPrice(PlatformConnection connection) =>
        _priceClients.Any(c => c.Platform == connection.Platform.ToProviderPlatform());

    /// <summary>
    /// The latest price command of each product (its highest version) under the connection's current store and supplier,
    /// in one query for the whole connection, never one per product. With <paramref name="productId"/>, that product only.
    /// Keyed by the canonical provider id.
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, PlatformPriceCommandSummary>> LoadPriceCommandsAsync(
        TenantDbContext db,
        PlatformConnection connection,
        string? productId,
        CancellationToken ct)
    {
        var commands = await db.PlatformCommands
            .AsNoTracking()
            .Where(c => c.ConnectionId == connection.Id
                        && c.TargetKind == PlatformTargetKind.ProductPrice
                        && (productId == null || c.ProviderTargetId == productId)
                        && !db.PlatformCommands.Any(later => later.ConnectionId == c.ConnectionId
                                                             && later.TargetKind == c.TargetKind
                                                             && later.ProviderTargetId == c.ProviderTargetId
                                                             && later.DesiredVersion > c.DesiredVersion))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var latest = new Dictionary<string, PlatformPriceCommandSummary>(StringComparer.Ordinal);
        foreach (var command in commands)
        {
            if (OrderStoreIdentity.SameStore(command.StoreIdSnapshot, command.SupplierIdSnapshot, connection))
                latest[ProviderIdentifier.Canonical(command.ProviderTargetId)] = PlatformCommandService.ToPriceSummary(command);
        }

        return latest;
    }

    public async Task<PlatformStoredProductResult> ReadStoredProductAsync(PlatformStoredProductRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The checks of a menu read, in the same order. The screen asks every few seconds while a command is under way, so
        // a refusal is not logged here: the request that started the command was.
        var access = await _gate.CheckTenantAsync(request.TenantId, ct).ConfigureAwait(false);
        if (access != PlatformManagementTenantAccess.Allowed)
            return new PlatformStoredProductResult(PlatformMenuReadAnswer.NotAvailable);
        if (request.ConnectionId == Guid.Empty)
            return new PlatformStoredProductResult(PlatformMenuReadAnswer.ConnectionNotFound);

        await using var db = await _dbFactory.CreateAsync(request.TenantId, ct).ConfigureAwait(false);
        var connection = await db.PlatformConnections.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == request.ConnectionId, ct)
            .ConfigureAwait(false);
        if (connection is null)
            return new PlatformStoredProductResult(PlatformMenuReadAnswer.ConnectionNotFound);
        if (!connection.IsActive)
            return new PlatformStoredProductResult(PlatformMenuReadAnswer.ConnectionInactive);
        if (!_menuClients.Any(c => c.Platform == connection.Platform.ToProviderPlatform()))
            return new PlatformStoredProductResult(PlatformMenuReadAnswer.CapabilityNotSupported);

        // The database only: no provider call and no cache, so a check never reaches the platform (WAS-280).
        var stored = await LoadStoredProductsAsync(db, connection, request.ProductId, ct).ConfigureAwait(false);
        var product = stored.GetValueOrDefault(ProviderIdentifier.Canonical(request.ProductId));
        return new PlatformStoredProductResult(
            PlatformMenuReadAnswer.Read,
            product?.Observed,
            product?.Request ?? PlatformTargetRequestView.None);
    }

    /// <summary>
    /// Hands a fresh read to the one recorder of observations and drift, which keeps the products that have a state row. The
    /// screen does not depend on the recording: a failure is logged, and the next read records again.
    /// </summary>
    private async Task RecordAsync(Guid tenantId, PlatformConnection connection, CachedMenuRead read, CancellationToken ct)
    {
        try
        {
            await _recorder.RecordProductsAsync(
                    tenantId,
                    new PlatformProductObservationsReport(
                        connection.Id,
                        read.StoreId,
                        read.SupplierId,
                        read.ReadAt,
                        read.Menu.Products.Select(p => new PlatformProductObservation(p.Id, PlatformTargetReader.ToTargetStatus(p.Status))).ToList()),
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Platform menu observations not recorded; the screen shows the read without them. ConnectionId={ConnectionId} Platform={Platform}",
                connection.Id,
                connection.Platform);
        }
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
    /// the current store, each with its latest command. Two queries for the whole connection, never one per product. They
    /// are not joined: a command being recorded writes the same two tables, and a joined read can deadlock with it. A command
    /// of an earlier store or supplier is never shown as the current store's (WAS-241). Keyed by the canonical provider id.
    /// With <paramref name="productId"/>, only that product, matched exactly as its commands store it (WAS-280).
    /// </summary>
    /// <remarks>
    /// The latest commands are read first, as the branch card reads its own: whatever ends a command writes it and its
    /// state row in one transaction, and a commit between the two reads then gives a command still under way with the
    /// newer row, never a finished command with the row from before it. The screen keeps following such a product, and
    /// its next check reads both final.
    /// </remarks>
    private static async Task<IReadOnlyDictionary<string, StoredMenuProduct>> LoadStoredProductsAsync(
        TenantDbContext db,
        PlatformConnection connection,
        string? productId,
        CancellationToken ct)
    {
        // A target's latest command has its highest version.
        var commands = await db.PlatformCommands
            .AsNoTracking()
            .Where(c => c.ConnectionId == connection.Id
                        && c.TargetKind == PlatformTargetKind.Product
                        && (productId == null || c.ProviderTargetId == productId)
                        && !db.PlatformCommands.Any(later => later.ConnectionId == c.ConnectionId
                                                             && later.TargetKind == c.TargetKind
                                                             && later.ProviderTargetId == c.ProviderTargetId
                                                             && later.DesiredVersion > c.DesiredVersion))
            .Select(c => new
            {
                c.Id,
                c.ProviderTargetId,
                c.StoreIdSnapshot,
                c.SupplierIdSnapshot,
                c.TargetStatus,
                c.Status,
                c.Outcome,
                c.CreatedAt,
                c.ReadBackAt,
                c.NextReadAt
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var latest = new Dictionary<string, PlatformLatestCommandView>(StringComparer.Ordinal);
        foreach (var command in commands)
        {
            if (OrderStoreIdentity.SameStore(command.StoreIdSnapshot, command.SupplierIdSnapshot, connection))
                latest[ProviderIdentifier.Canonical(command.ProviderTargetId)] =
                    new PlatformLatestCommandView(command.Id, command.TargetStatus!.Value, command.Status, command.Outcome, command.CreatedAt, command.ReadBackAt, command.NextReadAt);
        }

        var rows = await db.PlatformTargetStates
            .AsNoTracking()
            .Where(s => s.ConnectionId == connection.Id && s.TargetKind == PlatformTargetKind.Product)
            .Where(s => productId == null || s.ProviderTargetId == productId)
            .Select(s => new { s.ProviderTargetId, s.StoreIdSnapshot, s.Reconciliation, s.DesiredStatus, s.DesiredAt, s.ObservedStatus, s.ObservedAt })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        rows.RemoveAll(row => !ProviderIdentifier.Same(row.StoreIdSnapshot, connection.StoreId));

        var stored = new Dictionary<string, StoredMenuProduct>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var key = ProviderIdentifier.Canonical(row.ProviderTargetId);
            stored[key] = new StoredMenuProduct(
                row is { ObservedStatus: { } status, ObservedAt: { } at } ? new PlatformTargetObservation(status, at) : null,
                new PlatformTargetRequestView(row.Reconciliation, row.DesiredStatus, row.DesiredAt, latest.GetValueOrDefault(key)));
        }

        return stored;
    }
}

/// <summary>A product's state row of the current store: what the platform last showed and what a user last asked for.</summary>
internal sealed record StoredMenuProduct(PlatformTargetObservation? Observed, PlatformTargetRequestView Request);

/// <summary>Turns one provider read into the screen's overview. Pure, so the grouping and the warning rule are testable alone.</summary>
internal static class PlatformMenuOverviewBuilder
{
    internal static PlatformMenuOverview Build(
        PlatformMenu menu,
        DateTime readAt,
        bool fromCache,
        IReadOnlyDictionary<string, StoredMenuProduct> stored,
        IReadOnlyDictionary<string, PlatformPriceCommandSummary>? priceRequests = null)
    {
        var warnings = RequiredFreeOptionGroups(menu);
        var products = new Dictionary<string, PlatformMenuProductOverview>(StringComparer.Ordinal);
        var order = new List<string>();
        var optionIds = menu.ModifierGroups.SelectMany(g => g.Options).Select(o => ProviderIdentifier.Canonical(o.Id)).ToHashSet(StringComparer.Ordinal);
        foreach (var product in menu.Products)
        {
            var key = ProviderIdentifier.Canonical(product.Id);
            if (key.Length == 0 || products.ContainsKey(key))
                continue;

            // The newest provider read gives the status. The stored one is newer only when a command was read back, or a
            // newer menu read was recorded, after this menu read started.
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
                StatusReadAt = newer?.ObservedAt,
                PriceRequest = priceRequests?.GetValueOrDefault(key),
                OptionGroupIds = product.ModifierGroupIds.Select(ProviderIdentifier.Canonical).ToList(),
                IsOption = optionIds.Contains(key)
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
                sections.Add(new PlatformMenuSectionOverview(section.Id, section.Name, sectionProducts) { IsOffSale = section.Status == PlatformSaleStatus.Passive });
        }

        var unsectioned = order.Where(key => !listed.Contains(key)).Select(key => products[key]).ToList();
        return new PlatformMenuOverview(readAt, fromCache, sections, unsectioned)
        {
            ProductCount = products.Count,
            OptionGroups = menu.ModifierGroups
                .DistinctBy(g => ProviderIdentifier.Canonical(g.Id), StringComparer.Ordinal)
                .Select(g => new PlatformMenuOptionGroupOverview(
                    ProviderIdentifier.Canonical(g.Id),
                    g.Name,
                    PlatformTargetReader.ToTargetStatus(g.Status),
                    g.Min,
                    g.Max,
                    g.Options.Select(o => new PlatformMenuOptionOverview(o.Name, PlatformTargetReader.ToTargetStatus(o.Status), o.Price)).ToList()))
                .ToList()
        };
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
