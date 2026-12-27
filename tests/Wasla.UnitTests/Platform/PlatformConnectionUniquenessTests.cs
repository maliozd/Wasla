using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.Abstractions.Security;
using Wasla.Application.PlatformConnections;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Persistence.Tenant.Configurations;
using Wasla.Infrastructure.Services;

namespace Wasla.UnitTests.Platform;

public sealed class PlatformConnectionUniquenessTests : IAsyncLifetime
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private SqliteConnection _connection = null!;
    private PlatformConnectionService _service = null!;

    public async ValueTask InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        await using (var db = CreateContext())
        {
            await db.Database.EnsureCreatedAsync();
        }

        _service = new PlatformConnectionService(
            new SingleConnectionFactory(_connection),
            new PassthroughSecrets(),
            new CreatePlatformConnectionCommandValidator());
    }

    public ValueTask DisposeAsync()
    {
        PlatformConnectionTenantDbContext.SaveChangesException = null;
        _connection.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task FirstConnection_Succeeds_AndPersistsStoreId()
    {
        var created = await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "store-a"), TestContext.Current.CancellationToken);

        Assert.True(created.Succeeded);
        await using var db = CreateContext();
        var row = await db.PlatformConnections.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(FoodPlatform.TrendyolYemek, row.Platform);
        Assert.Equal("store-a", row.StoreId);
    }

    [Fact]
    public async Task SamePlatformAndSameStoreId_IsRejected()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.True((await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "vendor-1"), ct)).Succeeded);

        var duplicate = await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "vendor-1"), ct);

        Assert.False(duplicate.Succeeded);
        Assert.Equal("Duplicate", duplicate.ErrorCode);
        await using var db = CreateContext();
        Assert.Equal(1, await db.PlatformConnections.CountAsync(ct));
    }

    [Fact]
    public async Task SamePlatformAndDifferentStoreId_IsRejected()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.True((await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "store-a"), ct)).Succeeded);

        var duplicate = await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "store-b"), ct);

        Assert.False(duplicate.Succeeded);
        Assert.Equal("Duplicate", duplicate.ErrorCode);
        await using var db = CreateContext();
        Assert.Equal("store-a", await db.PlatformConnections.Select(x => x.StoreId).SingleAsync(ct));
    }

    [Fact]
    public async Task DifferentPlatform_Succeeds()
    {
        var ct = TestContext.Current.CancellationToken;
        // A Yemeksepeti connection comes from its link-or-code setup (WAS-328), not from this service.
        await SeedAsync(Connection(FoodPlatform.Yemeksepeti, "wasla-ys"), ct);

        var second = await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "ty"), ct);

        Assert.True(second.Succeeded);
        await using var db = CreateContext();
        Assert.Equal(2, await db.PlatformConnections.CountAsync(ct));
    }

    [Fact]
    public async Task EditingTheSameConnection_SucceedsWithoutChangingPlatform()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "old-store"), ct);
        Assert.True(created.Succeeded);

        var updated = await _service.UpdateAsync(
            _tenantId,
            created.Id!.Value,
            Update(FoodPlatform.TrendyolYemek, "new-store"),
            ct);

        Assert.True(updated.Succeeded);
        await using var db = CreateContext();
        var row = await db.PlatformConnections.SingleAsync(ct);
        Assert.Equal(FoodPlatform.TrendyolYemek, row.Platform);
        Assert.Equal("new-store", row.StoreId);
    }

    [Fact]
    public async Task ChangingPlatformToOneAlreadyUsed_IsRejected()
    {
        var ct = TestContext.Current.CancellationToken;
        var trendyol = await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "ty"), ct);
        await SeedAsync(Connection(FoodPlatform.Yemeksepeti, "wasla-ys"), ct);

        var updated = await _service.UpdateAsync(
            _tenantId,
            trendyol.Id!.Value,
            Update(FoodPlatform.Yemeksepeti, "ty-moved"),
            ct);

        Assert.False(updated.Succeeded);
        Assert.Equal("PlatformImmutable", updated.ErrorCode);
        await using var db = CreateContext();
        var row = await db.PlatformConnections.SingleAsync(x => x.Id == trendyol.Id, ct);
        Assert.Equal(FoodPlatform.TrendyolYemek, row.Platform);
        Assert.Equal("ty", row.StoreId);
        Assert.Equal("api-key", row.EncryptedApiKey);
    }

    [Fact]
    public async Task ChangingPlatformToAnUnusedPlatform_IsRejectedWithoutMutation()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "ty"), ct);

        var updated = await _service.UpdateAsync(
            _tenantId,
            created.Id!.Value,
            new UpdatePlatformConnectionCommand(
                FoodPlatform.Yemeksepeti,
                "moved",
                99,
                "supplier",
                "new-key",
                "new-secret"),
            ct);

        Assert.False(updated.Succeeded);
        Assert.Equal("PlatformImmutable", updated.ErrorCode);
        await using var db = CreateContext();
        var row = await db.PlatformConnections.SingleAsync(ct);
        Assert.Equal(FoodPlatform.TrendyolYemek, row.Platform);
        Assert.Equal("ty", row.StoreId);
        Assert.True(row.IsActive);
        Assert.Equal(30, row.SyncIntervalSeconds);
        Assert.Equal("api-key", row.EncryptedApiKey);
        Assert.Equal("api-secret", row.EncryptedApiSecret);
        Assert.Null(row.SupplierId);
        Assert.Equal("integration@wasla.tr", row.ExecutorEmail);
    }

    [Fact]
    public async Task SavingATrendyolConnection_StoresWaslasExecutorAddress_OnCreateAndOnEveryEdit()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "ty"), ct);
        Assert.True(created.Succeeded);
        Assert.Equal("integration@wasla.tr", await ExecutorEmailAsync(created.Id!.Value, ct));

        // A connection saved while the restaurant still entered an address gets Wasla's at its next save.
        await using (var db = CreateContext())
        {
            var row = await db.PlatformConnections.SingleAsync(x => x.Id == created.Id, ct);
            row.ExecutorEmail = "ops@example.com";
            await db.SaveChangesAsync(ct);
        }

        var updated = await _service.UpdateAsync(_tenantId, created.Id.Value, Update(FoodPlatform.TrendyolYemek, "ty"), ct);

        Assert.True(updated.Succeeded);
        Assert.Equal("integration@wasla.tr", await ExecutorEmailAsync(created.Id.Value, ct));
    }

    [Fact]
    public async Task AYemeksepetiConnection_IsNeitherCreatedNorEditedHere_SoItStoresNoExecutorAddressOrCredential()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _service.CreateAsync(_tenantId, Command(FoodPlatform.Yemeksepeti, "vendor-1"), ct);
        Assert.False(created.Succeeded);
        Assert.Equal("Validation", created.ErrorCode);
        Assert.Equal(PlatformConnectionService.YemeksepetiConnectsByLinkKey, created.ErrorMessage);

        // A connection the link-or-code setup created (WAS-328): no credential, no executor address.
        var setup = Connection(FoodPlatform.Yemeksepeti, "wasla-ys");
        setup.EncryptedApiKey = string.Empty;
        setup.EncryptedApiSecret = string.Empty;
        await SeedAsync(setup, ct);

        var updated = await _service.UpdateAsync(
            _tenantId,
            setup.Id,
            new UpdatePlatformConnectionCommand(FoodPlatform.Yemeksepeti, "moved", null, null, "plugin-user", "plugin-password"),
            ct);

        Assert.False(updated.Succeeded);
        Assert.Equal(PlatformConnectionService.YemeksepetiConnectsByLinkKey, updated.ErrorMessage);
        await using var db = CreateContext();
        var row = await db.PlatformConnections.AsNoTracking().SingleAsync(ct);
        Assert.Equal(("wasla-ys", "", "", (string?)null), (row.StoreId, row.EncryptedApiKey, row.EncryptedApiSecret, row.ExecutorEmail));
    }

    private async Task<string?> ExecutorEmailAsync(Guid id, CancellationToken ct)
    {
        await using var db = CreateContext();
        return (await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == id, ct)).ExecutorEmail;
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task EditThatBlanksTheStoreId_IsRejectedWithoutMutation(string storeId)
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "ty"), ct);

        var updated = await _service.UpdateAsync(
            _tenantId,
            created.Id!.Value,
            new UpdatePlatformConnectionCommand(
                FoodPlatform.TrendyolYemek,
                storeId,
                99,
                "supplier",
                "new-key",
                "new-secret"),
            ct);

        Assert.False(updated.Succeeded);
        Assert.Equal("Validation", updated.ErrorCode);
        Assert.Equal("Validation.StoreIdRequired", updated.ErrorMessage);
        await using var db = CreateContext();
        var row = await db.PlatformConnections.SingleAsync(ct);
        Assert.Equal("ty", row.StoreId);
        Assert.True(row.IsActive);
        Assert.Equal("api-key", row.EncryptedApiKey);
        Assert.Null(row.SupplierId);
    }

    // SupplierId: the column holds 64 characters. Create and edit both measure the value as it is stored (trimmed, blank
    // stored as null) and refuse a longer one before anything is written. SQLite does not enforce the column length, so a
    // value the service let through would be stored here, and would fail on SQL Server.

    public static TheoryData<string?, string?> StoredSupplierIds() => new()
    {
        { null, null },
        { "", null },
        { "   ", null },
        // Blank, however long, is stored as null and is never too long.
        { new string(' ', 100), null },
        { "  5501\t", "5501" },
        { new string('5', 64), new string('5', 64) },
        // Measured as stored: 64 characters once trimmed.
        { "  " + new string('5', 64) + " ", new string('5', 64) }
    };

    public static TheoryData<string> TooLongSupplierIds() => new()
    {
        new string('5', 65),
        " " + new string('5', 65) + " "
    };

    [Theory]
    [MemberData(nameof(StoredSupplierIds))]
    public async Task Create_StoresTheSupplierIdTrimmed_UpTo64Characters(string? supplierId, string? stored)
    {
        var ct = TestContext.Current.CancellationToken;

        var created = await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "ty") with { SupplierId = supplierId }, ct);

        Assert.True(created.Succeeded, created.ErrorMessage);
        await using var db = CreateContext();
        Assert.Equal(stored, (await db.PlatformConnections.SingleAsync(ct)).SupplierId);
    }

    [Theory]
    [MemberData(nameof(TooLongSupplierIds))]
    public async Task Create_RefusesASupplierIdOver64Characters_AndStoresNoRow(string supplierId)
    {
        var ct = TestContext.Current.CancellationToken;

        var created = await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "ty") with { SupplierId = supplierId }, ct);

        Assert.False(created.Succeeded);
        Assert.Equal("Validation", created.ErrorCode);
        Assert.Equal("Validation.SupplierIdMaxLength", created.ErrorMessage);
        await using var db = CreateContext();
        Assert.Equal(0, await db.PlatformConnections.CountAsync(ct));
    }

    [Theory]
    [MemberData(nameof(StoredSupplierIds))]
    public async Task Edit_StoresTheSupplierIdTrimmed_UpTo64Characters(string? supplierId, string? stored)
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "ty") with { SupplierId = "5501" }, ct);

        var updated = await _service.UpdateAsync(
            _tenantId,
            created.Id!.Value,
            Update(FoodPlatform.TrendyolYemek, "ty") with { SupplierId = supplierId },
            ct);

        Assert.True(updated.Succeeded, updated.ErrorMessage);
        await using var db = CreateContext();
        // An edit without a supplier id (null) keeps the stored one.
        Assert.Equal(supplierId is null ? "5501" : stored, (await db.PlatformConnections.SingleAsync(ct)).SupplierId);
    }

    [Theory]
    [MemberData(nameof(TooLongSupplierIds))]
    public async Task Edit_RefusesASupplierIdOver64Characters_AndChangesNoField(string supplierId)
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _service.CreateAsync(
            _tenantId,
            Command(FoodPlatform.TrendyolYemek, "ty") with { SupplierId = "5501" },
            ct);
        PlatformConnection before;
        await using (var db = CreateContext())
            before = await db.PlatformConnections.AsNoTracking().SingleAsync(ct);

        // Every other field changes too, so a partial write would show.
        var updated = await _service.UpdateAsync(
            _tenantId,
            created.Id!.Value,
            new UpdatePlatformConnectionCommand(
                FoodPlatform.TrendyolYemek,
                "moved",
                99,
                supplierId,
                "new-key",
                "new-secret"),
            ct);

        Assert.False(updated.Succeeded);
        Assert.Equal("Validation", updated.ErrorCode);
        Assert.Equal("Validation.SupplierIdMaxLength", updated.ErrorMessage);
        await using (var db = CreateContext())
            Assert.Equivalent(before, await db.PlatformConnections.AsNoTracking().SingleAsync(ct), strict: true);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Edit_StoresTheStoreIdTrimmed_UpTo100Characters(int padding)
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "ty"), ct);
        var spaces = new string(' ', padding);

        var updated = await _service.UpdateAsync(
            _tenantId,
            created.Id!.Value,
            Update(FoodPlatform.TrendyolYemek, spaces + new string('7', 100) + spaces),
            ct);

        Assert.True(updated.Succeeded, updated.ErrorMessage);
        await using var db = CreateContext();
        Assert.Equal(new string('7', 100), (await db.PlatformConnections.SingleAsync(ct)).StoreId);
    }

    // WAS-374: a space or a line break copied along with a credential would be sent to the platform as part of it.
    [Fact]
    public async Task Credentials_AreStoredWithoutTheSpacesAroundThem_OnCreateAndEdit()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _service.CreateAsync(
            _tenantId,
            Command(FoodPlatform.TrendyolYemek, "ty") with { ApiKey = "  first key\r\n", ApiSecret = "\tfirst-secret " },
            ct);
        Assert.True(created.Succeeded, created.ErrorMessage);
        await using (var db = CreateContext())
        {
            var row = await db.PlatformConnections.AsNoTracking().SingleAsync(ct);
            Assert.Equal(("first key", "first-secret"), (row.EncryptedApiKey, row.EncryptedApiSecret));
        }

        var updated = await _service.UpdateAsync(
            _tenantId,
            created.Id!.Value,
            Update(FoodPlatform.TrendyolYemek, "ty") with { ApiKey = "   ", ApiSecret = " second-secret\u00a0" },
            ct);
        Assert.True(updated.Succeeded, updated.ErrorMessage);
        await using (var db = CreateContext())
        {
            var row = await db.PlatformConnections.AsNoTracking().SingleAsync(ct);
            // Spaces alone still mean "keep the stored one".
            Assert.Equal(("first key", "second-secret"), (row.EncryptedApiKey, row.EncryptedApiSecret));
        }
    }

    // WAS-374: only a credential that is typed again is written, so one stored with its spaces before stays as it is.
    [Fact]
    public async Task Edit_WithoutNewCredentials_LeavesTheStoredOnesAsTheyAre()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = Connection(FoodPlatform.TrendyolYemek, "ty");
        connection.EncryptedApiKey = " key ";
        await SeedAsync(connection, ct);

        Assert.True((await _service.UpdateAsync(_tenantId, connection.Id, Update(FoodPlatform.TrendyolYemek, "ty-2"), ct)).Succeeded);

        await using var db = CreateContext();
        var row = await db.PlatformConnections.AsNoTracking().SingleAsync(ct);
        Assert.Equal((" key ", "secret"), (row.EncryptedApiKey, row.EncryptedApiSecret));
    }

    // The column holds 128 characters: 101 would still fit, 129 would fail while saving on SQL Server.
    [Theory]
    [InlineData(101)]
    [InlineData(129)]
    [InlineData(500)]
    public async Task Edit_RefusesAStoreIdOver100Characters_AndChangesNoField(int length)
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _service.CreateAsync(
            _tenantId,
            Command(FoodPlatform.TrendyolYemek, "ty") with { SupplierId = "5501" },
            ct);
        PlatformConnection before;
        await using (var db = CreateContext())
            before = await db.PlatformConnections.AsNoTracking().SingleAsync(ct);

        // Every other field changes too, so a partial write would show.
        var updated = await _service.UpdateAsync(
            _tenantId,
            created.Id!.Value,
            new UpdatePlatformConnectionCommand(
                FoodPlatform.TrendyolYemek,
                new string('7', length),
                99,
                "5502",
                "new-key",
                "new-secret"),
            ct);

        Assert.False(updated.Succeeded);
        Assert.Equal("Validation", updated.ErrorCode);
        Assert.Equal("Validation.StoreIdMaxLength", updated.ErrorMessage);
        await using (var db = CreateContext())
            Assert.Equivalent(before, await db.PlatformConnections.AsNoTracking().SingleAsync(ct), strict: true);
    }

    [Fact]
    public async Task Edit_WithAStoredStoreIdOver100Characters_ReplacesCredentialsWhenItIsUnchanged_AndRefusesAnotherLongOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var stored = new string('7', 110);
        var connection = Connection(FoodPlatform.TrendyolYemek, stored);
        await SeedAsync(connection, ct);

        var unchanged = await _service.UpdateAsync(
            _tenantId,
            connection.Id,
            Update(FoodPlatform.TrendyolYemek, stored) with { ApiKey = "new-key", ApiSecret = "new-secret" },
            ct);
        var another = await _service.UpdateAsync(
            _tenantId,
            connection.Id,
            Update(FoodPlatform.TrendyolYemek, new string('8', 110)) with { ApiKey = "refused-key" },
            ct);

        Assert.True(unchanged.Succeeded, unchanged.ErrorMessage);
        Assert.Equal("Validation.StoreIdMaxLength", another.ErrorMessage);
        await using (var db = CreateContext())
        {
            var row = await db.PlatformConnections.AsNoTracking().SingleAsync(ct);
            Assert.Equal((stored, "new-key", "new-secret"), (row.StoreId, row.EncryptedApiKey, row.EncryptedApiSecret));
        }

        // The restaurant can still correct it to a number within the limit.
        Assert.True((await _service.UpdateAsync(_tenantId, connection.Id, Update(FoodPlatform.TrendyolYemek, "ty"), ct)).Succeeded);
        await using (var db = CreateContext())
            Assert.Equal("ty", (await db.PlatformConnections.AsNoTracking().SingleAsync(ct)).StoreId);
    }

    // WAS-347: the length check never answers in place of the store lock, and a locked long number keeps its credentials editable.
    [Fact]
    public async Task Edit_OfALockedStoreIdOver100Characters_KeepsTheLock_AndReplacesCredentials()
    {
        var ct = TestContext.Current.CancellationToken;
        var stored = new string('7', 110);
        var connection = Connection(FoodPlatform.TrendyolYemek, stored);
        connection.LastSuccessfulSync = DateTime.UtcNow;
        await SeedAsync(connection, ct);

        var changed = await _service.UpdateAsync(
            _tenantId,
            connection.Id,
            Update(FoodPlatform.TrendyolYemek, new string('8', 110)) with { ApiKey = "refused-key" },
            ct);
        var unchanged = await _service.UpdateAsync(
            _tenantId,
            connection.Id,
            Update(FoodPlatform.TrendyolYemek, stored) with { ApiSecret = "new-secret" },
            ct);

        Assert.Equal("StoreLocked", changed.ErrorCode);
        Assert.True(unchanged.Succeeded, unchanged.ErrorMessage);
        await using var db = CreateContext();
        var row = await db.PlatformConnections.AsNoTracking().SingleAsync(ct);
        Assert.Equal((stored, "key", "new-secret"), (row.StoreId, row.EncryptedApiKey, row.EncryptedApiSecret));
    }

    [Fact]
    public async Task ANewConnection_IsAlwaysActive_AndAnEditNeverChangesWhetherItIsActive()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "store-a"), ct);
        await using (var db = CreateContext())
            Assert.True((await db.PlatformConnections.AsNoTracking().SingleAsync(ct)).IsActive);

        Assert.True((await _service.UpdateAsync(_tenantId, created.Id!.Value, Update(FoodPlatform.TrendyolYemek, "store-b"), ct)).Succeeded);
        await using (var db = CreateContext())
            Assert.True((await db.PlatformConnections.AsNoTracking().SingleAsync(ct)).IsActive);

        await DeactivateAsync(created.Id!.Value, ct);
        Assert.True((await _service.UpdateAsync(_tenantId, created.Id!.Value, Update(FoodPlatform.TrendyolYemek, "store-c"), ct)).Succeeded);
        await using (var db = CreateContext())
        {
            var row = await db.PlatformConnections.AsNoTracking().SingleAsync(ct);
            Assert.Equal("store-c", row.StoreId);
            Assert.False(row.IsActive);
        }
    }

    [Fact]
    public async Task InactiveConnection_StillBlocksAnotherRow_ForSameOrDifferentStoreId()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "store-a"), ct);
        await DeactivateAsync(created.Id!.Value, ct);

        var sameStore = await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "store-a"), ct);
        var otherStore = await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "store-b"), ct);

        Assert.Equal("Duplicate", sameStore.ErrorCode);
        Assert.Equal("Duplicate", otherStore.ErrorCode);
        await using var db = CreateContext();
        var row = await db.PlatformConnections.SingleAsync(ct);
        Assert.False(row.IsActive);
        Assert.Equal("store-a", row.StoreId);
    }

    [Fact]
    public async Task UniqueIndexRace_IsReturnedAsDuplicate_AndOtherDatabaseErrorsPropagate()
    {
        var ct = TestContext.Current.CancellationToken;

        // Another request stored the platform between this one's check and its save.
        PlatformConnectionTenantDbContext.SaveChangesException = new DbUpdateException(
            "duplicate",
            new InvalidOperationException(
                "Cannot insert duplicate key row with unique index 'IX_PlatformConnections_Platform'."));
        var raced = await _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "store-b"), ct);
        Assert.Equal("Duplicate", raced.ErrorCode);

        PlatformConnectionTenantDbContext.SaveChangesException = new DbUpdateException(
            "other",
            new InvalidOperationException("UNIQUE constraint failed: AppUsers.Email"));
        await Assert.ThrowsAsync<DbUpdateException>(() =>
            _service.CreateAsync(_tenantId, Command(FoodPlatform.TrendyolYemek, "store-c"), ct));

        PlatformConnectionTenantDbContext.SaveChangesException = null;
        await using var db = CreateContext();
        Assert.Equal(0, await db.PlatformConnections.CountAsync(ct));
    }

    [Fact]
    public async Task Database_RejectsASecondRowForTheSamePlatform()
    {
        await using var db = CreateContext();
        db.PlatformConnections.Add(Connection(FoodPlatform.TrendyolYemek, "store-a"));
        db.PlatformConnections.Add(Connection(FoodPlatform.TrendyolYemek, "store-b"));

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
    }

    private PlatformConnectionTenantDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(_connection).Options);

    private static CreatePlatformConnectionCommand Command(FoodPlatform platform, string storeId) =>
        new(platform, storeId, "api-key", "api-secret");

    private static UpdatePlatformConnectionCommand Update(FoodPlatform platform, string storeId) =>
        new(platform, storeId, null, null, null, null);

    /// <summary>
    /// An inactive connection is internal state only (WAS-343): no restaurant switch writes it, so tests set it directly,
    /// as data that existed before the switches were removed would have it.
    /// </summary>
    private async Task DeactivateAsync(Guid connectionId, CancellationToken ct)
    {
        await using var db = CreateContext();
        await db.PlatformConnections.Where(c => c.Id == connectionId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.IsActive, false), ct);
    }

    private async Task SeedAsync(PlatformConnection connection, CancellationToken ct)
    {
        await using var db = CreateContext();
        db.PlatformConnections.Add(connection);
        await db.SaveChangesAsync(ct);
    }

    private static PlatformConnection Connection(FoodPlatform platform, string storeId) =>
        new()
        {
            Platform = platform,
            StoreId = storeId,
            EncryptedApiKey = "key",
            EncryptedApiSecret = "secret",
            IsActive = true,
            SyncIntervalSeconds = 30
        };

    private sealed class SingleConnectionFactory(SqliteConnection connection) : ITenantDbContextFactory
    {
        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult<TenantDbContext>(new PlatformConnectionTenantDbContext(
                new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(connection).Options));
    }

    private sealed class PassthroughSecrets : ISecretManager
    {
        public Task<(string EncryptedBase64, int KeyVersion)> EncryptAsync(string plaintext, CancellationToken ct) =>
            Task.FromResult((plaintext, 1));

        public Task<string> DecryptAsync(string encryptedBase64, int keyVersion, CancellationToken ct) =>
            Task.FromResult(encryptedBase64);
    }

    /// <summary>
    /// Uses the production <see cref="PlatformConnectionConfiguration"/> without the rest of
    /// TenantDb, whose SQL Server nvarchar(max) columns cannot be created on SQLite.
    /// </summary>
    private sealed class PlatformConnectionTenantDbContext : TenantDbContext
    {
        public static Exception? SaveChangesException { get; set; }

        public PlatformConnectionTenantDbContext(DbContextOptions<TenantDbContext> options) : base(options)
        {
        }

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (SaveChangesException is not null)
            {
                var exception = SaveChangesException;
                SaveChangesException = null;
                throw exception;
            }

            return base.SaveChangesAsync(cancellationToken);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            // Its key is no "Id" convention, and every new order takes a number from it (WAS-358).
            modelBuilder.ApplyConfiguration(new Wasla.Infrastructure.Persistence.Tenant.Configurations.OrderNumberCounterConfiguration());
            modelBuilder.ApplyConfiguration(new Wasla.Infrastructure.Persistence.Tenant.Configurations.OrderPreviousPackageConfiguration());
            modelBuilder.ApplyConfiguration(new PlatformConnectionConfiguration());
        }
    }
}

