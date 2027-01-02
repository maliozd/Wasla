using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.CustomerData;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>
/// Placing and following an own-channel order (WAS-413, WAS-418, WAS-419, WAS-420) through the real services over SQLite.
/// Simultaneous submissions are tested on SQL Server (<see cref="OwnChannelSubmissionRaceSqlServerTests"/>).
/// </summary>
public sealed class OwnChannelStorefrontTests : IAsyncLifetime
{
    private TenantSessionWebHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _host = await TenantSessionWebHost.StartAsync(configuration: OwnChannelTestKit.Released);
        await OwnChannelTestKit.OpenAsync(_host, _host.AlphaId);
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task APickupOrder_IsStoredWithTheCatalogsPrices_WaitsForTheRestaurant_AndOwesNoAutomaticStep()
    {
        _host.Tenants.Seed(_host.AlphaId, db => db.TenantOperationalSettings.Add(new TenantOperationalSettings
        {
            Id = Guid.Parse("00000000-0000-0000-0000-000000000001"),
            AutoApproveNewOrders = true,
            OperationalMode = TenantOperationalMode.Live,
            ReceiptPrintCopyCount = 1
        }));

        var result = await PlaceAsync(OwnChannelTestKit.Pickup());

        Assert.Equal(StorefrontOrderOutcome.Placed, result.Outcome);
        var order = Assert.Single(await OrdersAsync());
        Assert.Equal((FoodPlatform.OwnChannel, OrderStatus.New, OrderFulfillmentMode.CustomerPickup), (order.Platform, order.InternalStatus, order.FulfillmentMode));
        Assert.Equal((360m, 0m, PaymentMethod.Cash, PaymentStatus.Pending), (order.TotalAmount, order.DeliveryFee, order.PaymentMethod, order.PaymentStatus));
        Assert.Equal(("Deneme Müşteri", "+905320000001", "Peçete lütfen", ""), (order.CustomerName, order.CustomerPhone, order.CustomerNote, order.CustomerAddress));
        Assert.Null(order.AutoApproveState);
        Assert.False(order.FirstReceiptDue);
        Assert.NotNull(order.WaslaOrderNumber);
        Assert.Equal(5, order.ExternalOrderCode.Length);
        var lines = order.Items.OrderBy(i => i.Sequence).ToList();
        Assert.Equal([("Karışık Pizza", 1, 280m, "Az pişmiş"), ("Ayran", 2, 80m, null)], lines.Select(i => (i.ProductName, i.Quantity, i.TotalPrice, i.Notes)));
        Assert.Equal([("Büyük", 50m), ("Ek peynir", 30m)], lines[0].Options.OrderBy(o => o.Sequence).Select(o => (o.Name, o.Price)));
    }

    [Fact]
    public async Task ADelivery_AddsTheFee_AndStoresTheAddress()
    {
        var result = await PlaceAsync(Delivery());

        Assert.Equal(StorefrontOrderOutcome.Placed, result.Outcome);
        var order = Assert.Single(await OrdersAsync());
        Assert.Equal((OrderFulfillmentMode.RestaurantCourier, 385m, 25m), (order.FulfillmentMode, order.TotalAmount, order.DeliveryFee));
        Assert.Equal(("Deneme Sokak 5, Kurgu Mahallesi", "Kurgu Mahallesi", "Zil bozuk"), (order.CustomerAddress, order.CustomerAddressArea, order.CustomerAddressDirections));
    }

