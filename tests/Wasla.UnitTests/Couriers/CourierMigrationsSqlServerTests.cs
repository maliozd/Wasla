using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Billing;
using Wasla.UnitTests.Deliveries;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Couriers;

/// <summary>The WAS-381 migrations on a real SQL Server (throwaway databases): applied over existing rows, reverted and applied again.</summary>
public sealed class CourierMigrationsSqlServerTests(SqlServerCentralDatabase central, SqlServerTenantDatabase tenant)
    : IClassFixture<SqlServerCentralDatabase>, IClassFixture<SqlServerTenantDatabase>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A business that exists already, and one written by a build that does not know the column, start closed.</summary>
    [Fact]
    public async Task TheCentralMigration_LeavesEveryBusinessClosed()
    {
        await using var db = central.Open();
        var migrator = db.GetService<IMigrator>();
        var previous = Before(db.Database.GetMigrations(), "AddCourierPackageAndPhones");
        var id = Guid.NewGuid();
        db.Tenants.Add(new Tenant { Id = id, Name = "Kurgu", Slug = "kurgu", PrimaryDomain = "kurgu.app.wasla.local", DatabaseName = "Wasla_Tenant_kurgu", EncryptedConnectionString = "fake", CourierPackage = CourierPackage.Basic });
        db.CourierPhones.Add(new CourierPhone { TenantId = id, CourierId = Guid.NewGuid(), CodeExpiresAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync(Ct);

        for (var time = 0; time < 2; time++)
        {
            await migrator.MigrateAsync(previous, Ct);
            Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM sys.tables WHERE [name] LIKE N'Courier%'").SingleAsync(Ct));
            await migrator.MigrateAsync(cancellationToken: Ct);
            Assert.Equal(CourierPackage.Closed, await db.Tenants.Where(t => t.Id == id).Select(t => t.CourierPackage).SingleAsync(Ct));
            Assert.False(await db.CourierPhones.AnyAsync(Ct));
        }

        // Deleting a business deletes its couriers' phones.
        db.ChangeTracker.Clear();
        db.CourierPhones.Add(new CourierPhone { TenantId = id, CourierId = Guid.NewGuid(), CodeExpiresAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync(Ct);
        await db.Tenants.Where(t => t.Id == id).ExecuteDeleteAsync(Ct);
        Assert.False(await db.CourierPhones.AnyAsync(Ct));
    }

    [Fact]
    public async Task TheTenantMigration_KeepsTheCouriers()
    {
        await using var db = tenant.Open();
        var migrator = db.GetService<IMigrator>();
        var previous = Before(db.Database.GetMigrations(), "AddCourierPhoneNumber");
        db.Couriers.Add(new Courier { Name = "Okan Örnek", PhoneNumber = "5321234567" });
        await db.SaveChangesAsync(Ct);

        await migrator.MigrateAsync(previous, Ct);
        await migrator.MigrateAsync(cancellationToken: Ct);

        var courier = await db.Couriers.AsNoTracking().SingleAsync(c => c.Name == "Okan Örnek", Ct);
        Assert.Equal(("Okan Örnek", null), (courier.Name, courier.PhoneNumber));
    }

    /// <summary>WAS-428: the phones' operations. Going back drops them and keeps the delivery they belong to.</summary>
    [Fact]
    public async Task TheOperationsMigration_KeepsTheDeliveries()
    {
        await using var db = tenant.Open();
        var kit = new DeliveryTestKit(tenant.Instance("kit"), tenant.Instance);
        var courier = await kit.CourierAsync();
        var (_, package) = await kit.OnTheRoadAsync(courier);
        await kit.Steps().DeliverAsync(kit.Step(courier), package, DeliveryRecipient.Customer, Ct);
        Assert.Single(await kit.OperationsAsync(courier));

        var migrator = db.GetService<IMigrator>();
        for (var time = 0; time < 2; time++)
        {
            await migrator.MigrateAsync(Before(db.Database.GetMigrations(), "AddCourierOperations"), Ct);
            await migrator.MigrateAsync(cancellationToken: Ct);
            Assert.Empty(await kit.OperationsAsync(courier));
            Assert.Equal(DeliveryStatus.OnTheWay, (await kit.ReadDeliveryAsync(package)).Status);
        }

        await kit.Steps().DeliverAsync(kit.Step(courier), package, DeliveryRecipient.Customer, Ct);
        Assert.Equal(1, await kit.FinishReportsAsync(ahead: TimeSpan.FromSeconds(11)));
    }

    private static string Before(IEnumerable<string> migrations, string name)
    {
        var all = migrations.ToList();
        return all[all.FindIndex(m => m.EndsWith(name, StringComparison.Ordinal)) - 1];
    }
}