public sealed class PlatformConnectionModelTests
{
    [Fact]
    public void Model_UniqueIndexIsPlatformOnly_AndStoreIdRemainsConfigured()
    {
        var options = new DbContextOptionsBuilder<TenantDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        using var db = new TenantDbContext(options);
        var entity = db.Model.FindEntityType(typeof(PlatformConnection));
        Assert.NotNull(entity);

        var platformIndex = Assert.Single(entity!.GetIndexes(), index =>
            index.GetDatabaseName() == "IX_PlatformConnections_Platform");
        Assert.True(platformIndex.IsUnique);
        Assert.Null(platformIndex.GetFilter());
        Assert.Equal(nameof(PlatformConnection.Platform), Assert.Single(platformIndex.Properties).Name);
        Assert.DoesNotContain(entity.GetIndexes(), index =>
            index.GetDatabaseName() == "IX_PlatformConnections_Platform_StoreId");

        var storeId = entity.FindProperty(nameof(PlatformConnection.StoreId));
        Assert.NotNull(storeId);
        Assert.Equal(128, storeId!.GetMaxLength());
        Assert.False(storeId.IsNullable);

        // Create and edit validate the supplier id against the column it is stored in.
        var supplierId = entity.FindProperty(nameof(PlatformConnection.SupplierId));
        Assert.NotNull(supplierId);
        Assert.Equal(64, supplierId!.GetMaxLength());
        Assert.Equal(CreatePlatformConnectionCommandValidator.MaxSupplierIdLength, supplierId.GetMaxLength());
        Assert.True(supplierId.IsNullable);
    }
}
