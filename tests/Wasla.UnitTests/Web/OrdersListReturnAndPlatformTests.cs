using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Localization;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;
using Wasla.Web.Models.Orders;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-322: the Orders list leads to an order's details and back to the same list (filters, page and row), and its
/// platform filter names each platform in the page's language. "Back to orders" accepts only the local Orders list, so
/// the details page cannot be turned into a link to another page or host. The pages are rendered by the real controllers
/// and views (<see cref="TenantVisualWebHost"/>) over seeded fake orders.
/// </summary>
public sealed partial class OrdersListReturnAndPlatformTests
{
    private static readonly string[] Cultures = ["tr-TR", "en-US", "ar-SA", "ru-RU"];

    [Theory]
    [InlineData("/orders", "/orders")]
    [InlineData("/orders?status=Delivered&page=2&pageSize=50", "/orders?status=Delivered&page=2&pageSize=50")]
    [InlineData("/orders?search=TY-1#order-81000000-0000-4000-8000-0000000000a1", "/orders?search=TY-1#order-81000000-0000-4000-8000-0000000000a1")]
    [InlineData("/orders#order-81000000-0000-4000-8000-0000000000a1", "/orders#order-81000000-0000-4000-8000-0000000000a1")]
    // A fragment that does not name an order row is dropped; the list itself is kept.
    [InlineData("/orders?page=2#javascript:alert(1)", "/orders?page=2")]
    [InlineData("/orders?page=2#order-not-a-guid", "/orders?page=2")]
    public void ResolveReturnUrl_KeepsTheLocalOrdersList(string returnUrl, string expected) =>
        Assert.Equal(expected, OrderListUrlHelper.ResolveReturnUrl(returnUrl));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://evil.example/orders")]
    [InlineData("//evil.example/orders")]
    [InlineData("/\\evil.example")]
    [InlineData("/orders\\..\\dashboard")]
    [InlineData("/ordersX")]
    [InlineData("/orders/details/81000000-0000-4000-8000-0000000000a1")]
    [InlineData("/orders/live-display")]
    [InlineData("/dashboard")]
    [InlineData("orders")]
    [InlineData("/orders?x=1\r\nLocation: https://evil.example")]
    [InlineData("/orders?x=a b")]
    [InlineData("javascript:alert(1)")]
    public void ResolveReturnUrl_FallsBackToTheList_ForAnythingElse(string? returnUrl) =>
        Assert.Equal("/orders", OrderListUrlHelper.ResolveReturnUrl(returnUrl));

    [Fact]
    public void ResolveReturnUrl_RefusesAnOverlongAddress() =>
        Assert.Equal("/orders", OrderListUrlHelper.ResolveReturnUrl("/orders?search=" + new string('a', 2100)));

    [Fact]
    public void DetailsHref_CarriesTheListAndTheRow_AndResolvesBackToThem()
    {
        var id = Guid.Parse("81000000-0000-4000-8000-0000000000a1");
        var filters = new OrderFilterViewModel
        {
            Platform = FoodPlatform.TrendyolYemek,
            Status = OrderStatus.Delivered,
            StartDate = new DateOnly(2026, 12, 1),
            EndDate = new DateOnly(2026, 12, 20),
            Search = "Ayşe & Co",
            SortBy = "totalAmount",
            SortDirection = "asc",
            Page = 3,
            PageSize = 50
        };

        var href = OrderListUrlHelper.BuildDetailsHref("/orders", filters, id);

        Assert.StartsWith($"/orders/details/{id:D}?returnUrl=", href, StringComparison.Ordinal);
        var returnUrl = Uri.UnescapeDataString(href[(href.IndexOf("returnUrl=", StringComparison.Ordinal) + "returnUrl=".Length)..]);
        Assert.Equal(OrderListUrlHelper.Build("/orders", filters) + "#order-" + id.ToString("D"), returnUrl);
        Assert.Equal(returnUrl, OrderListUrlHelper.ResolveReturnUrl(returnUrl));
        Assert.Contains("page=3", returnUrl, StringComparison.Ordinal);
        Assert.Contains("pageSize=50", returnUrl, StringComparison.Ordinal);
        Assert.Contains("status=Delivered", returnUrl, StringComparison.Ordinal);
        Assert.Contains("search=Ay%C5%9Fe%20%26%20Co", returnUrl, StringComparison.Ordinal);
    }

