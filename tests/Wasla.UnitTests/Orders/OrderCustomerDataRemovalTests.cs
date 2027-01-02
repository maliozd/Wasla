using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;
using Wasla.Application.Printing;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.CustomerData;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Printing;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Realtime;
using Wasla.UnitTests.Setup;
using CentralTenant = Wasla.Domain.Entities.Central.Tenant;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-369: thirty days after an order ended, the personal data of the person who ordered is gone from the order, its items,
/// its stored receipts and the stored provider notices, and the order itself stays. SQLite with the production model; locks,
/// the index and the migration are tested on SQL Server in <see cref="OrderCustomerDataRemovalSqlServerTests"/>, a late
/// platform update in <see cref="OrderSyncUnchangedShortCircuitTests"/>.
/// </summary>
public sealed class OrderCustomerDataRemovalTests : IDisposable
{
    private const string Personal = "personal";

    /// <summary>Text and amounts of an order that are the restaurant's own record. Everything else must be removed.</summary>
    private static readonly string[] KeptOnTheOrder =
    [
        nameof(Order.ExternalOrderId), nameof(Order.ExternalOrderCode), nameof(Order.ShortOrderCode), nameof(Order.IdempotencyKey),
        nameof(Order.StoreId), nameof(Order.SupplierId), nameof(Order.PlatformStatus),
        nameof(Order.TotalAmount), nameof(Order.DeliveryFee), nameof(Order.ServiceFee), nameof(Order.VatAmount), nameof(Order.DiscountAmount),
        // Products and numbers of units that were taken out of the order (WAS-375).
        nameof(Order.ItemRemovalRequestJson), nameof(Order.RemovedItemsJson), nameof(Order.TotalBeforeItemsChanged)
    ];

    /// <summary>Ids, the product, the platform's own words for the reason and the order's number (WAS-379).</summary>
    private static readonly string[] KeptOnTheRefund =
    [
        nameof(OrderRefundRequest.ExternalRequestId), nameof(OrderRefundRequest.OrderNumber),
        nameof(OrderRefundItem.ExternalItemId), nameof(OrderRefundItem.ProductName), nameof(OrderRefundItem.ReasonText)
    ];

    /// <summary>A receipt has the delivery fee under this name or as <c>deliveryFee</c>, never both (WAS-355).</summary>
    private const string FeeOutsideTotal = "deliveryFeeOutsideTotal";

    /// <summary>Only on the receipt of an order that changed: when, and which products are gone (WAS-375).</summary>
    private const string Changed = "changed";

    /// <summary>What the note for the courier is called, not what it says (WAS-394).</summary>
    private const string DirectionsLabel = "deliveryAddressDirectionsLabel";

    private static readonly string[] KeptOnTheReceipt =
    [
        "tenantDisplayName", "platform", "platformDisplayName", "externalOrderId", "externalOrderCode", "shortOrderCode", "waslaOrderNumber",
        "receivedAtUtc", "preOrder", "fulfillmentMode", "subtotal", "deliveryFee", FeeOutsideTotal, "discountAmount", "vatAmount", "totalAmount", "paymentMethod", "template", "items", Changed
    ];

    private static readonly string[] KeptOnTheReceiptItem = ["productName", "quantity", "unitPrice", "lineTotal", "options"];

    private readonly OperationalModeTestDatabases _databases = new();
    private readonly OperationalModeTestClock _clock = new();
    private readonly SqliteConnection _centralConnection = new("Data Source=:memory:");
    private readonly Guid _tenantId;

    public OrderCustomerDataRemovalTests()
    {
        _centralConnection.Open();
        using (var central = Central())
            central.Database.EnsureCreated();
        _tenantId = AddTenant("first");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _databases.Dispose();
        _centralConnection.Dispose();
    }

    // ---- When -----------------------------------------------------------------------------------------------------

    /// <summary>29 days are too few and 31 are enough, in each of the three ways an order ends; the boundary is thirty.</summary>
    [Theory]
    [InlineData(OrderStatus.Delivered)]
    [InlineData(OrderStatus.Cancelled)]
    [InlineData(OrderStatus.Failed)]
    public async Task AnEndedOrder_LosesItsCustomerData_ThirtyDaysAfterItsEnd(OrderStatus status)
    {
        var young = await SeedAsync(status, _clock.UtcNow.AddDays(-29));
        var almost = await SeedAsync(status, _clock.UtcNow.AddDays(-30).AddSeconds(1));
        var due = await SeedAsync(status, _clock.UtcNow.AddDays(-30));
        var old = await SeedAsync(status, _clock.UtcNow.AddDays(-31));

        await RunAsync();

        Assert.All([young, almost], id => Assert.False(IsRemoved(id)));
        Assert.All([due, old], id => Assert.True(IsRemoved(id)));
    }

