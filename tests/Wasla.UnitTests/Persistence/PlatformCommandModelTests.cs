using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Persistence;

/// <summary>
/// WAS-267: the platform branch and menu tables, <c>PlatformTargetStates</c> and <c>PlatformCommands</c>. The model and
/// the migration's operations are read on the SQL Server provider without opening a database. The checks and unique
/// indexes run on in-memory SQLite over the real model, which proves the rules, not SQL Server behaviour;
/// <see cref="PlatformCommandMigrationSqlServerTests"/> covers the migration on SQL Server. WAS-295 added the price
/// columns (<c>AddPlatformPriceCommands</c>); the SQL Server price tests apply it in <c>PlatformPriceCommandSqlServerTests</c>.
/// </summary>
public sealed class PlatformCommandModelTests : IDisposable
{
    private const string PreviousMigration = "20261129204714_AddOrderAutomationState";
    private const string Migration = "20261201050441_AddPlatformTargetStatesAndCommands";
    private const string PriceMigration = "20261213095240_AddPlatformPriceCommands";
    private static readonly DateTime At = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid User = Guid.NewGuid();

    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public PlatformCommandModelTests()
    {
        _connection.Open();
        using var setup = Sqlite();
        setup.Database.EnsureCreated();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _connection.Dispose();

    [Fact]
    public void TheMigration_OnlyCreatesTheTwoTables_AndFollowsTheOrderAutomationMigration()
    {
        using var tenant = SqlServerModel();
        var migrations = tenant.GetService<IMigrationsAssembly>();
        var provider = tenant.Database.ProviderName!;

        var ids = migrations.Migrations.Keys.Order(StringComparer.Ordinal).ToList();
        Assert.Equal(PreviousMigration, ids[ids.IndexOf(Migration) - 1]);

        var migration = migrations.CreateMigration(migrations.Migrations[Migration], provider);
        Assert.Equal(
            [
                "CreateIndex PlatformCommands IX_PlatformCommands_ConnectionId_TargetKind_ProviderTargetId",
                "CreateIndex PlatformCommands IX_PlatformCommands_IdempotencyKey",
                "CreateIndex PlatformCommands IX_PlatformCommands_Status_NextReadAt",
                "CreateIndex PlatformTargetStates IX_PlatformTargetStates_ConnectionId_TargetKind_ProviderTargetId",
                "CreateTable PlatformCommands",
                "CreateTable PlatformTargetStates",
            ],
            Describe(migration.UpOperations));
        Assert.Equal(["DropTable PlatformCommands", "DropTable PlatformTargetStates"], Describe(migration.DownOperations));

        // From the previous migration's model to this one's, only the two tables appear: every existing table, OrderItems
        // included, keeps its columns, keys, indexes and constraints.
        var before = Finalize(tenant, migrations.CreateMigration(migrations.Migrations[PreviousMigration], provider).TargetModel!);
        var after = Finalize(tenant, migration.TargetModel!);
        var differ = tenant.GetService<IMigrationsModelDiffer>();
        Assert.Equal(Describe(migration.UpOperations), Describe(differ.GetDifferences(before.GetRelationalModel(), after.GetRelationalModel())));
    }

    [Fact]
    public void ThePriceMigration_OnlyAddsNullableColumns_AndWidensTheChecks_OfTheTwoTables()
    {
        using var tenant = SqlServerModel();
        var migrations = tenant.GetService<IMigrationsAssembly>();
        var provider = tenant.Database.ProviderName!;
        var migration = migrations.CreateMigration(migrations.Migrations[PriceMigration], provider);

        var up = migration.UpOperations.Select(operation => operation switch
        {
            AddColumnOperation column => $"AddColumn {column.Table}.{column.Name} {column.ColumnType} {(column.IsNullable ? "NULL" : "NOT NULL")}",
            AlterColumnOperation column => $"AlterColumn {column.Table}.{column.Name} {(column.OldColumn.IsNullable ? "NULL" : "NOT NULL")}->{(column.IsNullable ? "NULL" : "NOT NULL")}",
            DropCheckConstraintOperation check => $"DropCheck {check.Table}.{check.Name}",
            AddCheckConstraintOperation check => $"AddCheck {check.Table}.{check.Name}",
            _ => operation.GetType().Name
        }).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(
            Sorted(
                "AddCheck PlatformCommands.CK_PlatformCommands_ReadBack",
                "AddCheck PlatformCommands.CK_PlatformCommands_Target",
                "AddCheck PlatformTargetStates.CK_PlatformTargetStates_Desired",
                "AddCheck PlatformTargetStates.CK_PlatformTargetStates_Observed",
                "AddCheck PlatformTargetStates.CK_PlatformTargetStates_Target",
                "AddColumn PlatformCommands.ProviderRequestId nvarchar(128) NULL",
                "AddColumn PlatformCommands.ReadBackPrice decimal(18,2) NULL",
                "AddColumn PlatformCommands.TargetPrice decimal(18,2) NULL",
                "AddColumn PlatformTargetStates.DesiredPrice decimal(18,2) NULL",
                "AddColumn PlatformTargetStates.ObservedPrice decimal(18,2) NULL",
                "AlterColumn PlatformCommands.TargetStatus NOT NULL->NULL",
                "DropCheck PlatformCommands.CK_PlatformCommands_ReadBack",
                "DropCheck PlatformCommands.CK_PlatformCommands_Target",
                "DropCheck PlatformTargetStates.CK_PlatformTargetStates_Desired",
                "DropCheck PlatformTargetStates.CK_PlatformTargetStates_Observed",
                "DropCheck PlatformTargetStates.CK_PlatformTargetStates_Target"),
            up);
    }

    // A price of 0 or less is refused by the checks on SQL Server (PlatformPriceCommandSqlServerTests). SQLite stores a
    // decimal as text, which compares above every number, so the same check cannot be shown here.
    [Fact]
    public async Task PriceRowsAndCommands_AreStoredAsWritten()
    {
        var connection = Guid.NewGuid();
        await using (var db = Sqlite())
        {
            db.PlatformTargetStates.AddRange(RequestedPrice(connection), RequestedProduct(connection, "16990"));
            db.PlatformCommands.Add(PriceCommand(connection, "key-price", c =>
            {
                c.Status = PlatformCommandStatus.Verified;
                c.ProviderRequestId = "06ef6ec6-ca4f-4db1-81f5-407e6567d651-1797161143";
                c.ReadBackPrice = 261m;
                c.ReadBackAt = At.AddSeconds(15);
                c.VerificationAttempts = 1;
            }));
            await db.SaveChangesAsync(Ct);
        }

        await using var read = Sqlite();
        var price = await read.PlatformTargetStates.AsNoTracking().SingleAsync(s => s.TargetKind == PlatformTargetKind.ProductPrice, Ct);
        Assert.Equal((261m, (decimal?)260m, (PlatformTargetStatus?)null), (price.DesiredPrice!.Value, price.ObservedPrice, price.DesiredStatus));
        var command = await read.PlatformCommands.AsNoTracking().SingleAsync(Ct);
        Assert.Equal((261m, (decimal?)261m, (PlatformTargetStatus?)null), (command.TargetPrice!.Value, command.ReadBackPrice, command.TargetStatus));
    }

    [Fact]
    public void PlatformCommands_HaveTheseColumnsIndexesAndChecks_AndNoForeignKey()
    {
        var table = Table("PlatformCommands");

        Assert.Equal(
            Sorted(
                "ConnectionId uniqueidentifier NOT NULL",
                "CreatedAt datetime2 NOT NULL",
                "DesiredVersion int NOT NULL",
                "Id uniqueidentifier NOT NULL",
                "IdempotencyKey nvarchar(88) NOT NULL",
                "LastError nvarchar(500) NULL",
                "LockedUntil datetime2 NULL",
                "NextReadAt datetime2 NULL",
                "Outcome nvarchar(100) NULL",
                "ProviderRequestId nvarchar(128) NULL",
                "ProviderStatusCode int NULL",
                "ProviderTargetId nvarchar(128) NOT NULL",
                "ReadBackAt datetime2 NULL",
                "ReadBackPrice decimal(18,2) NULL",
                "ReadBackStatus int NULL",
                "RequestedByUserId uniqueidentifier NOT NULL",
                "Status int NOT NULL",
                "StoreIdSnapshot nvarchar(128) NOT NULL",
                "SupplierIdSnapshot nvarchar(64) NULL",
                "TargetKind int NOT NULL",
                "TargetPrice decimal(18,2) NULL",
                "TargetStatus int NULL",
                "UnknownAt datetime2 NULL",
                "UpdatedAt datetime2 NOT NULL",
                "VerificationAttempts int NOT NULL"),
            Columns(table));
        Assert.Equal(
            Sorted(
                "IX_PlatformCommands_ConnectionId_TargetKind_ProviderTargetId ConnectionId,TargetKind,ProviderTargetId",
                "IX_PlatformCommands_IdempotencyKey IdempotencyKey unique",
                "IX_PlatformCommands_Status_NextReadAt Status,NextReadAt"),
            Indexes(table));
        Assert.Equal(
            Sorted(
                "CK_PlatformCommands_DesiredVersion",
                "CK_PlatformCommands_ReadBack",
                "CK_PlatformCommands_Status",
                "CK_PlatformCommands_Target",
                "CK_PlatformCommands_VerificationAttempts"),
            table.CheckConstraints.Select(check => check.Name!).Order(StringComparer.Ordinal).ToList());
        Assert.Empty(table.ForeignKeyConstraints);
    }

    [Fact]
    public void PlatformTargetStates_HaveTheseColumnsIndexesAndChecks_AndNoForeignKey()
    {
        var table = Table("PlatformTargetStates");

        Assert.Equal(
            Sorted(
                "ConnectionId uniqueidentifier NOT NULL",
                "CreatedAt datetime2 NOT NULL",
                "DesiredAt datetime2 NULL",
                "DesiredByUserId uniqueidentifier NULL",
                "DesiredPrice decimal(18,2) NULL",
                "DesiredStatus int NULL",
                "DesiredVersion int NOT NULL",
                "Id uniqueidentifier NOT NULL",
                "ObservedAt datetime2 NULL",
                "ObservedPrice decimal(18,2) NULL",
                "ObservedStatus int NULL",
                "ProviderTargetId nvarchar(128) NOT NULL",
                "Reconciliation int NOT NULL",
                "StoreIdSnapshot nvarchar(128) NOT NULL",
                "TargetKind int NOT NULL",
                "UpdatedAt datetime2 NOT NULL"),
            Columns(table));
        Assert.Equal(
            ["IX_PlatformTargetStates_ConnectionId_TargetKind_ProviderTargetId ConnectionId,TargetKind,ProviderTargetId unique"],
            Indexes(table));
        Assert.Equal(
            Sorted(
                "CK_PlatformTargetStates_Desired",
                "CK_PlatformTargetStates_Observed",
                "CK_PlatformTargetStates_Reconciliation",
                "CK_PlatformTargetStates_Target"),
            table.CheckConstraints.Select(check => check.Name!).Order(StringComparer.Ordinal).ToList());
        Assert.Empty(table.ForeignKeyConstraints);
    }

    [Fact]
    public async Task ObservedAndRequestedTargets_AndCommandsInEveryStage_AreStoredAsWritten()
    {
        var connection = Guid.NewGuid();
        var unknownSince = At.AddSeconds(20);

        await using (var db = Sqlite())
        {
            db.PlatformTargetStates.AddRange(
                ObservedStore(connection),
                RequestedProduct(connection, "product-1", state =>
                {
                    state.ObservedStatus = PlatformTargetStatus.Unrecognized;
                    state.ObservedAt = At;
                    state.Reconciliation = PlatformTargetReconciliation.Unknown;
                }));
            db.PlatformCommands.AddRange(
                StoreCommand(connection, "key-pending"),
                ProductCommand(connection, "key-verified", command =>
                {
                    command.Status = PlatformCommandStatus.Verified;
                    command.ProviderStatusCode = 200;
                    command.ReadBackStatus = PlatformTargetStatus.Passive;
                    command.ReadBackAt = At.AddSeconds(2);
                    command.VerificationAttempts = 1;
                }),
                ProductCommand(connection, "key-unknown", command =>
                {
                    command.DesiredVersion = 2;
                    command.Status = PlatformCommandStatus.Unknown;
                    command.Outcome = "PlatformCommand.WriteTimedOut";
                    command.LastError = "The write timed out.";
                    command.ReadBackStatus = PlatformTargetStatus.Unrecognized;
                    command.ReadBackAt = unknownSince;
                    command.UnknownAt = unknownSince;
                    command.VerificationAttempts = 1;
                    command.NextReadAt = unknownSince.AddSeconds(15);
                    command.LockedUntil = unknownSince.AddSeconds(45);
                }));
            await db.SaveChangesAsync(Ct);
        }

        await using var read = Sqlite();
        var store = await read.PlatformTargetStates.AsNoTracking().SingleAsync(s => s.TargetKind == PlatformTargetKind.Store, Ct);
        Assert.Null(store.DesiredStatus);
        Assert.Equal(0, store.DesiredVersion);
        Assert.Equal(PlatformTargetStatus.Open, store.ObservedStatus);
        Assert.Equal(PlatformTargetReconciliation.InSync, store.Reconciliation);

        var product = await read.PlatformTargetStates.AsNoTracking().SingleAsync(s => s.TargetKind == PlatformTargetKind.Product, Ct);
        Assert.Equal(PlatformTargetStatus.Passive, product.DesiredStatus);
        Assert.Equal(1, product.DesiredVersion);
        Assert.Equal(User, product.DesiredByUserId);
        Assert.Equal(PlatformTargetStatus.Unrecognized, product.ObservedStatus);

        var unknown = await read.PlatformCommands.AsNoTracking().SingleAsync(c => c.IdempotencyKey == "key-unknown", Ct);
        Assert.Equal(PlatformCommandStatus.Unknown, unknown.Status);
        Assert.Equal("PlatformCommand.WriteTimedOut", unknown.Outcome);
        Assert.Null(unknown.ProviderStatusCode);
        Assert.Equal(unknownSince, unknown.UnknownAt);
        Assert.Equal(unknownSince.AddSeconds(15), unknown.NextReadAt);
        Assert.Equal("supplier-1", unknown.SupplierIdSnapshot);

        var statuses = await read.PlatformCommands.AsNoTracking().ToDictionaryAsync(c => c.IdempotencyKey, c => c.Status, Ct);
        Assert.Equal(PlatformCommandStatus.Pending, statuses["key-pending"]);
        Assert.Equal(PlatformCommandStatus.Verified, statuses["key-verified"]);
        Assert.Equal(3, statuses.Count);
    }

    [Theory]
    [InlineData("ProductWithoutRequest", "CK_PlatformTargetStates_Target")]
    [InlineData("StoreRequestsProductStatus", "CK_PlatformTargetStates_Target")]
    [InlineData("ProductRequestsStoreStatus", "CK_PlatformTargetStates_Target")]
    [InlineData("RequestForUnrecognized", "CK_PlatformTargetStates_Target")]
    [InlineData("StoreObservedWithProductStatus", "CK_PlatformTargetStates_Target")]
    [InlineData("UndefinedKind", "CK_PlatformTargetStates_Target")]
    [InlineData("RequestWithoutVersion", "CK_PlatformTargetStates_Desired")]
    [InlineData("RequestWithoutUser", "CK_PlatformTargetStates_Desired")]
    [InlineData("VersionWithoutRequest", "CK_PlatformTargetStates_Desired")]
    [InlineData("ObservedStatusWithoutTime", "CK_PlatformTargetStates_Observed")]
    [InlineData("ObservedTimeWithoutStatus", "CK_PlatformTargetStates_Observed")]
    [InlineData("UndefinedReconciliation", "CK_PlatformTargetStates_Reconciliation")]
    [InlineData("PriceWithoutPrice", "CK_PlatformTargetStates_Desired")]
    [InlineData("PriceWithAStatus", "CK_PlatformTargetStates_Target")]
    [InlineData("ProductWithAPrice", "CK_PlatformTargetStates_Target")]
    [InlineData("StoreObservedWithAPrice", "CK_PlatformTargetStates_Target")]
    [InlineData("ObservedPriceWithoutTime", "CK_PlatformTargetStates_Observed")]
    public async Task ATargetStateThatBreaksARule_IsRefused(string rule, string check)
    {
        var connection = Guid.NewGuid();
        var state = rule switch
        {
            "ProductWithoutRequest" => RequestedProduct(connection, "product-1", s =>
            {
                s.DesiredStatus = null;
                s.DesiredVersion = 0;
                s.DesiredByUserId = null;
                s.DesiredAt = null;
            }),
            "StoreRequestsProductStatus" => RequestedStore(connection, s => s.DesiredStatus = PlatformTargetStatus.Active),
            "ProductRequestsStoreStatus" => RequestedProduct(connection, "product-1", s => s.DesiredStatus = PlatformTargetStatus.Open),
            "RequestForUnrecognized" => RequestedStore(connection, s => s.DesiredStatus = PlatformTargetStatus.Unrecognized),
            "StoreObservedWithProductStatus" => ObservedStore(connection, s => s.ObservedStatus = PlatformTargetStatus.Active),
            "UndefinedKind" => ObservedStore(connection, s => s.TargetKind = (PlatformTargetKind)4),
            "RequestWithoutVersion" => RequestedStore(connection, s => s.DesiredVersion = 0),
            "RequestWithoutUser" => RequestedStore(connection, s => s.DesiredByUserId = null),
            "VersionWithoutRequest" => ObservedStore(connection, s => s.DesiredVersion = 1),
            "ObservedStatusWithoutTime" => ObservedStore(connection, s => s.ObservedAt = null),
            "ObservedTimeWithoutStatus" => ObservedStore(connection, s => s.ObservedStatus = null),
            "UndefinedReconciliation" => ObservedStore(connection, s => s.Reconciliation = 0),
            "PriceWithoutPrice" => RequestedPrice(connection, s => s.DesiredPrice = null),
            "PriceWithAStatus" => RequestedPrice(connection, s => s.DesiredStatus = PlatformTargetStatus.Active),
            "ProductWithAPrice" => RequestedProduct(connection, "product-1", s => s.DesiredPrice = 10m),
            "StoreObservedWithAPrice" => ObservedStore(connection, s => s.ObservedPrice = 10m),
            "ObservedPriceWithoutTime" => RequestedPrice(connection, s => s.ObservedAt = null),
            _ => throw new ArgumentOutOfRangeException(nameof(rule), rule, null)
        };

        Assert.Contains($"CHECK constraint failed: {check}", await RefusedAsync(state));
    }

    [Theory]
    [InlineData("RequestsUnrecognized", "CK_PlatformCommands_Target")]
    [InlineData("StoreRequestsProductStatus", "CK_PlatformCommands_Target")]
    [InlineData("ProductRequestsStoreStatus", "CK_PlatformCommands_Target")]
    [InlineData("ReadBackOfTheOtherKind", "CK_PlatformCommands_Target")]
    [InlineData("UndefinedKind", "CK_PlatformCommands_Target")]
    [InlineData("ReadBackStatusWithoutTime", "CK_PlatformCommands_ReadBack")]
    [InlineData("ReadBackTimeWithoutStatus", "CK_PlatformCommands_ReadBack")]
    [InlineData("UndefinedStatus", "CK_PlatformCommands_Status")]
    [InlineData("NoDesiredVersion", "CK_PlatformCommands_DesiredVersion")]
    [InlineData("NegativeVerificationAttempts", "CK_PlatformCommands_VerificationAttempts")]
    [InlineData("StatusCommandWithoutStatus", "CK_PlatformCommands_Target")]
    [InlineData("StatusCommandWithAPrice", "CK_PlatformCommands_Target")]
    [InlineData("StatusCommandWithARequestId", "CK_PlatformCommands_Target")]
    [InlineData("PriceCommandWithAStatus", "CK_PlatformCommands_Target")]
    [InlineData("PriceCommandWithoutPrice", "CK_PlatformCommands_Target")]
    [InlineData("ReadBackPriceWithoutTime", "CK_PlatformCommands_ReadBack")]
    public async Task ACommandThatBreaksARule_IsRefused(string rule, string check)
    {
        var connection = Guid.NewGuid();
        var command = rule switch
        {
            "RequestsUnrecognized" => StoreCommand(connection, "key-1", c => c.TargetStatus = PlatformTargetStatus.Unrecognized),
            "StoreRequestsProductStatus" => StoreCommand(connection, "key-1", c => c.TargetStatus = PlatformTargetStatus.Active),
            "ProductRequestsStoreStatus" => ProductCommand(connection, "key-1", c => c.TargetStatus = PlatformTargetStatus.Open),
            "ReadBackOfTheOtherKind" => StoreCommand(connection, "key-1", c =>
            {
                c.ReadBackStatus = PlatformTargetStatus.Passive;
                c.ReadBackAt = At;
            }),
            "UndefinedKind" => StoreCommand(connection, "key-1", c => c.TargetKind = (PlatformTargetKind)4),
            "ReadBackStatusWithoutTime" => StoreCommand(connection, "key-1", c => c.ReadBackStatus = PlatformTargetStatus.Closed),
            "ReadBackTimeWithoutStatus" => StoreCommand(connection, "key-1", c => c.ReadBackAt = At),
            "UndefinedStatus" => StoreCommand(connection, "key-1", c => c.Status = 0),
            "NoDesiredVersion" => StoreCommand(connection, "key-1", c => c.DesiredVersion = 0),
            "NegativeVerificationAttempts" => StoreCommand(connection, "key-1", c => c.VerificationAttempts = -1),
            "StatusCommandWithoutStatus" => ProductCommand(connection, "key-1", c => c.TargetStatus = null),
            "StatusCommandWithAPrice" => ProductCommand(connection, "key-1", c => c.TargetPrice = 10m),
            "StatusCommandWithARequestId" => StoreCommand(connection, "key-1", c => c.ProviderRequestId = "batch-1"),
            "PriceCommandWithAStatus" => PriceCommand(connection, "key-1", c => c.TargetStatus = PlatformTargetStatus.Active),
            "PriceCommandWithoutPrice" => PriceCommand(connection, "key-1", c => c.TargetPrice = null),
            "ReadBackPriceWithoutTime" => PriceCommand(connection, "key-1", c => c.ReadBackPrice = 260m),
            _ => throw new ArgumentOutOfRangeException(nameof(rule), rule, null)
        };

        Assert.Contains($"CHECK constraint failed: {check}", await RefusedAsync(command));
    }

    [Fact]
    public async Task ARepeatedIdempotencyKey_IsRefused_EvenForAnotherTarget()
    {
        var connection = Guid.NewGuid();
        await using (var db = Sqlite())
        {
            db.PlatformCommands.Add(StoreCommand(connection, "key-1"));
            await db.SaveChangesAsync(Ct);
        }

        var message = await RefusedAsync(ProductCommand(Guid.NewGuid(), "key-1"));
        Assert.Contains("UNIQUE constraint failed: PlatformCommands.IdempotencyKey", message);
    }

    [Fact]
    public async Task OneRowPerConnectionAndTarget_TheSameIdUnderAnotherKindOrConnectionIsAnotherTarget()
    {
        var connection = Guid.NewGuid();
        await using (var db = Sqlite())
        {
            db.PlatformTargetStates.AddRange(
                ObservedStore(connection, s => s.ProviderTargetId = "42"),
                RequestedProduct(connection, "42"),
                RequestedProduct(Guid.NewGuid(), "42"));
            await db.SaveChangesAsync(Ct);
        }

        var message = await RefusedAsync(RequestedProduct(connection, "42"));
        Assert.Contains(
            "UNIQUE constraint failed: PlatformTargetStates.ConnectionId, PlatformTargetStates.TargetKind, PlatformTargetStates.ProviderTargetId",
            message);
    }

    private TenantDbContext Sqlite() =>
        new SqliteSchemaTenantDbContext(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(_connection).Options);

    private async Task<string> RefusedAsync(object entity)
    {
        await using var db = Sqlite();
        db.Add(entity);
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        return Assert.IsType<SqliteException>(error.InnerException).Message;
    }

    /// <summary>A branch observed by the Worker and never changed through Wasla.</summary>
    private static PlatformTargetState ObservedStore(Guid connection, Action<PlatformTargetState>? change = null)
    {
        var state = new PlatformTargetState
        {
            ConnectionId = connection,
            TargetKind = PlatformTargetKind.Store,
            ProviderTargetId = "store-1",
            StoreIdSnapshot = "store-1",
            ObservedStatus = PlatformTargetStatus.Open,
            ObservedAt = At,
            Reconciliation = PlatformTargetReconciliation.InSync
        };
        change?.Invoke(state);
        return state;
    }

    /// <summary>A branch a user asked to close.</summary>
    private static PlatformTargetState RequestedStore(Guid connection, Action<PlatformTargetState>? change = null) =>
        ObservedStore(connection, state =>
        {
            state.DesiredStatus = PlatformTargetStatus.Closed;
            state.DesiredVersion = 1;
            state.DesiredByUserId = User;
            state.DesiredAt = At;
            state.Reconciliation = PlatformTargetReconciliation.Pending;
            change?.Invoke(state);
        });

    /// <summary>A product a user asked to take off sale; not read since.</summary>
    private static PlatformTargetState RequestedProduct(Guid connection, string productId, Action<PlatformTargetState>? change = null)
    {
        var state = new PlatformTargetState
        {
            ConnectionId = connection,
            TargetKind = PlatformTargetKind.Product,
            ProviderTargetId = productId,
            StoreIdSnapshot = "store-1",
            DesiredStatus = PlatformTargetStatus.Passive,
            DesiredVersion = 1,
            DesiredByUserId = User,
            DesiredAt = At,
            Reconciliation = PlatformTargetReconciliation.Pending
        };
        change?.Invoke(state);
        return state;
    }

    private static PlatformCommand StoreCommand(Guid connection, string key, Action<PlatformCommand>? change = null)
    {
        var command = new PlatformCommand
        {
            ConnectionId = connection,
            TargetKind = PlatformTargetKind.Store,
            ProviderTargetId = "store-1",
            TargetStatus = PlatformTargetStatus.Closed,
            DesiredVersion = 1,
            IdempotencyKey = key,
            StoreIdSnapshot = "store-1",
            SupplierIdSnapshot = "supplier-1",
            RequestedByUserId = User
        };
        change?.Invoke(command);
        return command;
    }

    private static PlatformCommand ProductCommand(Guid connection, string key, Action<PlatformCommand>? change = null) =>
        StoreCommand(connection, key, command =>
        {
            command.TargetKind = PlatformTargetKind.Product;
            command.ProviderTargetId = "product-1";
            command.TargetStatus = PlatformTargetStatus.Passive;
            change?.Invoke(command);
        });

    /// <summary>A product price a user asked for (WAS-295), with the price the check read showed.</summary>
    private static PlatformTargetState RequestedPrice(Guid connection, Action<PlatformTargetState>? change = null)
    {
        var state = new PlatformTargetState
        {
            ConnectionId = connection,
            TargetKind = PlatformTargetKind.ProductPrice,
            ProviderTargetId = "16990",
            StoreIdSnapshot = "store-1",
            DesiredPrice = 261m,
            DesiredVersion = 1,
            DesiredByUserId = User,
            DesiredAt = At,
            ObservedPrice = 260m,
            ObservedAt = At,
            Reconciliation = PlatformTargetReconciliation.Pending
        };
        change?.Invoke(state);
        return state;
    }

    private static PlatformCommand PriceCommand(Guid connection, string key, Action<PlatformCommand>? change = null) =>
        StoreCommand(connection, key, command =>
        {
            command.TargetKind = PlatformTargetKind.ProductPrice;
            command.ProviderTargetId = "16990";
            command.TargetStatus = null;
            command.TargetPrice = 261m;
            change?.Invoke(command);
        });

    private static TenantDbContext SqlServerModel() => new(new DbContextOptionsBuilder<TenantDbContext>()
        .UseSqlServer("Server=unused;Database=unused;Integrated Security=true").Options);

    private static ITable Table(string name)
    {
        using var tenant = SqlServerModel();
        return tenant.GetService<IDesignTimeModel>().Model.GetRelationalModel().FindTable(name, null)!;
    }

    private static List<string> Columns(ITable table) => table.Columns
        .Select(column => $"{column.Name} {column.StoreType} {(column.IsNullable ? "NULL" : "NOT NULL")}")
        .Order(StringComparer.Ordinal)
        .ToList();

    private static List<string> Indexes(ITable table) => table.Indexes
        .Select(index => $"{index.Name} {string.Join(",", index.Columns.Select(column => column.Name))}{(index.IsUnique ? " unique" : "")}")
        .Order(StringComparer.Ordinal)
        .ToList();

    private static List<string> Sorted(params string[] values) => values.Order(StringComparer.Ordinal).ToList();

    private static List<string> Describe(IEnumerable<MigrationOperation> operations) => operations
        .Select(operation => operation switch
        {
            CreateTableOperation table => $"CreateTable {table.Name}",
            CreateIndexOperation index => $"CreateIndex {index.Table} {index.Name}",
            DropTableOperation table => $"DropTable {table.Name}",
            _ => operation.GetType().Name
        })
        .Order(StringComparer.Ordinal)
        .ToList();

    private static IModel Finalize(DbContext context, IModel model)
    {
        if (model is IMutableModel mutable)
            model = mutable.FinalizeModel();
        return context.GetService<IModelRuntimeInitializer>().Initialize(model);
    }
}
