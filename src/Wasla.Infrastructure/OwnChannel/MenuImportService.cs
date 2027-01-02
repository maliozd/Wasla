using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.OwnChannel;
using Wasla.Application.OwnChannel.MenuImport;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary><see cref="IMenuImportService"/> (WAS-425, WAS-426).</summary>
internal sealed class MenuImportService(
    ITenantDbContextFactory tenants,
    IPlatformMenuQuery platformMenu,
    IOptions<OwnChannelMenuImportOptions> options,
    ILogger<MenuImportService> logger) : IMenuImportService
{
    private const string LockResource = "Wasla.OwnChannel.MenuImport";
    private static readonly TimeSpan LockRetry = TimeSpan.FromMilliseconds(300);
    private const int LockTries = 50;

    public async Task<bool> CanCopyFromTrendyolGoAsync(Guid tenantId, CancellationToken ct) =>
        await TrendyolGoConnectionAsync(tenantId, ct).ConfigureAwait(false) is not null;

    public async Task<MenuCopyResult> CopyFromTrendyolGoAsync(Guid tenantId, CancellationToken ct)
    {
        if (await TrendyolGoConnectionAsync(tenantId, ct).ConfigureAwait(false) is not { } connectionId)
            return new MenuCopyResult(MenuCopyAnswer.NotAvailable);

        var read = await platformMenu.ReadMenuAsync(new PlatformMenuReadRequest(tenantId, connectionId), ct).ConfigureAwait(false);
        switch (read.Answer)
        {
            case PlatformMenuReadAnswer.Read:
                break;
            case PlatformMenuReadAnswer.ReadFailed:
                return new MenuCopyResult(MenuCopyAnswer.ReadFailed, Failure: read.Failure);
            case PlatformMenuReadAnswer.CapabilityNotSupported:
                return new MenuCopyResult(MenuCopyAnswer.ReadFailed, Failure: PlatformMenuReadFailure.NotSupported);
            default:
                return new MenuCopyResult(MenuCopyAnswer.NotAvailable);
        }

        if (read.Menu!.ProductCount == 0)
            return new MenuCopyResult(MenuCopyAnswer.Empty);

        return PlatformMenuImport.ToList(read.Menu, MenuImportSource.TrendyolGo, Guid.NewGuid()) is { } list
            ? new MenuCopyResult(MenuCopyAnswer.Read, list)
            : new MenuCopyResult(MenuCopyAnswer.TooLarge);
    }

    public async Task<MenuImportCheck> CheckAsync(Guid tenantId, MenuImportList list, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return Check(list, await MenuState.ReadAsync(db, ct).ConfigureAwait(false));
    }

    public async Task<MenuImportResult> AddAsync(Guid tenantId, MenuImportList list, CancellationToken ct)
    {
        // One list at a time for one menu, so the names, places and limits that are checked still hold when it is stored. A
        // second press waits here for the first and then finds its products.
        await using var lockDb = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        await using var held = await AcquireLockAsync(lockDb, ct).ConfigureAwait(false);
        if (held is null)
            return new MenuImportResult(MenuImportAnswer.Busy);

        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var ids = list.Products.Select((_, place) => ProductId(list.Id, place)).ToList();
        // The menu is read before the ids: a list stored in between is found by its ids, and its names are never taken for a clash.
        var menu = await MenuState.ReadAsync(db, ct).ConfigureAwait(false);
        if (await db.CatalogProducts.AnyAsync(p => ids.Contains(p.Id), ct).ConfigureAwait(false))
            return new MenuImportResult(MenuImportAnswer.AlreadyAdded);

        var check = Check(list, menu);
        if (check.Issues.Any(i => i.Blocks))
            return new MenuImportResult(MenuImportAnswer.Refused, Check: check);

        var added = Add(db, list, ids, menu);
        try
        {
            // One call, so one transaction: everything or nothing.
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (BillingSubscriptionStore.IsUniqueViolation(ex))
        {
            // The only unique keys written here are the ids of this list's products: another request stored the same list.
            return new MenuImportResult(MenuImportAnswer.AlreadyAdded);
        }

        logger.LogInformation(
            "Products added to the own channel's menu from a list. TenantId={TenantId} Source={Source} ListId={ListId} Products={Products} LeftOut={LeftOut}",
            tenantId, list.Source, list.Id, added, list.Products.Count - added);
        return new MenuImportResult(MenuImportAnswer.Added, added);
    }

    /// <summary>The id of a product of the list. The same list always gives the same ids, which the primary key allows once.</summary>
    internal static Guid ProductId(Guid listId, int place)
    {
        Span<byte> name = stackalloc byte[20];
        listId.TryWriteBytes(name);
        BinaryPrimitives.WriteInt32LittleEndian(name[16..], place);
        return new Guid(SHA256.HashData(name).AsSpan(0, 16));
    }

    private static int Add(TenantDbContext db, MenuImportList list, IReadOnlyList<Guid> ids, MenuState menu)
    {
        var categories = menu.Categories.DistinctBy(c => MenuImportNames.Key(c.Name)).ToDictionary(c => MenuImportNames.Key(c.Name), StringComparer.Ordinal);
        var lastCategory = menu.Categories.Select(c => c.Sequence).DefaultIfEmpty(-1).Max();
        var added = 0;
        // By category, because a product that was typed into the list stands at its end.
        foreach (var place in Enumerable.Range(0, list.Products.Count).OrderBy(p => list.Products[p].Category))
        {
            var product = list.Products[place];
            if (!product.Add)
                continue;

            var name = list.Categories[product.Category].Name.Trim();
            if (!categories.TryGetValue(MenuImportNames.Key(name), out var category))
            {
                category = new MenuCategory(Guid.NewGuid(), name, ++lastCategory) { LastProduct = -1 };
                categories.Add(MenuImportNames.Key(name), category);
                db.CatalogCategories.Add(new CatalogCategory { Id = category.Id, Name = name, Sequence = category.Sequence });
            }

            var input = new CatalogProductInput(
                ids[place], 0, category.Id, product.Name, product.Description, product.Price.Value,
                product.Groups.Select(g => list.Groups[g]).Where(g => g.Add).Select(g => new CatalogOptionGroupInput(
                    null, g.Name, g.Min ?? -1, g.Max ?? -1,
                    g.Options.Where(o => o.Add).Select(o => new CatalogOptionInput(null, o.Name, o.ExtraPrice.Value)).ToList())).ToList());
            // The list's rules found nothing, so the catalog's own find nothing either; if they ever differ, nothing is stored.
            if (CatalogService.AddNewProduct(db, input, ++category.LastProduct, product.IsSoldOut) is { } problem)
                throw new InvalidOperationException($"The catalog refused a product its import allowed: {problem}.");
            added++;
        }

        return added;
    }

    private static MenuImportCheck Check(MenuImportList list, MenuState menu)
    {
        var issues = MenuImportRules.Check(list, menu.ProductNames.Select(MenuImportNames.Key).ToHashSet(StringComparer.Ordinal)).ToList();
        void Report(MenuImportProblem problem) => issues.Add(new MenuImportIssue(problem, default, Blocks: true));

        var stored = menu.Categories.Select(c => MenuImportNames.Key(c.Name)).ToHashSet(StringComparer.Ordinal);
        var existing = Enumerable.Range(0, list.Categories.Count).Where(c => stored.Contains(MenuImportNames.Key(list.Categories[c].Name))).ToHashSet();

        var selected = list.Products.Where(p => p.Add).ToList();
        if (selected.Count == 0)
            Report(MenuImportProblem.NothingSelected);
        if (menu.ProductNames.Count + selected.Count > OwnChannelLimits.Products)
            Report(MenuImportProblem.TooManyProducts);
        var newCategories = selected.Select(p => p.Category).Distinct().Where(c => !existing.Contains(c)).Select(c => MenuImportNames.Key(list.Categories[c].Name)).Distinct().Count();
        if (newCategories > 0 && menu.Categories.Count + newCategories > OwnChannelLimits.Categories)
            Report(MenuImportProblem.TooManyCategories);
        if (selected.Sum(p => p.Groups.Select(g => list.Groups[g]).Where(g => g.Add).Sum(g => g.Options.Count(o => o.Add))) > MenuImportLimits.StoredOptions)
            Report(MenuImportProblem.TooManyStoredOptions);

        return new MenuImportCheck(issues, menu.ProductNames.Count, menu.Categories.Count, existing);
    }

    private async Task<Guid?> TrendyolGoConnectionAsync(Guid tenantId, CancellationToken ct)
    {
        if (!options.Value.TrendyolGoCopyEnabled)
            return null;

        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return await db.PlatformConnections.AsNoTracking()
            .Where(c => c.Platform == FoodPlatform.TrendyolYemek && c.IsActive)
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .Select(c => (Guid?)c.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    private static async Task<TenantApplicationLock?> AcquireLockAsync(TenantDbContext db, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var held = await TenantApplicationLock.TryAcquireAsync(
                db, LockResource, "Adding a list to the own channel's menu requires the tenant database on SQL Server.", ct).ConfigureAwait(false);
            if (held is not null || attempt == LockTries)
                return held;
            await Task.Delay(LockRetry, ct).ConfigureAwait(false);
        }
    }

    private sealed record MenuCategory(Guid Id, string Name, int Sequence)
    {
        public int LastProduct { get; set; }
    }

    /// <summary>What of the stored menu a list is compared with.</summary>
    private sealed record MenuState(IReadOnlyList<MenuCategory> Categories, IReadOnlyList<string> ProductNames)
    {
        public static async Task<MenuState> ReadAsync(TenantDbContext db, CancellationToken ct)
        {
            var products = await db.CatalogProducts.AsNoTracking().Select(p => new { p.CategoryId, p.Name, p.Sequence }).ToListAsync(ct).ConfigureAwait(false);
            var last = products.GroupBy(p => p.CategoryId).ToDictionary(g => g.Key, g => g.Max(p => p.Sequence));
            var categories = await db.CatalogCategories.AsNoTracking()
                .OrderBy(c => c.Sequence).ThenBy(c => c.CreatedAt).ThenBy(c => c.Id)
                .Select(c => new { c.Id, c.Name, c.Sequence })
                .ToListAsync(ct).ConfigureAwait(false);
            return new MenuState(
                categories.Select(c => new MenuCategory(c.Id, c.Name, c.Sequence) { LastProduct = last.GetValueOrDefault(c.Id, -1) }).ToList(),
                products.Select(p => p.Name).ToList());
        }
    }
}

/// <summary>Filling the own channel's menu from a list, with its own switch.</summary>
internal static class MenuImportRegistration
{
    public static IServiceCollection AddOwnChannelMenuImport(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<OwnChannelMenuImportOptions>().Bind(configuration.GetSection(OwnChannelMenuImportOptions.SectionName));
        return services.AddScoped<IMenuImportService, MenuImportService>();
    }
}