    /// <summary>An order that never ended keeps its data however old it is, and the count shows it apart.</summary>
    [Theory]
    [InlineData(OrderStatus.New)]
    [InlineData(OrderStatus.Preparing)]
    [InlineData(OrderStatus.ReadyForPickup)]
    [InlineData(OrderStatus.OnTheWay)]
    public async Task AnOpenOrder_IsNeverTouched_HoweverOldItIs(OrderStatus status)
    {
        var id = await SeedAsync(status, _clock.UtcNow.AddDays(-400));

        var due = Assert.Single(await Run().CountAsync(Ct)).Result!;
        await RunAsync();

        Assert.Equal((0, 0, 1), (due.Orders, due.Receipts, due.OpenOrders));
        Assert.False(IsRemoved(id));
    }

    /// <summary>
    /// The end counts, not the day the order was placed; an end nobody knows counts from the order's last change, which
    /// is never before it.
    /// </summary>
    [Fact]
    public async Task ThirtyDays_CountFromTheEnd_AndFromTheLastChange_WhenTheEndIsUnknown()
    {
        var placedLongAgo = await SeedAsync(OrderStatus.Delivered, _clock.UtcNow.AddDays(-10), placedAt: _clock.UtcNow.AddDays(-45));
        var unknownEnd = await SeedAsync(OrderStatus.Delivered, _clock.UtcNow.AddDays(-31), endKnown: false);
        var changedLater = await SeedAsync(OrderStatus.Delivered, _clock.UtcNow.AddDays(-5), placedAt: _clock.UtcNow.AddDays(-31), endKnown: false);

        await RunAsync();

        Assert.False(IsRemoved(placedLongAgo));
        Assert.True(IsRemoved(unknownEnd));
        Assert.False(IsRemoved(changedLater));
    }

    // ---- What -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Every text and every amount of an order is either on the kept list above or empty after the removal. A new column of
    /// the order fails here until someone decides which of the two it is.
    /// </summary>
    [Fact]
    public async Task EveryTextOfAnOrder_IsRemoved_UnlessItIsTheRestaurantsOwnRecord()
    {
        var id = await SeedAsync(OrderStatus.Delivered, _clock.UtcNow.AddDays(-31));
        var before = await ReadAsync(id);
        await RunAsync();
        var after = await ReadAsync(id);

        await using var db = await _databases.CreateAsync(_tenantId, Ct);
        var properties = db.Model.FindEntityType(typeof(Order))!.GetProperties().Where(p => p.PropertyInfo is not null).ToList();
        var contents = properties.Where(p => p.ClrType == typeof(string) || p.ClrType == typeof(decimal) || p.ClrType == typeof(decimal?) || p.ClrType == typeof(byte[])).ToList();
        foreach (var property in contents)
        {
            var (was, now) = (property.PropertyInfo!.GetValue(before), property.PropertyInfo.GetValue(after));
            Assert.False(was is null or "", $"The test order has no {property.Name}.");
            if (KeptOnTheOrder.Contains(property.Name))
                Assert.Equal(was, now);
            else
                Assert.True(now is null or "", $"Order.{property.Name} is still there: remove it in OrderCustomerDataRemover, or put it on the kept list.");
        }

        // Numbers, times, statuses and flags stay; only the mark is new. UpdatedAt and ChangeVersion are among them.
        foreach (var property in properties.Except(contents).Where(p => p.Name != nameof(Order.CustomerDataRemovedAt)))
            Assert.Equal(property.PropertyInfo!.GetValue(before), property.PropertyInfo.GetValue(after));
        Assert.Null(before.CustomerDataRemovedAt);
        Assert.Equal(_clock.UtcNow, after.CustomerDataRemovedAt);
    }

    /// <summary>The items stay with their options and amounts; only what the customer wrote on them goes.</summary>
    [Fact]
    public async Task TheItems_Stay_WithoutTheCustomersNotes()
    {
        var id = await SeedAsync(OrderStatus.Delivered, _clock.UtcNow.AddDays(-31));
        var before = await ReadAsync(id);

        await RunAsync();

        var after = await ReadAsync(id);
        Assert.Equal(before.Items.Select(ItemOf), after.Items.Select(ItemOf));
        Assert.Contains(before.Items, i => i.Notes is not null);
        Assert.All(after.Items, i => Assert.Null(i.Notes));

        static (Guid, string, int, decimal, decimal, OrderItemUnavailabilityHandling?, string) ItemOf(OrderItem i) =>
            (i.Id, i.ProductName, i.Quantity, i.UnitPrice, i.TotalPrice, i.UnavailabilityHandling, string.Join('|', i.Options.Select(o => $"{o.Name}:{o.Price}")));
    }

