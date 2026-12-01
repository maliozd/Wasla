using Microsoft.Extensions.Logging;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Integrations.Platform.TrendyolGo;

/// <summary>
/// Trendyol GO menu calls (WAS-271), sent through <see cref="TrendyolGoStoreMenuTransport"/>, so they use the Trendyol GO
/// named client, the API router, the order calls' headers and the <c>/product/meal</c> family limiter only. Documented
/// calls (developers.tgoapps.com, Menü Entegrasyonu, read 2026-12-01):
/// <list type="bullet">
/// <item>Read: <c>GET /integrator/product/meal/suppliers/{supplierId}/stores/{storeId}/products</c>, one answer with
/// <c>sections</c>, <c>products</c>, <c>ingredients</c> and <c>modifierGroups</c>; no paging is documented.</item>
/// <item>Write: <c>PUT /integrator/product/meal/suppliers/{supplierId}/stores/{storeId}/products/{productId}/status</c>
/// with <c>{"status":"ACTIVE"}</c> or <c>{"status":"PASSIVE"}</c>, the only two values.</item>
/// </list>
/// Nothing else is written: no section, ingredient, modifier or price. The transport classifies the answers (a 409 is
/// <see cref="PlatformCallOutcome.Conflict"/>, a 400 <see cref="PlatformCallOutcome.Rejected"/>, a plain-text 404
/// <see cref="PlatformCallOutcome.NotSupported"/>). Registered only in Real mode.
/// </summary>
/// <remarks>
/// A status other than <c>ACTIVE</c> or <c>PASSIVE</c>, or a missing one where the documentation shows one, reads as
/// <see cref="PlatformSaleStatus.Unknown"/> and is logged; it is never taken as active or passive. A modifier option has
/// no status or name of its own: it is a product, so it takes that product's, and reads as unknown when the menu does
/// not list that product.
/// </remarks>
internal sealed class TrendyolGoMenuClient : IPlatformMenuClient
{
    internal const string ReadMenuOperation = "ReadMenu";
    internal const string SetProductSaleStatusOperation = "SetProductSaleStatus";

    private const string Active = "ACTIVE";
    private const string Passive = "PASSIVE";

    private readonly TrendyolGoStoreMenuTransport _transport;
    private readonly ILogger<TrendyolGoMenuClient> _logger;

    public TrendyolGoMenuClient(TrendyolGoStoreMenuTransport transport, ILogger<TrendyolGoMenuClient> logger)
    {
        _transport = transport;
        _logger = logger;
    }

    public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;

    public async Task<PlatformCallResult<PlatformMenu>> ReadMenuAsync(ProviderConnectionContext connection, CancellationToken ct)
    {
        var path = MenuPath(connection);
        var read = await _transport.ReadAsync<TrendyolGoMenuResponse>(connection, ReadMenuOperation, path, ct);
        if (!read.IsSuccess)
            return PlatformCallResult<PlatformMenu>.Failed(read.Call);

        var findings = new ReadFindings();
        var menu = Map(read.Value, findings);
        if (menu is null)
        {
            _logger.LogWarning(
                "Provider response could not be read. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} StatusCode={StatusCode} Reason={Reason}",
                "TrendyolGo",
                ReadMenuOperation,
                connection.ConnectionId,
                read.StatusCode,
                "MissingProductsOrSections");
            return PlatformCallResult<PlatformMenu>.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.UnreadableResponse, read.StatusCode);
        }

