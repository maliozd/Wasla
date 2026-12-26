using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Orders;
using Wasla.UnitTests.PlatformManagement;

namespace Wasla.UnitTests.Persistence;

/// <summary>
/// The tenant migration that deletes the data of platform value 2 (GetirYemek, removed on 2026-12-17), on a real SQL
/// Server (a throwaway database, see <see cref="SqlServerTenantDatabase"/>): it deletes every row of that value with its
/// order lines, options, print jobs and the rows keyed by its connections or orders (whatever platform those rows
/// name), keeps every row of the other platforms, changes no schema, and its rollback restores nothing and deletes
/// nothing.
/// </summary>
public sealed class RemoveGetirYemekMigrationSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string PreviousMigration = "20261216052500_AddAppUserEmailLanguage";
    private const string Migration = "20261217155912_RemoveGetirYemekPlatformData";
    private const FoodPlatform RemovedPlatform = (FoodPlatform)2;
    private static readonly DateTime At = new(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheMigration_DeletesEveryRowOfValueTwo_KeepsTheOtherPlatforms_AndChangesNoSchema()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync(PreviousMigration, Ct);
        var schemaBefore = await SchemaAsync(db);
        var yemeksepeti = await SeedPlatformAsync(db, FoodPlatform.Yemeksepeti, "YS");
        var trendyol = await SeedPlatformAsync(db, FoodPlatform.TrendyolYemek, "TY");
        var removed = await SeedPlatformAsync(db, RemovedPlatform, "GY");
        // Rows that name another platform but belong to a value-2 connection or order go with them.
        db.IntegrationErrors.Add(new IntegrationError { Platform = FoodPlatform.Yemeksepeti, PlatformConnectionId = removed.ConnectionId, ErrorType = "Test", ErrorMessage = "Test" });
        db.ProviderWebhookEvents.Add(WebhookEvent(FoodPlatform.Yemeksepeti, "GY-1", "GY-other-event", removed.OrderId));
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        Assert.Equal(Counts(3, extra: 1), await CountsAsync(db));

        await migrator.MigrateAsync(Migration, Ct);

        Assert.Equal(schemaBefore, await SchemaAsync(db));
        Assert.Equal(Counts(2), await CountsAsync(db));
        Assert.Equal(0, await RowsOfValueTwoAsync(db));
        db.ChangeTracker.Clear();
        foreach (var kept in new[] { yemeksepeti, trendyol })
        {
            Assert.True(await db.PlatformConnections.AnyAsync(c => c.Id == kept.ConnectionId, Ct));
            Assert.True(await db.SyncLogs.AnyAsync(l => l.PlatformConnectionId == kept.ConnectionId, Ct));
            Assert.True(await db.IntegrationErrors.AnyAsync(e => e.PlatformConnectionId == kept.ConnectionId, Ct));
            Assert.True(await db.Orders.AnyAsync(o => o.Id == kept.OrderId, Ct));
            Assert.True(await db.OrderItems.AnyAsync(i => i.OrderId == kept.OrderId, Ct));
            Assert.True(await db.PrintJobs.AnyAsync(j => j.OrderId == kept.OrderId, Ct));
            Assert.True(await db.ProviderWebhookEvents.AnyAsync(e => e.OrderId == kept.OrderId, Ct));
            Assert.True(await db.PlatformCommands.AnyAsync(c => c.ConnectionId == kept.ConnectionId, Ct));
            Assert.True(await db.PlatformTargetStates.AnyAsync(s => s.ConnectionId == kept.ConnectionId, Ct));
        }

        // Rolling back restores nothing and deletes nothing; applying again finds nothing more to delete.
        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Equal(Counts(2), await CountsAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Contains(Migration, await db.Database.GetAppliedMigrationsAsync(Ct));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
        Assert.Equal(Counts(2), await CountsAsync(db));
    }

    private sealed record Seeded(Guid ConnectionId, Guid OrderId);

    /// <summary>One connection with a sync log, an integration error, a platform command and its target state, and one
    /// order with a line, an option, a print job and a webhook event, all of <paramref name="platform"/>.</summary>
    private static async Task<Seeded> SeedPlatformAsync(TenantDbContext db, FoodPlatform platform, string code)
    {
        var connection = new PlatformConnection
        {
            Platform = platform,
            StoreId = code + "-STORE",
            EncryptedApiKey = "fake-key",
            EncryptedApiSecret = "fake-secret",
            CreatedAt = At,
            UpdatedAt = At
        };
        var order = new Order
        {
            Id = Guid.NewGuid(),
            Platform = platform,
            ExternalOrderId = code + "-1",
            ExternalOrderCode = code + "-1",
            IdempotencyKey = $"{(int)platform}:{code}-1",
            InternalStatus = OrderStatus.Delivered,
            PlatformStatus = "DELIVERED",
            CustomerName = "Test",
            CustomerPhone = "5000000000",
            CustomerAddress = "Test",
            TotalAmount = 100m,
            CreatedAtPlatform = At,
            ReceivedAt = At,
            CreatedAt = At,
            UpdatedAt = At,
            RawPayloadJson = "{}",
            ChangeVersion = 1
        };
        var itemId = Guid.NewGuid();
        db.PlatformConnections.Add(connection);
        // The order and its line are stored with SQL: the database is at the schema before the migration, which has none
        // of the columns later migrations add (WAS-318 onwards), while the EF model has them all.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [Orders] ([Id], [Platform], [ExternalOrderId], [ExternalOrderCode], [IdempotencyKey], [InternalStatus],
                [PlatformStatus], [CustomerName], [CustomerPhone], [CustomerAddress], [TotalAmount], [DeliveryFee], [ServiceFee],
                [PaymentMethod], [PaymentStatus], [CreatedAtPlatform], [ReceivedAt], [RawPayloadJson], [CreatedAt], [UpdatedAt], [ChangeVersion])
            VALUES ({order.Id}, {(int)order.Platform}, {order.ExternalOrderId}, {order.ExternalOrderCode}, {order.IdempotencyKey}, {(int)order.InternalStatus},
                {order.PlatformStatus}, {order.CustomerName}, {order.CustomerPhone}, {order.CustomerAddress}, {order.TotalAmount}, 0, 0,
                0, 0, {order.CreatedAtPlatform}, {order.ReceivedAt}, {order.RawPayloadJson}, {order.CreatedAt}, {order.UpdatedAt}, {order.ChangeVersion});
            INSERT INTO [OrderItems] ([Id], [OrderId], [ProductName], [Quantity], [UnitPrice], [TotalPrice], [Sequence], [CreatedAt], [UpdatedAt])
            VALUES ({itemId}, {order.Id}, 'Ayran', 1, 100, 100, 0, {At}, {At});
            INSERT INTO [OrderItemOptions] ([Id], [OrderItemId], [Name], [Price], [Sequence], [CreatedAt], [UpdatedAt])
            VALUES ({Guid.NewGuid()}, {itemId}, N'Büyük', 0, 0, {At}, {At});
            """, Ct);
        db.PrintJobs.Add(new PrintJob { OrderId = order.Id, Type = PrintJobType.Receipt, Status = PrintJobStatus.Printed, PayloadJson = "{}", PrintedAt = At });
        await db.SaveChangesAsync(Ct);

        WorkerSeed.Unknown(db, connection.Id, At, storeId: connection.StoreId);
        db.SyncLogs.Add(new SyncLog { PlatformConnectionId = connection.Id, StartedAt = At, FinishedAt = At, Status = SyncStatus.Success });
        db.IntegrationErrors.Add(new IntegrationError { Platform = platform, PlatformConnectionId = connection.Id, ErrorType = "Test", ErrorMessage = "Test" });
        db.ProviderWebhookEvents.Add(WebhookEvent(platform, order.ExternalOrderId, code + "-event", order.Id));
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        return new Seeded(connection.Id, order.Id);
    }

    private static ProviderWebhookEvent WebhookEvent(FoodPlatform platform, string externalOrderId, string dedupKey, Guid orderId) => new()
    {
        Platform = platform,
        EventType = "Test",
        ExternalOrderId = externalOrderId,
        DedupKey = dedupKey,
        ReceivedAt = At,
        LastDeliveredAt = At,
        PayloadJson = "{}",
        NextAttemptAt = At,
        OrderId = orderId
    };

    private static string[] Counts(int each, int extra = 0) =>
    [
        $"PlatformConnections={each}", $"SyncLogs={each}", $"IntegrationErrors={each + extra}", $"ProviderWebhookEvents={each + extra}",
        $"PlatformCommands={each}", $"PlatformTargetStates={each}",
        $"Orders={each}", $"OrderItems={each}", $"OrderItemOptions={each}", $"PrintJobs={each}"
    ];

    private static async Task<string[]> CountsAsync(TenantDbContext db) =>
    [
        $"PlatformConnections={await db.PlatformConnections.CountAsync(Ct)}",
        $"SyncLogs={await db.SyncLogs.CountAsync(Ct)}",
        $"IntegrationErrors={await db.IntegrationErrors.CountAsync(Ct)}",
        $"ProviderWebhookEvents={await db.ProviderWebhookEvents.CountAsync(Ct)}",
        $"PlatformCommands={await db.PlatformCommands.CountAsync(Ct)}",
        $"PlatformTargetStates={await db.PlatformTargetStates.CountAsync(Ct)}",
        $"Orders={await db.Orders.CountAsync(Ct)}",
        $"OrderItems={await db.OrderItems.CountAsync(Ct)}",
        $"OrderItemOptions={await db.OrderItemOptions.CountAsync(Ct)}",
        $"PrintJobs={await db.PrintJobs.CountAsync(Ct)}"
    ];

    private static Task<int> RowsOfValueTwoAsync(TenantDbContext db) =>
        db.Database.SqlQuery<int>($"""
            SELECT (SELECT COUNT(*) FROM [PlatformConnections] WHERE [Platform] = 2)
                 + (SELECT COUNT(*) FROM [Orders] WHERE [Platform] = 2)
                 + (SELECT COUNT(*) FROM [IntegrationErrors] WHERE [Platform] = 2)
                 + (SELECT COUNT(*) FROM [ProviderWebhookEvents] WHERE [Platform] = 2) AS [Value]
            """).SingleAsync(Ct);

    /// <summary>Every column, index and foreign key of the database's tables, as text, sorted.</summary>
    private static async Task<List<string>> SchemaAsync(TenantDbContext db)
    {
        // Catalog names have their own collation; DATABASE_DEFAULT lets them join the literal text.
        var rows = await db.Database.SqlQuery<string>($"""
            SELECT 'column|' + t.[name] COLLATE DATABASE_DEFAULT + '|' + c.[name] COLLATE DATABASE_DEFAULT + '|' + ty.[name] COLLATE DATABASE_DEFAULT
                + '|' + CAST(c.[max_length] AS varchar(10)) + '|' + CAST(c.[is_nullable] AS varchar(1)) AS [Value]
            FROM sys.columns c JOIN sys.tables t ON t.[object_id] = c.[object_id] JOIN sys.types ty ON ty.[user_type_id] = c.[user_type_id]
            UNION ALL
            SELECT 'index|' + t.[name] COLLATE DATABASE_DEFAULT + '|' + i.[name] COLLATE DATABASE_DEFAULT AS [Value]
            FROM sys.indexes i JOIN sys.tables t ON t.[object_id] = i.[object_id] WHERE i.[name] IS NOT NULL
            UNION ALL
            SELECT 'foreignkey|' + OBJECT_NAME(f.[parent_object_id]) COLLATE DATABASE_DEFAULT + '|' + f.[name] COLLATE DATABASE_DEFAULT
                + '|' + f.[delete_referential_action_desc] COLLATE DATABASE_DEFAULT AS [Value]
            FROM sys.foreign_keys f
            """).ToListAsync(Ct);
        return rows.Order(StringComparer.Ordinal).ToList();
    }
}
