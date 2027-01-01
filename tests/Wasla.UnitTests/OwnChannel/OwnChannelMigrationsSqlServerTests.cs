using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.OwnChannel;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Billing;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>The own channel's migrations on a real SQL Server (throwaway databases): applied over existing rows, reverted and applied again.</summary>
public sealed class OwnChannelMigrationsSqlServerTests(SqlServerCentralDatabase central, SqlServerTenantDatabase tenant)
    : IClassFixture<SqlServerCentralDatabase>, IClassFixture<SqlServerTenantDatabase>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A business that exists already gets no right by the update, and of two admins one gives it.</summary>
    [Fact]
    public async Task TheCentralMigration_GivesNobodyTheRight_AndOneOfTwoAdminsRecordsIt()
    {
        await using var db = central.Open();
        var id = Guid.NewGuid();
        db.Tenants.Add(new Tenant { Id = id, Name = "Kurgu", Slug = "kurgu", PrimaryDomain = "kurgu.app.wasla.local", DatabaseName = "Wasla_Tenant_kurgu", EncryptedConnectionString = "fake", HasOwnChannel = true });
        await db.SaveChangesAsync(Ct);

        await ReapplyAsync(db, "AddOwnChannelRight");
        Assert.False(await db.Tenants.Where(t => t.Id == id).Select(t => t.HasOwnChannel).SingleAsync(Ct));

        await using var other = central.Open();
        var results = await Task.WhenAll(new[] { db, other }.Select(context => Task.Run(() =>
            new OwnChannelRightService(context, TimeProvider.System, NullLogger<OwnChannelRightService>.Instance).SetAsync(id, true, Guid.NewGuid(), Ct), Ct)));
        Assert.Equal([OwnChannelRightOutcome.Changed, OwnChannelRightOutcome.Unchanged], results.Select(r => r.Outcome).Order());
        Assert.True((await db.OwnChannelRightChanges.AsNoTracking().SingleAsync(c => c.TenantId == id, Ct)).Granted);

        // A tenant of the other product gets none, but one it already has can be ended.
        await db.Tenants.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Product, TenantProduct.Pos), Ct);
        var service = new OwnChannelRightService(db, TimeProvider.System, NullLogger<OwnChannelRightService>.Instance);
        Assert.False(await new OwnChannelGate(db).IsOpenAsync(id, Ct));
        Assert.Equal(OwnChannelRightOutcome.Changed, (await service.SetAsync(id, false, Guid.NewGuid(), Ct)).Outcome);
        Assert.Equal(OwnChannelRightOutcome.NotOrdersTenant, (await service.SetAsync(id, true, Guid.NewGuid(), Ct)).Outcome);
    }

    [Fact]
    public async Task TheTenantMigration_LeavesTheOrders_AndRemovingAProductKeepsAnOrder()
    {
        await using var db = tenant.Open();
        var order = Wasla.UnitTests.Realtime.PrintServices.Order(Guid.NewGuid(), Guid.NewGuid(), "OWN-1");
        db.Orders.Add(order);
        db.CatalogCategories.Add(OwnChannelTestKit.Menu());
        await db.SaveChangesAsync(Ct);

        await ReapplyAsync(db, "AddOwnChannel");

        Assert.True(await db.Orders.AnyAsync(o => o.Id == order.Id, Ct));
        Assert.False(await db.CatalogProducts.AnyAsync(Ct));
        db.ChangeTracker.Clear();
        db.CatalogCategories.Add(OwnChannelTestKit.Menu());
        await db.SaveChangesAsync(Ct);
        Assert.Equal(1, await db.CatalogProducts.Where(p => p.Id == OwnChannelTestKit.Pizza).ExecuteDeleteAsync(Ct));
        Assert.Equal((0, 0), (await db.CatalogOptionGroups.CountAsync(Ct), await db.CatalogOptions.CountAsync(Ct)));
    }

    /// <summary>
    /// WAS-427 over a menu and an order that are there already. The photo service runs here as well, because it writes and adds
    /// up the pictures in SQL Server.
    /// </summary>
    [Fact]
    public async Task ThePhotoMigration_LeavesMenuAndOrders_AndAPhotoGoesWithItsProduct()
    {
        await using var db = tenant.Open();
        var category = new CatalogCategory { Name = "Fotoğraflı", Products = [new CatalogProduct { Name = "Humus", Price = 85m }, new CatalogProduct { Name = "Cacık", Price = 60m }] };
        var (humus, cacik) = (category.Products[0].Id, category.Products[1].Id);
        var order = Wasla.UnitTests.Realtime.PrintServices.Order(Guid.NewGuid(), Guid.NewGuid(), "OWN-PHOTO");
        order.Items.Add(new OrderItem { ProductName = "Humus", Quantity = 1, UnitPrice = 85m, TotalPrice = 85m, Sequence = 99, CatalogProductId = humus });
        db.AddRange(category, order);
        await db.SaveChangesAsync(Ct);
        var photos = new ProductPhotoService(tenant.Instance("Photos"), NullLogger<ProductPhotoService>.Instance);
        Assert.Null(await photos.SaveAsync(Guid.Empty, humus, ProductPhotoTestKit.Photo(), Ct));

        await ReapplyAsync(db, "AddCatalogProductPhotos");

        Assert.Equal(2, await db.CatalogProducts.CountAsync(p => p.CategoryId == category.Id, Ct));
        var line = await db.OrderItems.AsNoTracking().SingleAsync(i => i.OrderId == order.Id && i.Sequence == 99, Ct);
        Assert.Equal(("Humus", 85m, null), (line.ProductName, line.TotalPrice, line.CatalogProductId));
        Assert.Null(await photos.GetAsync(Guid.Empty, humus, Ct));

        // Stored, replaced in place, and counted together with the other photos of the restaurant.
        var without = ProductPhotoTestKit.Photo(mark: 2, withPlace: false);
        foreach (var photo in new[] { ProductPhotoTestKit.Photo(), ProductPhotoTestKit.Photo(mark: 2) })
            Assert.Null(await photos.SaveAsync(Guid.Empty, humus, photo, Ct));
        Assert.Equal(without.Source, (await photos.ReadAsync(Guid.Empty, humus, ProductPhotoPicture.Source, Ct))!.Content);
        Assert.Equal(new ProductPhotoCrop(4674, 5000, 120), (await photos.GetAsync(Guid.Empty, humus, Ct))!.Crop);
        await db.CatalogProductPhotos.Where(p => p.Id == humus).ExecuteUpdateAsync(s => s.SetProperty(p => p.Bytes, ProductPhotoRules.RestaurantMegabytes * 1024 * 1024), Ct);
        Assert.Equal(ProductPhotoProblem.NoRoom, await photos.SaveAsync(Guid.Empty, cacik, ProductPhotoTestKit.Photo(), Ct));
        Assert.Null(await photos.CheckAsync(Guid.Empty, humus, ProductPhotoTestKit.Photo(), Ct));

        // The photo goes with its product. The order keeps its line and the product's id, which now leads nowhere.
        await db.OrderItems.Where(i => i.Id == line.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.CatalogProductId, humus), Ct);
        Assert.Equal(1, await db.CatalogProducts.Where(p => p.Id == humus).ExecuteDeleteAsync(Ct));
        Assert.False(await db.CatalogProductPhotos.AnyAsync(p => p.Id == humus, Ct));
        Assert.True(await db.OrderItems.AnyAsync(i => i.Id == line.Id && i.CatalogProductId == humus, Ct));
    }

    /// <summary>
    /// The product is stored before its photo. What SQL Server answers then, a product that is gone or a row another session
    /// holds too long, is a problem the page can say; an error that is not the write's own stays one.
    /// </summary>
    [Fact]
    public async Task APhotoThatCannotBeStored_IsAProblem_NotAnError()
    {
        await using var db = tenant.Open();
        var category = new CatalogCategory { Name = "Kilitli", Products = [new CatalogProduct { Name = "Ezme", Price = 70m }] };
        db.Add(category);
        await db.SaveChangesAsync(Ct);
        var ezme = category.Products[0].Id;
        var photos = new ProductPhotoService(new ImpatientTenant(tenant.ConnectionString("Impatient")), NullLogger<ProductPhotoService>.Instance);

        Assert.Equal(ProductPhotoProblem.ProductGone, await photos.SaveAsync(Guid.Empty, Guid.NewGuid(), ProductPhotoTestKit.Photo(), Ct));

        Assert.Null(await photos.SaveAsync(Guid.Empty, ezme, ProductPhotoTestKit.Photo(), Ct));
        var before = (await photos.GetAsync(Guid.Empty, ezme, Ct))!.Version;
        await using (await db.Database.BeginTransactionAsync(Ct))
        {
            await db.CatalogProductPhotos.Where(p => p.Id == ezme).ExecuteUpdateAsync(s => s.SetProperty(p => p.Zoom, 101), Ct);
            Assert.Equal(ProductPhotoProblem.NotStored, await photos.SaveAsync(Guid.Empty, ezme, ProductPhotoTestKit.Photo(mark: 2), Ct));
            Assert.Equal(ProductPhotoProblem.NotStored, await photos.RemoveAsync(Guid.Empty, ezme, Ct));
        }

        Assert.Equal(before, (await photos.GetAsync(Guid.Empty, ezme, Ct))!.Version);
        var missingTable = await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("SELECT 1 FROM NoSuchTable", Ct));
        Assert.Null(ProductPhotoService.FailureOf(missingTable));
    }

    /// <summary>Waits one second for an answer instead of thirty.</summary>
    private sealed class ImpatientTenant(string connection) : ITenantDbContextFactory
    {
        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>().UseSqlServer(connection, sql => sql.CommandTimeout(1)).Options));
    }

    private static async Task ReapplyAsync(DbContext db, string name)
    {
        var all = db.Database.GetMigrations().ToList();
        var at = all.FindIndex(m => m.EndsWith("_" + name, StringComparison.Ordinal));
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(all[at - 1], Ct);
        await migrator.MigrateAsync(cancellationToken: Ct);
    }
}