        findings.Log(_logger, connection.ConnectionId);
        return PlatformCallResult<PlatformMenu>.Success(menu, read.StatusCode);
    }

    public Task<PlatformCallResult> SetProductSaleStatusAsync(
        ProviderConnectionContext connection,
        string productId,
        PlatformSaleStatus status,
        CancellationToken ct)
    {
        var value = status switch
        {
            PlatformSaleStatus.Active => Active,
            PlatformSaleStatus.Passive => Passive,
            _ => throw new ArgumentOutOfRangeException(nameof(status), status, "A product can only be set to Active or Passive.")
        };
        ArgumentException.ThrowIfNullOrWhiteSpace(productId);

        // The transport refuses an id that decodes to a separator or a dot segment, before anything is sent.
        var path = $"{MenuPath(connection)}/{Uri.EscapeDataString(productId)}/status";
        return _transport.WriteAsync(connection, SetProductSaleStatusOperation, HttpMethod.Put, path, new { status = value }, ct);
    }

    /// <summary>The menu path of the connection's own store; throws before anything is sent when it cannot be built.</summary>
    private string MenuPath(ProviderConnectionContext connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.Platform != Platform)
            throw new ArgumentException($"The connection is not a {Platform} connection.", nameof(connection));

        var supplierId = TrendyolGoRequests.EnsureSupplierAndExecutor(connection);
        var storeId = connection.StoreId.Trim();
        if (storeId.Length == 0)
            throw new InvalidOperationException("StoreId not set on PlatformConnection");

        return $"{TrendyolGoStoreMenuTransport.ProductPathPrefix}suppliers/{Uri.EscapeDataString(supplierId)}/stores/{Uri.EscapeDataString(storeId)}/products";
    }

    /// <summary>
    /// The documented answer as a <see cref="PlatformMenu"/>; null when <c>products</c> or <c>sections</c> is missing, so
    /// an empty or foreign JSON object is never shown as an empty menu. Lists are ordered by their position (entries
    /// without one last, in the answer's order). An entry or reference without an id is left out and counted.
    /// </summary>
    private static PlatformMenu? Map(TrendyolGoMenuResponse response, ReadFindings findings)
    {
        if (response.Products is null || response.Sections is null)
            return null;

        var products = new List<PlatformMenuProduct>(response.Products.Count);
        var productsById = new Dictionary<string, PlatformMenuProduct>(StringComparer.Ordinal);
        foreach (var entry in response.Products)
        {
            if (IdOf(entry?.Id, findings) is not { } id)
                continue;

            var product = new PlatformMenuProduct(
                id,
                entry!.Name ?? string.Empty,
                findings.StatusOf(entry.Status, "Products", documented: true),
                Ids(entry.Ingredients, findings),
                Ordered(entry.ModifierGroups, r => r.Id, r => r.Position, findings),
                entry.Description,
                entry.SellingPrice,
                entry.ExtraIngredients is null ? null : Ids(entry.ExtraIngredients, findings));
            products.Add(product);
            productsById.TryAdd(id, product);
        }

        var sections = OrderedEntries(response.Sections, s => s.Id, s => s.Position, findings)
            .Select(x => new PlatformMenuSection(
                x.Id,
                x.Entry.Name ?? string.Empty,
                findings.StatusOf(x.Entry.Status, "Sections", documented: true),
                Ordered(x.Entry.Products, r => r.Id, r => r.Position, findings),
                x.Entry.Position))
            .ToList();

        var ingredients = new List<PlatformMenuIngredient>();
        foreach (var entry in response.Ingredients ?? [])
        {
            if (IdOf(entry?.Id, findings) is { } id)
                ingredients.Add(new PlatformMenuIngredient(id, entry!.Name ?? string.Empty, findings.StatusOf(entry.Status, "Ingredients", documented: true)));
        }

        var modifierGroups = new List<PlatformMenuModifierGroup>();
        foreach (var entry in response.ModifierGroups ?? [])
        {
            if (IdOf(entry?.Id, findings) is not { } id)
                continue;

            var options = OrderedEntries(entry!.ModifierProducts ?? [], o => o.Id, o => o.Position, findings)
                .Select(x => OptionOf(x.Id, x.Entry, productsById, findings))
                .ToList();
            modifierGroups.Add(new PlatformMenuModifierGroup(
                id,
                entry.Name ?? string.Empty,
                findings.StatusOf(entry.Status, "ModifierGroups", documented: false),
                options,
                entry.Min,
                entry.Max));
        }

        return new PlatformMenu(sections, products, ingredients, modifierGroups);
    }

    private static PlatformMenuModifierOption OptionOf(
        string id,
        TrendyolGoModifierProduct option,
        IReadOnlyDictionary<string, PlatformMenuProduct> productsById,
        ReadFindings findings)
    {
        if (productsById.TryGetValue(id, out var product))
            return new PlatformMenuModifierOption(id, product.Name, product.Status, option.Price);

        findings.OptionsWithoutProduct++;
        return new PlatformMenuModifierOption(id, string.Empty, PlatformSaleStatus.Unknown, option.Price);
    }

    private static IReadOnlyList<string> Ids(List<TrendyolGoId?>? ids, ReadFindings findings) =>
        ids is null ? [] : ids.Select(i => IdOf(i, findings)).OfType<string>().ToList();

    private static IReadOnlyList<string> Ordered<T>(
        List<T?>? entries,
        Func<T, TrendyolGoId?> id,
        Func<T, int?> position,
        ReadFindings findings)
        where T : class =>
        entries is null ? [] : OrderedEntries(entries, id, position, findings).Select(x => x.Id).ToList();

    /// <summary>The entries with an id, by position; entries without a position keep the answer's order, after the others.</summary>
    private static IEnumerable<(string Id, T Entry)> OrderedEntries<T>(
        List<T?> entries,
        Func<T, TrendyolGoId?> id,
        Func<T, int?> position,
        ReadFindings findings)
        where T : class
    {
        var kept = new List<(string Id, T Entry)>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry is not null && IdOf(id(entry), findings) is { } value)
                kept.Add((value, entry));
            else if (entry is null)
                findings.WithoutId++;
        }

        // OrderBy is stable: equal positions, and entries without one, keep the answer's order.
        return kept.OrderBy(x => position(x.Entry) is null).ThenBy(x => position(x.Entry));
    }

    private static string? IdOf(TrendyolGoId? id, ReadFindings findings)
    {
        if (id is { Value: var value } && !string.IsNullOrWhiteSpace(value))
            return value;

        findings.WithoutId++;
        return null;
    }

    /// <summary>What a read found that a user would otherwise not see: unknown statuses and entries left out.</summary>
    private sealed class ReadFindings
    {
        private const int MaxLoggedValues = 5;

        private readonly SortedDictionary<string, int> _missing = new(StringComparer.Ordinal);
        private readonly SortedDictionary<string, int> _unrecognized = new(StringComparer.Ordinal);
        private readonly SortedSet<string> _values = new(StringComparer.Ordinal);

        public int WithoutId { get; set; }

        public int OptionsWithoutProduct { get; set; }

        /// <param name="documented">Whether the documentation shows a status for this kind; only then is a missing one logged.</param>
        public PlatformSaleStatus StatusOf(string? raw, string kind, bool documented)
        {
            if (raw is null)
            {
                if (documented)
                    Count(_missing, kind);
                return PlatformSaleStatus.Unknown;
            }

            if (string.Equals(raw, Active, StringComparison.OrdinalIgnoreCase))
                return PlatformSaleStatus.Active;
            if (string.Equals(raw, Passive, StringComparison.OrdinalIgnoreCase))
                return PlatformSaleStatus.Passive;

            Count(_unrecognized, kind);
            if (_values.Count < MaxLoggedValues)
                _values.Add(LoggableValue(raw));
            return PlatformSaleStatus.Unknown;
        }

        public void Log(ILogger logger, Guid connectionId)
        {
            if (_missing.Count > 0 || _unrecognized.Count > 0 || OptionsWithoutProduct > 0)
            {
                logger.LogWarning(
                    "Provider menu has entries whose sale status is unknown; they are shown as unknown. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} MissingStatus={MissingStatus} UnrecognizedStatus={UnrecognizedStatus} UnrecognizedValues={UnrecognizedValues} OptionsWithoutProduct={OptionsWithoutProduct}",
                    "TrendyolGo",
                    ReadMenuOperation,
                    connectionId,
                    Summary(_missing),
                    Summary(_unrecognized),
                    string.Join(",", _values),
                    OptionsWithoutProduct);
            }

            if (WithoutId > 0)
            {
                logger.LogWarning(
                    "Provider menu has entries without an id; they are left out. Provider={Provider} Operation={Operation} ConnectionId={ConnectionId} WithoutId={WithoutId}",
                    "TrendyolGo",
                    ReadMenuOperation,
                    connectionId,
                    WithoutId);
            }
        }

        private static void Count(SortedDictionary<string, int> counts, string kind) =>
            counts[kind] = counts.GetValueOrDefault(kind) + 1;

        private static string Summary(SortedDictionary<string, int> counts) =>
            counts.Count == 0 ? "none" : string.Join(",", counts.Select(c => $"{c.Key}={c.Value}"));

        /// <summary>A status value as it came, when it looks like an enum name; anything else is not written to the log.</summary>
        private static string LoggableValue(string raw) =>
            raw.Length is > 0 and <= 32 && raw.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '_') ? raw : "(other)";
    }
}
