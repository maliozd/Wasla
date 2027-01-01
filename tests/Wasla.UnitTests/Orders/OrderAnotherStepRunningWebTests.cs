using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.Realtime;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-383: a press that met another running step of the same order (<see cref="OrderActionResult.AnotherStepRunningKey"/>)
/// answers with its own message key on every order action, and every page that sends order actions carries its text. The
/// claim itself is tested on SQL Server (<see cref="OrderActionConcurrencySqlServerTests"/>).
/// </summary>
public sealed class OrderAnotherStepRunningWebTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryOrderAction_AnswersThatAnotherStepIsRunning_AndEveryPageKnowsTheText()
    {
        await using var host = await TenantSessionWebHost.StartAsync(configureServices: services =>
        {
            services.RemoveAll<IOrderActionService>();
            services.AddSingleton<IOrderActionService, BusyOrder>();
            services.RemoveAll<IOrderItemRemovalService>();
            services.AddSingleton<IOrderItemRemovalService, BusyOrder>();
        });
        var orderId = Guid.NewGuid();
        host.Tenants.Seed(host.AlphaId, db => db.Orders.Add(PrintServices.Order(orderId, host.AlphaId, "BUSY-1")));
        var user = host.SeedUser(host.AlphaId, "owner-busy@test.local", UserRole.Owner);
        using var client = host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(user.Email);
        var token = await client.AntiforgeryTokenAsync("/orders/live-display");

        foreach (var action in new[]
                 {
                     "approve", "reject", "mark-ready", "hand-to-courier", "mark-delivered", "remove-items", "remove-items/retry", "tell-platform", "cancel"
                 })
        {
            var response = await client.SendAsync(
                HttpMethod.Post,
                $"/orders/{orderId}/{action}",
                new FormUrlEncodedContent([]),
                [new("RequestVerificationToken", token), new("X-Requested-With", "XMLHttpRequest")]);

            var message = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("message").GetString();
            Assert.Equal((action, HttpStatusCode.BadRequest, "ordersAnotherStepRunning"), (action, response.StatusCode, message));
        }

        foreach (var page in new[] { "/orders", "/orders/live-display", $"/orders/details/{orderId}" })
        {
            var html = await (await client.GetAsync(page)).Content.ReadAsStringAsync(Ct);
            Assert.True(html.Contains("ordersAnotherStepRunning", StringComparison.Ordinal), $"{page} has no text for a press that met another step.");
            Assert.DoesNotContain("Orders.AnotherStepRunning", html, StringComparison.Ordinal);
        }
    }

    /// <summary>An order on which another step is always running.</summary>
    private sealed class BusyOrder : IOrderActionService, IOrderItemRemovalService
    {
        private static readonly Task<OrderActionResult> Busy = Task.FromResult(new OrderActionResult(false, OrderActionResult.AnotherStepRunningKey));

        public Task<bool> TryUpdateStatusAsync(Guid tenantId, Guid orderId, OrderStatus newStatus, CancellationToken ct) => Task.FromResult(false);
        public Task<OrderActionResult> TryApproveAsync(Guid tenantId, Guid orderId, CancellationToken ct) => Busy;
        public Task<OrderActionResult> TryAutoApproveAsync(Guid tenantId, Guid orderId, CancellationToken ct) => Busy;
        public Task<OrderActionResult> TryRejectAsync(Guid tenantId, Guid orderId, int? reasonId, CancellationToken ct) => Busy;
        public Task<OrderActionResult> MarkReadyForPickupAsync(Guid tenantId, Guid orderId, CancellationToken ct) => Busy;
        public Task<OrderActionResult> MarkOnTheWayAsync(Guid tenantId, Guid orderId, CancellationToken ct) => Busy;
        public Task<OrderActionResult> MarkDeliveredAsync(Guid tenantId, Guid orderId, CancellationToken ct) => Busy;
        public Task<OrderActionResult> TryRemoveItemsAsync(
            Guid tenantId, Guid orderId, IReadOnlyList<OrderItemRemovalChoice> choices, string? itemsToken, CancellationToken ct, bool customerAgreed = false) => Busy;
        public Task<OrderActionResult> TryRemoveItemsAgainAsync(Guid tenantId, Guid orderId, CancellationToken ct) => Busy;
        public Task<OrderActionResult> TryCancelAcceptedAsync(Guid tenantId, Guid orderId, int? reasonId, CancellationToken ct) => Busy;
        public Task<OrderActionResult> TellPlatformAgainAsync(Guid tenantId, Guid orderId, CancellationToken ct) => Busy;
    }
}