    [Fact]
    public void StatusChipLinks_KeepEveryOtherFilter_AndReturnToPageOne()
    {
        var filters = new OrderFilterViewModel
        {
            Platform = FoodPlatform.Yemeksepeti,
            Status = OrderStatus.New,
            Search = "TY",
            SortBy = "customerName",
            SortDirection = "asc",
            Page = 4,
            PageSize = 100
        };

        var delivered = OrderListUrlHelper.BuildWithStatus("/orders", filters, OrderStatus.Delivered);
        var all = OrderListUrlHelper.BuildWithStatus("/orders", filters, null);

        Assert.Equal("/orders?platform=Yemeksepeti&status=Delivered&search=TY&page=1&pageSize=100&sortBy=customerName&sortDirection=asc", delivered);
        Assert.Equal("/orders?platform=Yemeksepeti&search=TY&page=1&pageSize=100&sortBy=customerName&sortDirection=asc", all);
        Assert.Equal(OrderStatus.New, filters.Status);
        Assert.Equal(4, filters.Page);
    }

    [Fact]
    public async Task OrdersList_LinksEachRowToItsDetails_WhoseBackLinkReturnsToTheSameListAndRow()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        using var client = await SignedInClientAsync(host, "tr-TR", ct);
        var (start, end) = WideRange();
        var list = $"/orders?platform=Yemeksepeti&startDate={start}&endDate={end}&page=1&pageSize=50&sortBy=totalAmount&sortDirection=asc";

        var html = await PageAsync(client, host, list, ct);

        var id = TenantVisualWebHost.DetailOrderId;
        var expectedReturn = $"/orders?platform=Yemeksepeti&startDate={start}&endDate={end}&page=1&pageSize=50&sortBy=totalAmount&sortDirection=asc#order-{id:D}";
        var href = $"/orders/details/{id:D}?returnUrl={Uri.EscapeDataString(expectedReturn)}";
        Assert.Contains($"id=\"order-{id:D}\"", html, StringComparison.Ordinal);
        Assert.Contains($"href=\"{href}\"", html, StringComparison.Ordinal);

        var details = await PageAsync(client, host, href, ct);
        Assert.Equal(expectedReturn, BackHref(details));

