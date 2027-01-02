using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.OwnChannel;
using Wasla.Infrastructure.Persistence.Central;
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
            Right(context).SetAsync(id, true, Guid.NewGuid(), Ct), Ct)));
        Assert.Equal([OwnChannelRightOutcome.Changed, OwnChannelRightOutcome.Unchanged], results.Select(r => r.Outcome).Order());
        Assert.True((await db.OwnChannelRightChanges.AsNoTracking().SingleAsync(c => c.TenantId == id, Ct)).Granted);

        // A tenant of the other product gets none, but one it already has can be ended.
        await db.Tenants.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Product, TenantProduct.Pos), Ct);
        var service = Right(db);
        Assert.False(await new OwnChannelGate(db, new OwnChannelRelease()).IsOpenAsync(id, Ct));
        Assert.Equal(OwnChannelRightOutcome.Changed, (await service.SetAsync(id, false, Guid.NewGuid(), Ct)).Outcome);
        Assert.Equal(OwnChannelRightOutcome.NotOrdersTenant, (await service.SetAsync(id, true, Guid.NewGuid(), Ct)).Outcome);
    }

    /// <summary>
    /// WAS-410: nobody is asked or opened by the update. Two presses of "open" are one record, two presses of "publish" are one
    /// request and one notice, and of an approval and a decline at the same moment one counts.
    /// </summary>
    [Fact]
    public async Task ThePublishingMigration_AsksNobody_AndOfTwoPressesAtOnceOneCounts()
    {
        await using var db = central.Open();
        await ReapplyAsync(db, "AddOwnChannelPublishing");
        Assert.False(await db.OwnChannelRequests.AnyAsync(Ct));
        await using (var own = tenant.Open())
        {
            await own.OwnChannelSettings.ExecuteDeleteAsync(Ct);
            own.AddRange(OwnChannelTestKit.Settings(published: false), new CatalogCategory { Name = "Yayın", Products = [new CatalogProduct { Name = "Çorba", Price = 90m }] });
            await own.SaveChangesAsync(Ct);
        }

        for (var round = 0; round < 5; round++)
        {
            var id = Guid.NewGuid();
            db.Tenants.Add(new Tenant { Id = id, Name = "Kurgu", Slug = $"kurgu-{round}", PrimaryDomain = $"kurgu-{round}.app.wasla.local", DatabaseName = $"Wasla_Tenant_kurgu_{round}", EncryptedConnectionString = "fake" });
            await db.SaveChangesAsync(Ct);

            Assert.All(await AtOnceAsync(own => Right(own).OpenAsync(id, Guid.NewGuid(), Ct)), Assert.True);
            Assert.Single(await db.OwnChannelRightChanges.AsNoTracking().Where(c => c.TenantId == id).ToListAsync(Ct));

            var mail = new RecordedMail();
            var asked = await AtOnceAsync(own => Publishing(own, mail).RequestAsync(id, Guid.NewGuid(), Ct));
            Assert.All(asked, a => Assert.Equal(OwnChannelPublishOutcome.Requested, a.Outcome));
            var request = Assert.Single(await db.OwnChannelRequests.AsNoTracking().Where(r => r.TenantId == id).ToListAsync(Ct));
            Assert.Equal(2, mail.Sent.Count);

            var (approve, turn) = (Requests(db), 0);
            var answers = await AtOnceAsync(own => Interlocked.Increment(ref turn) == 1
                ? Requests(own).ApproveAsync(request.Id, Guid.NewGuid(), Ct)
                : Requests(own).DeclineAsync(request.Id, Guid.NewGuid(), "Menü eksik", Ct));
            Assert.Equal([AdminOwnChannelOutcome.Done, AdminOwnChannelOutcome.NotOpen], answers.Select(a => a.Outcome).Order());
            Assert.Equal(AdminOwnChannelOutcome.NotOpen, (await approve.ApproveAsync(request.Id, Guid.NewGuid(), Ct)).Outcome);

            await Right(db).SetAsync(id, false, Guid.NewGuid(), Ct);
            Assert.All(await AtOnceAsync(own => Right(own).OpenAsync(id, Guid.NewGuid(), Ct)), Assert.False);
        }
    }

    /// <summary>WAS-424 over a request to publish that is there already: it stays as it was, and two presses are one request for a domain and one notice.</summary>
    [Fact]
    public async Task TheDomainMigration_KeepsTheRequests_AndOfTwoPressesAtOnceOneCounts()
    {
        await using var db = central.Open();
        var id = Guid.NewGuid();
        var publish = OwnChannelTestKit.Request(id);
        db.AddRange(new Tenant { Id = id, Name = "Kurgu", Slug = "kurgu-alan", PrimaryDomain = "kurgu-alan.app.wasla.local", DatabaseName = "Wasla_Tenant_kurgu_alan", EncryptedConnectionString = "fake" }, publish);
        await db.SaveChangesAsync(Ct);

        await ReapplyAsync(db, "AddOwnChannelDomainRequest");
        db.ChangeTracker.Clear();
        var kept = await db.OwnChannelRequests.AsNoTracking().SingleAsync(r => r.TenantId == id, Ct);
        Assert.Equal((publish.Id, OwnChannelRequestKind.Publish, OwnChannelRequestStatus.Open, null, false), (kept.Id, kept.Kind, kept.Status, kept.DomainName, kept.OwnsDomain));

        var mail = new RecordedMail();
        await AtOnceAsync(async own =>
        {
            await new OwnChannelDomainService(own, Requests(own, mail)).RequestAsync(id, Guid.NewGuid(), OwnDomainName.Read("kurguocakbaşı.com")!, owns: false, Ct);
            return true;
        });
        var asked = Assert.Single(await db.OwnChannelRequests.AsNoTracking().Where(r => r.TenantId == id && r.Kind == OwnChannelRequestKind.Domain).ToListAsync(Ct));
        Assert.Equal("kurguocakbaşı.com", OwnDomainName.TextOf(asked.DomainName!));

        // The release before would publish a page for it, so the way back is refused while it exists, and nothing is lost.
        Assert.Equal(50424, (await Assert.ThrowsAsync<SqlException>(() => ReapplyAsync(db, "AddOwnChannelDomainRequest"))).Number);
        Assert.Equal(2, await db.OwnChannelRequests.CountAsync(r => r.TenantId == id, Ct));
        await db.OwnChannelRequests.Where(r => r.Kind == OwnChannelRequestKind.Domain).ExecuteDeleteAsync(Ct);
        await ReapplyAsync(db, "AddOwnChannelDomainRequest");
        Assert.Equal(publish.Id, (await db.OwnChannelRequests.AsNoTracking().SingleAsync(r => r.TenantId == id, Ct)).Id);
        Assert.Equal(2, mail.Sent.Count);
    }

    /// <summary>The same call twice at the same moment, each on its own connection.</summary>
    private async Task<T[]> AtOnceAsync<T>(Func<CentralDbContext, Task<T>> call)
    {
        using var start = new Barrier(2);
        return await Task.WhenAll(new[] { "A", "B" }.Select(name => Task.Run(async () =>
        {
            await using var own = central.Open(name);
            start.SignalAndWait(Ct);
            return await call(own);
        }, Ct)));
    }

    private static OwnChannelRightService Right(CentralDbContext db) => new(
        db, new OwnChannelGate(db, new OwnChannelRelease()), TimeProvider.System, NullLogger<OwnChannelRightService>.Instance);

    private OwnChannelPublishingService Publishing(CentralDbContext db, RecordedMail mail) => new(
        db, tenant.Instance("Publishing"), new NoOwnChannelPaymentYet(), new OwnChannelRelease(), Requests(db, mail));

    private static OwnChannelRequests Requests(CentralDbContext db, RecordedMail mail) => new(
        db, mail.Channel(), TimeProvider.System, NullLogger<OwnChannelRequests>.Instance);

    private CentralAdminOwnChannelRequestService Requests(CentralDbContext db) => new(
        db, tenant.Instance("Requests"), new OwnChannelRelease(), new RecordedMail().Channel(), TimeProvider.System, NullLogger<CentralAdminOwnChannelRequestService>.Instance);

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

    /// <summary>WAS-410 over settings and an order that are there already: no meal card is taken, and nobody said an amount.</summary>
    [Fact]
    public async Task TheMealCardMigration_LeavesTheSettingsAndTheOrders()
    {
        await using var db = tenant.Open();
        await db.OwnChannelSettings.ExecuteDeleteAsync(Ct);
        var settings = OwnChannelTestKit.Settings();
        settings.MealCards = OwnChannelMealCards.Join(OwnChannelMealCards.Brands);
        var order = Wasla.UnitTests.Realtime.PrintServices.Order(Guid.NewGuid(), Guid.NewGuid(), "OWN-CASH");
        order.CashGiven = 500m;
        db.AddRange(settings, order);
        await db.SaveChangesAsync(Ct);

        await ReapplyAsync(db, "AddOwnChannelMealCardsAndCash");

        db.ChangeTracker.Clear();
        var kept = await db.OwnChannelSettings.AsNoTracking().SingleAsync(Ct);
        Assert.Equal((true, true, string.Empty), (kept.IsPublished, kept.AcceptsCard, kept.MealCards));
        Assert.Null((await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id, Ct)).CashGiven);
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
