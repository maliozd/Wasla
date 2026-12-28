using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Orders.Services;
using Wasla.Application.Abstractions.Platform;
using Wasla.Integrations.Platform;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.UnitTests.Platform;
using Wasla.Infrastructure.Platform;

namespace Wasla.UnitTests.Orders;

public sealed class OrderSyncUnchangedShortCircuitTests : IDisposable
{
    private const int RepeatCount = 5;

    private static readonly DateTime OrderedAt = new(2026, 9, 26, 8, 30, 0, DateTimeKind.Utc);

    private readonly WriteCommandCollector _writes = new();
    private readonly SqliteTenantFactory _db;
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly FakeClient _client = new();
    private readonly CountingAutoApprove _autoApprove = new();
    private readonly CountingReceipts _receipts = new();

    public OrderSyncUnchangedShortCircuitTests()
    {
        _db = new SqliteTenantFactory(_writes);
    }

    [Fact]
    public async Task StableOrder_RepeatedSync_DoesNotRewriteRows()
    {
        var sync = await CreateSyncAsync();
        var baseline = Sample(rawPayloadJson: "{\"poll\":0}");

        var first = await SyncAsync(sync, baseline);
        Assert.Equal(1, first.InsertedCount);
        Assert.Equal(0, first.UpdatedCount);
        Assert.Equal(0, first.UnchangedCount);

        var afterInsert = await ReadAsync(baseline.ExternalOrderId);
        Assert.Equal("{\"poll\":0}", afterInsert.RawPayloadJson);
        Assert.Single(afterInsert.ItemIds);
        Assert.Equal(2, afterInsert.OptionIds.Length);

        _writes.Clear();
        OrderSyncTenantResult? last = null;
        for (var i = 1; i < RepeatCount; i++)
        {
            var noisy = baseline with
            {
                Subtotal = 5_000m + i,
                RawPayloadJson = "{\"poll\":" + i + ",\"cursor\":\"page\"}",
                Items = baseline.Items
                    .Select(item => item with { ExternalItemId = "noise-" + i })
                    .ToArray()
            };

            last = await SyncAsync(sync, noisy);
            Assert.Equal(0, last.InsertedCount);
            Assert.Equal(0, last.UpdatedCount);
            Assert.Equal(0, last.SkippedCount);
            Assert.Equal(1, last.UnchangedCount);
            Assert.Equal(0, last.FailedConnections);
        }

        var afterRepeats = await ReadAsync(baseline.ExternalOrderId);
        Assert.Equal(afterInsert.Id, afterRepeats.Id);
        Assert.Equal(afterInsert.CreatedAt, afterRepeats.CreatedAt);
        Assert.Equal(afterInsert.UpdatedAt, afterRepeats.UpdatedAt);
        Assert.Equal(afterInsert.ItemIds, afterRepeats.ItemIds);
        Assert.Equal(afterInsert.OptionIds, afterRepeats.OptionIds);
        Assert.Equal(afterInsert.RawPayloadJson, afterRepeats.RawPayloadJson);
        Assert.Equal(OrderStatus.New, afterRepeats.InternalStatus);

        Assert.NotEmpty(_writes.Commands);
        Assert.Contains(_writes.Commands, sql => sql.Contains("SyncLogs", StringComparison.Ordinal));
        Assert.DoesNotContain(_writes.Commands, TouchesOrderTables);

        await using var db = await _db.CreateAsync(_tenantId, CancellationToken);
        var logs = await db.SyncLogs.ToListAsync(CancellationToken);
        Assert.Equal(RepeatCount, logs.Count);
        Assert.All(logs, log => Assert.Equal(SyncStatus.Success, log.Status));
        Assert.Equal(1, logs.Sum(log => log.OrdersInserted));
        Assert.Equal(0, logs.Sum(log => log.OrdersUpdated));
    }

    [Fact]
    public async Task NewOrder_IsInserted()
    {
        var sync = await CreateSyncAsync();
        var order = Sample(customerNote: "  Ring the bell  ");

        var result = await SyncAsync(sync, order);

        Assert.Equal(1, result.InsertedCount);
        Assert.Equal(0, result.UpdatedCount);
        Assert.Equal(0, result.UnchangedCount);

        var stored = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(OrderStatus.New, stored.InternalStatus);
        Assert.Equal("Created", stored.PlatformStatus);
        Assert.Equal("Ring the bell", stored.CustomerNote);
        Assert.Equal(120m, stored.TotalAmount);
        Assert.Single(stored.ItemIds);
        Assert.Equal(2, stored.OptionIds.Length);
    }

