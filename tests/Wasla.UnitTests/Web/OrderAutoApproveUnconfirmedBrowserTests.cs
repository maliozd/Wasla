using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;
using Xunit;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-178 in a real headless browser against <see cref="TenantVisualWebHost"/> with fictional orders: a New order whose
/// automatic acceptance has an unknown result shows the note to check the order on the platform's panel, instead of
/// Approve and Reject, on the Live Screen card, in the order detail and in the Orders table; a card changes to the note
/// and back as the order's state changes. Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrderAutoApproveUnconfirmedBrowserTests : IAsyncLifetime
{
    private static readonly Guid PlainOrderId = TenantVisualWebHost.DetailOrderId;
    private static readonly Guid UnconfirmedOrderId = Guid.Parse("84000000-0000-4000-8000-0000000000e1");
    private static readonly Guid ChangingOrderId = Guid.Parse("84000000-0000-4000-8000-0000000000e2");

    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: AddOrders);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task TheLiveScreenCard_ShowsTheNote_InsteadOfApproveAndReject()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", ct);
        await LoadAsync(browser, "/orders/live-display", "#ordersLiveScreenHost", ct);

        var card = await NoteAsync(browser, "#ordersLiveScreenHost", UnconfirmedOrderId, ct);
        Assert.Equal("Kabul doğrulanamadı", card.Title);
        Assert.StartsWith("Otomatik kabulün sonucu belli değil.", card.Text, StringComparison.Ordinal);
        Assert.Equal("status", card.Role);
        Assert.True(card.Visible, "The note is not visible.");
        Assert.Equal(0, card.Actions);
        Assert.True(await HasActionAsync(browser, "#ordersLiveScreenHost", "approve", PlainOrderId, ct), "Another New order lost its Approve.");
    }

    [Fact]
    public async Task TheOrderDetail_AndTheOrdersTable_ShowTheNote_InsteadOfApproveAndReject()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", ct);
        await LoadAsync(browser, "/orders/live-display", "#ordersLiveScreenHost", ct);

        await browser.EvaluateAsync<bool>($"(() => {{ window.WaslaOrders.liveDetailModal.open('{UnconfirmedOrderId}', null); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('#ordersLiveDetailModal.show .wasla-live-detail[data-order-id=\"{UnconfirmedOrderId}\"]')", TimeSpan.FromSeconds(10), ct),
            (_host.ServerErrors ?? "") + " The detail did not open.");
        var detail = await NoteAsync(browser, "#ordersLiveDetailModal .wasla-live-detail__actions", null, ct);
        Assert.Equal("Kabul doğrulanamadı", detail.Title);
        Assert.Equal(0, detail.Actions);

        // The Orders table opens on Türkiye's today. The orders were seeded a minute or two before now, so a run that
        // reaches this line just after Türkiye midnight would find them under yesterday: ask for yesterday and today.
        var today = OrdersReceivedAtQueryRange.GetTurkeyLocalToday();
        var range = $"startDate={OrdersReceivedAtQueryRange.FormatWebDate(today.AddDays(-1))}&endDate={OrdersReceivedAtQueryRange.FormatWebDate(today)}";
        await LoadAsync(browser, "/orders?" + range, "#ordersTableHost", ct);
        var row = await NoteAsync(browser, "#ordersTableHost", UnconfirmedOrderId, ct);
        Assert.Equal("Kabul doğrulanamadı", row.Title);
        Assert.Equal(0, row.Actions);
        Assert.True(await HasActionAsync(browser, "#ordersTableHost", "approve", PlainOrderId, ct), "Another New order lost its Approve.");
    }

    [Fact]
    public async Task ACard_ChangesToTheNote_AndBack_AsTheOrderChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", ct);
        await LoadAsync(browser, "/orders/live-display", "#ordersLiveScreenHost", ct);
        Assert.True(await HasActionAsync(browser, "#ordersLiveScreenHost", "approve", ChangingOrderId, ct), "The order did not start with Approve.");

        await UpdateOrderAsync(ChangingOrderId, OrderStatus.New, OrderAutoApproveState.Unconfirmed, ct);
        await RefreshAsync(browser, ct);
        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('#ordersLiveScreenHost [data-order-id=\"{ChangingOrderId}\"] .wasla-orders-actions-note')", TimeSpan.FromSeconds(10), ct),
            "The card did not change to the note.");
        Assert.False(await HasActionAsync(browser, "#ordersLiveScreenHost", "approve", ChangingOrderId, ct), "Approve stayed on the card.");

        // The provider reported the order accepted: the note goes, and the preparing order's action comes.
        await UpdateOrderAsync(ChangingOrderId, OrderStatus.Preparing, null, ct);
        await RefreshAsync(browser, ct);
        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('#ordersLiveScreenHost [data-order-action=\"mark-ready\"][data-order-id=\"{ChangingOrderId}\"]')", TimeSpan.FromSeconds(10), ct),
            "The accepted order did not get its action.");
        Assert.False(await browser.EvaluateAsync<bool>(
            $"!!document.querySelector('#ordersLiveScreenHost [data-order-id=\"{ChangingOrderId}\"] .wasla-orders-actions-note')", ct), "The note stayed on the accepted order.");
    }

    [Fact]
    public async Task InArabic_TheNoteIsTranslated_AndItsMarkSitsOnTheStartSide()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("ar-SA", ct);
        await LoadAsync(browser, "/orders/live-display", "#ordersLiveScreenHost", ct);

        var note = await NoteAsync(browser, "#ordersLiveScreenHost", UnconfirmedOrderId, ct);
        Assert.Equal("لم يتم تأكيد القبول", note.Title);
        Assert.Equal("rtl", await browser.EvaluateAsync<string>("document.documentElement.getAttribute('dir') || getComputedStyle(document.body).direction", ct));
        Assert.Equal("3px", await browser.EvaluateAsync<string>(
            $"getComputedStyle(document.querySelector('#ordersLiveScreenHost [data-order-id=\"{UnconfirmedOrderId}\"] .wasla-orders-actions-note')).borderRightWidth", ct));
    }

    private sealed record Note(string Title, string Text, string Role, bool Visible, int Actions);

    private static async Task<Note> NoteAsync(HeadlessChromium browser, string scope, Guid? orderId, CancellationToken ct)
    {
        var container = orderId is { } id ? $"{scope} [data-order-id=\"{id}\"]" : scope;
        var selector = $"{container} .wasla-orders-actions-note";
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{selector}')", TimeSpan.FromSeconds(10), ct), $"No note in {container}.");
        var values = await browser.EvaluateAsync<string[]>($$"""
            (() => {
              const note = document.querySelector('{{selector}}');
              const scope = note.closest('[data-order-id]') || note.closest('.wasla-live-detail__actions') || note.parentElement;
              const actions = scope.querySelectorAll('[data-order-action="approve"], [data-order-action="reject"]').length;
              const box = note.getBoundingClientRect();
              return [
                note.querySelector('.wasla-orders-actions-note__title').textContent.trim(),
                note.querySelector('.wasla-orders-actions-note__text').textContent.trim(),
                note.getAttribute('role') || '',
                String(box.width > 0 && box.height > 0),
                String(actions)
              ];
            })()
            """, ct);
        return new Note(values[0], values[1], values[2], values[3] == "true", int.Parse(values[4]));
    }

    private static Task<bool> HasActionAsync(HeadlessChromium browser, string scope, string action, Guid orderId, CancellationToken ct) =>
        browser.EvaluateAsync<bool>($"!!document.querySelector('{scope} [data-order-action=\"{action}\"][data-order-id=\"{orderId}\"]')", ct);

    private async Task LoadAsync(HeadlessChromium browser, string path, string host, CancellationToken ct)
    {
        await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct);
        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('{host} [data-order-action=\"approve\"][data-order-id=\"{PlainOrderId}\"]')", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + $" {path} did not render its orders.");
    }

    private static async Task RefreshAsync(HeadlessChromium browser, CancellationToken ct) =>
        await browser.EvaluateAsync<bool>("WaslaOrders.liveStore.requestRefresh().then(() => true)", ct);

    private async Task UpdateOrderAsync(Guid orderId, OrderStatus status, OrderAutoApproveState? state, CancellationToken ct)
    {
        DateTime? acceptedAt = status == OrderStatus.New ? null : DateTime.UtcNow;
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.InternalStatus, status)
            .SetProperty(o => o.AutoApproveState, state)
            .SetProperty(o => o.AcceptedAt, acceptedAt)
            .SetProperty(o => o.ChangeVersion, o => o.ChangeVersion + 1), ct);
    }

    private async Task<HeadlessChromium> BrowserAsync(string culture, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync(culture, 1440, 900, mobile: false, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the unconfirmed acceptance checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>("(() => { localStorage.clear(); localStorage.setItem('Wasla.liveScreen.viewMode', 'board'); return true; })()", ct);
        });
    }

    private static void AddOrders(TenantDbContext db, DateTime now)
    {
        db.Orders.AddRange(
            Order(UnconfirmedOrderId, "YS-48290", now, OrderAutoApproveState.Unconfirmed),
            Order(ChangingOrderId, "YS-48291", now, null));
    }

    private static Order Order(Guid id, string code, DateTime now, OrderAutoApproveState? state) => new()
    {
        Id = id,
        Platform = FoodPlatform.Yemeksepeti,
        ExternalOrderId = code,
        ExternalOrderCode = code,
        IdempotencyKey = $"{FoodPlatform.Yemeksepeti}:{code}",
        StoreId = TenantVisualWebHost.StoreIdOf(FoodPlatform.Yemeksepeti),
        SupplierId = TenantVisualWebHost.SupplierIdOf(FoodPlatform.Yemeksepeti),
        InternalStatus = OrderStatus.New,
        PlatformStatus = "Created",
        AutoApproveState = state,
        AutoApproveCallStartedAt = state is null ? null : now.AddSeconds(-40),
        CustomerName = "Derya Polat",
        CustomerPhone = "+90 500 000 00 09",
        CustomerAddress = "Örnek Mah. Deneme Sok. No: 5, Kadıköy / İstanbul",
        TotalAmount = 210m,
        PaymentMethod = PaymentMethod.OnlinePayment,
        PaymentStatus = PaymentStatus.Paid,
        CreatedAtPlatform = now.AddMinutes(-1),
        ReceivedAt = now.AddMinutes(-1),
        RawPayloadJson = "{}",
        ChangeVersion = 1,
        Items = [new OrderItem { ProductName = "Mercimek Çorbası", Quantity = 2, UnitPrice = 105m, TotalPrice = 210m }]
    };
}