        // Opened without a list (a bookmark, the Dashboard), it goes back to the plain list.
        Assert.Equal("/orders", BackHref(await PageAsync(client, host, $"/orders/details/{id:D}", ct)));
        Assert.Null(host.ServerErrors);
    }

    [Theory]
    [InlineData("https://evil.example/orders")]
    [InlineData("//evil.example")]
    [InlineData("/dashboard")]
    [InlineData("/orders/live-display")]
    public async Task OrderDetails_IgnoresAReturnAddressThatIsNotTheOrdersList(string returnUrl)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        using var client = await SignedInClientAsync(host, "en-US", ct);

        var details = await PageAsync(client, host, $"/orders/details/{TenantVisualWebHost.DetailOrderId:D}?returnUrl={Uri.EscapeDataString(returnUrl)}", ct);

        Assert.Equal("/orders", BackHref(details));
        // The address only ever appears percent-encoded inside the page's own links (the language menu keeps the URL),
        // never as a link target.
        Assert.DoesNotMatch("href=\"(https?:)?//evil", details);
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task OrdersList_NamesPlatformsInThePageLanguage_InTheFilterAndOnEveryRow()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        var (start, end) = WideRange();

        foreach (var culture in Cultures)
        {
            using var client = await SignedInClientAsync(host, culture, ct);
            var resources = Resources(culture);
            var html = await PageAsync(client, host, $"/orders?startDate={start}&endDate={end}&platform=TrendyolYemek", ct);

            var select = Element(html, "<select id=\"platformSelect\"", "</select>");
            // The filter's list has no room for the full name: the short one ("Trendyol Go").
            Assert.Contains($"<option value=\"TrendyolYemek\" selected>{resources["Orders.PlatformTrendyolGoShort"]}</option>", select, StringComparison.Ordinal);
            Assert.Contains($"<option value=\"Yemeksepeti\">{resources["Orders.PlatformYemeksepeti"]}</option>", select, StringComparison.Ordinal);
            // Never the enum name as the visible text.
            Assert.DoesNotContain(">TrendyolYemek<", select, StringComparison.Ordinal);

            // Rows show the shared platform logo, named by its label (and tooltip) in the page language.
            var rows = PlatformNames().Matches(Element(html, "<tbody>", "</tbody>")).Select(m => m.Groups[1].Value).ToList();
            Assert.NotEmpty(rows);
            Assert.All(rows, name => Assert.Equal(resources["Orders.PlatformTrendyolGo"], name));
        }

        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task OrdersList_HeadsItsTableWithTheResultCount_AndCountsEveryStatusChip()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        using var client = await SignedInClientAsync(host, "tr-TR", ct);
        var (start, end) = WideRange();

        var html = await PageAsync(client, host, $"/orders?startDate={start}&endDate={end}&status=Delivered", ct);

        // Two delivered orders are seeded (today and yesterday).
        Assert.Contains("<h2 class=\"wasla-orders-summary__count\">2 sipariş</h2>", html, StringComparison.Ordinal);
        var chips = Element(html, "<div class=\"wasla-orders-chips\"", "</div>");
        Assert.Equal(1 + Enum.GetValues<OrderStatus>().Length, Regex.Matches(chips, "class=\"wasla-orders-chip[ \"]").Count);
        Assert.Single(Regex.Matches(chips, "aria-current=\"true\""));
        Assert.Contains($"is-selected\" href=\"/orders?status=Delivered&startDate={start}&endDate={end}&page=1", chips, StringComparison.Ordinal);

        // The seed: New 1, Preparing 2, Ready 1, On the way 1, Delivered 2, Cancelled 1, Failed 0; All is their sum,
        // whatever the chosen status.
        Assert.Equal([8, 1, 2, 1, 1, 2, 1, 0], ChipCounts(chips));

        // The refreshed fragment carries the same counts for the chips.
        var fragment = await PageAsync(client, host, $"/orders/table?startDate={start}&endDate={end}&status=Delivered", ct);
        Assert.Contains("data-status-counts=\"{\"All\":8,\"New\":1,\"Preparing\":2,\"ReadyForPickup\":1,\"OnTheWay\":1,\"Delivered\":2,\"Cancelled\":1,\"Failed\":0}\"",
            fragment, StringComparison.Ordinal);

        // The counts follow the other filters: Trendyol GO only.
        var trendyol = Element(await PageAsync(client, host, $"/orders?startDate={start}&endDate={end}&platform=TrendyolYemek", ct),
            "<div class=\"wasla-orders-chips\"", "</div>");
        Assert.Equal([4, 0, 1, 0, 1, 2, 0, 0], ChipCounts(trendyol));

        // An unusable date filter lists nothing and counts nothing.
        var invalidPage = await PageAsync(client, host, "/orders?startDate=2026-12-20&endDate=2026-12-01", ct);
        var invalid = Element(invalidPage, "<div class=\"wasla-orders-chips\"", "</div>");
        Assert.Empty(ChipCounts(invalid));
        Assert.Equal(1 + Enum.GetValues<OrderStatus>().Length, Regex.Matches(invalid, "data-status-count=\"[A-Za-z]+\" hidden").Count);
        Assert.DoesNotContain("data-status-counts=\"{", invalidPage, StringComparison.Ordinal);
        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// WAS-318: a customer pickup is marked "Gel Al" beside its platform on the Orders list, its details page and the
    /// details the Live Screen loads, in every culture, with the sentence as its tooltip. Courier orders and orders whose
    /// mode is unknown carry no marker.
    /// </summary>
    [Fact]
    public async Task APickupOrder_IsMarked_OnTheListAndItsDetails_InEveryCulture()
    {
        var ct = TestContext.Current.CancellationToken;
        var pickupId = Guid.Parse("81000000-0000-4000-8000-0000000000f1");
        var courierId = Guid.Parse("81000000-0000-4000-8000-0000000000f2");
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, now) =>
        {
            var pickup = ContentsOrder("TY-91001", now.AddMinutes(-3), [("Tavuk Pilav", 1)]);
            pickup.Id = pickupId;
            pickup.FulfillmentMode = OrderFulfillmentMode.CustomerPickup;
            pickup.CustomerAddress = string.Empty;
            var courier = ContentsOrder("TY-91002", now.AddMinutes(-4), [("Ayran", 1)]);
            courier.Id = courierId;
            courier.FulfillmentMode = OrderFulfillmentMode.PlatformCourier;
            db.Orders.Add(pickup);
            db.Orders.Add(courier);
        });
        var (start, end) = WideRange();

        foreach (var culture in Cultures)
        {
            using var client = await SignedInClientAsync(host, culture, ct);
            var resources = Resources(culture);
            var marker = $"<span class=\"wasla-fulfillment-badge wasla-fulfillment-badge--pickup\" data-fulfillment-badge=\"CustomerPickup\" title=\"{resources["Orders.Fulfillment.PickupHint"]}\">";
            var label = $"<span class=\"wasla-fulfillment-badge__text\">{resources["Orders.Fulfillment.Pickup"]}</span>";

            var rows = Element(await PageAsync(client, host, $"/orders?startDate={start}&endDate={end}", ct), "<tbody>", "</tbody>");
            Assert.Contains(marker, Row(rows, "TY-91001"), StringComparison.Ordinal);
            Assert.Contains(label, Row(rows, "TY-91001"), StringComparison.Ordinal);
            Assert.DoesNotContain("data-fulfillment-badge", Row(rows, "TY-91002"), StringComparison.Ordinal);
            Assert.DoesNotContain("data-fulfillment-badge", Row(rows, "YS-48211"), StringComparison.Ordinal);
            Assert.Single(Regex.Matches(rows, "data-fulfillment-badge="));

            foreach (var path in new[] { $"/orders/details/{pickupId:D}", $"/orders/{pickupId:D}/detail-panel", $"/orders/{pickupId:D}/detail-panel?view=window" })
            {
                var html = await PageAsync(client, host, path, ct);
                Assert.Contains(marker, html, StringComparison.Ordinal);
                Assert.Contains(label, html, StringComparison.Ordinal);
            }

            foreach (var path in new[] { $"/orders/details/{courierId:D}", $"/orders/{courierId:D}/detail-panel", $"/orders/{courierId:D}/detail-panel?view=window", $"/orders/{TenantVisualWebHost.DetailOrderId:D}/detail-panel" })
                Assert.DoesNotContain("data-fulfillment-badge", await PageAsync(client, host, path, ct), StringComparison.Ordinal);
        }

        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// WAS-320: a ready Yemeksepeti pickup offers "Picked up by customer" on the Orders list and in its details, which
    /// show the pickup code and time the platform sent. WAS-315: a ready Trendyol GO pickup offers it too. A ready courier
    /// order offers nothing, as before.
    /// </summary>
    [Fact]
    public async Task AReadyYemeksepetiPickup_OffersPickedUp_AndItsDetailsShowTheCodeAndTime()
    {
        var ct = TestContext.Current.CancellationToken;
        var pickupId = Guid.Parse("81000000-0000-4000-8000-0000000000f3");
        var courierId = Guid.Parse("81000000-0000-4000-8000-0000000000f4");
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, now) =>
        {
            var pickup = YemeksepetiOrder(ContentsOrder("YS-92001", now.AddMinutes(-8), [("Hardal Burger", 1)]));
            pickup.Id = pickupId;
            pickup.InternalStatus = OrderStatus.ReadyForPickup;
            pickup.FulfillmentMode = OrderFulfillmentMode.CustomerPickup;
            pickup.PickupCode = "P-4821";
            pickup.PickupAt = now.AddMinutes(12);
            var trendyolPickup = ContentsOrder("TY-92002", now.AddMinutes(-9), [("Ayran", 1)]);
            trendyolPickup.InternalStatus = OrderStatus.ReadyForPickup;
            trendyolPickup.FulfillmentMode = OrderFulfillmentMode.CustomerPickup;
            var courier = YemeksepetiOrder(ContentsOrder("YS-92003", now.AddMinutes(-10), [("Lahmacun", 1)]));
            courier.Id = courierId;
            courier.InternalStatus = OrderStatus.ReadyForPickup;
            courier.FulfillmentMode = OrderFulfillmentMode.PlatformCourier;
            db.Orders.AddRange(pickup, trendyolPickup, courier);
        });
        var (start, end) = WideRange();

        foreach (var culture in Cultures)
        {
            using var client = await SignedInClientAsync(host, culture, ct);
            var resources = Resources(culture);
            var button = $"data-order-action=\"mark-delivered\"";

            var rows = Element(await PageAsync(client, host, $"/orders?startDate={start}&endDate={end}", ct), "<tbody>", "</tbody>");
            Assert.Contains(button, Row(rows, "YS-92001"), StringComparison.Ordinal);
            Assert.Contains(resources["Orders.MarkPickedUp"], Row(rows, "YS-92001"), StringComparison.Ordinal);
            // WAS-315: a ready Trendyol GO pickup is completed by the restaurant too.
            Assert.Contains(button, Row(rows, "TY-92002"), StringComparison.Ordinal);
            Assert.DoesNotContain(button, Row(rows, "YS-92003"), StringComparison.Ordinal);

            // The panel shows one pickup row (code and time, each with its label) in place of the address row.
            var panel = await PageAsync(client, host, $"/orders/{pickupId:D}/detail-panel", ct);
            Assert.Contains(button, panel, StringComparison.Ordinal);
            Assert.Contains($"<dt>{resources["Orders.Details.PickupSection"]}</dt>", panel, StringComparison.Ordinal);
            Assert.Contains($"{resources["Orders.Details.PickupCode"]}:</span>", panel, StringComparison.Ordinal);
            Assert.Contains("P-4821", panel, StringComparison.Ordinal);
            Assert.Contains($"{resources["Orders.Details.PickupTime"]}:</span>", panel, StringComparison.Ordinal);
            Assert.Equal(1, Occurrences(panel, "wasla-live-detail__fact--pickup\""));
            Assert.DoesNotContain("wasla-live-detail__fact--address", panel, StringComparison.Ordinal);

            // The side window of the list says them once above the products, beside the action; no address row.
            var window = await PageAsync(client, host, $"/orders/{pickupId:D}/detail-panel?view=window", ct);
            Assert.Contains(button, window, StringComparison.Ordinal);
            AssertPickup(window, layouts: 1);

            // The order's page says them in the box of the Ready step, and in its phone layout like the window.
            var details = await PageAsync(client, host, $"/orders/details/{pickupId:D}", ct);
            Assert.Contains(button, details, StringComparison.Ordinal);
            AssertPickup(details, layouts: 2);

            void AssertPickup(string html, int layouts)
            {
                Assert.Equal(layouts, Occurrences(html, "data-pickup>"));
                Assert.Equal(layouts, Occurrences(html, "data-pickup-code"));
                Assert.Equal(layouts, Occurrences(html, "data-pickup-time"));
                Assert.Equal(layouts, Occurrences(html, $">{resources["Orders.Details.PickupCode"]}</span>"));
                Assert.Equal(layouts, Occurrences(html, $">{resources["Orders.Details.PickupTime"]}</span>"));
                Assert.Contains("P-4821", html, StringComparison.Ordinal);
                Assert.DoesNotContain("data-order-address", html, StringComparison.Ordinal);
            }

            // A delivery order keeps its address and says nothing about a pickup.
            foreach (var path in new[] { $"/orders/details/{courierId:D}", $"/orders/{courierId:D}/detail-panel?view=window" })
            {
                var courierDetails = await PageAsync(client, host, path, ct);
                Assert.Contains($"<dt>{resources["Orders.Details.Address"]}</dt>", courierDetails, StringComparison.Ordinal);
                Assert.Contains("data-order-address", courierDetails, StringComparison.Ordinal);
                Assert.DoesNotContain("data-pickup", courierDetails, StringComparison.Ordinal);
            }
            var courierPanel = await PageAsync(client, host, $"/orders/{courierId:D}/detail-panel", ct);
            Assert.Contains("wasla-live-detail__fact--address", courierPanel, StringComparison.Ordinal);
            Assert.DoesNotContain("data-pickup", courierPanel, StringComparison.Ordinal);

            // The Focus panel says it once above the products, and its customer part has no address.
            var focus = await PageAsync(client, host, $"/orders/{pickupId:D}/detail-panel?view=focus", ct);
            Assert.Contains(button, focus, StringComparison.Ordinal);
            Assert.Equal(1, Occurrences(focus, "data-pickup-code"));
            Assert.Equal(1, Occurrences(focus, "data-pickup-time"));
            Assert.Contains(resources["Orders.Details.PickupCode"], focus, StringComparison.Ordinal);
            Assert.Contains("P-4821", focus, StringComparison.Ordinal);
            Assert.DoesNotContain("wasla-focus-order__address", focus, StringComparison.Ordinal);
            var courierFocus = await PageAsync(client, host, $"/orders/{courierId:D}/detail-panel?view=focus", ct);
            Assert.Contains("wasla-focus-order__address", courierFocus, StringComparison.Ordinal);
            Assert.DoesNotContain("data-pickup", courierFocus, StringComparison.Ordinal);
        }

        Assert.Null(host.ServerErrors);
    }

    private static Wasla.Domain.Entities.TenantDb.Order YemeksepetiOrder(Wasla.Domain.Entities.TenantDb.Order order)
    {
        order.Platform = FoodPlatform.Yemeksepeti;
        order.IdempotencyKey = $"Yemeksepeti:{order.ExternalOrderId}";
        order.StoreId = TenantVisualWebHost.StoreIdOf(FoodPlatform.Yemeksepeti);
        order.SupplierId = TenantVisualWebHost.SupplierIdOf(FoodPlatform.Yemeksepeti);
        return order;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OrdersList_ShowsTheOrderContents_NeverTheCustomer(bool nameHiddenOnTheReceipt)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, now) =>
        {
            if (nameHiddenOnTheReceipt)
                db.TenantOperationalSettings.Single().ReceiptTemplateSettingsJson = "{\"showCustomerName\":false,\"showCustomerPhone\":false}";
            db.Orders.Add(ContentsOrder("TY-90001", now.AddMinutes(-3), [("Tavuk Pilav", 1)]));
            db.Orders.Add(ContentsOrder("TY-90002", now.AddMinutes(-4), []));
            db.Orders.Add(ContentsOrder("TY-90003", now.AddMinutes(-5),
                [("Çok uzun adlı ev yapımı fırın sütlaç, tarçınlı ve fındıklı, büyük porsiyon", 3), ("Ayran", 1)]));
        });
        var (start, end) = WideRange();

        foreach (var culture in Cultures)
        {
            using var client = await SignedInClientAsync(host, culture, ct);
            var resources = Resources(culture);
            var more = (int n) => resources["Orders.List.MoreItems"].Replace("{0}", n.ToString(CultureInfo.GetCultureInfo(culture)), StringComparison.Ordinal);
            var list = $"/orders?startDate={start}&endDate={end}";

            var page = await PageAsync(client, host, list, ct);
            var fragment = await PageAsync(client, host, $"/orders/table?startDate={start}&endDate={end}", ct);
            Assert.Contains($"<th scope=\"col\">{resources["Orders.List.OrderContents"]}</th>", page, StringComparison.Ordinal);

            foreach (var (path, html) in new[] { (list, page), ("/orders/table", fragment) })
            {
                var rows = Element(html, "<tbody>", "</tbody>");
                foreach (var name in new[] { "Zeynep Kaya", "Can Demir", "Elif Şahin", "Burak Yılmaz", "Ece Koç", "Hidden Person" })
                    Assert.False(rows.Contains(name, StringComparison.Ordinal), $"{culture} {path}: {name} shown");
                Assert.DoesNotContain("5551112233", rows, StringComparison.Ordinal);

                // Seeded: three lines (Adana Kebap ×2, Ayran ×2, Künefe ×1): the first and "+2", lines not quantities.
                var seeded = Contents(Row(rows, "YS-48211"));
                Assert.Equal($"Adana Kebap {more(2)}", seeded.Title);
                Assert.Equal("Adana Kebap", seeded.Item);
                Assert.Equal(more(2), seeded.More);

                // One item: its name only.
                var single = Contents(Row(rows, "TY-90001"));
                Assert.Equal("Tavuk Pilav", single.Title);
                Assert.Equal("Tavuk Pilav", single.Item);
                Assert.Null(single.More);

                // A long name keeps its whole text in the tooltip.
                var longName = Contents(Row(rows, "TY-90003"));
                Assert.Equal($"Çok uzun adlı ev yapımı fırın sütlaç, tarçınlı ve fındıklı, büyük porsiyon {more(1)}", longName.Title);

                // No items: a dash, named for screen readers.
                var empty = Row(rows, "TY-90002");
                Assert.Contains($"wasla-orders-contents--empty\" title=\"{resources["Orders.List.NoItems"]}\"", empty, StringComparison.Ordinal);
                Assert.Contains($"<span class=\"visually-hidden\">{resources["Orders.List.NoItems"]}</span>", empty, StringComparison.Ordinal);
            }
        }

        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task WithTheNameHidden_TheSearchMatchesOnlyTheOrderCode()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) =>
            db.TenantOperationalSettings.Single().ReceiptTemplateSettingsJson = "{\"showCustomerName\":false}");
        using var client = await SignedInClientAsync(host, "tr-TR", ct);
        var resources = Resources("tr-TR");
        var (start, end) = WideRange();
        var list = $"/orders?startDate={start}&endDate={end}";

        // The seeded order YS-48211 belongs to Zeynep Kaya, phone 5551112233 (every seeded order has that phone).
        foreach (var term in new[] { "Zeynep", "Kaya", "5551112233", "1112233" })
        {
            foreach (var path in new[] { list, $"/orders/table?startDate={start}&endDate={end}" })
            {
                var html = await PageAsync(client, host, $"{path}&search={Uri.EscapeDataString(term)}", ct);
                Assert.DoesNotContain("class=\"wasla-orders-row\"", html, StringComparison.Ordinal);
                Assert.Contains(resources["Orders.NoFilteredOrdersFound"], html, StringComparison.Ordinal);
            }
        }

        // The chips count nothing for a name or phone search either.
        var byName = Element(await PageAsync(client, host, $"{list}&search=Zeynep", ct), "<div class=\"wasla-orders-chips\"", "</div>");
        Assert.Equal([0, 0, 0, 0, 0, 0, 0, 0], ChipCounts(byName));

        var byCode = await PageAsync(client, host, $"{list}&search=48211", ct);
        Assert.Single(Regex.Matches(byCode, "class=\"wasla-orders-row\""));
        Assert.Equal([1, 1, 0, 0, 0, 0, 0, 0], ChipCounts(Element(byCode, "<div class=\"wasla-orders-chips\"", "</div>")));
        Assert.Contains("YS-48211", byCode, StringComparison.Ordinal);

        // The search box says what it searches.
        Assert.Contains($"placeholder=\"{resources["Orders.History.SearchPlaceholderCodeOnly"]}\"", byCode, StringComparison.Ordinal);

        // A customer sort is ignored: newest order first, as by default, and no header link offers it.
        var sorted = await PageAsync(client, host, $"{list}&sortBy=customerName&sortDirection=asc", ct);
        var byDefault = await PageAsync(client, host, list, ct);
        Assert.Equal(RowCodes(byDefault), RowCodes(sorted));
        Assert.DoesNotContain("sortBy=customerName", sorted, StringComparison.Ordinal);
        Assert.Contains("<input type=\"hidden\" name=\"sortBy\" value=\"orderedAt\" />", sorted, StringComparison.Ordinal);
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task WithTheNameShown_TheSearchIsUnchanged_AndACustomerSortStillFallsBackToTheOrderTime()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        using var client = await SignedInClientAsync(host, "tr-TR", ct);
        var resources = Resources("tr-TR");
        var (start, end) = WideRange();
        var list = $"/orders?startDate={start}&endDate={end}";

        var byName = await PageAsync(client, host, $"{list}&search=Zeynep", ct);
        Assert.Equal(["YS-48211"], RowCodes(byName));
        Assert.Equal(8, RowCodes(await PageAsync(client, host, $"{list}&search=5551112233", ct)).Count);
        Assert.Contains($"placeholder=\"{resources["Orders.History.SearchPlaceholder"]}\"", byName, StringComparison.Ordinal);
        // The search does not look at products.
        Assert.Empty(RowCodes(await PageAsync(client, host, $"{list}&search=Adana", ct)));

        // The list has no customer column, so a customer sort from an old link is the default order.
        var sorted = await PageAsync(client, host, $"{list}&sortBy=customerName&sortDirection=asc", ct);
        Assert.Equal(RowCodes(await PageAsync(client, host, list, ct)), RowCodes(sorted));
        Assert.Contains("<input type=\"hidden\" name=\"sortBy\" value=\"orderedAt\" />", sorted, StringComparison.Ordinal);
        Assert.Contains("<input type=\"hidden\" name=\"sortDirection\" value=\"desc\" />", sorted, StringComparison.Ordinal);
        Assert.DoesNotContain("sortBy=customerName", sorted, StringComparison.Ordinal);
        Assert.Null(host.ServerErrors);
    }

    private static List<int> ChipCounts(string chips) =>
        ChipCount().Matches(chips).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();

    [GeneratedRegex("<span class=\"wasla-orders-chip__count\" data-status-count=\"[A-Za-z]+\">(\\d+)</span>")]
    private static partial Regex ChipCount();

    private static List<string> RowCodes(string html) =>
        RowLinks().Matches(html).Select(m => m.Groups[1].Value).ToList();

    [GeneratedRegex("class=\"wasla-table__link wasla-orders-row__link\" href=\"[^\"]*\">([^<]+)</a>")]
    private static partial Regex RowLinks();

    private static string Row(string rows, string code)
    {
        var at = rows.IndexOf($">{code}</a>", StringComparison.Ordinal);
        Assert.True(at >= 0, $"{code} not listed");
        var start = rows.LastIndexOf("<tr ", at, StringComparison.Ordinal);
        return rows[start..rows.IndexOf("</tr>", at, StringComparison.Ordinal)];
    }

    private static (string Title, string Item, string? More) Contents(string row)
    {
        var match = ContentsCell().Match(row);
        Assert.True(match.Success, "no contents");
        return (match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Success ? match.Groups[3].Value : null);
    }

    [GeneratedRegex("<span class=\"wasla-orders-contents\" title=\"([^\"]+)\">\\s*<span class=\"wasla-orders-contents__item\" dir=\"auto\">([^<]+)</span>\\s*(?:<span class=\"wasla-orders-contents__more\">([^<]+)</span>)?")]
    private static partial Regex ContentsCell();

    private static Wasla.Domain.Entities.TenantDb.Order ContentsOrder(string code, DateTime placedUtc, (string Name, int Quantity)[] items) => new()
    {
        Id = Guid.NewGuid(),
        Platform = FoodPlatform.TrendyolYemek,
        ExternalOrderId = code,
        ExternalOrderCode = code,
        IdempotencyKey = $"TrendyolYemek:{code}",
        StoreId = TenantVisualWebHost.StoreIdOf(FoodPlatform.TrendyolYemek),
        SupplierId = TenantVisualWebHost.SupplierIdOf(FoodPlatform.TrendyolYemek),
        InternalStatus = OrderStatus.Delivered,
        PlatformStatus = "Delivered",
        CustomerName = "Hidden Person",
        CustomerPhone = "5550000000",
        CustomerAddress = "Moda Cd. 12",
        TotalAmount = 100m,
        CreatedAtPlatform = placedUtc,
        ReceivedAt = placedUtc,
        AcceptedAt = placedUtc.AddMinutes(1),
        RawPayloadJson = "{}",
        Items = items.Select((item, index) => new Wasla.Domain.Entities.TenantDb.OrderItem
        {
            ProductName = item.Name, Quantity = item.Quantity, UnitPrice = 10m, TotalPrice = 10m * item.Quantity, Sequence = index
        }).ToList()
    };

    [GeneratedRegex("<span class=\"platform-badge [^\"]*\" role=\"img\" aria-label=\"([^\"]+)\" title=\"\\1\">")]
    private static partial Regex PlatformNames();

    [GeneratedRegex("<a class=\"wasla-od-back\" href=\"([^\"]*)\" data-order-details-back>")]
    private static partial Regex BackLink();

    private static string BackHref(string detailsHtml)
    {
        // One in the page's wide layout and one in its phone layout, to the same place.
        var links = BackLink().Matches(detailsHtml).Select(match => match.Groups[1].Value).ToList();
        Assert.True(links.Count == 2, $"{links.Count} Back to orders links");
        return Assert.Single(links.Distinct());
    }

    private static string Element(string html, string start, string end)
    {
        var from = html.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"{start} not found");
        var to = html.IndexOf(end, from, StringComparison.Ordinal);
        Assert.True(to > from, $"{end} not found after {start}");
        return html[from..to];
    }

    /// <summary>A few days around today in Türkiye, so every seeded order is in range whatever the hour.</summary>
    private static (string Start, string End) WideRange()
    {
        var today = OrdersReceivedAtQueryRange.GetTurkeyLocalToday();
        return (today.AddDays(-3).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            today.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    private static async Task<HttpClient> SignedInClientAsync(TenantVisualWebHost host, string culture, CancellationToken ct)
    {
        var cookies = new CookieContainer();
        var client = new HttpClient(new HttpClientHandler { CookieContainer = cookies, UseCookies = true }) { BaseAddress = host.BaseAddress };
        (await client.GetAsync(TenantVisualWebHost.SignInPath, ct)).EnsureSuccessStatusCode();
        cookies.Add(host.BaseAddress, new Cookie(
            CookieRequestCultureProvider.DefaultCookieName,
            Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)))));
        return client;
    }

    private static async Task<string> PageAsync(HttpClient client, TenantVisualWebHost host, string path, CancellationToken ct)
    {
        using var response = await client.GetAsync(path, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: HTTP {(int)response.StatusCode}; {host.ServerErrors}");
        return WebUtility.HtmlDecode(body);
    }

    private static int Occurrences(string text, string value) =>
        (text.Length - text.Replace(value, string.Empty, StringComparison.Ordinal).Length) / value.Length;

    private static Dictionary<string, string> Resources(string culture)
    {
        var path = TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var element in XDocument.Load(path).Root!.Elements("data"))
            values.TryAdd(element.Attribute("name")!.Value, element.Element("value")?.Value ?? string.Empty);
        return values;
    }
}