    [Fact]
    public async Task StatusChanged_UpdatesOrder()
    {
        var sync = await CreateSyncAsync();
        var created = Sample();
        await SyncAsync(sync, created);
        var before = await ReadAsync(created.ExternalOrderId);

        var result = await SyncAsync(sync, created with { ExternalStatus = "Picking" });

        Assert.Equal(1, result.UpdatedCount);
        Assert.Equal(0, result.UnchangedCount);
        var after = await ReadAsync(created.ExternalOrderId);
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.CreatedAt, after.CreatedAt);
        Assert.Equal(OrderStatus.Preparing, after.InternalStatus);
        Assert.Equal("Picking", after.PlatformStatus);
        Assert.NotNull(after.AcceptedAt);
        Assert.NotEqual(before.ItemIds, after.ItemIds);
    }

    [Fact]
    public async Task TotalChanged_UpdatesOrder()
    {
        var sync = await CreateSyncAsync();
        var order = Sample();
        await SyncAsync(sync, order);
        var before = await ReadAsync(order.ExternalOrderId);

        var result = await SyncAsync(sync, order with { Total = 150m });

        Assert.Equal(1, result.UpdatedCount);
        var after = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.CreatedAt, after.CreatedAt);
        Assert.Equal(150m, after.TotalAmount);
        Assert.NotEqual(before.ItemIds, after.ItemIds);
        Assert.NotEqual(before.UpdatedAt, after.UpdatedAt);
    }

    [Fact]
    public async Task CustomerNoteChanged_UpdatesOrder()
    {
        var sync = await CreateSyncAsync();
        var order = Sample(customerNote: "Ring the bell");
        await SyncAsync(sync, order);

        var result = await SyncAsync(sync, order with { CustomerNote = "  Leave at the door  " });

        Assert.Equal(1, result.UpdatedCount);
        var after = await ReadAsync(order.ExternalOrderId);
        Assert.Equal("Leave at the door", after.CustomerNote);
    }

    [Fact]
    public async Task EquivalentBlankAndPaddedNotes_DoNotRewrite()
    {
        var sync = await CreateSyncAsync();
        var blank = Sample(
            externalOrderId: "blank",
            customerNote: "   ",
            items: [Item("Soup", 1, 40m, 40m, "   ", "soup")]);
        var padded = Sample(
            externalOrderId: "padded",
            customerNote: "  Ring the bell  ",
            items: [Item("Soup", 1, 40m, 40m, "  spicy  ", "soup")]);

        var inserted = await SyncAsync(sync, blank, padded);
        Assert.Equal(2, inserted.InsertedCount);

        var blankBefore = await ReadAsync("blank");
        var paddedBefore = await ReadAsync("padded");
        Assert.Null(blankBefore.CustomerNote);
        Assert.Equal("   ", blankBefore.Items[0].Notes);
        Assert.Equal("Ring the bell", paddedBefore.CustomerNote);
        Assert.Equal("  spicy  ", paddedBefore.Items[0].Notes);

        var blankAgain = blank with
        {
            CustomerNote = "",
            Items = [blank.Items.Single() with { Notes = null, ExternalItemId = "soup-2" }]
        };
        var paddedAgain = padded with
        {
            CustomerNote = "\tRing the bell\t",
            Subtotal = 1m,
            RawPayloadJson = "{\"different\":true}",
            Items = [padded.Items.Single() with { Notes = "spicy", ExternalItemId = "soup-3" }]
        };

        var result = await SyncAsync(sync, blankAgain, paddedAgain);

        Assert.Equal(0, result.InsertedCount);
        Assert.Equal(0, result.UpdatedCount);
        Assert.Equal(2, result.UnchangedCount);

        var blankAfter = await ReadAsync("blank");
        var paddedAfter = await ReadAsync("padded");
        Assert.Equal(blankBefore.Id, blankAfter.Id);
        Assert.Equal(paddedBefore.Id, paddedAfter.Id);
        Assert.Equal(blankBefore.UpdatedAt, blankAfter.UpdatedAt);
        Assert.Equal(paddedBefore.UpdatedAt, paddedAfter.UpdatedAt);
        Assert.Equal(blankBefore.ItemIds, blankAfter.ItemIds);
        Assert.Equal(paddedBefore.ItemIds, paddedAfter.ItemIds);
        Assert.Equal(blankBefore.OptionIds, blankAfter.OptionIds);
        Assert.Null(blankAfter.CustomerNote);
        Assert.Equal("   ", blankAfter.Items[0].Notes);
        Assert.Equal("Ring the bell", paddedAfter.CustomerNote);
        Assert.Equal("  spicy  ", paddedAfter.Items[0].Notes);
        Assert.Equal(paddedBefore.RawPayloadJson, paddedAfter.RawPayloadJson);
    }

    /// <summary>
    /// WAS-330: the address directions and the call code are stored trimmed; a repeat whose values differ only by
    /// padding, blankness or the raw payload is unchanged and writes nothing.
    /// </summary>
    [Fact]
    public async Task DirectionsAndCallCode_AreStoredTrimmed_AndAnEquivalentRepeatDoesNotRewrite()
    {
        var sync = await CreateSyncAsync();
        var order = Sample() with { CustomerAddressDirections = "  Arka kapı, 3. kat  ", CustomerCallCode = " 12345678 " };

        Assert.Equal(1, (await SyncAsync(sync, order)).InsertedCount);
        var before = await ReadAsync(order.ExternalOrderId);
        var stored = await ReadAddressFieldsAsync(order.ExternalOrderId);
        Assert.Equal(("Arka kapı, 3. kat", "12345678", 1L), stored);

        _writes.Clear();
        var result = await SyncAsync(sync, order with
        {
            CustomerAddressDirections = "Arka kapı, 3. kat\t",
            CustomerCallCode = "12345678",
            RawPayloadJson = "{\"poll\":2}"
        });

        Assert.Equal(1, result.UnchangedCount);
        Assert.Equal(0, result.UpdatedCount);
        Assert.DoesNotContain(_writes.Commands, TouchesOrderTables);
        var after = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        Assert.Equal(before.RawPayloadJson, after.RawPayloadJson);
        Assert.Equal(stored, await ReadAddressFieldsAsync(order.ExternalOrderId));
    }

    /// <summary>
    /// WAS-330: an order stored without directions (as every order stored before them) gets them when the provider
    /// sends them, in place: the same row, Id and CreatedAt, one ChangeVersion step. A later payload without them clears
    /// them. Nothing is filled in without a provider change.
    /// </summary>
    [Fact]
    public async Task DirectionsAndCallCode_Changes_UpdateTheSameOrder()
    {
        var sync = await CreateSyncAsync();
        var order = Sample();
        await SyncAsync(sync, order);
        var before = await ReadAsync(order.ExternalOrderId);
        Assert.Equal((null, null, 1L), await ReadAddressFieldsAsync(order.ExternalOrderId));

        var unchanged = await SyncAsync(sync, order with { CustomerAddressDirections = "   ", CustomerCallCode = "" });
        Assert.Equal(1, unchanged.UnchangedCount);

        var withDirections = await SyncAsync(sync, order with { CustomerAddressDirections = "Zil bozuk", CustomerCallCode = "87654321" });
        Assert.Equal(1, withDirections.UpdatedCount);
        Assert.Equal(0, withDirections.InsertedCount);
        var after = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.CreatedAt, after.CreatedAt);
        Assert.Equal(("Zil bozuk", "87654321", 2L), await ReadAddressFieldsAsync(order.ExternalOrderId));

        var codeOnly = await SyncAsync(sync, order with { CustomerAddressDirections = "Zil bozuk", CustomerCallCode = "11112222" });
        Assert.Equal(1, codeOnly.UpdatedCount);
        Assert.Equal(("Zil bozuk", "11112222", 3L), await ReadAddressFieldsAsync(order.ExternalOrderId));

        var dropped = await SyncAsync(sync, order);
        Assert.Equal(1, dropped.UpdatedCount);
        Assert.Equal((null, null, 4L), await ReadAddressFieldsAsync(order.ExternalOrderId));
        Assert.Equal(before.Id, (await ReadAsync(order.ExternalOrderId)).Id);
    }

    /// <summary>WAS-330: values longer than their columns are cut on the way in, and the same long value again is no change.</summary>
    [Fact]
    public async Task LongDirectionsAndCallCode_AreCutToTheColumns()
    {
        var sync = await CreateSyncAsync();
        var order = Sample() with { CustomerAddressDirections = new string('d', 700), CustomerCallCode = new string('7', 40) };

        await SyncAsync(sync, order);
        Assert.Equal((new string('d', 500), new string('7', 32), 1L), await ReadAddressFieldsAsync(order.ExternalOrderId));

        Assert.Equal(1, (await SyncAsync(sync, order)).UnchangedCount);
    }

    [Fact]
    public async Task QuantityChanged_ReplacesItems()
    {
        var sync = await CreateSyncAsync();
        var order = Sample();
        await SyncAsync(sync, order);
        var before = await ReadAsync(order.ExternalOrderId);

        var changedItem = order.Items.Single() with { Quantity = 3, TotalPrice = 300m };
        var result = await SyncAsync(sync, order with { Items = [changedItem], Total = 320m });

        Assert.Equal(1, result.UpdatedCount);
        var after = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(3, after.Items[0].Quantity);
        Assert.NotEqual(before.ItemIds, after.ItemIds);
        Assert.NotEqual(before.OptionIds, after.OptionIds);
    }

    [Fact]
    public async Task ItemNoteChanged_ReplacesItems()
    {
        var sync = await CreateSyncAsync();
        var order = Sample();
        await SyncAsync(sync, order);
        var before = await ReadAsync(order.ExternalOrderId);

        var changedItem = order.Items.Single() with { Notes = "extra sauce" };
        var result = await SyncAsync(sync, order with { Items = [changedItem] });

        Assert.Equal(1, result.UpdatedCount);
        var after = await ReadAsync(order.ExternalOrderId);
        Assert.Equal("extra sauce", after.Items[0].Notes);
        Assert.NotEqual(before.ItemIds, after.ItemIds);
    }

    [Fact]
    public async Task ModifierChanged_ReplacesItems()
    {
        var sync = await CreateSyncAsync();
        var order = Sample();
        await SyncAsync(sync, order);
        var before = await ReadAsync(order.ExternalOrderId);

        var changedItem = order.Items.Single() with
        {
            Options = [new ExternalOrderItemOptionDto("Cheese", 9m), new ExternalOrderItemOptionDto("Spicy", 2m)]
        };
        var result = await SyncAsync(sync, order with { Items = [changedItem] });

        Assert.Equal(1, result.UpdatedCount);
        var after = await ReadAsync(order.ExternalOrderId);
        Assert.Contains(after.Items[0].Options, option => option.Name == "Cheese" && option.Price == 9m);
        Assert.NotEqual(before.ItemIds, after.ItemIds);
        Assert.NotEqual(before.OptionIds, after.OptionIds);
    }

    /// <summary>
    /// The provider's order is part of the order (WAS-44): the same lines (same ids) and modifiers listed in a different
    /// order are an update, stored with their new positions. Ids and payload noise alone still change nothing (see
    /// StableOrder_RepeatedSync_DoesNotRewriteRows). OrderItemSequenceTests covers every surface, the order's version and
    /// the change notification.
    /// </summary>
    [Fact]
    public async Task ReorderedItemsAndModifiers_AreAnUpdate()
    {
        var sync = await CreateSyncAsync();
        var cheese = new ExternalOrderItemOptionDto("Cheese", 5m);
        var bacon = new ExternalOrderItemOptionDto("Bacon", 7m);
        var ketchup = new ExternalOrderItemOptionDto("Ketchup", 2m);
        var burger = Item("Burger", 1, 80m, 80m, null, "burger", cheese, bacon);
        var fries = Item("Fries", 2, 20m, 40m, "extra salt", "fries", ketchup);
        var original = Sample(items: [burger, fries]);

        await SyncAsync(sync, original);
        var before = await ReadAsync(original.ExternalOrderId);

        // The same provider lines (same ids, quantities, prices and modifiers), listed in a different order.
        var reordered = original with
        {
            RawPayloadJson = "{\"reordered\":true}",
            Items = [fries, burger with { Options = [bacon, cheese] }]
        };

        var result = await SyncAsync(sync, reordered);

        Assert.Equal(0, result.UnchangedCount);
        Assert.Equal(1, result.UpdatedCount);
        var after = await ReadAsync(original.ExternalOrderId);
        Assert.NotEqual(before.ItemIds, after.ItemIds);
        Assert.Equal("{\"reordered\":true}", after.RawPayloadJson);
        Assert.Equal(2, after.Items.Length);
        Assert.Equal(3, after.OptionIds.Length);

        await using (var db = await _db.CreateAsync(_tenantId, CancellationToken))
        {
            var items = await db.OrderItems.Include(i => i.Options).OrderBy(i => i.Sequence).ToListAsync(CancellationToken);
            Assert.Equal(["Fries", "Burger"], items.Select(i => i.ProductName).ToArray());
            Assert.Equal([0, 1], items.Select(i => i.Sequence).ToArray());
            Assert.Equal(["Bacon", "Cheese"], items[1].Options.OrderBy(o => o.Sequence).Select(o => o.Name).ToArray());
        }

        // Stored as the provider lists it now, so the same list again is unchanged.
        Assert.Equal(1, (await SyncAsync(sync, reordered)).UnchangedCount);
    }

    [Fact]
    public async Task MoneyInsidePersistedCent_DoesNotRewrite_NextCentDoes()
    {
        var sync = await CreateSyncAsync();
        var order = Sample(total: 120.00m);
        await SyncAsync(sync, order);
        var before = await ReadAsync(order.ExternalOrderId);

        var withinCent = await SyncAsync(sync, order with { Total = 120.004m });
        Assert.Equal(1, withinCent.UnchangedCount);
        var still = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(before.UpdatedAt, still.UpdatedAt);
        Assert.Equal(before.ItemIds, still.ItemIds);
        Assert.Equal(120.00m, still.TotalAmount);

        var nextCent = await SyncAsync(sync, order with { Total = 120.005m });
        Assert.Equal(1, nextCent.UpdatedCount);
        var after = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(120.005m, after.TotalAmount);
        Assert.NotEqual(before.ItemIds, after.ItemIds);
    }

    [Fact]
    public async Task SynchronizedScalarFields_UpdateWhenChanged()
    {
        var sync = await CreateSyncAsync();
        var order = Sample();
        await SyncAsync(sync, order);
        var id = (await ReadAsync(order.ExternalOrderId)).Id;

        await AssertUpdatedAsync(sync, order with { DeliveryFee = 18m }, stored => Assert.Equal(18m, stored.DeliveryFee));
        await AssertUpdatedAsync(sync, order with { DeliveryFee = 18m, ServiceFee = 6m }, stored => Assert.Equal(6m, stored.ServiceFee));
        await AssertUpdatedAsync(
            sync,
            order with { DeliveryFee = 18m, ServiceFee = 6m, PaymentMethod = ProviderPaymentMethod.Cash },
            stored => Assert.Equal(PaymentMethod.Cash, stored.PaymentMethod));
        await AssertUpdatedAsync(
            sync,
            order with { DeliveryFee = 18m, ServiceFee = 6m, PaymentMethod = ProviderPaymentMethod.Cash, PaymentStatus = ProviderPaymentStatus.Pending },
            stored => Assert.Equal(PaymentStatus.Pending, stored.PaymentStatus));
        var later = OrderedAt.AddMinutes(5);
        await AssertUpdatedAsync(
            sync,
            order with { DeliveryFee = 18m, ServiceFee = 6m, PaymentMethod = ProviderPaymentMethod.Cash, PaymentStatus = ProviderPaymentStatus.Pending, OrderedAtUtc = later },
            stored => Assert.Equal(later, stored.CreatedAtPlatform));
        await AssertUpdatedAsync(
            sync,
            order with
            {
                DeliveryFee = 18m,
                ServiceFee = 6m,
                PaymentMethod = ProviderPaymentMethod.Cash,
                PaymentStatus = ProviderPaymentStatus.Pending,
                OrderedAtUtc = later,
                CustomerName = "Mehmet Demir"
            },
            stored => Assert.Equal("Mehmet Demir", stored.CustomerName));
        await AssertUpdatedAsync(
            sync,
            order with
            {
                DeliveryFee = 18m,
                ServiceFee = 6m,
                PaymentMethod = ProviderPaymentMethod.Cash,
                PaymentStatus = ProviderPaymentStatus.Pending,
                OrderedAtUtc = later,
                CustomerName = "Mehmet Demir",
                CustomerPhone = "5550000000"
            },
            stored => Assert.Equal("5550000000", stored.CustomerPhone));
        await AssertUpdatedAsync(
            sync,
            order with
            {
                DeliveryFee = 18m,
                ServiceFee = 6m,
                PaymentMethod = ProviderPaymentMethod.Cash,
                PaymentStatus = ProviderPaymentStatus.Pending,
                OrderedAtUtc = later,
                CustomerName = "Mehmet Demir",
                CustomerPhone = "5550000000",
                CustomerAddress = "Bagdat Cad. No:2"
            },
            stored => Assert.Equal("Bagdat Cad. No:2", stored.CustomerAddress));
        await AssertUpdatedAsync(
            sync,
            order with
            {
                DeliveryFee = 18m,
                ServiceFee = 6m,
                PaymentMethod = ProviderPaymentMethod.Cash,
                PaymentStatus = ProviderPaymentStatus.Pending,
                OrderedAtUtc = later,
                CustomerName = "Mehmet Demir",
                CustomerPhone = "5550000000",
                CustomerAddress = "Bagdat Cad. No:2",
                ExternalOrderCode = "TY-CHANGED"
            },
            stored =>
            {
                Assert.Equal("TY-CHANGED", stored.ExternalOrderCode);
                Assert.Equal(id, stored.Id);
            });
    }

    [Fact]
    public async Task UnchangedProviderPayload_KeepsOperatorStatusAndRows()
    {
        var sync = await CreateSyncAsync();
        var order = Sample();
        await SyncAsync(sync, order);
        await SetStatusAsync(order.ExternalOrderId, OrderStatus.Preparing);
        var before = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(OrderStatus.Preparing, before.InternalStatus);

        var result = await SyncAsync(sync, order);

        Assert.Equal(1, result.UnchangedCount);
        Assert.Equal(0, result.UpdatedCount);
        var after = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(OrderStatus.Preparing, after.InternalStatus);
        Assert.Equal("Created", after.PlatformStatus);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        Assert.Equal(before.ItemIds, after.ItemIds);
        Assert.Equal(before.OptionIds, after.OptionIds);
    }

    [Fact]
    public async Task ProviderStatusTextChange_DoesNotRegressOperatorStatus()
    {
        var sync = await CreateSyncAsync();
        var order = Sample();
        await SyncAsync(sync, order);
        await SetStatusAsync(order.ExternalOrderId, OrderStatus.Preparing);

        var result = await SyncAsync(sync, order with { ExternalStatus = "Yeni" });

        Assert.Equal(1, result.UpdatedCount);
        var after = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(OrderStatus.Preparing, after.InternalStatus);
        Assert.Equal("Yeni", after.PlatformStatus);
    }

    [Fact]
    public async Task ProviderCancellation_OverridesInProgressStatus()
    {
        var sync = await CreateSyncAsync();
        var order = Sample();
        await SyncAsync(sync, order);
        await SetStatusAsync(order.ExternalOrderId, OrderStatus.Preparing);

        var result = await SyncAsync(sync, order with { ExternalStatus = "Cancelled" });

        Assert.Equal(1, result.UpdatedCount);
        var after = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(OrderStatus.Cancelled, after.InternalStatus);
        Assert.Equal("Cancelled", after.PlatformStatus);
        Assert.NotNull(after.CancelledAt);
    }

    [Fact]
    public async Task DeliveredOrder_IgnoresProviderCancellation()
    {
        var sync = await CreateSyncAsync();
        // A first sync looks back an hour, which dates no milestone; after it, polling is live.
        await SyncAsync(sync);
        var delivered = Sample(externalStatus: "Delivered");
        await SyncAsync(sync, delivered);
        var before = await ReadAsync(delivered.ExternalOrderId);
        Assert.Equal(OrderStatus.Delivered, before.InternalStatus);
        Assert.NotNull(before.DeliveredAt);

        var result = await SyncAsync(sync, delivered with { ExternalStatus = "Cancelled" });

        Assert.Equal(1, result.UpdatedCount);
        Assert.Equal(0, result.UnchangedCount);
        var after = await ReadAsync(delivered.ExternalOrderId);
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(OrderStatus.Delivered, after.InternalStatus);
        Assert.Equal("Cancelled", after.PlatformStatus);
        Assert.Equal(before.DeliveredAt, after.DeliveredAt);
        Assert.Null(after.CancelledAt);
    }

    /// <summary>
    /// A client that ignores the fetch window (this fake, like Yemeksepeti and the mocks): milestones still follow the
    /// window planned from the checkpoint, so only live polling dates them.
    /// </summary>
    [Fact]
    public async Task WindowlessClient_DatesMilestonesOnlyWhilePollingIsLive()
    {
        var sync = await CreateSyncAsync();

        // The first sync looks back an hour.
        var first = Sample(externalOrderId: "ext-first", externalStatus: "Delivered");
        await SyncAsync(sync, first);
        Assert.Null((await ReadAsync("ext-first")).DeliveredAt);

        // Live polling: the window starts five minutes before the checkpoint.
        var live = Sample(externalOrderId: "ext-live", externalStatus: "Cancelled");
        await SyncAsync(sync, first, live);
        Assert.NotNull((await ReadAsync("ext-live")).CancelledAt);
        Assert.Null((await ReadAsync("ext-first")).DeliveredAt);

        // Twenty minutes without a successful sync: the next window is too long to date what it finds.
        await MoveCheckpointAsync(TimeSpan.FromMinutes(-20));
        var afterGap = Sample(externalOrderId: "ext-gap", externalStatus: "Delivered");
        await SyncAsync(sync, first, live, afterGap);
        Assert.Null((await ReadAsync("ext-gap")).DeliveredAt);
    }

    [Fact]
    public async Task CancelledOrder_IsNotReopenedByProviderRefresh()
    {
        var sync = await CreateSyncAsync();
        await SyncAsync(sync);
        var cancelled = Sample(externalStatus: "Cancelled");
        await SyncAsync(sync, cancelled);

        var result = await SyncAsync(sync, cancelled with { ExternalStatus = "Created" });

        Assert.Equal(1, result.UpdatedCount);
        var after = await ReadAsync(cancelled.ExternalOrderId);
        Assert.Equal(OrderStatus.Cancelled, after.InternalStatus);
        Assert.Equal("Created", after.PlatformStatus);
        Assert.NotNull(after.CancelledAt);
    }

    [Fact]
    public async Task CourierSteps_ComeFromTheProvider_NotFromRestaurantCommands()
    {
        var sync = await CreateSyncAsync();
        var order = Sample(externalStatus: "Invoiced");
        await SyncAsync(sync, order);
        var ready = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(OrderStatus.ReadyForPickup, ready.InternalStatus);
        var actions = new OrderActionService(_db, [_client], new PassthroughSecrets(), NullTenantChangeNotifier.Instance, NullLogger<OrderActionService>.Instance);

        // Pickup: refused before any provider call or status change; provider sync applies it.
        var manualPickup = await actions.MarkOnTheWayAsync(_tenantId, ready.Id, CancellationToken);
        Assert.False(manualPickup.Succeeded);
        Assert.Equal(OrderDeliveryPolicy.UserPickupNotAllowedKey, manualPickup.MessageKey);
        Assert.Equal(0, _client.MarkShippedCalls);
        Assert.Equal(OrderStatus.ReadyForPickup, (await ReadAsync(order.ExternalOrderId)).InternalStatus);

        Assert.Equal(1, (await SyncAsync(sync, order with { ExternalStatus = "Shipped" })).UpdatedCount);
        var onTheWay = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(OrderStatus.OnTheWay, onTheWay.InternalStatus);

        // Delivery: same rule.
        var manualDelivery = await actions.MarkDeliveredAsync(_tenantId, onTheWay.Id, CancellationToken);
        Assert.False(manualDelivery.Succeeded);
        Assert.Equal(OrderDeliveryPolicy.UserDeliveryNotAllowedKey, manualDelivery.MessageKey);
        Assert.Equal(0, _client.MarkDeliveredCalls);
        var refused = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(OrderStatus.OnTheWay, refused.InternalStatus);
        Assert.Null(refused.DeliveredAt);

        Assert.Equal(1, (await SyncAsync(sync, order with { ExternalStatus = "Delivered" })).UpdatedCount);
        var delivered = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(ready.Id, delivered.Id);
        Assert.Equal(OrderStatus.Delivered, delivered.InternalStatus);
        Assert.NotNull(delivered.DeliveredAt);
    }

    /// <summary>
    /// WAS-318: the mode is stored when the order is first stored, and an observation that does not state it (a webhook
    /// reconciliation, a provider that omits it) keeps it: a known mode never becomes unknown, and its absence alone is
    /// not a change. A stated mode is compared like any synchronized field.
    /// </summary>
    [Fact]
    public async Task FulfillmentMode_IsStoredOnCreate_AndNeverReplacedByAnUnknownMode()
    {
        var sync = await CreateSyncAsync();
        var pickup = Sample() with { FulfillmentMode = ProviderFulfillmentMode.CustomerPickup };
        Assert.Equal(1, (await SyncAsync(sync, pickup)).InsertedCount);
        var stored = await ReadAsync(pickup.ExternalOrderId);
        Assert.Equal(OrderFulfillmentMode.CustomerPickup, await ReadFulfillmentModeAsync(pickup.ExternalOrderId));

        var silent = await SyncAsync(sync, pickup with { FulfillmentMode = null });
        Assert.Equal(1, silent.UnchangedCount);
        Assert.Equal(stored.UpdatedAt, (await ReadAsync(pickup.ExternalOrderId)).UpdatedAt);
        Assert.Equal(OrderFulfillmentMode.CustomerPickup, await ReadFulfillmentModeAsync(pickup.ExternalOrderId));

        var silentWithStatus = await SyncAsync(sync, pickup with { FulfillmentMode = null, ExternalStatus = "Picking" });
        Assert.Equal(1, silentWithStatus.UpdatedCount);
        Assert.Equal(OrderStatus.Preparing, (await ReadAsync(pickup.ExternalOrderId)).InternalStatus);
        Assert.Equal(OrderFulfillmentMode.CustomerPickup, await ReadFulfillmentModeAsync(pickup.ExternalOrderId));

        var restated = await SyncAsync(sync, pickup with { ExternalStatus = "Picking", FulfillmentMode = ProviderFulfillmentMode.RestaurantCourier });
        Assert.Equal(1, restated.UpdatedCount);
        var after = await ReadAsync(pickup.ExternalOrderId);
        Assert.Equal(stored.Id, after.Id);
        Assert.Equal(stored.CreatedAt, after.CreatedAt);
        Assert.Equal(OrderFulfillmentMode.RestaurantCourier, await ReadFulfillmentModeAsync(pickup.ExternalOrderId));
    }

    /// <summary>
    /// WAS-318: an order stored without a mode (every order before the column existed) gets it from the next observation
    /// that states it: one update, in place, like a provider time a later poll first sends.
    /// </summary>
    [Fact]
    public async Task AnOrderStoredWithoutAMode_GetsItFromTheNextObservationThatStatesIt()
    {
        var sync = await CreateSyncAsync();
        var order = Sample();
        await SyncAsync(sync, order);
        var before = await ReadAsync(order.ExternalOrderId);
        Assert.Null(await ReadFulfillmentModeAsync(order.ExternalOrderId));
        Assert.Equal(1, (await SyncAsync(sync, order)).UnchangedCount);

        var result = await SyncAsync(sync, order with { FulfillmentMode = ProviderFulfillmentMode.PlatformCourier });

        Assert.Equal(1, result.UpdatedCount);
        var after = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.CreatedAt, after.CreatedAt);
        Assert.Equal(OrderFulfillmentMode.PlatformCourier, await ReadFulfillmentModeAsync(order.ExternalOrderId));
        Assert.Equal(1, (await SyncAsync(sync, order with { FulfillmentMode = ProviderFulfillmentMode.PlatformCourier })).UnchangedCount);
    }

    /// <summary>
    /// WAS-353: an order stored before the short code was recorded gets it from the first poll that states it: one update
    /// in place (one new version, so one live refresh), with no approval and no receipt, whatever step the order is at.
    /// The next polls write nothing.
    /// </summary>
    [Theory]
    [InlineData(OrderStatus.New)]
    [InlineData(OrderStatus.Preparing)]
    [InlineData(OrderStatus.Delivered)]
    public async Task AnOrderStoredWithoutAShortCode_IsUpdatedOnce_WithoutApprovalOrReceipt(OrderStatus status)
    {
        var sync = await CreateSyncAsync();
        var order = Sample();
        await SyncAsync(sync, order);
        await SetStatusAsync(order.ExternalOrderId, status);
        var before = await ReadAsync(order.ExternalOrderId);
        var (noCode, versionBefore) = await ReadShortCodeAsync(order.ExternalOrderId);
        Assert.Null(noCode);
        var approvals = _autoApprove.Calls;

        var coded = order with { ShortOrderCode = "047" };
        Assert.Equal(1, (await SyncAsync(sync, coded)).UpdatedCount);

        var after = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(("047", versionBefore + 1), await ReadShortCodeAsync(order.ExternalOrderId));
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.CreatedAt, after.CreatedAt);
        Assert.Equal(status, after.InternalStatus);
        Assert.Equal(before.ExternalOrderCode, after.ExternalOrderCode);
        Assert.Equal(approvals, _autoApprove.Calls);
        Assert.Equal(0, _receipts.Calls);

        for (var i = 0; i < 3; i++)
            Assert.Equal(1, (await SyncAsync(sync, coded)).UnchangedCount);
        Assert.Equal(("047", versionBefore + 1), await ReadShortCodeAsync(order.ExternalOrderId));
    }

    /// <summary>
    /// WAS-353: a poll without the code keeps the stored one and is no change; another code is one. Two orders with the
    /// same code stay two orders, because the code never identifies one.
    /// </summary>
    [Fact]
    public async Task ShortCode_IsStoredOnCreate_KeptWhenMissing_AndNeverAnIdentity()
    {
        var sync = await CreateSyncAsync();
        var first = Sample("ext-a") with { ShortOrderCode = "1E1" };
        var second = Sample("ext-b") with { ShortOrderCode = "1E1" };
        Assert.Equal(2, (await SyncAsync(sync, first, second)).InsertedCount);
        Assert.Equal("1E1", (await ReadShortCodeAsync("ext-a")).Code);
        Assert.Equal("1E1", (await ReadShortCodeAsync("ext-b")).Code);

        Assert.Equal(1, (await SyncAsync(sync, first with { ShortOrderCode = null })).UnchangedCount);
        Assert.Equal(1, (await SyncAsync(sync, first with { ShortOrderCode = null, ExternalStatus = "Picking" })).UpdatedCount);
        Assert.Equal("1E1", (await ReadShortCodeAsync("ext-a")).Code);

        Assert.Equal(1, (await SyncAsync(sync, first with { ShortOrderCode = "4D5AC", ExternalStatus = "Picking" })).UpdatedCount);
        Assert.Equal("4D5AC", (await ReadShortCodeAsync("ext-a")).Code);
        Assert.Equal("1E1", (await ReadShortCodeAsync("ext-b")).Code);
    }

    /// <summary>
    /// WAS-315: a Trendyol GO pickup ("Gel Al") is completed by the restaurant straight from Ready with the existing
    /// <c>manual-delivered</c> call, without OnTheWay (the stage check of 2026-12-19). The courier handover is still
    /// refused, and a second completion finds the order Delivered and calls nothing.
    /// </summary>
    [Fact]
    public async Task ATrendyolGoPickup_IsCompletedFromReady_WithOneManualDeliveredCall()
    {
        var sync = await CreateSyncAsync();
        var order = Sample(externalStatus: "Invoiced") with { FulfillmentMode = ProviderFulfillmentMode.CustomerPickup };
        await SyncAsync(sync, order);
        var ready = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(OrderStatus.ReadyForPickup, ready.InternalStatus);
        var actions = new OrderActionService(_db, [_client], new PassthroughSecrets(), NullTenantChangeNotifier.Instance, NullLogger<OrderActionService>.Instance);

        var handedOver = await actions.MarkOnTheWayAsync(_tenantId, ready.Id, CancellationToken);
        var completed = await actions.MarkDeliveredAsync(_tenantId, ready.Id, CancellationToken);
        var again = await actions.MarkDeliveredAsync(_tenantId, ready.Id, CancellationToken);

        Assert.Equal(OrderDeliveryPolicy.UserPickupNotAllowedKey, handedOver.MessageKey);
        Assert.True(completed.Succeeded, completed.MessageKey);
        Assert.Equal("Orders.InvalidStatusForAction", again.MessageKey);
        Assert.Equal(1, _client.MarkDeliveredCalls);
        Assert.Equal(0, _client.MarkShippedCalls);
        var after = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(OrderStatus.Delivered, after.InternalStatus);
        Assert.NotNull(after.DeliveredAt);
    }

    /// <summary>
    /// WAS-315: a <c>manual-delivered</c> call whose answer is lost is never made again; the next poll that reports the
    /// package Delivered settles the order.
    /// </summary>
    [Fact]
    public async Task ATrendyolGoPickupCompletionWithALostAnswer_IsNeverSentAgain_AndPollingSettlesIt()
    {
        var sync = await CreateSyncAsync();
        var order = Sample(externalStatus: "Invoiced") with { FulfillmentMode = ProviderFulfillmentMode.CustomerPickup };
        await SyncAsync(sync, order);
        var ready = await ReadAsync(order.ExternalOrderId);
        var actions = new OrderActionService(_db, [_client], new PassthroughSecrets(), NullTenantChangeNotifier.Instance, NullLogger<OrderActionService>.Instance);
        _client.DeliveredFailure = new HttpRequestException("Synthetic timeout after the request was sent.");

        var first = await actions.MarkDeliveredAsync(_tenantId, ready.Id, CancellationToken);
        _client.DeliveredFailure = null;
        var retry = await actions.MarkDeliveredAsync(_tenantId, ready.Id, CancellationToken);

        Assert.Equal("Orders.ProviderStepUnconfirmed", first.MessageKey);
        Assert.Equal("Orders.ProviderStepUnconfirmed", retry.MessageKey);
        Assert.Equal(1, _client.MarkDeliveredCalls);
        Assert.Equal(OrderStatus.ReadyForPickup, (await ReadAsync(order.ExternalOrderId)).InternalStatus);

        Assert.Equal(1, (await SyncAsync(sync, order with { ExternalStatus = "Delivered" })).UpdatedCount);
        Assert.Equal(OrderStatus.Delivered, (await ReadAsync(order.ExternalOrderId)).InternalStatus);
        Assert.Equal(1, _client.MarkDeliveredCalls);
    }

    /// <summary>
    /// A Trendyol GO order its own courier carries (Model 1, or an unknown mode) has neither restaurant step, at Ready or
    /// on the way.
    /// </summary>
    [Theory]
    [InlineData(ProviderFulfillmentMode.PlatformCourier)]
    [InlineData(null)]
    public async Task ATrendyolGoCouriersOrder_HasNoRestaurantStep(ProviderFulfillmentMode? mode)
    {
        var sync = await CreateSyncAsync();
        var order = Sample(externalStatus: "Invoiced") with { FulfillmentMode = mode };
        await SyncAsync(sync, order);
        var ready = await ReadAsync(order.ExternalOrderId);
        var actions = new OrderActionService(_db, [_client], new PassthroughSecrets(), NullTenantChangeNotifier.Instance, NullLogger<OrderActionService>.Instance);

        var left = await actions.MarkOnTheWayAsync(_tenantId, ready.Id, CancellationToken);
        var completedFromReady = await actions.MarkDeliveredAsync(_tenantId, ready.Id, CancellationToken);
        await SetStatusAsync(order.ExternalOrderId, OrderStatus.OnTheWay);
        var completedOnTheWay = await actions.MarkDeliveredAsync(_tenantId, ready.Id, CancellationToken);

        Assert.Equal(OrderDeliveryPolicy.UserPickupNotAllowedKey, left.MessageKey);
        Assert.Equal("Orders.InvalidStatusForAction", completedFromReady.MessageKey);
        Assert.Equal(OrderDeliveryPolicy.UserDeliveryNotAllowedKey, completedOnTheWay.MessageKey);
        Assert.Equal(0, _client.MarkShippedCalls);
        Assert.Equal(0, _client.MarkDeliveredCalls);
        Assert.Equal(OrderStatus.OnTheWay, (await ReadAsync(order.ExternalOrderId)).InternalStatus);
    }

    /// <summary>
    /// WAS-319: the restaurant's own courier (Model 2) gives the restaurant both steps, each with one call to Trendyol GO
    /// (<c>manual-shipped</c>, then <c>manual-delivered</c>). A repeated step calls nothing, polls that report the same
    /// steps change no status, and a later Cancelled does not undo a delivery Trendyol GO was told about.
    /// </summary>
    [Fact]
    public async Task ATrendyolGoOwnCourierOrder_HasBothSteps_EachReportedOnce()
    {
        var sync = await CreateSyncAsync();
        var order = Sample(externalStatus: "Invoiced") with { FulfillmentMode = ProviderFulfillmentMode.RestaurantCourier };
        await SyncAsync(sync, order);
        var ready = await ReadAsync(order.ExternalOrderId);
        var actions = new OrderActionService(_db, [_client], new PassthroughSecrets(), NullTenantChangeNotifier.Instance, NullLogger<OrderActionService>.Instance);

        var tooEarly = await actions.MarkDeliveredAsync(_tenantId, ready.Id, CancellationToken);
        var left = await actions.MarkOnTheWayAsync(_tenantId, ready.Id, CancellationToken);
        var leftAgain = await actions.MarkOnTheWayAsync(_tenantId, ready.Id, CancellationToken);

        Assert.Equal("Orders.InvalidStatusForAction", tooEarly.MessageKey);
        Assert.True(left.Succeeded, left.MessageKey);
        Assert.Equal("Orders.InvalidStatusForAction", leftAgain.MessageKey);
        Assert.Equal(1, _client.MarkShippedCalls);
        Assert.Equal(0, _client.MarkDeliveredCalls);
        Assert.Equal(OrderStatus.OnTheWay, (await ReadAsync(order.ExternalOrderId)).InternalStatus);
        await SyncAsync(sync, order with { ExternalStatus = "Shipped" });
        Assert.Equal(OrderStatus.OnTheWay, (await ReadAsync(order.ExternalOrderId)).InternalStatus);

        var delivered = await actions.MarkDeliveredAsync(_tenantId, ready.Id, CancellationToken);
        var deliveredAgain = await actions.MarkDeliveredAsync(_tenantId, ready.Id, CancellationToken);

        Assert.True(delivered.Succeeded, delivered.MessageKey);
        Assert.Equal("Orders.InvalidStatusForAction", deliveredAgain.MessageKey);
        Assert.Equal(1, _client.MarkShippedCalls);
        Assert.Equal(1, _client.MarkDeliveredCalls);
        var after = await ReadAsync(order.ExternalOrderId);
        Assert.Equal(OrderStatus.Delivered, after.InternalStatus);
        Assert.NotNull(after.DeliveredAt);

        await SyncAsync(sync, order with { ExternalStatus = "Cancelled" });
        Assert.Equal(OrderStatus.Delivered, (await ReadAsync(order.ExternalOrderId)).InternalStatus);
    }

    /// <summary>
    /// WAS-319: a <c>manual-shipped</c> call whose answer is lost is never made again; the next poll that reports the
    /// package Shipped settles the order, and the delivery can then be reported.
    /// </summary>
    [Fact]
    public async Task ATrendyolGoDepartureWithALostAnswer_IsNeverSentAgain_AndPollingSettlesIt()
    {
        var sync = await CreateSyncAsync();
        var order = Sample(externalStatus: "Invoiced") with { FulfillmentMode = ProviderFulfillmentMode.RestaurantCourier };
        await SyncAsync(sync, order);
        var ready = await ReadAsync(order.ExternalOrderId);
        var actions = new OrderActionService(_db, [_client], new PassthroughSecrets(), NullTenantChangeNotifier.Instance, NullLogger<OrderActionService>.Instance);
        _client.ShippedFailure = new HttpRequestException("Synthetic timeout after the request was sent.");

        var first = await actions.MarkOnTheWayAsync(_tenantId, ready.Id, CancellationToken);
        _client.ShippedFailure = null;
        var retry = await actions.MarkOnTheWayAsync(_tenantId, ready.Id, CancellationToken);

        Assert.Equal("Orders.ProviderStepUnconfirmed", first.MessageKey);
        Assert.Equal("Orders.ProviderStepUnconfirmed", retry.MessageKey);
        Assert.Equal(1, _client.MarkShippedCalls);
        Assert.Equal(OrderStatus.ReadyForPickup, (await ReadAsync(order.ExternalOrderId)).InternalStatus);
        Assert.Null((await ReadMilestonesAsync(order.ExternalOrderId)).OnTheWay);

        Assert.Equal(1, (await SyncAsync(sync, order with { ExternalStatus = "Shipped" })).UpdatedCount);
        Assert.Equal(OrderStatus.OnTheWay, (await ReadAsync(order.ExternalOrderId)).InternalStatus);
        Assert.Equal(OrderMilestoneSource.ObservedBySync, (await ReadMilestonesAsync(order.ExternalOrderId)).OnTheWay!.Source);
        Assert.True((await actions.MarkDeliveredAsync(_tenantId, ready.Id, CancellationToken)).Succeeded);
        Assert.Equal(1, _client.MarkShippedCalls);
        Assert.Equal(1, _client.MarkDeliveredCalls);
    }

    // ---- Milestone times and their sources (WAS-201) ----

    /// <summary>
    /// Steps taken in Wasla are stored as the operator's, each in the write of its status; the polls that echo them later
    /// move neither a time nor a source.
    /// </summary>
    [Fact]
    public async Task OperatorSteps_StoreTheirTimesAsTheOperators_AndLaterPollsKeepThem()
    {
        var sync = await CreateSyncAsync();
        var order = Sample(externalStatus: "Created") with { FulfillmentMode = ProviderFulfillmentMode.RestaurantCourier };
        await SyncAsync(sync, order);
        var id = (await ReadAsync(order.ExternalOrderId)).Id;
        Assert.Equal(new StoredMilestones(null, null, null, null, null), await ReadMilestonesAsync(order.ExternalOrderId));
        var actions = Actions();
        var before = DateTime.UtcNow;

        Assert.True((await actions.TryApproveAsync(_tenantId, id, CancellationToken)).Succeeded);
        Assert.True((await actions.MarkReadyForPickupAsync(_tenantId, id, CancellationToken)).Succeeded);
        Assert.True((await actions.MarkOnTheWayAsync(_tenantId, id, CancellationToken)).Succeeded);
        Assert.True((await actions.MarkDeliveredAsync(_tenantId, id, CancellationToken)).Succeeded);

        var stored = await ReadMilestonesAsync(order.ExternalOrderId);
        Assert.All(new[] { stored.Accepted, stored.Ready, stored.OnTheWay, stored.Delivered }, m => Assert.Equal(OrderMilestoneSource.OperatorAction, m!.Source));
        Assert.Null(stored.Cancelled);
        Assert.True(before <= stored.Accepted!.At && stored.Accepted.At <= stored.Ready!.At
                    && stored.Ready.At <= stored.OnTheWay!.At && stored.OnTheWay.At <= stored.Delivered!.At);

        foreach (var echo in new[] { "Picking", "Invoiced", "Shipped", "Delivered" })
            await SyncAsync(sync, order with { ExternalStatus = echo });
        Assert.Equal(stored, await ReadMilestonesAsync(order.ExternalOrderId));
    }

    /// <summary>Statuses seen by live polls are dated as observed, each once, however often the poll repeats them.</summary>
    [Fact]
    public async Task StatusesSeenByLivePolls_AreStoredAsObserved_Once()
    {
        var sync = await CreateSyncAsync();
        var order = Sample(externalStatus: "Created");
        await SyncAsync(sync, order);

        foreach (var status in new[] { "Picking", "Invoiced", "Shipped", "Delivered" })
            await SyncAsync(sync, order with { ExternalStatus = status });
        var stored = await ReadMilestonesAsync(order.ExternalOrderId);
        Assert.All(new[] { stored.Accepted, stored.Ready, stored.OnTheWay, stored.Delivered }, m => Assert.Equal(OrderMilestoneSource.ObservedBySync, m!.Source));
        Assert.Null(stored.Cancelled);

        await SyncAsync(sync, order with { ExternalStatus = "Delivered", Total = order.Total + 1m });
        await SyncAsync(sync, order with { ExternalStatus = "Invoiced" });
        Assert.Equal(stored, await ReadMilestonesAsync(order.ExternalOrderId));
    }

    /// <summary>
    /// A step found after a gap, or never seen, has neither a time nor a source: no time is made up for it, and later live
    /// polls that repeat the status do not date it either.
    /// </summary>
    [Fact]
    public async Task StepsFoundAfterAGap_OrNeverSeen_StayUnknown()
    {
        var sync = await CreateSyncAsync();
        var gap = Sample(externalOrderId: "ext-gap", externalStatus: "Created");
        var skipped = Sample(externalOrderId: "ext-skipped", externalStatus: "Created");
        await SyncAsync(sync, gap, skipped);

        await MoveCheckpointAsync(TimeSpan.FromMinutes(-20));
        await SyncAsync(sync, gap with { ExternalStatus = "Invoiced" }, skipped);
        await SyncAsync(sync, gap with { ExternalStatus = "Invoiced", Total = gap.Total + 1m }, skipped with { ExternalStatus = "Shipped" });

        Assert.Equal(OrderStatus.ReadyForPickup, (await ReadAsync("ext-gap")).InternalStatus);
        Assert.Equal(new StoredMilestones(null, null, null, null, null), await ReadMilestonesAsync("ext-gap"));
        var jumped = await ReadMilestonesAsync("ext-skipped");
        Assert.Equal(OrderMilestoneSource.ObservedBySync, jumped.OnTheWay!.Source);
        Assert.Equal((null, null), (jumped.Accepted, jumped.Ready));

        await MoveCheckpointAsync(TimeSpan.FromMinutes(-20));
        await SyncAsync(sync, gap with { ExternalStatus = "Shipped" });
        Assert.Equal(OrderStatus.OnTheWay, (await ReadAsync("ext-gap")).InternalStatus);
        Assert.Null((await ReadMilestonesAsync("ext-gap")).OnTheWay);
    }

    /// <summary>The automatic approval is not an operator's step; a rejection is, and a platform's cancellation is observed.</summary>
    [Fact]
    public async Task AutomaticApproval_Rejection_AndProviderCancellation_KeepTheirOwnSources()
    {
        var sync = await CreateSyncAsync();
        var approved = Sample(externalOrderId: "ext-auto", externalStatus: "Created");
        var rejected = Sample(externalOrderId: "ext-rejected", externalStatus: "Created");
        await SyncAsync(sync, approved, rejected);
        await EditAsync("ext-auto", o => o.AutoApproveState = OrderAutoApproveState.Due);

        Assert.True((await Actions().TryAutoApproveAsync(_tenantId, (await ReadAsync("ext-auto")).Id, CancellationToken)).Succeeded);
        Assert.True((await Actions().TryRejectAsync(_tenantId, (await ReadAsync("ext-rejected")).Id, 623, CancellationToken)).Succeeded);
        Assert.Equal(OrderMilestoneSource.AutomaticApproval, (await ReadMilestonesAsync("ext-auto")).Accepted!.Source);
        var rejection = await ReadMilestonesAsync("ext-rejected");
        Assert.Equal(OrderMilestoneSource.OperatorAction, rejection.Cancelled!.Source);
        Assert.Null(rejection.Accepted);

        await SyncAsync(sync, approved with { ExternalStatus = "Cancelled" }, rejected with { ExternalStatus = "UnSupplied" });
        var cancelled = await ReadMilestonesAsync("ext-auto");
        Assert.Equal(OrderMilestoneSource.ObservedBySync, cancelled.Cancelled!.Source);
        Assert.Equal(OrderMilestoneSource.AutomaticApproval, cancelled.Accepted!.Source);
        Assert.Equal(rejection, await ReadMilestonesAsync("ext-rejected"));
    }

    /// <summary>A time stored before sources existed keeps its value and stays unknown, whoever writes the status next.</summary>
    [Fact]
    public async Task ATimeStoredWithoutASource_IsNeitherMovedNorGivenOne()
    {
        var sync = await CreateSyncAsync();
        var order = Sample(externalStatus: "Created");
        await SyncAsync(sync, order);
        var old = new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);
        await EditAsync(order.ExternalOrderId, o => (o.AcceptedAt, o.ReadyAt, o.OnTheWayAt, o.DeliveredAt) = (old, old, old, old));
        var id = (await ReadAsync(order.ExternalOrderId)).Id;

        Assert.True((await Actions().TryApproveAsync(_tenantId, id, CancellationToken)).Succeeded);
        Assert.True((await Actions().MarkReadyForPickupAsync(_tenantId, id, CancellationToken)).Succeeded);
        await SyncAsync(sync, order with { ExternalStatus = "Shipped" });
        await SyncAsync(sync, order with { ExternalStatus = "Delivered" });

        Assert.Equal(OrderStatus.Delivered, (await ReadAsync(order.ExternalOrderId)).InternalStatus);
        var unknown = new StoredMilestone(old, null);
        Assert.Equal(new StoredMilestones(unknown, unknown, unknown, unknown, null), await ReadMilestonesAsync(order.ExternalOrderId));
    }

    private OrderActionService Actions() =>
        new(_db, [_client], new PassthroughSecrets(), NullTenantChangeNotifier.Instance, NullLogger<OrderActionService>.Instance);

    private async Task EditAsync(string externalOrderId, Action<Order> edit)
    {
        await using var db = await _db.CreateAsync(_tenantId, CancellationToken);
        edit(await db.Orders.SingleAsync(o => o.ExternalOrderId == externalOrderId, CancellationToken));
        await db.SaveChangesAsync(CancellationToken);
    }

    private sealed record StoredMilestone(DateTime? At, OrderMilestoneSource? Source);

    /// <summary>An order's milestones; one with neither a time nor a source is null.</summary>
    private sealed record StoredMilestones(
        StoredMilestone? Accepted, StoredMilestone? Ready, StoredMilestone? OnTheWay, StoredMilestone? Delivered, StoredMilestone? Cancelled);

    private async Task<StoredMilestones> ReadMilestonesAsync(string externalOrderId)
    {
        await using var db = await _db.CreateAsync(_tenantId, CancellationToken);
        var o = await db.Orders.AsNoTracking().SingleAsync(x => x.ExternalOrderId == externalOrderId, CancellationToken);
        return new StoredMilestones(
            Read(o.AcceptedAt, o.AcceptedAtSource),
            Read(o.ReadyAt, o.ReadyAtSource),
            Read(o.OnTheWayAt, o.OnTheWayAtSource),
            Read(o.DeliveredAt, o.DeliveredAtSource),
            Read(o.CancelledAt, o.CancelledAtSource));

        static StoredMilestone? Read(DateTime? at, OrderMilestoneSource? source) =>
            at is null && source is null ? null : new StoredMilestone(at, source);
    }

    public void Dispose() => _db.Dispose();

    private async Task<OrderFulfillmentMode?> ReadFulfillmentModeAsync(string externalOrderId)
    {
        await using var db = await _db.CreateAsync(_tenantId, CancellationToken);
        return await db.Orders.Where(o => o.ExternalOrderId == externalOrderId).Select(o => o.FulfillmentMode).SingleAsync(CancellationToken);
    }

    private CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private async Task<OrderSyncService> CreateSyncAsync()
    {
        var ct = CancellationToken;
        await using var db = await _db.CreateAsync(_tenantId, ct);
        db.PlatformConnections.Add(new PlatformConnection
        {
            Platform = FoodPlatform.TrendyolYemek,
            StoreId = "store-1",
            EncryptedApiKey = "encrypted",
            EncryptedApiSecret = "encrypted",
            IsActive = true,
            SyncIntervalSeconds = 0
        });
        db.TenantOperationalSettings.Add(new TenantOperationalSettings
        {
            Id = Guid.Parse("00000000-0000-0000-0000-000000000001")
        });
        await db.SaveChangesAsync(ct);

        return new OrderSyncService(
            _db,
            [_client],
            new PassthroughSecrets(),
            new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            _autoApprove,
            _receipts,
            NullTenantChangeNotifier.Instance,
            NullLogger<OrderSyncService>.Instance);
    }

    private async Task<OrderSyncTenantResult> SyncAsync(OrderSyncService sync, params ExternalOrderDto[] orders)
    {
        _client.Set(orders);
        return await sync.SyncTenantWithResultAsync(_tenantId, CancellationToken);
    }

    private async Task MoveCheckpointAsync(TimeSpan fromNow)
    {
        await using var db = await _db.CreateAsync(_tenantId, CancellationToken);
        var connection = await db.PlatformConnections.SingleAsync(CancellationToken);
        connection.LastSuccessfulSync = DateTime.UtcNow + fromNow;
        await db.SaveChangesAsync(CancellationToken);
    }

    private async Task SetStatusAsync(string externalOrderId, OrderStatus status)
    {
        await using var db = await _db.CreateAsync(_tenantId, CancellationToken);
        var order = await db.Orders.SingleAsync(o => o.ExternalOrderId == externalOrderId, CancellationToken);
        order.InternalStatus = status;
        await db.SaveChangesAsync(CancellationToken);
    }

    private async Task AssertUpdatedAsync(
        OrderSyncService sync,
        ExternalOrderDto order,
        Action<StoredOrder> assert)
    {
        var result = await SyncAsync(sync, order);
        Assert.Equal(1, result.UpdatedCount);
        Assert.Equal(0, result.UnchangedCount);
        assert(await ReadAsync(order.ExternalOrderId));
    }

    private async Task<(string? Directions, string? CallCode, long ChangeVersion)> ReadAddressFieldsAsync(string externalOrderId)
    {
        await using var db = await _db.CreateAsync(_tenantId, CancellationToken);
        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.ExternalOrderId == externalOrderId, CancellationToken);
        return (order.CustomerAddressDirections, order.CustomerCallCode, order.ChangeVersion);
    }

    private static readonly ExternalAddressParts AllParts = ExternalAddressParts.From(
        "Örnek Cd.", "5", "A Blok", "B", "3", "8", "Örnek Mah.", "Örnek İlçe", "Örnekköy", "00001", "40.123456", "29.5", "https://maps.example.invalid/1")!;

    /// <summary>
    /// WAS-365: the address parts and the location are stored with a new order, and the same delivery again, with another
    /// raw payload, writes nothing.
    /// </summary>
    [Fact]
    public async Task AddressParts_AreStoredOnCreate_AndARepeatDoesNotRewrite()
    {
        var sync = await CreateSyncAsync();
        var order = Sample() with { AddressParts = AllParts };

        Assert.Equal(1, (await SyncAsync(sync, order)).InsertedCount);
        Assert.Equal((AllParts, order.CustomerAddress, 1L), await ReadAddressPartsAsync(order.ExternalOrderId));

        _writes.Clear();
        Assert.Equal(1, (await SyncAsync(sync, order with { RawPayloadJson = "{\"poll\":2}" })).UnchangedCount);
        Assert.DoesNotContain(_writes.Commands, TouchesOrderTables);
    }

    /// <summary>
    /// WAS-365: a later observation changes the parts together with the text, in the same row. A changed part is a change
    /// of its own, an address with fewer parts clears the others, and one without any clears them all.
    /// </summary>
    [Fact]
    public async Task AddressParts_ChangeWithTheAddress_InTheSameOrder()
    {
        var sync = await CreateSyncAsync();
        var plain = Sample();
        await SyncAsync(sync, plain);
        var before = await ReadAsync(plain.ExternalOrderId);
        Assert.Equal((null, plain.CustomerAddress, 1L), await ReadAddressPartsAsync(plain.ExternalOrderId));

        ExternalOrderDto[] steps =
        [
            plain with { AddressParts = AllParts },
            plain with { AddressParts = ExternalAddressParts.From("Örnek Cd.", "5", "A Blok", "B", "4", "8", latitude: "40.123456", longitude: "29.5") },
            plain with { AddressParts = ExternalAddressParts.From("Örnek Cd.", "5", "A Blok", "B", "4", "8", latitude: "40.123457", longitude: "29.5") },
            plain with { CustomerAddress = "Yeni Sk. 7", AddressParts = ExternalAddressParts.From("Yeni Sk.", "7") },
            plain with { CustomerAddress = string.Empty }
        ];
        for (var i = 0; i < steps.Length; i++)
        {
            Assert.Equal(1, (await SyncAsync(sync, steps[i])).UpdatedCount);
            Assert.Equal((steps[i].AddressParts, steps[i].CustomerAddress, i + 2L), await ReadAddressPartsAsync(plain.ExternalOrderId));
            Assert.Equal(1, (await SyncAsync(sync, steps[i])).UnchangedCount);
        }

        var after = await ReadAsync(plain.ExternalOrderId);
        Assert.Equal((before.Id, before.CreatedAt, before.InternalStatus), (after.Id, after.CreatedAt, after.InternalStatus));
    }

    private async Task<(ExternalAddressParts? Parts, string Address, long ChangeVersion)> ReadAddressPartsAsync(string externalOrderId)
    {
        await using var db = await _db.CreateAsync(_tenantId, CancellationToken);
        var o = await db.Orders.AsNoTracking().SingleAsync(x => x.ExternalOrderId == externalOrderId, CancellationToken);
        var parts = ExternalAddressParts.From(
            o.CustomerAddressStreet, o.CustomerAddressHouseNumber, o.CustomerAddressBuilding, o.CustomerAddressEntrance, o.CustomerAddressFloor,
            o.CustomerAddressFlat, o.CustomerAddressArea, o.CustomerAddressMainArea, o.CustomerAddressCity, o.CustomerAddressPostcode,
            o.CustomerAddressLatitude?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            o.CustomerAddressLongitude?.ToString(System.Globalization.CultureInfo.InvariantCulture), o.CustomerAddressMapUrl);
        return (parts, o.CustomerAddress, o.ChangeVersion);
    }

    private static readonly DateTime PlannedAt = new(2026, 9, 27, 17, 30, 0, DateTimeKind.Utc);

    private static ExternalOrderDto WithOrderDetails(ExternalOrderDto order) => order with
    {
        IsPreOrder = true,
        ExpectedDeliveryAtUtc = PlannedAt,
        CourierPickupAtUtc = PlannedAt.AddMinutes(-25),
        CustomerDoorCode = "1907#",
        VatAmount = 12.50m,
        DiscountAmount = 7.25m,
        Items = order.Items.Select(i => i with { UnavailabilityHandling = ProviderItemUnavailabilityHandling.CallCustomerAndReplace }).ToArray()
    };

    /// <summary>
    /// The pre-order flag, the planned times, the door code, the VAT, the discount and the items' wishes are stored with a
    /// new order, and the same delivery again writes nothing.
    /// </summary>
    [Fact]
    public async Task OrderDetails_AreStoredOnCreate_AndARepeatDoesNotRewrite()
    {
        var sync = await CreateSyncAsync();
        var order = WithOrderDetails(Sample());

        Assert.Equal(1, (await SyncAsync(sync, order)).InsertedCount);
        var stored = await ReadOrderDetailsAsync(order.ExternalOrderId);
        Assert.Equal(new StoredDetails(true, PlannedAt, PlannedAt.AddMinutes(-25), "1907#", 12.50m, 7.25m, OrderItemUnavailabilityHandling.CallCustomerAndReplace, 1L), stored);

        _writes.Clear();
        // A different payload and an amount that rounds to the stored one are no change.
        for (var i = 0; i < 3; i++)
            Assert.Equal(1, (await SyncAsync(sync, order with { RawPayloadJson = "{\"again\":" + i + "}", VatAmount = 12.504m, DiscountAmount = 7.246m })).UnchangedCount);
        Assert.DoesNotContain(_writes.Commands, TouchesOrderTables);
        Assert.Equal(stored, await ReadOrderDetailsAsync(order.ExternalOrderId));
    }

    /// <summary>
    /// A payload that does not state them, as a Trendyol GO order without a discount, keeps what is stored and is no change; an order
    /// that never had them stays without them.
    /// </summary>
    [Fact]
    public async Task OrderDetails_ThatAreNotStated_ChangeNothing()
    {
        var sync = await CreateSyncAsync();
        var plain = Sample("plain");
        var detailed = WithOrderDetails(Sample("detailed"));
        await SyncAsync(sync, plain, detailed);
        Assert.Equal(new StoredDetails(false, null, null, null, null, null, null, 1L), await ReadOrderDetailsAsync("plain"));
        var stored = await ReadOrderDetailsAsync("detailed");

        _writes.Clear();
        Assert.Equal(2, (await SyncAsync(sync, plain, Sample("detailed"))).UnchangedCount);
        Assert.DoesNotContain(_writes.Commands, TouchesOrderTables);

        // Another change of the order leaves the order's own stored values alone.
        Assert.Equal(1, (await SyncAsync(sync, Sample("detailed", externalStatus: "Picking"))).UpdatedCount);
        Assert.Equal(stored with { Handling = null, ChangeVersion = 2L }, await ReadOrderDetailsAsync("detailed"));
    }

    /// <summary>An order stored before the fields gets them in place, once; each stated change after that is one update.</summary>
    [Fact]
    public async Task OrderDetails_Changes_UpdateTheSameOrder()
    {
        var sync = await CreateSyncAsync();
        var plain = Sample();
        await SyncAsync(sync, plain);
        var before = await ReadAsync(plain.ExternalOrderId);
        var detailed = WithOrderDetails(plain);
        var approvals = _autoApprove.Calls;

        ExternalOrderDto[] steps =
        [
            detailed,
            detailed with { ExpectedDeliveryAtUtc = PlannedAt.AddMinutes(10) },
            detailed with { CourierPickupAtUtc = PlannedAt },
            detailed with { CustomerDoorCode = "2023" },
            detailed with { VatAmount = 0m },
            detailed with { DiscountAmount = 9m },
            detailed with { IsPreOrder = false },
            detailed with { Items = detailed.Items.Select(i => i with { UnavailabilityHandling = ProviderItemUnavailabilityHandling.Remove }).ToArray() }
        ];
        for (var i = 0; i < steps.Length; i++)
        {
            Assert.Equal(1, (await SyncAsync(sync, steps[i])).UpdatedCount);
            Assert.Equal(1, (await SyncAsync(sync, steps[i])).UnchangedCount);
            Assert.Equal(i + 2L, (await ReadOrderDetailsAsync(plain.ExternalOrderId)).ChangeVersion);
        }

        var after = await ReadAsync(plain.ExternalOrderId);
        Assert.Equal((before.Id, before.CreatedAt, before.InternalStatus), (after.Id, after.CreatedAt, after.InternalStatus));
        Assert.Equal(OrderItemUnavailabilityHandling.Remove, (await ReadOrderDetailsAsync(plain.ExternalOrderId)).Handling);
        Assert.Equal(approvals, _autoApprove.Calls);
        Assert.Equal(0, _receipts.Calls);
    }

    /// <summary>
    /// WAS-369: once Wasla removed an order's customer data, no later payload brings it back. The same payload again, or one
    /// with another customer, is no change; one with a new status or amount is applied without the customer, the raw message
    /// and the item notes.
    /// </summary>
    [Fact]
    public async Task ALatePlatformUpdate_NeverBringsRemovedCustomerDataBack()
    {
        var sync = await CreateSyncAsync();
        var parts = ExternalAddressParts.From("Örnek Sk.", "7", "Örnek Apt.", "B", "3", "12", "Moda", "Kadıköy", "İstanbul", "34710", "41.015137", "28.979530", null);
        var order = Sample(externalStatus: "Delivered") with
        {
            CustomerAddressDirections = "Köşedeki bina",
            CustomerCallCode = "123",
            CustomerDoorCode = "1907#",
            PickupCode = "42",
            AddressParts = parts
        };
        await SyncAsync(sync, order);
        await using (var db = await _db.CreateAsync(_tenantId, CancellationToken))
        {
            await db.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.ReceivedAt, OrderedAt).SetProperty(o => o.UpdatedAt, OrderedAt), CancellationToken);
            var removed = await Wasla.Infrastructure.CustomerData.OrderCustomerDataRemover.RemoveDueAsync(
                db, OrderedAt.AddDays(31), () => true, TimeSpan.Zero, NullLogger.Instance, CancellationToken);
            Assert.Equal(1, removed.Orders);
        }

        _writes.Clear();
        Assert.Equal(1, (await SyncAsync(sync, order)).UnchangedCount);
        Assert.Equal(1, (await SyncAsync(sync, order with { CustomerName = "Mehmet Örnek", CustomerNote = "Zile basmayın", PickupCode = "43" })).UnchangedCount);
        Assert.DoesNotContain(_writes.Commands, TouchesOrderTables);

        Assert.Equal(1, (await SyncAsync(sync, order with { ExternalStatus = "Returned", Total = 95m })).UpdatedCount);

        await using var read = await _db.CreateAsync(_tenantId, CancellationToken);
        var stored = await read.Orders.AsNoTracking().Include(o => o.Items).ThenInclude(i => i.Options).SingleAsync(CancellationToken);
        Assert.Equal(("Returned", 95m), (stored.PlatformStatus, stored.TotalAmount));
        Assert.NotNull(stored.CustomerDataRemovedAt);
        Assert.Equal(("", "", "", ""), (stored.CustomerName, stored.CustomerPhone, stored.CustomerAddress, stored.RawPayloadJson));
        Assert.All(
            new[]
            {
                stored.CustomerNote, stored.CustomerAddressDirections, stored.CustomerCallCode, stored.CustomerDoorCode, stored.PickupCode,
                stored.CustomerAddressStreet, stored.CustomerAddressHouseNumber, stored.CustomerAddressBuilding, stored.CustomerAddressEntrance,
                stored.CustomerAddressFloor, stored.CustomerAddressFlat, stored.CustomerAddressArea, stored.CustomerAddressMainArea,
                stored.CustomerAddressCity, stored.CustomerAddressPostcode, stored.CustomerAddressMapUrl
            },
            value => Assert.Null(value));
        Assert.Equal((null, null), (stored.CustomerAddressLatitude, stored.CustomerAddressLongitude));
        var item = Assert.Single(stored.Items);
        Assert.Equal(("Lahmacun", null, 2), (item.ProductName, item.Notes, item.Options.Count));
        Assert.Equal(1, (await SyncAsync(sync, order with { ExternalStatus = "Returned", Total = 95m })).UnchangedCount);
    }

    /// <summary>
    /// WAS-354: an order stored while Wasla did not know its meal card is corrected by the next poll, once, and repeated
    /// polls then write nothing. The card goes with the payment method: when the customer pays another way it is gone. An
    /// order without a card stays as it is, whatever its platform.
    /// </summary>
    [Fact]
    public async Task MealCard_CorrectsAnOlderOrderOnce_AndFollowsThePaymentMethod()
    {
        var sync = await CreateSyncAsync();
        var before = Sample("card", paymentMethod: PaymentMethod.Unknown, paymentStatus: PaymentStatus.Pending);
        var online = Sample("online", paymentMethod: PaymentMethod.OnlinePayment);
        await SyncAsync(sync, before, online);
        Assert.Equal((PaymentMethod.Unknown, null, null, 1L), await ReadPaymentAsync("card"));
        var approvals = _autoApprove.Calls;

        (ExternalOrderDto Order, (PaymentMethod, MealCardBrand?, MealCardForm?, long) Stored)[] steps =
        [
            (before with { PaymentMethod = ProviderPaymentMethod.MealCard, MealCard = new(ProviderMealCardBrand.Multinet, ProviderMealCardForm.Card) }, (PaymentMethod.MealCard, MealCardBrand.Multinet, MealCardForm.Card, 2L)),
            (before with { PaymentMethod = ProviderPaymentMethod.MealCard, MealCard = new(ProviderMealCardBrand.Multinet, ProviderMealCardForm.Code) }, (PaymentMethod.MealCard, MealCardBrand.Multinet, MealCardForm.Code, 3L)),
            (before with { PaymentMethod = ProviderPaymentMethod.MealCard, MealCard = new(ProviderMealCardBrand.Edenred, ProviderMealCardForm.Code) }, (PaymentMethod.MealCard, MealCardBrand.Edenred, MealCardForm.Code, 4L)),
            (before with { PaymentMethod = ProviderPaymentMethod.Cash }, (PaymentMethod.Cash, null, null, 5L))
        ];
        foreach (var (order, stored) in steps)
        {
            Assert.Equal(1, (await SyncAsync(sync, order)).UpdatedCount);
            Assert.Equal(stored, await ReadPaymentAsync("card"));

            _writes.Clear();
            for (var i = 0; i < 3; i++)
                Assert.Equal(1, (await SyncAsync(sync, order with { RawPayloadJson = "{\"again\":" + i + "}" })).UnchangedCount);
            Assert.DoesNotContain(_writes.Commands, TouchesOrderTables);
        }

        // An online payment that now names its card gets the brand once and stays paid online.
        var named = online with { MealCard = new(ProviderMealCardBrand.Pluxee) };
        Assert.Equal(1, (await SyncAsync(sync, named)).UpdatedCount);
        Assert.Equal(1, (await SyncAsync(sync, named)).UnchangedCount);
        Assert.Equal((PaymentMethod.OnlinePayment, MealCardBrand.Pluxee, null, 2L), await ReadPaymentAsync("online"));
        Assert.Equal((approvals, 0), (_autoApprove.Calls, _receipts.Calls));
    }

    /// <summary>
    /// WAS-355: an order stored while Wasla kept no delivery fee (0) and no discount is corrected by the next poll, once;
    /// polling it again writes nothing, and neither do amounts inside the stored cent.
    /// </summary>
    [Fact]
    public async Task DeliveryFeeAndDiscount_CorrectAnOlderOrderOnce()
    {
        var sync = await CreateSyncAsync();
        var before = Sample(total: 110m, deliveryFee: 0m, serviceFee: 0m);
        await SyncAsync(sync, before);
        var now = before with { DeliveryFee = 15.99m, DiscountAmount = 5.99m };

        Assert.Equal(1, (await SyncAsync(sync, now)).UpdatedCount);
        _writes.Clear();
        for (var i = 0; i < 3; i++)
            Assert.Equal(1, (await SyncAsync(sync, now with { DeliveryFee = 15.992m, DiscountAmount = 5.988m, RawPayloadJson = "{\"again\":" + i + "}" })).UnchangedCount);

        Assert.DoesNotContain(_writes.Commands, TouchesOrderTables);
        var stored = await ReadAsync(before.ExternalOrderId);
        Assert.Equal((110m, 15.99m), (stored.TotalAmount, stored.DeliveryFee));
        var details = await ReadOrderDetailsAsync(before.ExternalOrderId);
        Assert.Equal((5.99m, 2L), (details.Discount, details.ChangeVersion));
        Assert.Equal(0, _receipts.Calls);
    }

    private async Task<(PaymentMethod Method, MealCardBrand? Brand, MealCardForm? Form, long ChangeVersion)> ReadPaymentAsync(string externalOrderId)
    {
        await using var db = await _db.CreateAsync(_tenantId, CancellationToken);
        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.ExternalOrderId == externalOrderId, CancellationToken);
        return (order.PaymentMethod, order.MealCardBrand, order.MealCardForm, order.ChangeVersion);
    }

    private static readonly DateTime CourierAt = new(2026, 9, 26, 9, 0, 0, DateTimeKind.Utc);

    private static ProviderCourierArrival Arriving(double fromSeconds = 0, double toSeconds = 0) =>
        new(ProviderCourierArrivalState.Estimated, CourierAt.AddSeconds(fromSeconds), CourierAt.AddMinutes(5).AddSeconds(toSeconds));

    /// <summary>
    /// WAS-357: a state and an estimate that moves by a minute are written, each as one update of the same order; smaller
    /// shifts write nothing, also when the platform moves its modification time with them, until they add up to a minute.
    /// Nothing of it approves an order or prints a receipt.
    /// </summary>
    [Fact]
    public async Task CourierArrival_IsWrittenByStateAndByWholeMinutes()
    {
        var sync = await CreateSyncAsync();
        var order = Sample("go", externalStatus: "Picking") with { FulfillmentMode = ProviderFulfillmentMode.PlatformCourier, ModifiedAtUtc = OrderedAt };
        await SyncAsync(sync, order);
        Assert.Equal((null, null, null, 1L), await ReadCourierAsync("go"));
        var before = await ReadAsync("go");
        var (approvals, receipts) = (_autoApprove.Calls, _receipts.Calls);
        var minute = 0;
        ExternalOrderDto With(ProviderCourierArrival? arrival) => order with { CourierArrival = arrival, ModifiedAtUtc = OrderedAt.AddMinutes(++minute) };

        await AssertWrittenAsync(new ProviderCourierArrival(ProviderCourierArrivalState.NotAssigned), 2L);
        // A later assignment replaces it.
        await AssertWrittenAsync(Arriving(), 3L);

        _writes.Clear();
        foreach (var (from, to) in new[] { (20, 0), (-59, 59), (59, -59), (40, 40) })
            Assert.Equal(1, (await SyncAsync(sync, With(Arriving(from, to)))).UnchangedCount);
        Assert.DoesNotContain(_writes.Commands, TouchesOrderTables);
        Assert.Equal((OrderCourierArrivalState.Estimated, CourierAt, CourierAt.AddMinutes(5), 3L), await ReadCourierAsync("go"));

        // Measured from what is stored, not from the last poll: together the small shifts are a minute.
        await AssertWrittenAsync(Arriving(60, 40), 4L);
        await AssertWrittenAsync(Arriving(60, 100), 5L);
        await AssertWrittenAsync(new ProviderCourierArrival(ProviderCourierArrivalState.NotAssigned), 6L);
        await AssertWrittenAsync(null, 7L);

        var after = await ReadAsync("go");
        Assert.Equal((before.Id, before.CreatedAt, before.InternalStatus, before.AcceptedAt), (after.Id, after.CreatedAt, after.InternalStatus, after.AcceptedAt));
        Assert.Equal((approvals, receipts), (_autoApprove.Calls, _receipts.Calls));

        async Task AssertWrittenAsync(ProviderCourierArrival? arrival, long version)
        {
            var observed = With(arrival);
            Assert.Equal(1, (await SyncAsync(sync, observed)).UpdatedCount);
            Assert.Equal((arrival is null ? null : (OrderCourierArrivalState)(int)arrival.State, arrival?.EarliestAtUtc, arrival?.LatestAtUtc, version), await ReadCourierAsync("go"));
            Assert.Equal(1, (await SyncAsync(sync, observed)).UnchangedCount);
        }
    }

    /// <summary>A small shift hides no other change of the order, and that change brings the newest estimate with it.</summary>
    [Fact]
    public async Task CourierArrival_ASmallShift_HidesNoOtherChange()
    {
        var sync = await CreateSyncAsync();
        var order = Sample("go", externalStatus: "Picking") with { FulfillmentMode = ProviderFulfillmentMode.PlatformCourier, ModifiedAtUtc = OrderedAt, CourierArrival = Arriving() };
        await SyncAsync(sync, order);

        Assert.Equal(1, (await SyncAsync(sync, order with { ExternalStatus = "Invoiced", CourierArrival = Arriving(20, 20) })).UpdatedCount);
        Assert.Equal((OrderCourierArrivalState.Estimated, CourierAt.AddSeconds(20), CourierAt.AddMinutes(5).AddSeconds(20), 2L), await ReadCourierAsync("go"));

        // Without any shift a new modification time is a change, as before.
        Assert.Equal(1, (await SyncAsync(sync, order with { ExternalStatus = "Invoiced", CourierArrival = Arriving(20, 20), ModifiedAtUtc = OrderedAt.AddMinutes(1) })).UpdatedCount);
    }

    private async Task<(OrderCourierArrivalState? State, DateTime? Earliest, DateTime? Latest, long ChangeVersion)> ReadCourierAsync(string externalOrderId)
    {
        await using var db = await _db.CreateAsync(_tenantId, CancellationToken);
        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.ExternalOrderId == externalOrderId, CancellationToken);
        return (order.CourierArrivalState, order.CourierArrivalEarliestAt, order.CourierArrivalLatestAt, order.ChangeVersion);
    }

    private sealed record StoredDetails(
        bool IsPreOrder, DateTime? ExpectedDeliveryAt, DateTime? CourierPickupAt, string? DoorCode, decimal? Vat, decimal? Discount, OrderItemUnavailabilityHandling? Handling, long ChangeVersion);

    private async Task<StoredDetails> ReadOrderDetailsAsync(string externalOrderId)
    {
        await using var db = await _db.CreateAsync(_tenantId, CancellationToken);
        var order = await db.Orders.AsNoTracking().Include(o => o.Items).SingleAsync(o => o.ExternalOrderId == externalOrderId, CancellationToken);
        return new StoredDetails(order.IsPreOrder, order.ExpectedDeliveryAt, order.CourierPickupAt, order.CustomerDoorCode, order.VatAmount,
            order.DiscountAmount, order.Items.Single().UnavailabilityHandling, order.ChangeVersion);
    }

    private async Task<(string? Code, long ChangeVersion)> ReadShortCodeAsync(string externalOrderId)
    {
        await using var db = await _db.CreateAsync(_tenantId, CancellationToken);
        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.ExternalOrderId == externalOrderId, CancellationToken);
        return (order.ShortOrderCode, order.ChangeVersion);
    }

    private async Task<StoredOrder> ReadAsync(string externalOrderId)
    {
        await using var db = await _db.CreateAsync(_tenantId, CancellationToken);
        var order = await db.Orders
            .Include(o => o.Items)
            .ThenInclude(i => i.Options)
            .SingleAsync(o => o.ExternalOrderId == externalOrderId, CancellationToken);

        var items = order.Items
            .OrderBy(i => i.ProductName, StringComparer.Ordinal)
            .ThenBy(i => i.Quantity)
            .Select(i => new StoredItem(
                i.ProductName,
                i.Quantity,
                i.UnitPrice,
                i.TotalPrice,
                i.Notes,
                i.Options
                    .OrderBy(o => o.Name, StringComparer.Ordinal)
                    .ThenBy(o => o.Price)
                    .Select(o => new StoredOption(o.Name, o.Price))
                    .ToArray()))
            .ToArray();

        return new StoredOrder(
            order.Id,
            order.CreatedAt,
            order.UpdatedAt,
            order.CreatedAtPlatform,
            order.InternalStatus,
            order.PlatformStatus,
            order.ExternalOrderCode,
            order.CustomerName,
            order.CustomerPhone,
            order.CustomerAddress,
            order.CustomerNote,
            order.TotalAmount,
            order.DeliveryFee,
            order.ServiceFee,
            order.PaymentMethod,
            order.PaymentStatus,
            order.RawPayloadJson,
            order.AcceptedAt,
            order.DeliveredAt,
            order.CancelledAt,
            order.Items.Select(i => i.Id).OrderBy(id => id).ToArray(),
            order.Items.SelectMany(i => i.Options).Select(o => o.Id).OrderBy(id => id).ToArray(),
            items);
    }

    private static ExternalOrderDto Sample(
        string externalOrderId = "ext-1",
        string externalStatus = "Created",
        decimal total = 120m,
        decimal deliveryFee = 15m,
        decimal serviceFee = 5m,
        string? customerNote = "Ring the bell",
        string rawPayloadJson = """{"id":"ext-1"}""",
        decimal subtotal = 100m,
        DateTime? orderedAtUtc = null,
        PaymentMethod paymentMethod = PaymentMethod.CreditCard,
        PaymentStatus paymentStatus = PaymentStatus.Paid,
        IReadOnlyCollection<ExternalOrderItemDto>? items = null)
    {
        items ??=
        [
            Item("Lahmacun", 1, 100m, 100m, "No onions", externalOrderId + "-item",
                new ExternalOrderItemOptionDto("Cheese", 5m),
                new ExternalOrderItemOptionDto("Spicy", 2m))
        ];

        return new ExternalOrderDto(
            ProviderPlatform.TrendyolYemek,
            externalOrderId,
            "TY-" + externalOrderId,
            orderedAtUtc ?? OrderedAt,
            "Ayse Yilmaz",
            "5313241245",
            "Istiklal Cad. No:1",
            subtotal,
            deliveryFee,
            serviceFee,
            total,
            paymentMethod.ToProviderPaymentMethod(),
            paymentStatus.ToProviderPaymentStatus(),
            externalStatus,
            rawPayloadJson,
            items,
            customerNote);
    }

    private static ExternalOrderItemDto Item(
        string name,
        int quantity,
        decimal unitPrice,
        decimal totalPrice,
        string? notes,
        string externalItemId,
        params ExternalOrderItemOptionDto[] options) =>
        new(externalItemId, name, quantity, unitPrice, totalPrice, notes, options);

    private static bool TouchesOrderTables(string sql) =>
        sql.Contains("\"Orders\"", StringComparison.OrdinalIgnoreCase)
        || sql.Contains("\"OrderItems\"", StringComparison.OrdinalIgnoreCase)
        || sql.Contains("\"OrderItemOptions\"", StringComparison.OrdinalIgnoreCase);

    private sealed record StoredOrder(
        Guid Id,
        DateTime CreatedAt,
        DateTime UpdatedAt,
        DateTime? CreatedAtPlatform,
        OrderStatus InternalStatus,
        string PlatformStatus,
        string ExternalOrderCode,
        string CustomerName,
        string CustomerPhone,
        string CustomerAddress,
        string? CustomerNote,
        decimal TotalAmount,
        decimal DeliveryFee,
        decimal ServiceFee,
        PaymentMethod PaymentMethod,
        PaymentStatus PaymentStatus,
        string RawPayloadJson,
        DateTime? AcceptedAt,
        DateTime? DeliveredAt,
        DateTime? CancelledAt,
        Guid[] ItemIds,
        Guid[] OptionIds,
        StoredItem[] Items);

    private sealed record StoredItem(
        string ProductName,
        int Quantity,
        decimal UnitPrice,
        decimal TotalPrice,
        string? Notes,
        StoredOption[] Options);

    private sealed record StoredOption(string Name, decimal Price);

    private sealed class FakeClient : IFoodPlatformClient
    {
        private IReadOnlyCollection<ExternalOrderDto> _orders = [];

        public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;
        public TimeSpan? MaxFetchWindow => null;

        public void Set(params ExternalOrderDto[] orders) => _orders = orders;

        public Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(ProviderConnectionContext connection, OrderFetchWindow window, CancellationToken ct) =>
            Task.FromResult(_orders);

        public Task AcceptOrderAsync(ProviderConnectionContext connection, string externalOrderId, int preparationMinutes, CancellationToken ct) =>
            Task.CompletedTask;

        public Task MarkInvoicedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) =>
            Task.CompletedTask;

        public int MarkShippedCalls { get; private set; }

        /// <summary>Thrown by the next shipped calls after they are counted, as a call that may have reached the provider.</summary>
        public Exception? ShippedFailure { get; set; }

        public Task MarkShippedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct)
        {
            MarkShippedCalls++;
            return ShippedFailure is null ? Task.CompletedTask : Task.FromException(ShippedFailure);
        }

        public int MarkDeliveredCalls { get; private set; }

        /// <summary>Thrown by the next delivered calls after they are counted, as a call that may have reached the provider.</summary>
        public Exception? DeliveredFailure { get; set; }

        public Task MarkDeliveredAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct)
        {
            MarkDeliveredCalls++;
            return DeliveredFailure is null ? Task.CompletedTask : Task.FromException(DeliveredFailure);
        }

        public Task RejectOrderAsync(ProviderConnectionContext connection, ProviderOrderReference order, int? reasonId, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class CountingAutoApprove : IOrderAutoApproveService
    {
        public int Calls { get; private set; }

        public Task ProcessNewlyInsertedOrderAsync(Guid tenantId, Guid orderId, OrderStatus insertedStatus, CancellationToken ct)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private sealed class CountingReceipts : IOrderReceiptCreationService
    {
        public int Calls { get; private set; }

        public Task TryCreateOnOrderAcceptedAsync(Guid tenantId, Guid orderId, CancellationToken ct)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private sealed class WriteCommandCollector : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public void Clear() => Commands.Clear();

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            Record(command);
            return base.NonQueryExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Record(command);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Record(DbCommand command)
        {
            var sql = command.CommandText ?? string.Empty;
            if (WriteStatement.IsMatch(sql))
                Commands.Add(sql);
        }

        private static readonly Regex WriteStatement = new(
            @"(?:^\s*|;\s*)(INSERT|UPDATE|DELETE)\b",
            RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);
    }

    private sealed class SqliteTenantFactory : ITenantDbContextFactory, IDisposable
    {
        private readonly WriteCommandCollector _writes;
        private readonly Dictionary<Guid, SqliteConnection> _connections = new();

        public SqliteTenantFactory(WriteCommandCollector writes) => _writes = writes;

        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct)
        {
            if (!_connections.TryGetValue(tenantId, out var connection))
            {
                connection = new SqliteConnection("DataSource=:memory:");
                connection.Open();
                _connections[tenantId] = connection;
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

        private DbContextOptions<TenantDbContext> Options(SqliteConnection connection) =>
            new DbContextOptionsBuilder<TenantDbContext>()
                .UseSqlite(connection)
                .AddInterceptors(_writes)
                .Options;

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

                modelBuilder.Entity<SyncLog>(builder =>
                {
                    builder.ToTable("SyncLogs");
                    builder.HasKey(x => x.Id);
                });

                modelBuilder.Entity<IntegrationError>(builder =>
                {
                    builder.ToTable("IntegrationErrors");
                    builder.HasKey(x => x.Id);
                });
            }
        }
    }
}
