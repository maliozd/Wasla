using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary><see cref="ICatalogService"/> (WAS-415).</summary>
internal sealed class CatalogService(ITenantDbContextFactory tenants) : ICatalogService
{
    public async Task<IReadOnlyList<CatalogCategoryView>> ListAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return await ReadMenuAsync(db, ct).ConfigureAwait(false);
    }

    public async Task<CatalogProductView?> GetProductAsync(Guid tenantId, Guid productId, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var product = await WithOptions(db.CatalogProducts.AsNoTracking()).FirstOrDefaultAsync(p => p.Id == productId, ct).ConfigureAwait(false);
        return product is null ? null : ToView(product);
    }

    public async Task<CatalogResult> AddCategoryAsync(Guid tenantId, string? name, CancellationToken ct)
    {
        if (NameProblem(name, OwnChannelLimits.CategoryName) is { } problem)
            return new CatalogResult(problem);

        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        if (await db.CatalogCategories.CountAsync(ct).ConfigureAwait(false) >= OwnChannelLimits.Categories)
            return new CatalogResult(CatalogProblem.TooMany);

        var last = await db.CatalogCategories.MaxAsync(c => (int?)c.Sequence, ct).ConfigureAwait(false) ?? -1;
        var category = new CatalogCategory { Name = name!.Trim(), Sequence = last + 1 };
        db.CatalogCategories.Add(category);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new CatalogResult(null, category.Id);
    }

    public async Task<CatalogResult> RenameCategoryAsync(Guid tenantId, Guid categoryId, string? name, CancellationToken ct)
    {
        if (NameProblem(name, OwnChannelLimits.CategoryName) is { } problem)
            return new CatalogResult(problem);

        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var trimmed = name!.Trim();
        var rows = await db.CatalogCategories.Where(c => c.Id == categoryId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Name, trimmed).SetProperty(c => c.UpdatedAt, DateTime.UtcNow), ct)
            .ConfigureAwait(false);
        return Found(rows, categoryId);
    }

    public async Task<CatalogResult> RemoveCategoryAsync(Guid tenantId, Guid categoryId, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var rows = await db.CatalogCategories
            .Where(c => c.Id == categoryId && !c.Products.Any())
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
        if (rows > 0)
            return new CatalogResult(null, categoryId);

        return new CatalogResult(await db.CatalogCategories.AnyAsync(c => c.Id == categoryId, ct).ConfigureAwait(false)
            ? CatalogProblem.CategoryNotEmpty
            : CatalogProblem.NotFound);
    }

    public async Task<CatalogResult> MoveCategoryAsync(Guid tenantId, Guid categoryId, bool up, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var all = await db.CatalogCategories.OrderBy(c => c.Sequence).ThenBy(c => c.CreatedAt).ThenBy(c => c.Id).ToListAsync(ct).ConfigureAwait(false);
        if (!Move(all, c => c.Id == categoryId, up, (c, place) => c.Sequence = place))
            return new CatalogResult(CatalogProblem.NotFound);

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new CatalogResult(null, categoryId);
    }

    public async Task<CatalogResult> SaveProductAsync(Guid tenantId, CatalogProductInput input, CancellationToken ct)
    {
        if (ProductProblem(input) is { } problem)
            return new CatalogResult(problem);

        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        if (!await db.CatalogCategories.AnyAsync(c => c.Id == input.CategoryId, ct).ConfigureAwait(false))
            return new CatalogResult(CatalogProblem.NotFound);

        CatalogProduct product;
        if (input.Id is { } id)
        {
            var stored = await WithOptions(db.CatalogProducts).FirstOrDefaultAsync(p => p.Id == id, ct).ConfigureAwait(false);
            if (stored is null)
                return new CatalogResult(CatalogProblem.NotFound);
            if (stored.Version != input.Version)
                return new CatalogResult(CatalogProblem.ChangedMeanwhile);

            product = stored;
            product.Version++;
        }
        else
        {
            if (await db.CatalogProducts.CountAsync(ct).ConfigureAwait(false) >= OwnChannelLimits.Products)
                return new CatalogResult(CatalogProblem.TooMany);

            product = new CatalogProduct();
            db.CatalogProducts.Add(product);
        }

        if (input.Id is null || product.CategoryId != input.CategoryId)
        {
            var last = await db.CatalogProducts.Where(p => p.CategoryId == input.CategoryId).MaxAsync(p => (int?)p.Sequence, ct).ConfigureAwait(false) ?? -1;
            product.Sequence = last + 1;
            product.CategoryId = input.CategoryId;
        }

        product.Name = input.Name!.Trim();
        product.Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
        product.Price = input.Price!.Value;
        product.IsHidden = input.IsHidden;
        WriteOptions(db, product, input.OptionGroups);

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return new CatalogResult(CatalogProblem.ChangedMeanwhile);
        }

        return new CatalogResult(null, product.Id);
    }

    public async Task<CatalogResult> RemoveProductAsync(Guid tenantId, Guid productId, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return Found(await db.CatalogProducts.Where(p => p.Id == productId).ExecuteDeleteAsync(ct).ConfigureAwait(false), productId);
    }

    public async Task<CatalogResult> MoveProductAsync(Guid tenantId, Guid productId, bool up, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var categoryId = await db.CatalogProducts.Where(p => p.Id == productId).Select(p => (Guid?)p.CategoryId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var siblings = await db.CatalogProducts.Where(p => p.CategoryId == categoryId)
            .OrderBy(p => p.Sequence).ThenBy(p => p.CreatedAt).ThenBy(p => p.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        if (!Move(siblings, p => p.Id == productId, up, (p, place) => p.Sequence = place))
            return new CatalogResult(CatalogProblem.NotFound);

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return new CatalogResult(CatalogProblem.ChangedMeanwhile);
        }

        return new CatalogResult(null, productId);
    }

    /// <summary>It is no part of the product's edit form, so it does not raise the version an open form was read with.</summary>
    public async Task<CatalogResult> SetSoldOutAsync(Guid tenantId, Guid productId, bool soldOut, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return Found(
            await db.CatalogProducts.Where(p => p.Id == productId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.IsSoldOut, soldOut).SetProperty(p => p.UpdatedAt, DateTime.UtcNow), ct)
                .ConfigureAwait(false),
            productId);
    }

    /// <summary>The whole catalog in the order the restaurant gave it.</summary>
    internal static async Task<IReadOnlyList<CatalogCategoryView>> ReadMenuAsync(TenantDbContext db, CancellationToken ct)
    {
        var categories = await db.CatalogCategories.AsNoTracking()
            .OrderBy(c => c.Sequence).ThenBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        var products = (await WithOptions(db.CatalogProducts.AsNoTracking()).ToListAsync(ct).ConfigureAwait(false)).ToLookup(p => p.CategoryId);
        return categories
            .Select(c => new CatalogCategoryView(
                c.Id, c.Name, products[c.Id].OrderBy(p => p.Sequence).ThenBy(p => p.CreatedAt).ThenBy(p => p.Id).Select(ToView).ToList()))
            .ToList();
    }

    internal static IQueryable<CatalogProduct> WithOptions(IQueryable<CatalogProduct> products) =>
        products.Include(p => p.OptionGroups).ThenInclude(g => g.Options).AsSplitQuery();

    private static CatalogProductView ToView(CatalogProduct p) => new(
        p.Id, p.CategoryId, p.Name, p.Description, p.Price, p.IsHidden, p.IsSoldOut, p.Version,
        p.OptionGroups.OrderBy(g => g.Sequence).Select(g => new CatalogOptionGroupView(
            g.Id, g.Name, g.MinChoices, g.MaxChoices,
            g.Options.OrderBy(o => o.Sequence).Select(o => new CatalogOptionView(o.Id, o.Name, o.ExtraPrice)).ToList())).ToList());

    /// <summary>Changes the options in place by their ids, adds the new ones and removes the rest.</summary>
    private static void WriteOptions(TenantDbContext db, CatalogProduct product, IReadOnlyList<CatalogOptionGroupInput> inputs)
    {
        var oldGroups = product.OptionGroups.ToList();
        for (var g = 0; g < inputs.Count; g++)
        {
            var input = inputs[g];
            var group = oldGroups.FirstOrDefault(x => x.Id == input.Id);
            if (group is null)
            {
                group = new CatalogOptionGroup { ProductId = product.Id };
                product.OptionGroups.Add(group);
                db.CatalogOptionGroups.Add(group);
            }
            else
            {
                oldGroups.Remove(group);
            }

            group.Name = input.Name!.Trim();
            group.MinChoices = input.MinChoices;
            group.MaxChoices = input.MaxChoices;
            group.Sequence = g;

            var oldOptions = group.Options.ToList();
            for (var o = 0; o < input.Options.Count; o++)
            {
                var optionInput = input.Options[o];
                var option = oldOptions.FirstOrDefault(x => x.Id == optionInput.Id);
                if (option is null)
                {
                    option = new CatalogOption { GroupId = group.Id };
                    group.Options.Add(option);
                    db.CatalogOptions.Add(option);
                }
                else
                {
                    oldOptions.Remove(option);
                }

                option.Name = optionInput.Name!.Trim();
                option.ExtraPrice = optionInput.ExtraPrice ?? 0m;
                option.Sequence = o;
            }

            db.CatalogOptions.RemoveRange(oldOptions);
        }

        db.CatalogOptionGroups.RemoveRange(oldGroups);
    }

    private static CatalogProblem? ProductProblem(CatalogProductInput input)
    {
        if (NameProblem(input.Name, OwnChannelLimits.ProductName) is { } nameProblem)
            return nameProblem;
        if (input.Description?.Trim().Length > OwnChannelLimits.ProductDescription)
            return CatalogProblem.DescriptionTooLong;
        if (input.Price is not > 0m || !OwnChannelSettingsService.IsAmount(input.Price.Value))
            return CatalogProblem.PriceInvalid;
        if (input.OptionGroups.Count > OwnChannelLimits.OptionGroups)
            return CatalogProblem.TooMany;

        foreach (var group in input.OptionGroups)
        {
            if (NameProblem(group.Name, OwnChannelLimits.OptionName) is not null || group.Options.Count == 0)
                return CatalogProblem.OptionGroupInvalid;
            if (group.Options.Count > OwnChannelLimits.OptionsPerGroup)
                return CatalogProblem.TooMany;
            if (group.Options.Any(o => NameProblem(o.Name, OwnChannelLimits.OptionName) is not null || !OwnChannelSettingsService.IsAmount(o.ExtraPrice ?? 0m)))
                return CatalogProblem.OptionInvalid;
            // A customer must be able to fulfil the rule with the options there are.
            if (group.MinChoices < 0 || group.MaxChoices < 1 || group.MinChoices > group.MaxChoices || group.MaxChoices > group.Options.Count)
                return CatalogProblem.ChoiceRuleInvalid;
        }

        return null;
    }

    private static CatalogProblem? NameProblem(string? name, int maxLength) =>
        string.IsNullOrWhiteSpace(name) ? CatalogProblem.NameRequired
        : name.Trim().Length > maxLength ? CatalogProblem.NameTooLong
        : null;

    /// <summary>Swaps the found entry with its neighbour and numbers all again. False when it is not in the list.</summary>
    private static bool Move<T>(List<T> ordered, Predicate<T> isMoved, bool up, Action<T, int> setPlace)
    {
        var from = ordered.FindIndex(isMoved);
        if (from < 0)
            return false;

        var to = up ? from - 1 : from + 1;
        if (to >= 0 && to < ordered.Count)
            (ordered[from], ordered[to]) = (ordered[to], ordered[from]);
        for (var place = 0; place < ordered.Count; place++)
            setPlace(ordered[place], place);
        return true;
    }

    /// <summary>
    /// Puts a new product in the context by the same rules as <see cref="SaveProductAsync"/>, for a list that is stored in one
    /// call (WAS-425). The input's id becomes the product's. Returns the problem, and then adds nothing.
    /// </summary>
    internal static CatalogProblem? AddNewProduct(TenantDbContext db, CatalogProductInput input, int sequence, bool isSoldOut)
    {
        if (ProductProblem(input) is { } problem)
            return problem;

        var product = new CatalogProduct
        {
            Id = input.Id!.Value,
            CategoryId = input.CategoryId,
            Name = input.Name!.Trim(),
            Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim(),
            Price = input.Price!.Value,
            Sequence = sequence,
            IsHidden = input.IsHidden,
            IsSoldOut = isSoldOut
        };
        db.CatalogProducts.Add(product);
        WriteOptions(db, product, input.OptionGroups);
        return null;
    }

    private static CatalogResult Found(int rows, Guid id) => rows > 0 ? new CatalogResult(null, id) : new CatalogResult(CatalogProblem.NotFound);
}
