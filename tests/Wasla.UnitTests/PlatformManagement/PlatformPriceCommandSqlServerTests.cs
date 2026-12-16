using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.PlatformManagement;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Orders;
using Wasla.UnitTests.Platform;
using static Wasla.UnitTests.PlatformManagement.PlatformCommandTestKit;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-295 on a real SQL Server (a throwaway LocalDB database migrated with this build's tenant migrations, so the
/// <c>AddPlatformPriceCommands</c> migration and its check constraints are applied): the connection lock that price and
/// status commands share, concurrent price presses, and a price command through the Worker to Verified. Every caller
/// uses its own service, DbContext and connection pool, as separate Web and Worker processes would.
/// </summary>
public sealed class PlatformPriceCommandSqlServerTests : IClassFixture<SqlServerTenantDatabase>
{
    private static readonly Guid Tenant = Guid.Parse("5a0f3e2d-1c4b-4a69-8f70-3b2c1d0e9295");
    private static readonly Guid User = Guid.Parse("c0ffee00-0000-4000-8000-000000000295");
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);
    private const string Product = "16990";

    private readonly SqlServerTenantDatabase _database;
    private readonly ManualClock _clock = new();
    private readonly ScriptedStoreClient _store = new(ProviderPlatform.TrendyolYemek);
    private readonly QueuedPriceShop _shop = new();
    private readonly Guid _connectionId;

    public PlatformPriceCommandSqlServerTests(SqlServerTenantDatabase database)
    {
        _database = database;
        using var db = _database.Open("Setup");
        db.PlatformCommands.ExecuteDelete();
        db.PlatformTargetStates.ExecuteDelete();
        db.IntegrationErrors.ExecuteDelete();
        db.PlatformConnections.ExecuteDelete();
        var connection = Connection(FoodPlatform.TrendyolYemek, "STORE-1", "SUPPLIER-1");
        db.PlatformConnections.Add(connection);
        db.SaveChanges();
        _connectionId = connection.Id;
        _shop.Add("STORE-1", Product, 260m);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ConcurrentPricePressesWithDifferentKeys_SendOneWrite()
    {
        _shop.HoldWrites = true;
        var winner = Service("web-1").SetProductPriceAsync(Request(261m, "tab-1"), Ct);
        await _shop.WaitForWriteAsync(Ct).WaitAsync(Deadline, Ct);

        // The winner is at the provider and holds the connection lock: other presses are refused at once.
        var loser = await Service("web-2").SetProductPriceAsync(Request(261m, "tab-2"), Ct).WaitAsync(Deadline, Ct);
        _shop.HoldWrites = false;
        _shop.Release();
        var first = await winner;

        Assert.Equal(PlatformCommandAnswer.Busy, loser.Answer);
        Assert.Equal(PlatformCommandStatus.Unknown, first.Command!.Status);

        // The same price pressed again while the first awaits verification gets the first command; nothing more is sent.
        var again = await Service("web-3").SetProductPriceAsync(Request(261m, "tab-3"), Ct);

        Assert.Equal(first.Command.Id, again.Command!.Id);
        Assert.True(again.IsRepeat);
        Assert.Equal(1, _shop.Writes);
        Assert.Single(Commands());
    }

    [Fact]
    public async Task APriceWrite_AndAStatusWriteOfTheSameConnection_ShareTheLock()
    {
        _shop.HoldWrites = true;
        var price = Service("web-1").SetProductPriceAsync(Request(261m, "price"), Ct);
        await _shop.WaitForWriteAsync(Ct).WaitAsync(Deadline, Ct);

        var status = await Service("web-2")
            .SetProductSaleStatusAsync(new PlatformProductCommandRequest(Tenant, _connectionId, User, Product, PlatformTargetStatus.Passive, "status"), Ct)
            .WaitAsync(Deadline, Ct);
        _shop.HoldWrites = false;
        _shop.Release();
        await price;

        Assert.Equal(PlatformCommandAnswer.Busy, status.Answer);
        Assert.Equal(0, _shop.Calls.Count(c => c.Kind == "product-write"));

        // Once the price request ended, the status write goes through and the price command keeps its reads.
        var later = await Service("web-3").SetProductSaleStatusAsync(
            new PlatformProductCommandRequest(Tenant, _connectionId, User, Product, PlatformTargetStatus.Passive, "status-2"),
            Ct);
        Assert.Equal(PlatformCommandStatus.Verified, later.Command!.Status);
        var priceCommand = Assert.Single(Commands(), c => c.TargetKind == PlatformTargetKind.ProductPrice);
        Assert.Equal(PlatformCommandStatus.Unknown, priceCommand.Status);
        Assert.NotNull(priceCommand.NextReadAt);
    }

    [Fact]
    public async Task APriceCommand_IsVerifiedByTheWorker_OnTheMigratedSchema()
    {
        var accepted = await Service("web-1").SetProductPriceAsync(Request(261m, "press"), Ct);
        Assert.Equal(PlatformCommandStatus.Unknown, accepted.Command!.Status);

        await using var worker = WorkerProcess.Create(
            _database.Instance("worker"),
            Gate(enabled: true, [Tenant], [Tenant]),
            _clock,
            [_store],
            [_shop],
            [_shop]);
        _clock.Advance(TimeSpan.FromSeconds(15));
        await worker.RunRoundAsync(Ct);

        var command = Assert.Single(Commands());
        Assert.Equal((PlatformCommandStatus.Verified, 261m, (decimal?)261m), (command.Status, command.TargetPrice!.Value, command.ReadBackPrice));
        Assert.Null(command.TargetStatus);
        using var db = _database.Open("Check");
        var state = db.PlatformTargetStates.AsNoTracking().Single(s => s.TargetKind == PlatformTargetKind.ProductPrice);
        Assert.Equal((261m, (decimal?)261m, PlatformTargetReconciliation.InSync), (state.DesiredPrice!.Value, state.ObservedPrice, state.Reconciliation));
    }

    [Fact]
    public async Task ARejectedItem_IsStoredAsFailed_OnTheMigratedSchema()
    {
        await Service("web-1").SetProductPriceAsync(Request(261m, "press"), Ct);
        _shop.ItemFails = true;
        await using var worker = WorkerProcess.Create(
            _database.Instance("worker"),
            Gate(enabled: true, [Tenant], [Tenant]),
            _clock,
            [_store],
            [_shop],
            [_shop]);
        _clock.Advance(TimeSpan.FromSeconds(15));

        await worker.RunRoundAsync(Ct);

        var command = Assert.Single(Commands());
        Assert.Equal((PlatformCommandStatus.Failed, PlatformCommandOutcomes.ItemRejected), (command.Status, command.Outcome));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void APriceOfZeroOrLess_IsRefusedByTheChecks(string price)
    {
        var value = decimal.Parse(price, System.Globalization.CultureInfo.InvariantCulture);
        using var db = _database.Open("Checks");

        db.PlatformTargetStates.Add(new PlatformTargetState
        {
            ConnectionId = _connectionId,
            TargetKind = PlatformTargetKind.ProductPrice,
            ProviderTargetId = Product,
            StoreIdSnapshot = "STORE-1",
            DesiredPrice = value,
            DesiredVersion = 1,
            DesiredByUserId = User,
            DesiredAt = _clock.UtcNow,
            Reconciliation = PlatformTargetReconciliation.Pending,
            CreatedAt = _clock.UtcNow,
            UpdatedAt = _clock.UtcNow
        });
        var state = Assert.Throws<DbUpdateException>(() => db.SaveChanges());
        Assert.Contains("CK_PlatformTargetStates_Target", state.InnerException!.Message);

        db.ChangeTracker.Clear();
        db.PlatformCommands.Add(new PlatformCommand
        {
            ConnectionId = _connectionId,
            TargetKind = PlatformTargetKind.ProductPrice,
            ProviderTargetId = Product,
            TargetPrice = value,
            DesiredVersion = 1,
            IdempotencyKey = "zero",
            StoreIdSnapshot = "STORE-1",
            SupplierIdSnapshot = "SUPPLIER-1",
            RequestedByUserId = User,
            CreatedAt = _clock.UtcNow,
            UpdatedAt = _clock.UtcNow
        });
        var command = Assert.Throws<DbUpdateException>(() => db.SaveChanges());
        Assert.Contains("CK_PlatformCommands_Target", command.InnerException!.Message);
    }

    private PlatformProductPriceCommandRequest Request(decimal price, string key) => new(Tenant, _connectionId, User, Product, price, key);

    private PlatformCommandService Service(string instance) =>
        new(
            Gate(enabled: true, [Tenant], [Tenant]),
            _database.Instance(instance),
            [_store],
            [_shop],
            new PassthroughSecrets(),
            _clock,
            NullLogger<PlatformCommandService>.Instance,
            [_shop]);

    private List<PlatformCommand> Commands()
    {
        using var db = _database.Open();
        return db.PlatformCommands.AsNoTracking().Where(c => c.ConnectionId == _connectionId).ToList();
    }
}
