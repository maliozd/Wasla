using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Platform;
using Wasla.Integrations.Platform;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Application.Printing;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Platform;
using Wasla.Infrastructure.Platform;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// Behavioral protection for Live Screen order actions, acceptance receipts, and detail data.
/// Does not freeze the today-only query, the 100-row page, or full-page HTML replacement.
/// The custom SQLite model exercises service behavior; it does not validate production EF mappings,
/// SQL Server constraints, or concurrent requests.
/// </summary>
public sealed class LiveScreenOperationalRegressionTests : IDisposable
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly TenantSqlite _tenantDb = new();
    private readonly CentralSqlite _centralDb = new();

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Lifecycle_FollowsTheExistingPathAndRejectsInvalidJumps()
    {
        var client = new RecordingPlatformClient();
        var actions = CreateActions(client);
        var orderId = await SeedOrderAsync(OrderStatus.New);

        var readyTooEarly = await actions.MarkReadyForPickupAsync(_tenantId, orderId, Ct);
        Assert.False(readyTooEarly.Succeeded);
        Assert.Equal("Orders.InvalidStatusForAction", readyTooEarly.MessageKey);
        Assert.Empty(client.Calls);
        await AssertStatusAsync(orderId, OrderStatus.New, accepted: false, delivered: false, cancelled: false);

        // Accepting the order starts its preparation (WAS-185): no Accepted step and no start-preparing action.
        var approved = await actions.TryApproveAsync(_tenantId, orderId, Ct);
        Assert.True(approved.Succeeded);
        Assert.Equal("Orders.ApproveSuccess", approved.MessageKey);
        Assert.Equal(new[] { "accept" }, client.Calls);
        await AssertStatusAsync(orderId, OrderStatus.Preparing, accepted: true, delivered: false, cancelled: false);

        var approvedAgain = await actions.TryApproveAsync(_tenantId, orderId, Ct);
        Assert.False(approvedAgain.Succeeded);
        Assert.Equal("Orders.InvalidStatusForAction", approvedAgain.MessageKey);
        Assert.Equal(new[] { "accept" }, client.Calls);

        var ready = await actions.MarkReadyForPickupAsync(_tenantId, orderId, Ct);
        Assert.True(ready.Succeeded);
        Assert.Equal(new[] { "accept", "invoiced" }, client.Calls);

        var courierTooEarly = await actions.MarkDeliveredAsync(_tenantId, orderId, Ct);
        Assert.False(courierTooEarly.Succeeded);
        Assert.Equal(new[] { "accept", "invoiced" }, client.Calls);

        // Mark ready is the restaurant's last action: the platform courier reports pickup and
        // delivery through provider sync, so both commands are refused before any provider call.
        var onTheWay = await actions.MarkOnTheWayAsync(_tenantId, orderId, Ct);
        Assert.False(onTheWay.Succeeded);
        Assert.Equal(OrderDeliveryPolicy.UserPickupNotAllowedKey, onTheWay.MessageKey);
        Assert.Equal(new[] { "accept", "invoiced" }, client.Calls);
        await AssertStatusAsync(orderId, OrderStatus.ReadyForPickup, accepted: true, delivered: false, cancelled: false);

        var delivered = await actions.MarkDeliveredAsync(_tenantId, orderId, Ct);
        Assert.False(delivered.Succeeded);
        Assert.Equal("Orders.InvalidStatusForAction", delivered.MessageKey);
        Assert.Equal(new[] { "accept", "invoiced" }, client.Calls);
        await AssertStatusAsync(orderId, OrderStatus.ReadyForPickup, accepted: true, delivered: false, cancelled: false);

        await using var db = await _tenantDb.CreateAsync(_tenantId, Ct);
        Assert.Equal(0, await db.PrintJobs.CountAsync(Ct));
    }

    [Fact]
    public async Task Reject_FromNew_CancelsWithoutAReceiptAndLaterActionsFail()
    {
        var client = new RecordingPlatformClient();
        var actions = CreateActions(client);
        var orderId = await SeedOrderAsync(OrderStatus.New);

        var rejected = await actions.TryRejectAsync(_tenantId, orderId, 623, Ct);

        Assert.True(rejected.Succeeded);
        Assert.Equal("Orders.RejectSuccess", rejected.MessageKey);
        Assert.Equal(new[] { "reject" }, client.Calls);
        // The provider client receives the stored order's provider id and stored payload (not Wasla's row id, WAS-231):
        // it derives the provider's item ids from that payload.
        Assert.Equal("ORDER-1", client.RejectedOrder?.ExternalOrderId);
        Assert.Equal("{}", client.RejectedOrder?.StoredPayloadJson);
        Assert.Equal(623, client.RejectReasonId);
        await AssertStatusAsync(orderId, OrderStatus.Cancelled, accepted: false, delivered: false, cancelled: true);

        var ready = await actions.MarkReadyForPickupAsync(_tenantId, orderId, Ct);
        Assert.False(ready.Succeeded);
        Assert.Equal(new[] { "reject" }, client.Calls);

        await using var db = await _tenantDb.CreateAsync(_tenantId, Ct);
        Assert.Equal(0, await db.PrintJobs.CountAsync(Ct));
    }

    [Theory]
    [InlineData(621)]
    [InlineData(622)]
    [InlineData(623)]
    [InlineData(627)]
    public async Task Reject_TrendyolGo_PassesTheChosenReasonToTheProvider(int reasonId)
    {
        var client = new RecordingPlatformClient();
        var actions = CreateActions(client);
        var orderId = await SeedOrderAsync(OrderStatus.New);

        var rejected = await actions.TryRejectAsync(_tenantId, orderId, reasonId, Ct);

        Assert.True(rejected.Succeeded);
        Assert.Equal(new[] { "reject" }, client.Calls);
        Assert.Equal(reasonId, client.RejectReasonId);
        await AssertStatusAsync(orderId, OrderStatus.Cancelled, accepted: false, delivered: false, cancelled: true);
    }

    /// <summary>
    /// Trendyol GO requires one of its platform-courier restaurant reasons: no reason, a restaurant-courier reason (624,
    /// 626) or any other id is refused before the provider is called, and the order stays New.
    /// </summary>
    [Theory]
    [InlineData(null, OrderRejectReasons.ReasonRequiredKey)]
    [InlineData(0, OrderRejectReasons.ReasonNotSupportedKey)]
    [InlineData(624, OrderRejectReasons.ReasonNotSupportedKey)]
    [InlineData(626, OrderRejectReasons.ReasonNotSupportedKey)]
    [InlineData(601, OrderRejectReasons.ReasonNotSupportedKey)]
    [InlineData(999, OrderRejectReasons.ReasonNotSupportedKey)]
    public async Task Reject_TrendyolGo_WithAMissingOrUnsupportedReason_ChangesNothing(int? reasonId, string expectedKey)
    {
        var client = new RecordingPlatformClient();
        var actions = CreateActions(client);
        var orderId = await SeedOrderAsync(OrderStatus.New);

        var rejected = await actions.TryRejectAsync(_tenantId, orderId, reasonId, Ct);

        Assert.False(rejected.Succeeded);
        Assert.Equal(expectedKey, rejected.MessageKey);
        Assert.Empty(client.Calls);
        await AssertStatusAsync(orderId, OrderStatus.New, accepted: false, delivered: false, cancelled: false);
    }

    /// <summary>
    /// Yemeksepeti has its own reason list since WAS-306: another platform's reason and a missing reason are refused
    /// without a provider call, and the chosen reason is passed to the provider.
    /// </summary>
    [Theory]
    [InlineData(FoodPlatform.Yemeksepeti)]
    public async Task Reject_Yemeksepeti_RequiresOneOfItsOwnReasons(FoodPlatform platform)
    {
        var client = new RecordingPlatformClient(platform);
        var actions = CreateActions(client);
        var orderId = await SeedOrderAsync(OrderStatus.New, platform: platform);

        var withReason = await actions.TryRejectAsync(_tenantId, orderId, 623, Ct);
        Assert.False(withReason.Succeeded);
        Assert.Equal(OrderRejectReasons.ReasonNotSupportedKey, withReason.MessageKey);
        Assert.Empty(client.Calls);
        await AssertStatusAsync(orderId, OrderStatus.New, accepted: false, delivered: false, cancelled: false);

        var withoutReason = await actions.TryRejectAsync(_tenantId, orderId, null, Ct);
        Assert.False(withoutReason.Succeeded);
        Assert.Equal(OrderRejectReasons.ReasonRequiredKey, withoutReason.MessageKey);
        Assert.Empty(client.Calls);

        var rejected = await actions.TryRejectAsync(_tenantId, orderId, 2, Ct);
        Assert.True(rejected.Succeeded);
        Assert.Equal(new[] { "reject" }, client.Calls);
        Assert.Equal(2, client.RejectReasonId);
        await AssertStatusAsync(orderId, OrderStatus.Cancelled, accepted: false, delivered: false, cancelled: true);
    }

    [Fact]
    public async Task Reject_WhenTheProviderFails_LeavesTheOrderNew()
    {
        var client = new RecordingPlatformClient { Failure = new InvalidOperationException("provider refused") };
        var actions = CreateActions(client);
        var orderId = await SeedOrderAsync(OrderStatus.New);

        var result = await actions.TryRejectAsync(_tenantId, orderId, 622, Ct);

        Assert.False(result.Succeeded);
        Assert.Equal("Orders.RejectFailed", result.MessageKey);
        await AssertStatusAsync(orderId, OrderStatus.New, accepted: false, delivered: false, cancelled: false);
    }

    [Fact]
    public async Task Reject_Repeated_CallsTheProviderOnce()
    {
        var client = new RecordingPlatformClient();
        var actions = CreateActions(client);
        var orderId = await SeedOrderAsync(OrderStatus.New);

        Assert.True((await actions.TryRejectAsync(_tenantId, orderId, 621, Ct)).Succeeded);
        var again = await actions.TryRejectAsync(_tenantId, orderId, 621, Ct);

        Assert.False(again.Succeeded);
        Assert.Equal("Orders.InvalidStatusForAction", again.MessageKey);
        Assert.Equal(new[] { "reject" }, client.Calls);
        await AssertStatusAsync(orderId, OrderStatus.Cancelled, accepted: false, delivered: false, cancelled: true);
    }

    [Fact]
    public async Task ApprovedOrder_IsMarkedReadyDirectly_AndKeepsItsAcceptedTime()
    {
        var client = new RecordingPlatformClient();
        var actions = CreateActions(client);
        var orderId = await SeedOrderAsync(OrderStatus.New);
        Assert.True((await actions.TryApproveAsync(_tenantId, orderId, Ct)).Succeeded);
        DateTime? acceptedAt;
        await using (var read = await _tenantDb.CreateAsync(_tenantId, Ct))
        {
            acceptedAt = (await read.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Ct)).AcceptedAt;
        }

        var ready = await actions.MarkReadyForPickupAsync(_tenantId, orderId, Ct);

        Assert.True(ready.Succeeded);
        Assert.Equal("Orders.MarkReadySuccess", ready.MessageKey);
        Assert.Equal(new[] { "accept", "invoiced" }, client.Calls);
        await AssertStatusAsync(orderId, OrderStatus.ReadyForPickup, accepted: true, delivered: false, cancelled: false);
        await using var db = await _tenantDb.CreateAsync(_tenantId, Ct);
        Assert.NotNull(acceptedAt);
        Assert.Equal(acceptedAt, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Ct)).AcceptedAt);
    }

    [Fact]
    public async Task AutoApprove_StartsPreparation_AndCreatesTheReceiptOnce()
    {
        var client = new RecordingPlatformClient();
        var actions = CreateActions(client);
        var orderId = await SeedOrderAsync(OrderStatus.New, autoPrintOnAccepted: true);
        await SeedCentralTenantAsync("Sushi M");
        await using (var seed = await _tenantDb.CreateAsync(_tenantId, Ct))
        {
            await seed.TenantOperationalSettings.ExecuteUpdateAsync(s => s.SetProperty(x => x.AutoApproveNewOrders, true), Ct);
            // What ingestion stores with a new order of a Live tenant with both automations on (WAS-178).
            await seed.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s
                .SetProperty(o => o.AutoApproveState, OrderAutoApproveState.Due)
                .SetProperty(o => o.FirstReceiptDue, true), Ct);
        }
        var autoApprove = new OrderAutoApproveService(_tenantDb, actions, CreateReceipts(), new Plans.FixedPackageGate(), NullLogger<OrderAutoApproveService>.Instance);

        await autoApprove.ProcessNewlyInsertedOrderAsync(_tenantId, orderId, OrderStatus.New, Ct);
        await autoApprove.ProcessNewlyInsertedOrderAsync(_tenantId, orderId, OrderStatus.New, Ct);

        Assert.Equal(new[] { "accept" }, client.Calls);
        await AssertStatusAsync(orderId, OrderStatus.Preparing, accepted: true, delivered: false, cancelled: false);
        await using var db = await _tenantDb.CreateAsync(_tenantId, Ct);
        var job = await db.PrintJobs.SingleAsync(Ct);
        Assert.Equal(orderId, job.OrderId);
        Assert.Equal(PrintJobType.Receipt, job.Type);
    }

    [Fact]
    public async Task OrdersFilter_MatchesTheRequestedStatusExactly()
    {
        var reader = new OrderReadService(_tenantDb, TimeProvider.System, NullLogger<OrderReadService>.Instance);
        var preparing = await SeedOrderAsync(OrderStatus.Preparing, externalOrderId: "ORDER-PREPARING");
        var fresh = await SeedOrderAsync(OrderStatus.New, externalOrderId: "ORDER-NEW");
        var ready = await SeedOrderAsync(OrderStatus.ReadyForPickup, externalOrderId: "ORDER-READY");

        async Task<Guid[]> ListAsync(OrderStatus status) => (await reader.GetListAsync(
            _tenantId, platform: null, status, startDateUtc: null, endDateUtc: null, sortBy: null, sortDirection: null,
            page: 1, pageSize: 25, search: null, Ct)).Items.Select(row => row.Id).ToArray();

        Assert.Equal([preparing], await ListAsync(OrderStatus.Preparing));
        Assert.Equal([fresh], await ListAsync(OrderStatus.New));
        Assert.Equal([ready], await ListAsync(OrderStatus.ReadyForPickup));
        Assert.Empty(await ListAsync(OrderStatus.OnTheWay));
    }

    [Fact]
    public async Task MarkReady_WhenTheProviderFails_LeavesTheOrderPreparing()
    {
        var client = new RecordingPlatformClient();
        var actions = CreateActions(client);
        var orderId = await SeedOrderAsync(OrderStatus.New);
        Assert.True((await actions.TryApproveAsync(_tenantId, orderId, Ct)).Succeeded);
        client.Failure = new InvalidOperationException("provider down");

        var ready = await actions.MarkReadyForPickupAsync(_tenantId, orderId, Ct);

        Assert.False(ready.Succeeded);
        Assert.Equal("Orders.OrderActionFailed", ready.MessageKey);
        Assert.Equal(new[] { "accept" }, client.Calls);
        await AssertStatusAsync(orderId, OrderStatus.Preparing, accepted: true, delivered: false, cancelled: false);
    }

    [Fact]
    public async Task Approve_WhenTheProviderFails_LeavesTheOrderNew()
    {
        var client = new RecordingPlatformClient { Failure = new InvalidOperationException("provider down") };
        var actions = CreateActions(client);
        var orderId = await SeedOrderAsync(OrderStatus.New);

        var result = await actions.TryApproveAsync(_tenantId, orderId, Ct);

        Assert.False(result.Succeeded);
        Assert.Equal("Orders.ApproveFailed", result.MessageKey);
        Assert.Empty(client.Calls);
        await AssertStatusAsync(orderId, OrderStatus.New, accepted: false, delivered: false, cancelled: false);
    }

    [Fact]
    public async Task AcceptanceReceipt_IsCreatedOnlyWhenTheAcceptedSettingIsOn()
    {
        var orderId = await SeedOrderAsync(OrderStatus.Preparing, autoPrintOnAccepted: true, copyCount: 2);
        await SeedCentralTenantAsync("Sushi M");
        var receipts = CreateReceipts();

        await receipts.TryCreateOnOrderAcceptedAsync(_tenantId, orderId, Ct);
        await receipts.TryCreateOnOrderAcceptedAsync(_tenantId, orderId, Ct);

        await using var db = await _tenantDb.CreateAsync(_tenantId, Ct);
        var job = await db.PrintJobs.SingleAsync(Ct);
        Assert.Equal(orderId, job.OrderId);
        Assert.Equal(PrintJobType.Receipt, job.Type);
        Assert.Equal(PrintJobStatus.Pending, job.Status);
        Assert.Equal(2, job.CopyCount);
        Assert.Contains("Sushi M", job.PayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AcceptanceReceipt_IsSkippedWhenTheSettingIsOff()
    {
        var orderId = await SeedOrderAsync(OrderStatus.Preparing, autoPrintOnAccepted: false);
        await SeedCentralTenantAsync("Sushi M");

        await CreateReceipts().TryCreateOnOrderAcceptedAsync(_tenantId, orderId, Ct);

        await using var db = await _tenantDb.CreateAsync(_tenantId, Ct);
        Assert.Equal(0, await db.PrintJobs.CountAsync(Ct));
    }

    [Fact]
    public async Task AcceptanceReceipt_FailureDoesNotEscapeTheBestEffortCall()
    {
        var orderId = await SeedOrderAsync(OrderStatus.Preparing, autoPrintOnAccepted: true);
        await SeedCentralTenantAsync("Sushi M");
        var receiptJobs = new ThrowingReceiptJobs();
        var receipts = new OrderReceiptCreationService(
            _tenantDb,
            _centralDb.Context,
            receiptJobs,
            NullLogger<OrderReceiptCreationService>.Instance);

        var pending = receipts.TryCreateOnOrderAcceptedAsync(_tenantId, orderId, Ct);

        await pending;
        Assert.True(pending.IsCompletedSuccessfully);
        Assert.Equal(1, receiptJobs.CallCount);
    }

    [Fact]
    public async Task ListAndDetailReads_PreserveItemNotesWhileDetailsIncludeOptions()
    {
        var orderId = await SeedOrderAsync(OrderStatus.New, itemNotes: "No onion", optionName: "Extra sauce");
        var reader = new OrderReadService(_tenantDb, TimeProvider.System, NullLogger<OrderReadService>.Instance);

        var cards = await reader.GetListAsync(
            _tenantId,
            platform: null,
            status: null,
            startDateUtc: null,
            endDateUtc: null,
            sortBy: "receivedAt",
            sortDirection: "desc",
            page: 1,
            pageSize: 25,
            search: null,
            Ct,
            includeLineItems: true);
        var management = await reader.GetListAsync(
            _tenantId,
            platform: null,
            status: null,
            startDateUtc: null,
            endDateUtc: null,
            sortBy: "receivedAt",
            sortDirection: "desc",
            page: 1,
            pageSize: 25,
            search: null,
            Ct,
            includeLineItems: false);
        var detail = await reader.GetByIdAsync(_tenantId, orderId, Ct);
        var otherTenant = await reader.GetByIdAsync(Guid.NewGuid(), orderId, Ct);

        var cardItem = Assert.Single(Assert.Single(cards.Items).LineItems);
        Assert.Equal("Lahmacun", cardItem.ProductName);
        Assert.Equal("No onion", cardItem.Notes);
        Assert.Empty(Assert.Single(management.Items).LineItems);

        Assert.NotNull(detail);
        Assert.Equal("+905555555555", detail.CustomerPhone);
        Assert.Equal("Test Address", detail.CustomerAddress);
        var detailItem = Assert.Single(detail.Items);
        Assert.Equal("No onion", detailItem.Notes);
        Assert.Equal("Extra sauce", Assert.Single(detailItem.Options).Name);
        Assert.Null(otherTenant);
    }

    [Fact]
    public void LiveScreenSources_ReferenceItemNotesAndLifecycleActionTokens()
    {
        var cards = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Wasla.Web", "Areas", "Tenant", "Views", "Orders", "_LiveScreenOrders.cshtml"));
        var actions = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Wasla.Web", "Areas", "Tenant", "Views", "Orders", "_OrderLifecycleActions.cshtml"));

        // Token presence only: this source contract does not prove conditional association or rendered visibility.
        Assert.Contains("item.Notes", cards, StringComparison.Ordinal);
        Assert.Contains("data-order-action=\"approve\"", actions, StringComparison.Ordinal);
        Assert.Contains("data-order-action=\"reject\"", actions, StringComparison.Ordinal);
        Assert.Contains("data-order-action=\"mark-ready\"", actions, StringComparison.Ordinal);
        // Approving starts preparation (WAS-185): there is no separate start-preparing action.
        Assert.DoesNotContain("start-preparing", actions, StringComparison.Ordinal);
        // The steps after Ready are offered only behind the per-order policy: a pickup's completion (WAS-320), and the
        // restaurant's own courier and a delivery no platform reports (WAS-319), which the screen must also opt in to.
        Assert.Contains("Model.Status == OrderStatus.ReadyForPickup && Model.CanCompletePickup", actions, StringComparison.Ordinal);
        Assert.Contains("Model.Status == OrderStatus.ReadyForPickup && Model.CanReportOnTheWay", actions, StringComparison.Ordinal);
        Assert.Contains("Model.Status == OrderStatus.OnTheWay && Model.CanCompleteDelivery", actions, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(actions, "data-order-action=\"hand-to-courier\""));
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(actions, "data-order-action=\"mark-delivered\"").Count);
        Assert.DoesNotContain("OffersCourierSteps", cards, StringComparison.Ordinal);
    }

    private OrderActionService CreateActions(RecordingPlatformClient client) =>
        new(_tenantDb, [client], new PassthroughSecrets(), NullTenantChangeNotifier.Instance, NullLogger<OrderActionService>.Instance);

    private OrderReceiptCreationService CreateReceipts() =>
        new(
            _tenantDb,
            _centralDb.Context,
            new ReceiptPrintJobService(
                _tenantDb,
                new FixedReceiptTemplateSettings(),
                NullTenantChangeNotifier.Instance,
                NullLogger<ReceiptPrintJobService>.Instance),
            NullLogger<OrderReceiptCreationService>.Instance);

    private async Task<Guid> SeedOrderAsync(
        OrderStatus status,
        bool autoPrintOnAccepted = false,
        int copyCount = 1,
        string? itemNotes = null,
        string? optionName = null,
        string externalOrderId = "ORDER-1",
        FoodPlatform platform = FoodPlatform.TrendyolYemek)
    {
        await using var db = await _tenantDb.CreateAsync(_tenantId, Ct);
        if (!await db.TenantOperationalSettings.AnyAsync(Ct))
        {
            db.TenantOperationalSettings.Add(new TenantOperationalSettings
            {
                Id = Guid.Parse("00000000-0000-0000-0000-000000000001"),
                AutoApproveNewOrders = false,
                AutoPrintReceiptOnAutoApprove = autoPrintOnAccepted,
                ReceiptPrintCopyCount = copyCount,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
        }

        if (!await db.PlatformConnections.AnyAsync(c => c.Platform == platform, Ct))
        {
            db.PlatformConnections.Add(new PlatformConnection
            {
                Id = Guid.NewGuid(),
                Platform = platform,
                StoreId = "store-1",
                EncryptedApiKey = "enc-key",
                EncryptedApiSecret = "enc-secret",
                IsActive = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
        }

        var orderId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var item = new OrderItem
        {
            Id = itemId,
            ProductName = "Lahmacun",
            Quantity = 1,
            UnitPrice = 100m,
            TotalPrice = 100m,
            Notes = itemNotes,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        if (optionName is not null)
        {
            item.Options.Add(new OrderItemOption
            {
                Id = Guid.NewGuid(),
                Name = optionName,
                Price = 5m,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
        }

        db.Orders.Add(new Order
        {
            Id = orderId,
            Platform = platform,
            ExternalOrderId = externalOrderId,
            ExternalOrderCode = "TY-" + externalOrderId,
            IdempotencyKey = $"{platform}:{externalOrderId}:{_tenantId:N}",
            // Imported under the connection above (WAS-241).
            StoreId = "store-1",
            InternalStatus = status,
            PlatformStatus = "Created",
            CustomerName = "Test Customer",
            CustomerPhone = "+905555555555",
            CustomerAddress = "Test Address",
            TotalAmount = 100m,
            PaymentMethod = PaymentMethod.CreditCard,
            PaymentStatus = PaymentStatus.Paid,
            CreatedAtPlatform = DateTime.UtcNow.AddMinutes(-5),
            ReceivedAt = DateTime.UtcNow.AddMinutes(-4),
            RawPayloadJson = "{}",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Items = [item]
        });
        await db.SaveChangesAsync(Ct);
        return orderId;
    }

    private async Task SeedCentralTenantAsync(string name)
    {
        _centralDb.Context.Tenants.Add(new Tenant
        {
            Id = _tenantId,
            Name = name,
            Slug = "sushi-m",
            PrimaryDomain = "sushi-m.app.wasla.local",
            DatabaseName = "Wasla_SushiM",
            EncryptedConnectionString = "enc",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        await _centralDb.Context.SaveChangesAsync(Ct);
    }

    private async Task AssertStatusAsync(Guid orderId, OrderStatus status, bool accepted, bool delivered, bool cancelled)
    {
        await using var db = await _tenantDb.CreateAsync(_tenantId, Ct);
        var order = await db.Orders.SingleAsync(o => o.Id == orderId, Ct);
        Assert.Equal(status, order.InternalStatus);
        Assert.Equal(accepted, order.AcceptedAt.HasValue);
        Assert.Equal(delivered, order.DeliveredAt.HasValue);
        Assert.Equal(cancelled, order.CancelledAt.HasValue);
    }

    public void Dispose()
    {
        _tenantDb.Dispose();
        _centralDb.Dispose();
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Wasla.sln")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Repository root was not found.");
    }

    private sealed class RecordingPlatformClient(FoodPlatform platform = FoodPlatform.TrendyolYemek) : IFoodPlatformClient
    {
        public ProviderPlatform Platform => platform.ToProviderPlatform();
        public TimeSpan? MaxFetchWindow => null;
        public List<string> Calls { get; } = new();
        public Exception? Failure { get; set; }
        public ProviderOrderReference? RejectedOrder { get; private set; }
        public int? RejectReasonId { get; private set; }

        public Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(
            ProviderConnectionContext connection,
            OrderFetchWindow window,
            CancellationToken ct) =>
            Task.FromResult<IReadOnlyCollection<ExternalOrderDto>>([]);

        public Task AcceptOrderAsync(ProviderConnectionContext connection, string externalOrderId, int preparationMinutes, CancellationToken ct) =>
            Record("accept");

        public Task MarkInvoicedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) =>
            Record("invoiced");

        public Task MarkShippedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) =>
            Record("shipped");

        public Task MarkDeliveredAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) =>
            Record("delivered");

        public Task RejectOrderAsync(
            ProviderConnectionContext connection,
            ProviderOrderReference order,
            int? reasonId,
            CancellationToken ct)
        {
            RejectedOrder = order;
            RejectReasonId = reasonId;
            return Record("reject");
        }

        private Task Record(string name)
        {
            if (Failure is not null)
                throw Failure;

            Calls.Add(name);
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingReceiptJobs : IReceiptPrintJobService
    {
        public int CallCount { get; private set; }

        public Task<bool> TryCreateReceiptJobAsync(
            Guid tenantId,
            Guid orderId,
            int copyCount,
            string? tenantDisplayName,
            CancellationToken ct)
        {
            CallCount++;
            throw new InvalidOperationException("print pipeline unavailable");
        }

        public Task<bool> TryCreateFirstReceiptJobAsync(
            Guid tenantId,
            Guid orderId,
            int copyCount,
            string? tenantDisplayName,
            CancellationToken ct) =>
            TryCreateReceiptJobAsync(tenantId, orderId, copyCount, tenantDisplayName, ct);

        public Task<bool> TryCreateAutomaticFirstReceiptJobAsync(
            Guid tenantId,
            Guid orderId,
            int copyCount,
            string? tenantDisplayName,
            CancellationToken ct) =>
            TryCreateReceiptJobAsync(tenantId, orderId, copyCount, tenantDisplayName, ct);

        public Task<bool> TryCreateChangedReceiptJobAsync(Guid tenantId, Guid orderId, int copyCount, string? tenantDisplayName, CancellationToken ct) =>
            throw new InvalidOperationException("print queue unavailable");
    }

    private sealed class FixedReceiptTemplateSettings : IReceiptTemplateSettingsService
    {
        public Task<ReceiptTemplateSettings> GetAsync(
            Guid tenantId,
            string? tenantDisplayName,
            string? defaultReceiptLanguage,
            CancellationToken ct) =>
            Task.FromResult(ReceiptTemplateSettings.CreateDefaults(tenantDisplayName, defaultReceiptLanguage));

        public Task<ReceiptTemplateSettings> UpdateAsync(
            Guid tenantId,
            string? tenantDisplayName,
            UpdateReceiptTemplateSettingsCommand command,
            CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class CentralSqlite : IDisposable
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        public CentralDbContext Context { get; }

        public CentralSqlite()
        {
            _connection.Open();
            Context = new CentralDbContext(
                new DbContextOptionsBuilder<CentralDbContext>().UseSqlite(_connection).Options);
            Context.Database.EnsureCreated();
        }

        public void Dispose()
        {
            Context.Dispose();
            _connection.Dispose();
        }
    }

    private sealed class TenantSqlite : ITenantDbContextFactory, IDisposable
    {
        private readonly Dictionary<Guid, SqliteConnection> _connections = new();

        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct)
        {
            if (!_connections.TryGetValue(tenantId, out var connection))
            {
                connection = new SqliteConnection("Data Source=:memory:");
                connection.Open();
                _connections.Add(tenantId, connection);
                using var setup = new TestTenantDbContext(Options(connection));
                setup.Database.EnsureCreated();
            }

            return Task.FromResult<TenantDbContext>(new TestTenantDbContext(Options(connection)));
        }

        public void Dispose()
        {
            foreach (var connection in _connections.Values)
                connection.Dispose();
        }

        private static DbContextOptions<TenantDbContext> Options(SqliteConnection connection) =>
            new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(connection).Options;
    }

    private sealed class TestTenantDbContext : TenantDbContext
    {
        public TestTenantDbContext(DbContextOptions<TenantDbContext> options) : base(options)
        {
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            // Its key is no "Id" convention, and every new order takes a number from it (WAS-358).
            modelBuilder.ApplyConfiguration(new Wasla.Infrastructure.Persistence.Tenant.Configurations.OrderNumberCounterConfiguration());
            modelBuilder.ApplyConfiguration(new Wasla.Infrastructure.Persistence.Tenant.Configurations.OrderPreviousPackageConfiguration());
            modelBuilder.Entity<TenantOperationalSettings>(builder =>
            {
                builder.ToTable("TenantOperationalSettings");
                builder.HasKey(x => x.Id);
            });

            modelBuilder.Entity<PlatformConnection>(builder =>
            {
                builder.ToTable("PlatformConnections");
                builder.HasKey(x => x.Id);
            });

            modelBuilder.Entity<Order>(builder =>
            {
                builder.ToTable("Orders");
                builder.HasKey(x => x.Id);
                builder.HasIndex(x => x.IdempotencyKey).IsUnique();
                builder.Property(x => x.OrderedAt).HasComputedColumnSql(Wasla.Infrastructure.Persistence.Tenant.Configurations.OrderConfiguration.OrderedAtSql, stored: true);
                builder.HasMany(x => x.Items).WithOne(x => x.Order).HasForeignKey(x => x.OrderId);
            });

            modelBuilder.Entity<OrderItem>(builder =>
            {
                builder.ToTable("OrderItems");
                builder.HasKey(x => x.Id);
                builder.HasMany(x => x.Options).WithOne(x => x.OrderItem).HasForeignKey(x => x.OrderItemId);
            });

            modelBuilder.Entity<OrderItemOption>(builder =>
            {
                builder.ToTable("OrderItemOptions");
                builder.HasKey(x => x.Id);
            });

            modelBuilder.Entity<PrintJob>(builder =>
            {
                builder.ToTable("PrintJobs");
                builder.HasKey(x => x.Id);
                builder.HasOne(x => x.Order).WithMany().HasForeignKey(x => x.OrderId);
            });
        }
    }
}
