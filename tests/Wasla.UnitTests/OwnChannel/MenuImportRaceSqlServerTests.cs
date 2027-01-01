using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.OwnChannel.MenuImport;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.OwnChannel;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>
/// WAS-425 on a real SQL Server: approvals at the same moment. Every caller has its own service and connection pool, as
/// separate Web processes would.
/// </summary>
public sealed class MenuImportRaceSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private static readonly Guid Tenant = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>One list approved six times at once is stored once, and the other presses say that it is there.</summary>
    [Fact]
    public async Task SimultaneousApprovals_OfOneList_StoreItOnce()
    {
        for (var round = 0; round < 5; round++)
        {
            var list = List($"Aynı {round}", 20);
            var answers = await AtOnceAsync(6, _ => list);

            Assert.Equal([MenuImportAnswer.Added, .. Enumerable.Repeat(MenuImportAnswer.AlreadyAdded, 5)], answers.Order());
            Assert.Equal((1, 20, 40), await StoredAsync($"Aynı {round}"));
        }
    }

    /// <summary>Two lists with the same names are two lists. The one that comes second finds the names taken and adds nothing.</summary>
    [Fact]
    public async Task SimultaneousApprovals_OfTwoListsWithOneMenu_AskAboutTheNames()
    {
        for (var round = 0; round < 5; round++)
        {
            var name = $"Farklı {round}";
            var answers = await AtOnceAsync(4, _ => List(name, 20));

            Assert.Equal([MenuImportAnswer.Refused, MenuImportAnswer.Refused, MenuImportAnswer.Refused, MenuImportAnswer.Added], answers.Order());
            Assert.Equal((1, 20, 40), await StoredAsync(name));
        }
    }

    private async Task<IReadOnlyList<MenuImportAnswer>> AtOnceAsync(int callers, Func<int, MenuImportList> list)
    {
        using var start = new Barrier(callers);
        return await Task.WhenAll(Enumerable.Range(0, callers).Select(i => Task.Run(async () =>
        {
            var imports = new MenuImportService(database.Instance($"web-{i}"), new NoMenu(), Options.Create(new OwnChannelMenuImportOptions()), NullLogger<MenuImportService>.Instance);
            var mine = list(i);
            start.SignalAndWait(Ct);
            return (await imports.AddAsync(Tenant, mine, Ct)).Answer;
        }, Ct)));
    }

    private static MenuImportList List(string category, int products) => new(
        Guid.NewGuid(), MenuImportSource.Excel, DateTime.UtcNow, [new MenuImportCategory(category)],
        Enumerable.Range(0, products).Select(p => new MenuImportProduct(0, $"{category} {p}", null, new MenuImportAmount(10m + p), false, [0])).ToList(),
        [new MenuImportGroup("Boy", 1, 1, [new MenuImportOption("Küçük", new MenuImportAmount(0m)), new MenuImportOption("Büyük", new MenuImportAmount(50m))])],
        []);

    private async Task<(int Categories, int Products, int Options)> StoredAsync(string category)
    {
        await using var db = database.Open();
        var stored = await db.CatalogCategories.AsNoTracking().Where(c => c.Name == category)
            .Include(c => c.Products).ThenInclude(p => p.OptionGroups).ThenInclude(g => g.Options).AsSplitQuery().ToListAsync(Ct);
        return (stored.Count, stored.Sum(c => c.Products.Count), stored.SelectMany(c => c.Products).SelectMany(p => p.OptionGroups).Sum(g => g.Options.Count));
    }

    private sealed class NoMenu : IPlatformMenuQuery
    {
        public Task<PlatformMenuReadResult> ReadMenuAsync(PlatformMenuReadRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<PlatformStoredProductResult> ReadStoredProductAsync(PlatformStoredProductRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<PlatformStoredPriceResult> ReadStoredPriceAsync(PlatformStoredProductRequest request, CancellationToken ct) => throw new NotSupportedException();
    }
}