    /// <summary>
    /// Every receipt of the order, whatever became of it, keeps what is the restaurant's and loses the customer. A property
    /// the receipt builder adds later fails here until someone puts it on a list.
    /// </summary>
    [Fact]
    public async Task EveryReceiptOfTheOrder_LosesTheCustomer_AndKeepsTheRest()
    {
        var id = await SeedAsync(OrderStatus.Delivered, _clock.UtcNow.AddDays(-31));
        var before = await ReceiptsAsync(id);
        Assert.Equal(KeptOnTheReceipt.Append(DirectionsLabel).Concat(ReceiptPayloadCustomerData.OrderProperties).Order(), Declared("ReceiptPayloadSnapshot"));
        Assert.Equal(KeptOnTheReceiptItem.Concat(ReceiptPayloadCustomerData.ItemProperties).Order(), Declared("ReceiptItemSnapshot"));
        var kept = KeptOnTheReceipt.Append(DirectionsLabel).Where(n => n is not (FeeOutsideTotal or Changed)).ToArray();
        foreach (var receipt in before.Select(j => JsonDocument.Parse(j.PayloadJson).RootElement))
        {
            Assert.Equal(kept.Concat(ReceiptPayloadCustomerData.OrderProperties).Order(), receipt.EnumerateObject().Select(p => p.Name).Order());
            Assert.Equal(
                KeptOnTheReceiptItem.Concat(ReceiptPayloadCustomerData.ItemProperties).Order(),
                receipt.GetProperty("items").EnumerateArray().SelectMany(i => i.EnumerateObject()).Select(p => p.Name).Distinct().Order());
        }

        var removed = await RunAsync();

        Assert.Equal(Enum.GetValues<PrintJobStatus>().Length, removed.Receipts);
        var after = await ReceiptsAsync(id);
        foreach (var (was, now) in before.Zip(after))
        {
            Assert.DoesNotContain(Personal, now.PayloadJson, StringComparison.OrdinalIgnoreCase);
            Assert.Equal((was.Id, was.Status, was.StatusVersion, was.UpdatedAt), (now.Id, now.Status, now.StatusVersion, now.UpdatedAt));
            var (wasReceipt, nowReceipt) = (JsonDocument.Parse(was.PayloadJson).RootElement, JsonDocument.Parse(now.PayloadJson).RootElement);
            Assert.Equal(kept.Order(), nowReceipt.EnumerateObject().Select(p => p.Name).Order());
            foreach (var name in kept.Where(n => n != "items"))
                Assert.Equal(wasReceipt.GetProperty(name).GetRawText(), nowReceipt.GetProperty(name).GetRawText());
            Assert.Equal("Örnek Lahmacun", nowReceipt.GetProperty("items")[0].GetProperty("productName").GetString());
        }

        // Every property the builder can write, also one it leaves out of this receipt.
        static IEnumerable<string> Declared(string snapshot) =>
            typeof(ReceiptPayloadBuilder).GetNestedType(snapshot, System.Reflection.BindingFlags.NonPublic)!
                .GetProperties().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).Order();
    }

    [Theory]
    [InlineData("""{"totalAmount":10,"items":[{"productName":"Ayran"}]}""", null)]
    [InlineData("""{"CustomerName":"personal","TotalAmount":10}""", """{"TotalAmount":10}""")]
    [InlineData("""{"totalAmount":10,"items":null,"customerNote":"personal"}""", """{"totalAmount":10,"items":null}""")]
    [InlineData("""{"totalAmount":10,"deliveryFeeOutsideTotal":5,"customerPhone":"personal"}""", """{"totalAmount":10,"deliveryFeeOutsideTotal":5}""")]
    [InlineData("{}", null)]
    [InlineData("""{"customerName":"personal" """, "{}")]
    [InlineData("""{"customerName":"personal","customerName":"personal"}""", "{}")]
    [InlineData("""["personal"]""", "{}")]
    [InlineData("", "{}")]
    public void AnUnusualReceipt_NeverKeepsTheCustomer(string payload, string? expected) =>
        Assert.Equal(expected, ReceiptPayloadCustomerData.Remove(payload));

    /// <summary>What the customer said they would hand over in cash goes from a stored receipt, the way to pay stays (WAS-410).</summary>
    [Fact]
    public void TheCashTheCustomerHandsOver_IsRemovedFromTheReceipt()
    {
        var order = new Order
        {
            PaymentMethod = PaymentMethod.Cash, PaymentStatus = PaymentStatus.Pending, FulfillmentMode = OrderFulfillmentMode.RestaurantCourier,
            TotalAmount = 315m, CashGiven = 500m
        };
        var payment = ReceiptPaymentTexts.For(order, ReceiptLanguageCodes.Turkish);
        Assert.Contains("500,00", payment, StringComparison.Ordinal);

        var cleaned = ReceiptPayloadCustomerData.Remove(JsonSerializer.Serialize(new { paymentMethod = payment, totalAmount = 315m }));

        Assert.Equal("Kapıda nakit", JsonDocument.Parse(cleaned!).RootElement.GetProperty("paymentMethod").GetString());
        Assert.Null(ReceiptPayloadCustomerData.Remove(cleaned!));
    }

    /// <summary>A reprint is built from the order, so the paper of a cleaned order carries no customer either.</summary>
    [Fact]
    public async Task AReprintAfterTheRemoval_PrintsTheOrderWithoutTheCustomer()
    {
        var id = await SeedAsync(OrderStatus.Delivered, _clock.UtcNow.AddDays(-31));
        await RunAsync();
        await using (var db = await _databases.CreateAsync(_tenantId, Ct))
            await db.PrintJobs.Where(j => j.Status != PrintJobStatus.Printed).ExecuteDeleteAsync(Ct);
        var source = Assert.Single(await ReceiptsAsync(id));

        var reprint = await new PrintJobHistoryService(_databases, new DefaultReceiptTemplates(), NullTenantChangeNotifier.Instance, NullLogger<PrintJobHistoryService>.Instance)
            .CreateReprintAsync(_tenantId, source.Id, "Örnek Restoran", Ct);

        Assert.True(reprint.Success);
        var printed = (await ReceiptsAsync(id)).Single(j => j.Id == reprint.NewPrintJobId).PayloadJson;
        Assert.DoesNotContain(Personal, printed, StringComparison.OrdinalIgnoreCase);
        Assert.Null(ReceiptPayloadCustomerData.Remove(printed));
        Assert.Equal(126m, JsonDocument.Parse(printed).RootElement.GetProperty("totalAmount").GetDecimal());
    }

    /// <summary>
    /// A provider notice the Trendyol GO stage pilot left loses its body thirty days after it came, whether or not it belongs
    /// to an order and whatever its status says: nothing processes these rows any more (WAS-175).
    /// </summary>
    [Fact]
    public async Task ProviderNotices_LoseTheirBody_ThirtyDaysAfterTheyCame()
    {
        var old = _clock.UtcNow.AddDays(-31);
        var done = Enum.GetValues<ProviderWebhookEventStatus>();
        foreach (var status in done)
            await AddNoticeAsync(status, old, $"old-{status}");
        await AddNoticeAsync(ProviderWebhookEventStatus.Processed, _clock.UtcNow.AddDays(-29), "young");

        Assert.Equal(done.Length, Assert.Single(await Run().CountAsync(Ct)).Result!.Notices);
        Assert.Equal(done.Length, (await RunAsync()).Notices);
        Assert.Equal(0, (await RunAsync()).Notices);

        await using var db = await _databases.CreateAsync(_tenantId, Ct);
        var bodies = await db.ProviderWebhookEvents.AsNoTracking().ToDictionaryAsync(e => e.DedupKey, e => e.PayloadJson, Ct);
        Assert.Equal(7, bodies.Count);
        Assert.Equal(
            done.Select(s => $"old-{s}").Order(),
            bodies.Where(b => b.Value.Length == 0).Select(b => b.Key).Order());
    }

    /// <summary>
    /// The tables that hang on an order are the ones this removal knows. A new one fails here until someone decides whether
    /// it holds personal data: add its removal, then name it here. <see cref="OrderPreviousPackage"/> holds platform ids and
    /// a preparation time, nothing about the customer (WAS-375).
    /// </summary>
    [Fact]
    public async Task EveryTableOfAnOrder_IsKnownToTheRemoval()
    {
        await using var db = await _databases.CreateAsync(_tenantId, Ct);
        var tables = db.Model.GetEntityTypes()
            .Where(t => t.GetForeignKeys().Any(k => k.PrincipalEntityType.ClrType == typeof(Order) || k.PrincipalEntityType.ClrType == typeof(OrderItem))
                || t.FindProperty("OrderId") is not null)
            .Select(t => t.ClrType.Name);

        Assert.Equal(
            [nameof(Delivery), nameof(OrderItem), nameof(OrderItemOption), nameof(OrderPreviousPackage), nameof(OrderRefundRequest), nameof(PrintJob), nameof(ProviderWebhookEvent)],
            tables.Order());
    }

    /// <summary>
    /// WAS-379: a refund request holds what the customer wrote and the links of their photos. Both go with the order's data;
    /// the request, its products and its result stay. A new text column fails here until someone decides whose it is.
    /// </summary>
    [Fact]
    public async Task ARefundRequest_LosesTheCustomersWordsAndPhotos_AndKeepsTheRest()
    {
        var due = await SeedAsync(OrderStatus.Delivered, _clock.UtcNow.AddDays(-31));
        var young = await SeedAsync(OrderStatus.Delivered, _clock.UtcNow.AddDays(-5));
        // Read at the very moment its order was cleaned: the next run finds it.
        var late = await SeedAsync(OrderStatus.Delivered, _clock.UtcNow.AddDays(-60));
        await RunAsync();
        await using (var db = await _databases.CreateAsync(_tenantId, Ct))
        {
            await db.Orders.Where(o => o.Id == due).ExecuteUpdateAsync(s => s.SetProperty(o => o.CustomerDataRemovedAt, (DateTime?)null), Ct);
            foreach (var order in new[] { due, young, late })
                db.OrderRefundRequests.Add(FilledRefund(db, order));
            await db.SaveChangesAsync(Ct);
        }

        await RunAsync();

        await using var read = await _databases.CreateAsync(_tenantId, Ct);
        var refunds = await read.OrderRefundRequests.AsNoTracking().Include(r => r.Items).ToDictionaryAsync(r => r.OrderId!.Value, Ct);
        foreach (var order in new[] { due, late })
        {
            var item = Assert.Single(refunds[order].Items);
            Assert.Equal((null, null, false), (item.CustomerNote, item.CustomerPhotosJson, item.HasPhotosWithoutLink));
            Assert.DoesNotContain(Personal, System.Text.Json.JsonSerializer.Serialize(refunds[order]), StringComparison.Ordinal);
            Assert.Equal((OrderRefundItemState.Accepted, 43.6m, "kept ProductName", "kept ReasonText"), (item.State, item.Amount, item.ProductName, item.ReasonText));
        }

        Assert.Equal((Personal + " CustomerNote", Personal + " CustomerPhotosJson"), (refunds[young].Items[0].CustomerNote, refunds[young].Items[0].CustomerPhotosJson));
        Assert.True(refunds[young].Items[0].HasPhotosWithoutLink);

        static OrderRefundRequest FilledRefund(TenantDbContext db, Guid order)
        {
            var item = new OrderRefundItem { State = OrderRefundItemState.Accepted, Amount = 43.6m, HasPhotosWithoutLink = true };
            var request = new OrderRefundRequest { Platform = FoodPlatform.Yemeksepeti, OrderId = order, Items = [item] };
            foreach (var row in new object[] { request, item })
            {
                foreach (var text in db.Model.FindEntityType(row.GetType())!.GetProperties().Where(p => p.ClrType == typeof(string)))
                    text.PropertyInfo!.SetValue(row, (KeptOnTheRefund.Contains(text.Name) ? "kept " : Personal + " ") + text.Name);
            }

            request.ExternalRequestId += order;
            return request;
        }
    }

    /// <summary>
    /// The courier tables (WAS-373) hold nothing of the person who ordered, so the removal leaves them alone: ids, times,
    /// numbers and fixed choices, and the courier's own name and phone number as the only text. A new column fails here until someone
    /// decides whether it holds the customer's data; if it does, add its removal.
    /// </summary>
    [Fact]
    public async Task TheCourierTables_HoldNothingOfTheCustomer()
    {
        await using var db = await _databases.CreateAsync(_tenantId, Ct);

        Assert.Equal(["CreatedAt", "Id", "Name", "PhoneNumber", "RemovedAt", "UpdatedAt"], Columns(typeof(Courier)));
        Assert.Equal(["CourierId", "CreatedAt", "EndedAt", "Id", "StartedAt", "UpdatedAt"], Columns(typeof(DeliveryTrip)));
        Assert.Equal(
            [
                "AssignedAt", "Attempt", "CourierId", "CreatedAt", "DeliveredAt", "DepartedAt", "Id", "OrderId", "PlatformRefusedAt",
                "Recipient", "RefusalReason", "Status", "TripId", "UndeliveredAt", "UndeliveredReason", "UpdatedAt"
            ],
            Columns(typeof(Delivery)));
        Assert.Equal(["ActorId", "ActorKind", "DeliveryId", "Id", "Kind", "OccurredAt"], Columns(typeof(DeliveryEvent)));
        // WAS-428: the hash is over ids and fixed choices, and the packages are ids with their results.
        Assert.Equal(
            [
                "ContentHash", "CourierId", "CreatedAt", "DeliveryId", "DueAt", "FailingSince", "Id", "Kind", "OperationId", "Outcome", "Packages", "PressedAt",
                "Recipient", "State", "UndeliveredReason", "UndoUntil", "UpdatedAt"
            ],
            Columns(typeof(CourierOperation)));
        Assert.Equal(
            ["Courier.Name", "Courier.PhoneNumber", "CourierOperation.ContentHash", "CourierOperation.Packages"],
            new[] { typeof(Courier), typeof(CourierOperation), typeof(DeliveryTrip), typeof(Delivery), typeof(DeliveryEvent) }
                .SelectMany(t => db.Model.FindEntityType(t)!.GetProperties())
                .Where(p => p.ClrType == typeof(string) || p.ClrType == typeof(byte[]))
                .Select(p => $"{p.DeclaringType.ClrType.Name}.{p.Name}"));

        IEnumerable<string> Columns(Type table) => db.Model.FindEntityType(table)!.GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal);
    }

    // ---- How ------------------------------------------------------------------------------------------------------

    /// <summary>Counting changes nothing, a second run finds nothing, and the first removal's time stays.</summary>
    [Fact]
    public async Task ACount_ChangesNothing_AndASecondRunFindsNothing()
    {
        var id = await SeedAsync(OrderStatus.Delivered, _clock.UtcNow.AddDays(-31));

        Assert.Equal(new OrderCustomerDataDue(1, 5, 0, 0), Assert.Single(await Run().CountAsync(Ct)).Result);
        Assert.False(IsRemoved(id));

        Assert.Equal(new OrderCustomerDataRemoved(1, 5, 0, 0, Finished: true), await RunAsync());
        var first = await ReadAsync(id);

        _clock.Now = _clock.Now.AddDays(1);
        Assert.Equal(new OrderCustomerDataDue(0, 0, 0, 0), Assert.Single(await Run().CountAsync(Ct)).Result);
        Assert.Equal(new OrderCustomerDataRemoved(0, 0, 0, 0, Finished: true), await RunAsync());
        Assert.Equal(first.CustomerDataRemovedAt, (await ReadAsync(id)).CustomerDataRemovedAt);
    }

    /// <summary>More orders than one read takes are all done in one run.</summary>
    [Fact]
    public async Task MoreOrdersThanOneBatch_AreAllDone()
    {
        const int count = OrderCustomerDataRemover.ReadBatchSize + 3;
        for (var i = 0; i < count; i++)
            await SeedAsync(OrderStatus.Delivered, _clock.UtcNow.AddDays(-31).AddMinutes(-i), receipts: false);

        Assert.Equal(count, (await RunAsync()).Orders);
    }

    /// <summary>
    /// An order that fails stays whole, receipts included, the other orders go on, and the next run does it. Nothing of the
    /// customer reaches the log.
    /// </summary>
    [Fact]
    public async Task AnOrderThatFails_StaysWhole_AndTheNextRunDoesIt()
    {
        var failing = await SeedAsync(OrderStatus.Delivered, _clock.UtcNow.AddDays(-40));
        var other = await SeedAsync(OrderStatus.Delivered, _clock.UtcNow.AddDays(-35));
        var log = new RecordingLogger();
        _databases.FailWith = () => new InvalidOperationException($"{Personal} text in an exception");
        _databases.FailNextStatementContaining = "UPDATE \"OrderItems\"";

        var tenant = Assert.Single(await Run(log).RemoveAsync(TimeSpan.FromHours(1), Ct));

        Assert.Equal((1, 1), (tenant.Result!.Orders, tenant.Result.Failed));
        Assert.Equal("1 order(s) failed", tenant.Problem);
        Assert.False(IsRemoved(failing));
        Assert.Contains(await ReceiptsAsync(failing), j => j.PayloadJson.Contains(Personal, StringComparison.Ordinal));
        Assert.True(IsRemoved(other));
        Assert.Contains(log.Lines, l => l.Contains(failing.ToString(), StringComparison.Ordinal) && l.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, l => l.Contains(Personal, StringComparison.OrdinalIgnoreCase));

        Assert.Equal((1, 0), (await RunAsync()) is var next ? (next.Orders, next.Failed) : default);
        Assert.True(IsRemoved(failing));
    }

    /// <summary>When the run's time is over no new order is started, and the next night goes on where it stopped.</summary>
    [Fact]
    public async Task ARunOutOfTime_LeavesTheRestDue()
    {
        await SeedAsync(OrderStatus.Delivered, _clock.UtcNow.AddDays(-31));

        var stopped = await Run().RemoveAsync(TimeSpan.Zero, Ct);

        Assert.Empty(stopped);
        Assert.Equal(1, Assert.Single(await Run().CountAsync(Ct)).Result!.Orders);
        Assert.Equal(1, (await RunAsync()).Orders);
    }

    // ---- Which restaurants ------------------------------------------------------------------------------------------

    /// <summary>
    /// Every restaurant on Orders is cleaned, an inactive one too. One whose database cannot be opened is reported and does
    /// not stop the next one, and a restaurant of another product is left alone.
    /// </summary>
    [Fact]
    public async Task OneFailingRestaurant_DoesNotStopTheOthers_AndInactiveOnesAreIncluded()
    {
        var broken = AddTenant("broken");
        var inactive = AddTenant("inactive", isActive: false);
        var pos = AddTenant("pos", product: TenantProduct.Pos);
        var dueSince = _clock.UtcNow.AddDays(-31);
        await SeedAsync(OrderStatus.Delivered, dueSince);
        await SeedAsync(OrderStatus.Delivered, dueSince, tenantId: inactive);
        await SeedAsync(OrderStatus.Delivered, dueSince, tenantId: pos);

        var results = await Run(databases: new FailingFor(_databases, broken)).RemoveAsync(TimeSpan.FromHours(1), Ct);

        Assert.Equal(["broken", "first", "inactive"], results.Select(r => r.Slug));
        Assert.Equal([nameof(InvalidOperationException), null, null], results.Select(r => r.Problem));
        Assert.Equal([null, 1, 1], results.Select(r => r.Result?.Orders));
        Assert.Equal([true, true, false], results.Select(r => r.IsActive));
        await using var posDb = await _databases.CreateAsync(pos, Ct);
        Assert.Null(Assert.Single(await posDb.Orders.AsNoTracking().ToListAsync(Ct)).CustomerDataRemovedAt);
    }

    // ---- The switch and the night -------------------------------------------------------------------------------------

    /// <summary>Off is the default, and then the Worker's service ends without opening anything.</summary>
    [Fact]
    public async Task TheNightlyRemoval_IsOffByDefault()
    {
        Assert.False(new OrderCustomerDataOptions().Enabled);
        var id = await SeedAsync(OrderStatus.Delivered, _clock.UtcNow.AddDays(-31));
        var log = new RecordingLogger();
        using var worker = Worker(enabled: false, log, new ServiceCollection().BuildServiceProvider());

        await worker.StartAsync(Ct);
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Contains(log.Lines, l => l.Contains("OrderCustomerDataRemoval:Enabled", StringComparison.Ordinal));
        Assert.False(IsRemoved(id));
    }

    /// <summary>The Worker's own registration: one hosted service, on only when its key says so.</summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void TheSwitch_IsReadFromItsConfigurationKey(string? value, bool enabled)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(value is null ? [] : [new("OrderCustomerDataRemoval:Enabled", value)])
            .Build();
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(_clock)
            .AddOrderCustomerDataWorker(configuration)
            .BuildServiceProvider();

        Assert.Equal(enabled, services.GetRequiredService<IOptions<OrderCustomerDataOptions>>().Value.Enabled);
        Assert.IsType<OrderCustomerDataWorker>(Assert.Single(services.GetServices<IHostedService>()));
    }

    [Fact]
    public async Task TheNightlyRemoval_RemovesWhatIsDue_AndReportsCountsOnly()
    {
        var id = await SeedAsync(OrderStatus.Delivered, _clock.UtcNow.AddDays(-31));
        var log = new RecordingLogger();
        await using var services = new ServiceCollection().AddScoped(_ => Run(log)).BuildServiceProvider();
        using var worker = Worker(enabled: true, log, services);

        await worker.RunOnceAsync(Ct);

        Assert.True(IsRemoved(id));
        Assert.Contains(log.Lines, l => l.StartsWith("Information Order customer data removal finished. Tenants=1 Orders=1 Receipts=5", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, l => l.Contains(Personal, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>05:00 in Turkey is 02:00 UTC all year.</summary>
    [Theory]
    [InlineData("2026-12-27T01:59:59Z", "2026-12-27T02:00:00Z")]
    [InlineData("2026-12-27T02:00:00Z", "2026-12-28T02:00:00Z")]
    [InlineData("2026-12-27T21:30:00Z", "2026-12-28T02:00:00Z")]
    [InlineData("2026-07-31T23:00:00Z", "2026-08-01T02:00:00Z")]
    public void TheRemoval_RunsAtFiveInTheMorning(string now, string next) =>
        Assert.Equal(DateTimeOffset.Parse(next).UtcDateTime, OrderCustomerDataWorker.NextRunUtc(DateTimeOffset.Parse(now).UtcDateTime));

    // ---- Helpers ------------------------------------------------------------------------------------------------------

    private CentralDbContext Central() =>
        new(new DbContextOptionsBuilder<CentralDbContext>().UseSqlite(_centralConnection).Options);

    private OrderCustomerDataRun Run(ILogger<OrderCustomerDataRun>? log = null, ITenantDbContextFactory? databases = null) =>
        new(Central(), databases ?? _databases, _clock, log ?? NullLogger<OrderCustomerDataRun>.Instance) { Pause = TimeSpan.Zero };

    /// <summary>One run over the only restaurant, which must go through.</summary>
    private async Task<OrderCustomerDataRemoved> RunAsync()
    {
        var tenant = Assert.Single(await Run().RemoveAsync(TimeSpan.FromHours(1), Ct));
        Assert.Null(tenant.Problem);
        return tenant.Result!;
    }

    private OrderCustomerDataWorker Worker(bool enabled, RecordingLogger log, ServiceProvider services) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), Options.Create(new OrderCustomerDataOptions { Enabled = enabled }), _clock, log);

    private Guid AddTenant(string slug, bool isActive = true, TenantProduct product = TenantProduct.Orders)
    {
        using var central = Central();
        var tenant = new CentralTenant
        {
            Id = Guid.NewGuid(),
            Name = "Örnek " + slug,
            Slug = slug,
            PrimaryDomain = slug + ".app.wasla.local",
            DatabaseName = "Wasla_test_" + slug,
            EncryptedConnectionString = "unused",
            IsActive = isActive,
            Product = product
        };
        central.Tenants.Add(tenant);
        central.SaveChanges();
        return tenant.Id;
    }

    private bool IsRemoved(Guid orderId)
    {
        var order = ReadAsync(orderId).GetAwaiter().GetResult();
        Assert.Equal(order.CustomerDataRemovedAt is null, order.CustomerName.Length > 0);
        Assert.Equal(order.CustomerDataRemovedAt is null, order.RawPayloadJson.Length > 0);
        return order.CustomerDataRemovedAt is not null;
    }

    private async Task<Order> ReadAsync(Guid orderId)
    {
        await using var db = await _databases.CreateAsync(_tenantId, Ct);
        return await db.Orders.AsNoTracking().Include(o => o.Items.OrderBy(i => i.Sequence)).ThenInclude(i => i.Options.OrderBy(o => o.Sequence)).SingleAsync(o => o.Id == orderId, Ct);
    }

    private async Task<List<PrintJob>> ReceiptsAsync(Guid orderId)
    {
        await using var db = await _databases.CreateAsync(_tenantId, Ct);
        return await db.PrintJobs.AsNoTracking().Where(j => j.OrderId == orderId).OrderBy(j => j.Status).ToListAsync(Ct);
    }

    /// <summary>
    /// An order with every text and amount filled, two items, and one receipt in every status, built by the real builder.
    /// </summary>
    private async Task<Guid> SeedAsync(
        OrderStatus status,
        DateTime endedAt,
        DateTime? placedAt = null,
        bool endKnown = true,
        bool receipts = true,
        Guid? tenantId = null)
    {
        await using var db = await _databases.CreateAsync(tenantId ?? _tenantId, Ct);
        var id = Guid.NewGuid();
        var placed = placedAt ?? endedAt.AddHours(-1);
        var order = new Order
        {
            Id = id,
            Platform = FoodPlatform.Yemeksepeti,
            InternalStatus = status,
            FulfillmentMode = OrderFulfillmentMode.RestaurantCourier,
            IsPreOrder = true,
            ExpectedDeliveryAt = endedAt,
            WaslaOrderNumber = await db.Orders.CountAsync(Ct) + 1,
            WaslaOrderNumberSequence = 0,
            TotalAmount = 126m, // net prices: 114 + extra 2 + fees 6 - discount 10 + VAT 14, so the receipt has both rows
            DeliveryFee = 5m,
            ServiceFee = 1m,
            TotalBeforeItemsChanged = 200m,
            CashGiven = 200m,
            VatAmount = 14m,
            DiscountAmount = 10m,
            CustomerAddressLatitude = 41.015137m,
            CustomerAddressLongitude = 28.979530m,
            PaymentMethod = PaymentMethod.MealCard,
            MealCardBrand = MealCardBrand.Multinet,
            MealCardForm = MealCardForm.Card,
            CourierArrivalState = OrderCourierArrivalState.Waiting,
            CourierArrivalEarliestAt = placed.AddMinutes(20),
            CourierArrivalLatestAt = placed.AddMinutes(25),
            CourierWaitingNoticeAt = placed.AddMinutes(22),
            PaymentStatus = PaymentStatus.Paid,
            CreatedAtPlatform = placed,
            ReceivedAt = placed,
            AcceptedAt = placed,
            DeliveredAt = endKnown && status == OrderStatus.Delivered ? endedAt : null,
            CancelledAt = endKnown && status == OrderStatus.Cancelled ? endedAt : null,
            ChangeVersion = 4,
            CreatedAt = placed,
            // Failed has no time of its own.
            UpdatedAt = endKnown && status is OrderStatus.Delivered or OrderStatus.Cancelled ? endedAt.AddMinutes(5) : endedAt,
            Items =
            [
                new OrderItem
                {
                    ProductName = "Örnek Lahmacun", Quantity = 2, UnitPrice = 50m, TotalPrice = 100m, Notes = $"{Personal} item note", Sequence = 0,
                    UnavailabilityHandling = OrderItemUnavailabilityHandling.Remove,
                    Options = [new OrderItemOption { Name = "Acılı", Price = 2m }]
                },
                new OrderItem { ProductName = "Ayran", Quantity = 1, UnitPrice = 14m, TotalPrice = 14m, Sequence = 1 }
            ]
        };
        foreach (var text in db.Model.FindEntityType(typeof(Order))!.GetProperties().Where(p => p.ClrType == typeof(string) && p.PropertyInfo is not null))
        {
            var value = $"{(KeptOnTheOrder.Contains(text.Name) ? "kept" : Personal)} {id:N} {text.Name}";
            text.PropertyInfo!.SetValue(order, value[..Math.Min(value.Length, text.GetMaxLength() ?? int.MaxValue)]);
        }

        db.Orders.Add(order);
        if (receipts)
        {
            foreach (var jobStatus in Enum.GetValues<PrintJobStatus>())
            {
                db.PrintJobs.Add(new PrintJob
                {
                    OrderId = id,
                    Type = PrintJobType.Receipt,
                    Status = jobStatus,
                    PayloadJson = ReceiptPayloadBuilder.Build(order, "Örnek Restoran", ReceiptTemplateSettings.CreateDefaults("Örnek Restoran", null)),
                    StatusVersion = (long)jobStatus,
                    CreatedAt = placed,
                    UpdatedAt = placed
                });
            }
        }

        await db.SaveChangesAsync(Ct);
        return id;
    }

    private async Task AddNoticeAsync(ProviderWebhookEventStatus status, DateTime receivedAt, string key)
    {
        await using var db = await _databases.CreateAsync(_tenantId, Ct);
        db.ProviderWebhookEvents.Add(new ProviderWebhookEvent
        {
            Platform = FoodPlatform.TrendyolYemek,
            EventType = "created",
            ExternalOrderId = key,
            DedupKey = key,
            ReceivedAt = receivedAt,
            LastDeliveredAt = receivedAt,
            NextAttemptAt = receivedAt,
            Status = status,
            PayloadJson = $$"""{"customer":"{{Personal}}"}""",
            CreatedAt = receivedAt,
            UpdatedAt = receivedAt
        });
        await db.SaveChangesAsync(Ct);
    }

    private sealed class FailingFor(ITenantDbContextFactory databases, Guid tenant) : ITenantDbContextFactory
    {
        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct) =>
            tenantId == tenant ? throw new InvalidOperationException("The database cannot be opened.") : databases.CreateAsync(tenantId, ct);
    }

    private sealed class RecordingLogger : ILogger<OrderCustomerDataRun>, ILogger<OrderCustomerDataWorker>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add($"{logLevel} {formatter(state, exception)}{exception}");
    }
}
