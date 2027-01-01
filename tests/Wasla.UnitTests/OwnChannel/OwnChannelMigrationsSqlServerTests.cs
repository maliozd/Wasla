using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.OwnChannel;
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

    private static async Task ReapplyAsync(DbContext db, string name)
    {
        var all = db.Database.GetMigrations().ToList();
        var at = all.FindIndex(m => m.EndsWith("_" + name, StringComparison.Ordinal));
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(all[at - 1], Ct);
        await migrator.MigrateAsync(cancellationToken: Ct);
    }
}