    /// <summary>The 30-day removal (WAS-369) asks no platform: nothing the customer typed stays in an own-channel order.</summary>
    [Fact]
    public async Task ThirtyDaysAfterTheEnd_NothingTheCustomerTyped_IsLeft()
    {
        await PlaceAsync(Delivery());
        var endedAt = DateTime.UtcNow;
        await using (var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct))
        {
            await db.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.Delivered).SetProperty(o => o.DeliveredAt, endedAt), Ct);
            Assert.Equal(0, (await OrderCustomerDataRemover.RemoveDueAsync(db, endedAt.AddDays(29), () => true, TimeSpan.Zero, NullLogger.Instance, Ct)).Orders);
            Assert.Equal(1, (await OrderCustomerDataRemover.RemoveDueAsync(db, endedAt.AddDays(30), () => true, TimeSpan.Zero, NullLogger.Instance, Ct)).Orders);
        }

        var order = Assert.Single(await OrdersAsync());
        Assert.All(
            [order.CustomerName, order.CustomerPhone, order.CustomerAddress, order.CustomerAddressArea, order.CustomerAddressDirections, order.CustomerNote, .. order.Items.Select(i => i.Notes)],
            text => Assert.True(string.IsNullOrEmpty(text)));
        Assert.Equal((385m, 2), (order.TotalAmount, order.Items.Count));
    }

    /// <summary>The browser's total is never stored: a total the catalog does not give places nothing.</summary>
    [Fact]
    public async Task AnythingTheMenuDoesNotOffer_PlacesNothing()
    {
        var pizza = (params Guid[] options) => new OwnChannelCartLine(OwnChannelTestKit.Pizza, 1, options, null);
        var ayran = (int quantity) => new OwnChannelCartLine(OwnChannelTestKit.Ayran, quantity, null, null);
        var refused = new (string Case, StorefrontOrderRequest Request)[]
        {
            ("another total", OwnChannelTestKit.Pickup() with { ShownTotal = 1m }),
            ("no total", OwnChannelTestKit.Pickup() with { ShownTotal = null }),
            ("no size", Cart(200m, pizza())),
            ("two sizes", Cart(250m, pizza(OwnChannelTestKit.Small, OwnChannelTestKit.Large))),
            ("the same option twice", Cart(250m, pizza(OwnChannelTestKit.Large, OwnChannelTestKit.Large))),
            ("an unknown option", Cart(200m, pizza(OwnChannelTestKit.Small, Guid.NewGuid()))),
            ("another product's option", Cart(70m, new OwnChannelCartLine(OwnChannelTestKit.Ayran, 1, [OwnChannelTestKit.Cheese], null))),
            ("an unknown product", Cart(40m, new OwnChannelCartLine(Guid.NewGuid(), 1, null, null))),
            ("nothing", Cart(0m)),
            ("no quantity", Cart(0m, ayran(0))),
            ("a negative quantity", Cart(-40m, ayran(-1))),
            ("too many", Cart(51 * 40m, ayran(51)))
        };

        foreach (var (name, request) in refused)
            Assert.Equal((name, StorefrontOrderOutcome.MenuChanged), (name, (await PlaceAsync(request)).Outcome));
        Assert.Empty(await OrdersAsync());

        static StorefrontOrderRequest Cart(decimal total, params OwnChannelCartLine[] lines) => OwnChannelTestKit.Pickup() with { ShownTotal = total, Lines = lines };
    }

    [Fact]
    public async Task AChangeWhileTheCustomerChooses_StopsTheOrder()
    {
        var catalog = Service<ICatalogService>();
        var pizza = (await catalog.GetProductAsync(_host.AlphaId, OwnChannelTestKit.Pizza, Ct))!;

        Assert.True((await catalog.SetSoldOutAsync(_host.AlphaId, OwnChannelTestKit.Ayran, true, Ct)).Succeeded);
        Assert.Equal(StorefrontOrderOutcome.MenuChanged, (await PlaceAsync(OwnChannelTestKit.Pickup())).Outcome);
        Assert.True((await catalog.SetSoldOutAsync(_host.AlphaId, OwnChannelTestKit.Ayran, false, Ct)).Succeeded);

        Assert.True((await catalog.SaveProductAsync(_host.AlphaId, Edit(pizza) with { Price = 210m }, Ct)).Succeeded);
        Assert.Equal(StorefrontOrderOutcome.MenuChanged, (await PlaceAsync(OwnChannelTestKit.Pickup())).Outcome);
        Assert.Empty(await OrdersAsync());

        // The options kept their ids, so the same cart works with the new price.
        Assert.Equal(StorefrontOrderOutcome.Placed, (await PlaceAsync(OwnChannelTestKit.Pickup() with { ShownTotal = 370m })).Outcome);
    }

    [Fact]
    public async Task TheSameSubmission_IsOneOrder_AlsoAfterThePageClosed()
    {
        var request = OwnChannelTestKit.Pickup();
        var first = await PlaceAsync(request);

        Assert.Equal(first.StatusKey, (await PlaceAsync(request)).StatusKey);
        await Service<IOwnChannelPublishingService>().StopAsync(_host.AlphaId, Ct);
        Assert.Equal(first.StatusKey, (await PlaceAsync(request)).StatusKey);
        Assert.Single(await OrdersAsync());
    }

    [Fact]
    public async Task WithoutTheRight_OrWhenStopped_NewOrdersEnd_AndAnOpenOrderIsStillFollowed()
    {
        var placed = await PlaceAsync(OwnChannelTestKit.Pickup());

        await OwnChannelTestKit.SetRightAsync(_host, _host.AlphaId, false);
        Assert.Equal(StorefrontOrderOutcome.Closed, (await PlaceAsync(OwnChannelTestKit.Pickup())).Outcome);
        Assert.Null(await Service<IOwnChannelStorefront>().ReadAsync(_host.AlphaId, Ct));
        Assert.Equal(OrderStatus.New, (await StatusAsync(_host.AlphaId, placed.StatusKey))!.Status);

        await OwnChannelTestKit.SetRightAsync(_host, _host.AlphaId, true);
        Assert.NotNull(await Service<IOwnChannelStorefront>().ReadAsync(_host.AlphaId, Ct));
        await Service<IOwnChannelPublishingService>().StopAsync(_host.AlphaId, Ct);
        Assert.Equal(StorefrontOrderOutcome.Closed, (await PlaceAsync(OwnChannelTestKit.Pickup())).Outcome);
        Assert.NotNull(await StatusAsync(_host.AlphaId, placed.StatusKey));
        Assert.Single(await OrdersAsync());

        // A restaurant that never had the channel.
        Assert.Equal(StorefrontOrderOutcome.Closed, (await PlaceAsync(OwnChannelTestKit.Pickup(), _host.BetaId)).Outcome);
    }

    [Fact]
    public async Task OutsideTheOpeningHours_TheMenuIsShown_AndNoOrderIsTaken()
    {
        await ChangeSettingsAsync(s => s.OpeningHours = string.Empty);

        var page = await Service<IOwnChannelStorefront>().ReadAsync(_host.AlphaId, Ct);
        Assert.False(page!.IsOpen);
        Assert.Equal(2, page.Menu.Single().Products.Count);
        Assert.Equal(StorefrontOrderOutcome.OutsideHours, (await PlaceAsync(OwnChannelTestKit.Pickup())).Outcome);
    }

    [Fact]
    public async Task EveryWrongField_IsNamed()
    {
        var wrong = Delivery() with { Payment = PaymentMethod.OnlinePayment, CustomerName = " ", CustomerPhone = "0212 000 00 00", Area = "Başka Mahalle", Address = "" };

        var result = await PlaceAsync(wrong);

        Assert.Equal(StorefrontOrderOutcome.Invalid, result.Outcome);
        Assert.Equal(
            [StorefrontField.Payment, StorefrontField.CustomerName, StorefrontField.CustomerPhone, StorefrontField.Area, StorefrontField.Address],
            result.InvalidFields);
        foreach (var key in new[] { null, "", "1", Guid.Empty.ToString() })
            Assert.Equal(StorefrontOrderOutcome.Invalid, (await PlaceAsync(OwnChannelTestKit.Pickup() with { SubmissionKey = key })).Outcome);
    }

    [Fact]
    public async Task OnlyWhatTheRestaurantOffers_IsAccepted()
    {
        await ChangeSettingsAsync(s => s.OffersDelivery = false);
        Assert.Equal([StorefrontField.Mode], (await PlaceAsync(Delivery())).InvalidFields);

        await ChangeSettingsAsync(s => { s.OffersDelivery = true; s.OffersPickup = false; s.AcceptsCash = false; });
        Assert.Equal([StorefrontField.Mode, StorefrontField.Payment], (await PlaceAsync(OwnChannelTestKit.Pickup())).InvalidFields);

        // The least amount counts the products without the fee, and only for a delivery.
        await ChangeSettingsAsync(s => { s.OffersPickup = true; s.AcceptsCash = true; });
        var small = Delivery() with { ShownTotal = 145m, Lines = [new OwnChannelCartLine(OwnChannelTestKit.Ayran, 3, null, null)] };
        Assert.Equal(StorefrontOrderOutcome.BelowMinimum, (await PlaceAsync(small)).Outcome);
        Assert.Equal(StorefrontOrderOutcome.Placed, (await PlaceAsync(small with { Mode = OrderFulfillmentMode.CustomerPickup, ShownTotal = 120m })).Outcome);
    }

    /// <summary>WAS-410: only a brand the restaurant ticked, and always which one.</summary>
    [Fact]
    public async Task AMealCard_IsTakenOnlyOfABrandTheRestaurantTakes()
    {
        var order = Delivery() with { Payment = PaymentMethod.MealCard, MealCard = MealCardBrand.Multinet, CashGiven = 500m };
        // None is ticked, so a meal card is no way to pay here.
        Assert.Equal([StorefrontField.Payment], (await PlaceAsync(order)).InvalidFields);

        await ChangeSettingsAsync(s => s.MealCards = OwnChannelMealCards.Join([MealCardBrand.Edenred, MealCardBrand.Multinet]));
        foreach (var brand in new MealCardBrand?[] { null, MealCardBrand.Pluxee, MealCardBrand.Tokenflex, (MealCardBrand)99 })
            Assert.Equal([StorefrontField.MealCard], (await PlaceAsync(order with { MealCard = brand })).InvalidFields);
        Assert.Empty(await OrdersAsync());

        var placed = await PlaceAsync(order);

        // As a platform's order says it: still to be collected, whose card, and nothing about its form or about cash.
        var stored = Assert.Single(await OrdersAsync());
        Assert.Equal((PaymentMethod.MealCard, PaymentStatus.Pending, MealCardBrand.Multinet), (stored.PaymentMethod, stored.PaymentStatus, stored.MealCardBrand));
        Assert.Equal((null, null), (stored.MealCardForm, stored.CashGiven));
        var status = (await StatusAsync(_host.AlphaId, placed.StatusKey))!;
        Assert.Equal((PaymentMethod.MealCard, MealCardBrand.Multinet, null), (status.Payment, status.MealCard, status.Cash));

        // A brand sent along with another way to pay is not stored.
        Assert.Equal(StorefrontOrderOutcome.Placed, (await PlaceAsync(order with { SubmissionKey = Guid.NewGuid().ToString("N"), Payment = PaymentMethod.CreditCard })).Outcome);
        Assert.Equal((null, null), (await OrdersAsync()).Where(o => o.PaymentMethod == PaymentMethod.CreditCard).Select(o => (o.MealCardBrand, o.CashGiven)).Single());
    }

    /// <summary>WAS-410: less than the total, or no amount, is refused at its field. The change is never stored.</summary>
    [Fact]
    public async Task Cash_TheChangeFollowsTheOrdersTotal()
    {
        foreach (var wrong in new[] { decimal.MinusOne, 0m, 384.99m, OwnChannelLimits.CashGiven + 0.01m })
            Assert.Equal([StorefrontField.CashGiven], (await PlaceAsync(Delivery() with { CashGiven = wrong })).InvalidFields);
        Assert.Empty(await OrdersAsync());

        // The delivery fee is in the total.
        var exact = await PlaceAsync(Delivery() with { CashGiven = 385m });
        Assert.Equal((385m, 0m), CashOf(await StatusAsync(_host.AlphaId, exact.StatusKey)));

        var placed = await PlaceAsync(Delivery() with { CashGiven = 500m, CustomerPhone = "0532 000 00 02" });
        Assert.Equal((500m, 115m), CashOf(await StatusAsync(_host.AlphaId, placed.StatusKey)));

        await ChangeTotalAsync(450m);
        Assert.Equal((500m, 50m), CashOf(await StatusAsync(_host.AlphaId, placed.StatusKey)));
        // More than the customer said they would bring: nobody knows now what they will hand over.
        await ChangeTotalAsync(500.01m);
        Assert.Null((await StatusAsync(_host.AlphaId, placed.StatusKey))!.Cash);

        var silent = await PlaceAsync(Delivery() with { CustomerPhone = "0532 000 00 03" });
        Assert.Null((await StatusAsync(_host.AlphaId, silent.StatusKey))!.Cash);

        static (decimal, decimal)? CashOf(StorefrontOrderStatus? status) => status?.Cash is { } cash ? (cash.Given, cash.Change) : null;

        async Task ChangeTotalAsync(decimal total)
        {
            await using var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct);
            await db.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.TotalAmount, total), Ct);
        }
    }

    /// <summary>WAS-410: meal cards alone are a way to pay. What is not one of the offered brands is not stored.</summary>
    [Fact]
    public async Task MealCardsAlone_AreEnoughForAPublishedPage()
    {
        var settings = Service<IOwnChannelSettingsService>();
        var stored = (await settings.GetAsync(_host.AlphaId, Ct)).Settings;
        Assert.Empty(stored.MealCards);
        var cardsOnly = stored with { AcceptsCash = false, AcceptsCard = false, MealCards = [MealCardBrand.Paye, MealCardBrand.Tokenflex, MealCardBrand.Multinet, (MealCardBrand)99] };

        Assert.True((await settings.SaveAsync(_host.AlphaId, OwnChannelSetupStep.Delivery, cardsOnly, Ct)).Succeeded);

        var saved = await settings.GetAsync(_host.AlphaId, Ct);
        Assert.Empty(saved.Missing);
        Assert.Equal([MealCardBrand.Multinet, MealCardBrand.Paye], saved.Settings.MealCards);
        Assert.Equal([StorefrontField.Payment], (await PlaceAsync(OwnChannelTestKit.Pickup())).InvalidFields);
        Assert.Equal([OwnChannelProblem.NoPayment], (await settings.SaveAsync(_host.AlphaId, OwnChannelSetupStep.Delivery, cardsOnly with { MealCards = [MealCardBrand.Tokenflex] }, Ct)).Problems);
    }

    [Fact]
    public async Task APhoneNumber_HasAFewOrdersWaitingAtMost()
    {
        for (var i = 0; i < OwnChannelLimits.WaitingOrdersPerPhone; i++)
            Assert.Equal(StorefrontOrderOutcome.Placed, (await PlaceAsync(OwnChannelTestKit.Pickup())).Outcome);

        Assert.Equal(StorefrontOrderOutcome.TooManyWaiting, (await PlaceAsync(OwnChannelTestKit.Pickup() with { CustomerPhone = "+90 532 000 0001" })).Outcome);
        Assert.Equal(StorefrontOrderOutcome.Placed, (await PlaceAsync(OwnChannelTestKit.Pickup() with { CustomerPhone = "0532 000 00 02" })).Outcome);

        // An answered order makes room again.
        await using (var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct))
            await db.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.Preparing), Ct);
        Assert.Equal(StorefrontOrderOutcome.Placed, (await PlaceAsync(OwnChannelTestKit.Pickup())).Outcome);
    }

    [Fact]
    public async Task OnlyTheOrdersOwnKey_AtItsOwnRestaurant_OpensItsStatus()
    {
        var placed = await PlaceAsync(OwnChannelTestKit.Pickup());

        var status = (await StatusAsync(_host.AlphaId, placed.StatusKey))!;
        Assert.Equal((OrderStatus.New, 360m, "0212 000 00 00", "Kurgu Caddesi 1"), (status.Status, status.Total, status.RestaurantPhone, status.PickupAddress));
        Assert.Equal(["Karışık Pizza", "Ayran"], status.Lines.Select(l => l.Name));

        Assert.Null(await StatusAsync(_host.BetaId, placed.StatusKey));
        var orderId = (await OrdersAsync()).Single().Id;
        var changed = placed.StatusKey![..^1] + (placed.StatusKey[^1] == '0' ? '1' : '0');
        foreach (var key in new[] { null, "", orderId.ToString(), orderId.ToString("N"), changed, placed.StatusKey + "00" })
            Assert.Null(await StatusAsync(_host.AlphaId, key));

        // An old order's page ends, and a platform order has none.
        await using (var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct))
            await db.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.ReceivedAt, DateTime.UtcNow.AddDays(-4)), Ct);
        Assert.Null(await StatusAsync(_host.AlphaId, placed.StatusKey));
    }

    [Fact]
    public async Task ThePageIsPublished_OnlyWhenNothingIsMissing_AndAPublishedPageStaysComplete()
    {
        await OwnChannelTestKit.SetRightAsync(_host, _host.BetaId, true);
        var settings = Service<IOwnChannelSettingsService>();

        await using (var central = _host.Central.CreateContext())
        {
            central.OwnChannelRequests.Add(OwnChannelTestKit.Request(_host.BetaId, OwnChannelRequestStatus.Approved));
            await central.SaveChangesAsync(Ct);
        }

        var publishing = Service<IOwnChannelPublishingService>();
        var empty = await publishing.PublishAsync(_host.BetaId, Ct);
        Assert.Equal(
            [OwnChannelProblem.NoProduct, OwnChannelProblem.NoFulfillment, OwnChannelProblem.NoContactPhone, OwnChannelProblem.NoOpeningHours],
            empty.Missing);

        var complete = (await settings.GetAsync(_host.AlphaId, Ct)).Settings;
        foreach (var step in new[] { OwnChannelSetupStep.Delivery, OwnChannelSetupStep.Phone, OwnChannelSetupStep.Hours })
            Assert.True((await settings.SaveAsync(_host.BetaId, step, complete, Ct)).Succeeded);
        Assert.Equal([OwnChannelProblem.NoProduct], (await publishing.PublishAsync(_host.BetaId, Ct)).Missing);
        var category = await Service<ICatalogService>().AddCategoryAsync(_host.BetaId, "İçecek", Ct);
        Assert.True((await Service<ICatalogService>().SaveProductAsync(
            _host.BetaId, new CatalogProductInput(null, 0, category.Id!.Value, "Su", null, 10m, []), Ct)).Succeeded);
        Assert.Equal(OwnChannelPublishOutcome.Published, (await publishing.PublishAsync(_host.BetaId, Ct)).Outcome);

        Assert.Equal([OwnChannelProblem.NoDeliveryArea], (await settings.SaveAsync(_host.BetaId, OwnChannelSetupStep.Delivery, complete with { DeliveryAreas = [] }, Ct)).Problems);
        Assert.Equal(2, (await settings.GetAsync(_host.BetaId, Ct)).Settings.DeliveryAreas.Count);
        // A step saves and judges its own fields only.
        var wrong = complete with { ContactPhone = "ara beni", DeliveryFee = -1m };
        Assert.Equal([OwnChannelProblem.ContactPhoneInvalid], (await settings.SaveAsync(_host.BetaId, OwnChannelSetupStep.Phone, wrong, Ct)).Problems);
        Assert.Equal([OwnChannelProblem.DeliveryAmountInvalid], (await settings.SaveAsync(_host.BetaId, OwnChannelSetupStep.Delivery, wrong, Ct)).Problems);
        Assert.True((await settings.SaveAsync(_host.BetaId, OwnChannelSetupStep.Hours, wrong, Ct)).Succeeded);
        Assert.Equal((complete.ContactPhone, complete.DeliveryFee), ((await settings.GetAsync(_host.BetaId, Ct)).Settings is var kept ? (kept.ContactPhone, kept.DeliveryFee) : default));

        // A hidden menu is not this form's fault: the phone number of a published page can still be corrected.
        await using (var db = await _host.Tenants.CreateAsync(_host.BetaId, Ct))
            await db.CatalogProducts.ExecuteUpdateAsync(s => s.SetProperty(p => p.IsHidden, true), Ct);
        Assert.True((await settings.SaveAsync(_host.BetaId, OwnChannelSetupStep.Phone, complete with { ContactPhone = "0212 111 11 11" }, Ct)).Succeeded);
        Assert.Equal([OwnChannelProblem.NoProduct], (await settings.GetAsync(_host.BetaId, Ct)).Missing);
    }

    /// <summary>Without the installation's release settings no right and no published page takes an order.</summary>
    [Fact]
    public async Task WithoutTheReleaseSettings_ThePageIsClosed()
    {
        await using var host = await TenantSessionWebHost.StartAsync(
            configuration: new Dictionary<string, string?> { ["Wasla:OwnChannel:Enabled"] = "true" });
        await OwnChannelTestKit.OpenAsync(host, host.AlphaId);
        await using var scope = host.Services.CreateAsyncScope();

        Assert.Null(await scope.ServiceProvider.GetRequiredService<IOwnChannelStorefront>().ReadAsync(host.AlphaId, Ct));
        Assert.Equal([OwnChannelProblem.NotReleased], (await scope.ServiceProvider.GetRequiredService<IOwnChannelPublishingService>().PublishAsync(host.AlphaId, Ct)).Missing);
    }

    [Fact]
    public async Task TwoPeople_EditingOneProduct_DoNotOverwriteEachOther()
    {
        var catalog = Service<ICatalogService>();
        var read = (await catalog.GetProductAsync(_host.AlphaId, OwnChannelTestKit.Pizza, Ct))!;

        // A sold-out switch is not part of the form and does not refuse it.
        await catalog.SetSoldOutAsync(_host.AlphaId, OwnChannelTestKit.Pizza, true, Ct);
        Assert.True((await catalog.SaveProductAsync(_host.AlphaId, Edit(read) with { Name = "Birinci", OptionGroups = [] }, Ct)).Succeeded);
        Assert.Equal(CatalogProblem.ChangedMeanwhile, (await catalog.SaveProductAsync(_host.AlphaId, Edit(read) with { Name = "İkinci" }, Ct)).Problem);

        var now = (await catalog.GetProductAsync(_host.AlphaId, OwnChannelTestKit.Pizza, Ct))!;
        Assert.Equal(("Birinci", true, 0), (now.Name, now.IsSoldOut, now.OptionGroups.Count));
        // Another restaurant cannot reach it by its id.
        Assert.Equal(CatalogProblem.NotFound, (await catalog.RemoveProductAsync(_host.BetaId, OwnChannelTestKit.Pizza, Ct)).Problem);
        Assert.Null(await catalog.GetProductAsync(_host.BetaId, OwnChannelTestKit.Pizza, Ct));
    }

    [Fact]
    public async Task AProductThatCannotBeOrdered_IsNotSaved()
    {
        var catalog = Service<ICatalogService>();
        var good = Edit((await catalog.GetProductAsync(_host.AlphaId, OwnChannelTestKit.Pizza, Ct))!);
        var size = good.OptionGroups[0];
        (CatalogProblem Problem, CatalogProductInput Input)[] refused =
        [
            (CatalogProblem.NameRequired, good with { Name = " " }),
            (CatalogProblem.NameTooLong, good with { Name = new string('a', OwnChannelLimits.ProductName + 1) }),
            (CatalogProblem.PriceInvalid, good with { Price = null }),
            (CatalogProblem.PriceInvalid, good with { Price = 0m }),
            (CatalogProblem.PriceInvalid, good with { Price = 10.005m }),
            (CatalogProblem.OptionGroupInvalid, good with { OptionGroups = [size with { Options = [] }] }),
            (CatalogProblem.OptionInvalid, good with { OptionGroups = [size with { Options = [new CatalogOptionInput(null, "", 1m)] }] }),
            (CatalogProblem.ChoiceRuleInvalid, good with { OptionGroups = [size with { MinChoices = 2, MaxChoices = 1 }] }),
            (CatalogProblem.ChoiceRuleInvalid, good with { OptionGroups = [size with { MinChoices = 1, MaxChoices = 3 }] }),
            (CatalogProblem.NotFound, good with { CategoryId = Guid.NewGuid() })
        ];

        foreach (var (problem, input) in refused)
            Assert.Equal(problem, (await catalog.SaveProductAsync(_host.AlphaId, input, Ct)).Problem);
        var category = (await catalog.ListAsync(_host.AlphaId, Ct)).Single();
        Assert.Equal(CatalogProblem.CategoryNotEmpty, (await catalog.RemoveCategoryAsync(_host.AlphaId, category.Id, Ct)).Problem);
        Assert.True((await catalog.MoveProductAsync(_host.AlphaId, OwnChannelTestKit.Ayran, up: true, Ct)).Succeeded);
        Assert.Equal(["Ayran", "Karışık Pizza"], (await catalog.ListAsync(_host.AlphaId, Ct)).Single().Products.Select(p => p.Name));
    }

    [Theory]
    [InlineData("2027-01-04 10:59", false)] // Monday 11:00-23:00
    [InlineData("2027-01-04 11:00", true)]
    [InlineData("2027-01-04 23:00", false)]
    [InlineData("2027-01-08 23:59", true)] // Friday 18:00-02:00
    [InlineData("2027-01-09 01:59", true)]
    [InlineData("2027-01-09 02:00", false)]
    [InlineData("2027-01-10 04:00", true)] // Sunday, all day
    public void TheOpeningHours_ReachIntoTheNextDay(string localTime, bool open)
    {
        var hours = OwnChannelOpeningHours.Parse("1=11:00-23:00;5=18:00-02:00;0=00:00-00:00;x;6=25:00-26:00");

        Assert.Equal(open, hours.IsOpenAt(DateTime.Parse(localTime, System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal("0=00:00-00:00;1=11:00-23:00;5=18:00-02:00", hours.ToString());
    }

    /// <summary>385.00 with the fee of 25.00.</summary>
    private static StorefrontOrderRequest Delivery() => OwnChannelTestKit.Pickup() with
    {
        Mode = OrderFulfillmentMode.RestaurantCourier,
        Area = OwnChannelTestKit.Area,
        Address = "Deneme Sokak 5",
        Directions = "Zil bozuk",
        ShownTotal = 385m
    };

    private static CatalogProductInput Edit(CatalogProductView p) => new(
        p.Id, p.Version, p.CategoryId, p.Name, p.Description, p.Price,
        p.OptionGroups.Select(g => new CatalogOptionGroupInput(
            g.Id, g.Name, g.MinChoices, g.MaxChoices, g.Options.Select(o => new CatalogOptionInput(o.Id, o.Name, o.ExtraPrice)).ToList())).ToList());

    private T Service<T>() where T : notnull => _host.Services.CreateScope().ServiceProvider.GetRequiredService<T>();

    private Task<StorefrontOrderResult> PlaceAsync(StorefrontOrderRequest request, Guid? tenantId = null) =>
        Service<IOwnChannelStorefront>().PlaceOrderAsync(tenantId ?? _host.AlphaId, request, Ct);

    private Task<StorefrontOrderStatus?> StatusAsync(Guid tenantId, string? key) => Service<IOwnChannelStorefront>().ReadOrderAsync(tenantId, key, Ct);

    private async Task ChangeSettingsAsync(Action<OwnChannelSettings> change)
    {
        await using var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct);
        change(await db.OwnChannelSettings.SingleAsync(Ct));
        await db.SaveChangesAsync(Ct);
    }

    private async Task<List<Order>> OrdersAsync()
    {
        await using var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct);
        return await db.Orders.AsNoTracking().Include(o => o.Items).ThenInclude(i => i.Options).ToListAsync(Ct);
    }
}
