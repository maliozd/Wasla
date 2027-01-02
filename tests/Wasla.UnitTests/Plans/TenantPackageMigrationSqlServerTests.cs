using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.UnitTests.Billing;

namespace Wasla.UnitTests.Plans;

/// <summary>
/// The WAS-430 migration on a real SQL Server (a throwaway database) that holds what the release before it can have written:
/// every business becomes Pro, Pro+ becomes Pro wherever a plan is named, a Pro+ price never becomes a Pro price, a pilot is
/// Pro, and the way back is refused once a package has been given (error 50430).
/// </summary>
public sealed class TenantPackageMigrationSqlServerTests(SqlServerCentralDatabase database) : IClassFixture<SqlServerCentralDatabase>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheMigration_KeepsEveryBusiness_MovesProPlus_AndRefusesTheWayBackOnceAPackageWasGiven()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();
        var all = db.Database.GetMigrations().ToList();
        var index = all.FindIndex(m => m.EndsWith("AddTenantPackages", StringComparison.Ordinal));
        await migrator.MigrateAsync(all[index - 1], Ct);
        await SeedPreviousReleaseAsync(db);

        await migrator.MigrateAsync(all[index], Ct);

        Assert.Equal(["2"], await TextsAsync(db, "SELECT DISTINCT CAST([Package] AS nvarchar(9)) FROM [Tenants]"));
        Assert.Equal(["awaiting=Pro", "pilot=Pro", "starter=Starter"], await TextsAsync(db, "SELECT [Slug] + '=' + [PlanCode] FROM [PendingRegistrations]"));
        Assert.Equal(["<none>", "Pro", "Pro", "Starter"], await TextsAsync(db, "SELECT ISNULL([PlanCode], '<none>') FROM [RegistrationDrafts]"));
        Assert.Equal(["Pro"], await TextsAsync(db, "SELECT [PlanCode] FROM [TenantMemberships]"));
        // The Pro, Monthly price of the fixture stays the only Pro price. The unused Pro+ price is gone, the corrected one stays.
        Assert.Equal([$"Pro {BillingTestData.MonthlyPrice.Amount.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}", "ProPlus 888.00"], await TextsAsync(db, "SELECT [PlanCode] + ' ' + CAST([Amount] AS nvarchar(20)) FROM [BillingPlanPrices]"));

        // The release before it still runs while this is applied, and names no package when it adds a business.
        await db.Database.ExecuteSqlRawAsync(Tenant("e3000000-0000-0000-0000-000000000430", "later"), Ct);
        Assert.Equal(["2"], await TextsAsync(db, "SELECT CAST([Package] AS nvarchar(9)) FROM [Tenants] WHERE [Slug] = 'later'"));

        // Nothing given yet: the way back is open. With one business on Starter it is not.
        await migrator.MigrateAsync(all[index - 1], Ct);
        await migrator.MigrateAsync(all[index], Ct);
        await db.Database.ExecuteSqlRawAsync("UPDATE [Tenants] SET [Package] = 1 WHERE [Slug] = 'later'", Ct);
        var refusal = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(all[index - 1], Ct));
        Assert.Equal(50430, refusal.Number);
        Assert.Equal(["1", "2"], await TextsAsync(db, "SELECT DISTINCT CAST([Package] AS nvarchar(9)) FROM [Tenants]"));

        await db.Database.ExecuteSqlRawAsync(
            "UPDATE [Tenants] SET [Package] = 2; INSERT INTO [TenantPackageChanges] ([TenantId], [Before], [After], [ActorKind], [ActorId], [ChangedAtUtc]) VALUES (NEWID(), 2, 1, 1, NEWID(), SYSUTCDATETIME());", Ct);
        Assert.Equal(50430, (await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(all[index - 1], Ct))).Number);
    }

    private static string Tenant(string id, string slug) =>
        $"INSERT INTO [Tenants] ([Id], [Name], [Slug], [PrimaryDomain], [DatabaseName], [EncryptedConnectionString], [EncryptionKeyVersion], [SchemaVersion], [IsActive], [BillingPaymentStatus], [ProvisioningStatus], [SubscriptionStatus], [CreatedAt], [UpdatedAt]) " +
        $"VALUES ('{id}', N'Kurgu {slug}', '{slug}', '{slug}.app.wasla.local', 'Wasla_{slug}', 'unused', 1, '1.0.0', 1, 0, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME());";

    private static async Task SeedPreviousReleaseAsync(CentralDbContext db)
    {
        static string Registration(string id, string slug, string plan) =>
            $"INSERT INTO [PendingRegistrations] ([Id], [Status], [Slug], [BusinessName], [BusinessPhoneType], [WantsOwnChannel], [PrimaryDomain], [DatabaseName], [BusinessPhone], [Country], [City], [District], [OwnerFullName], [OwnerEmail], [PasswordHash], [PlanCode], [BillingPeriod], [CreatedAtUtc]) " +
            $"VALUES ('{id}', 1, '{slug}', N'Kurgu {slug}', 1, 0, '{slug}.app.wasla.local', 'Wasla_{slug}', '+900000000000', 'TR', N'Kurgu', N'Kurgu', N'Kurgu', '{slug}@example.test', 'x', '{plan}', 'Monthly', SYSUTCDATETIME());";
        static string Price(string id, string plan, string period, string amount) =>
            $"INSERT INTO [BillingPlanPrices] ([Id], [PlanCode], [BillingPeriod], [Amount], [Currency], [VatIncluded], [EffectiveFromUtc], [CreatedByCentralAdminUserId], [CreatedAtUtc], [Revision]) " +
            $"VALUES ('{id}', '{plan}', '{period}', {amount}, 'TRY', 1, '2030-01-01', NEWID(), SYSUTCDATETIME(), 1);";
        static string Draft(string plan, string? pilot = null) =>
            $"INSERT INTO [RegistrationDrafts] ([Id], [CreatedAtUtc], [UpdatedAtUtc], [ExpiresAtUtc], [Revision], [WantsOwnChannel], [PlanCode], [PilotInvitationId]) " +
            $"VALUES (NEWID(), SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), 1, 0, {plan}, {(pilot is null ? "NULL" : $"'{pilot}'")});";

        await db.Database.ExecuteSqlRawAsync(Tenant("a1000000-0000-0000-0000-000000000430", "plus") + Tenant("a2000000-0000-0000-0000-000000000430", "plain"), Ct);
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO [TenantMemberships] ([Id], [TenantId], [PlanCode], [Status], [BillingPeriod], [StartedAt], [CreatedAt], [UpdatedAt]) " +
            "VALUES (NEWID(), 'a1000000-0000-0000-0000-000000000430', 'ProPlus', 1, 'Monthly', SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME());", Ct);
        await db.Database.ExecuteSqlRawAsync(
            Registration("b1000000-0000-0000-0000-000000000430", "awaiting", "ProPlus")
            + Registration("b2000000-0000-0000-0000-000000000430", "starter", "Starter")
            + Registration("b3000000-0000-0000-0000-000000000430", "pilot", "Starter")
            + "INSERT INTO [PilotInvitations] ([Id], [PendingRegistrationId], [TokenHash], [CreatedAtUtc], [TokenIssuedAtUtc], [ExpiresAtUtc]) "
            + "VALUES ('d1000000-0000-0000-0000-000000000430', 'b3000000-0000-0000-0000-000000000430', CAST(1 AS binary(32)), SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME());"
            + Draft("'ProPlus'") + Draft("'Starter'") + Draft("NULL") + Draft("'Starter'", "d1000000-0000-0000-0000-000000000430"), Ct);
        await db.Database.ExecuteSqlRawAsync(
            Price("c1000000-0000-0000-0000-000000000430", "ProPlus", "Monthly", "777")
            + Price("c2000000-0000-0000-0000-000000000430", "ProPlus", "Yearly", "888")
            + "INSERT INTO [BillingPlanPriceCorrections] ([Id], [PlanPriceId], [Revision], [PreviousAmount], [NewAmount], [PreviousCurrency], [NewCurrency], [PreviousVatIncluded], [NewVatIncluded], [PreviousEffectiveFromUtc], [NewEffectiveFromUtc], [CorrectedByCentralAdminUserId], [CorrectedAtUtc]) "
            + "VALUES (NEWID(), 'c2000000-0000-0000-0000-000000000430', 1, 880, 888, 'TRY', 'TRY', 1, 1, '2030-01-01', '2030-01-01', NEWID(), SYSUTCDATETIME());", Ct);
    }

    private static async Task<List<string>> TextsAsync(CentralDbContext db, string sql)
    {
        var texts = await db.Database.SqlQueryRaw<string>(sql).ToListAsync(Ct);
        return [.. texts.Order(StringComparer.Ordinal)];
    }
}
