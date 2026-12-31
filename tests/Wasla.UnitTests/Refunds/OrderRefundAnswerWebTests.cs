using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.Realtime;

namespace Wasla.UnitTests.Refunds;

/// <summary>WAS-379: who may answer a refund request over HTTP, and what reaches the service. The real pipeline and policies.</summary>
public sealed class OrderRefundAnswerWebTests
{
    private static readonly Guid Order = Guid.NewGuid();
    private static readonly Guid Request = Guid.NewGuid();
    private static readonly Guid First = Guid.NewGuid();
    private static readonly Guid Second = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(UserRole.Owner, true)]
    [InlineData(UserRole.Manager, true)]
    [InlineData(UserRole.Cashier, true)]
    [InlineData(UserRole.Kitchen, false)]
    [InlineData(UserRole.Viewer, false)]
    public async Task OnlyOwnerManagerAndCashier_Answer(UserRole role, bool mayAnswer)
    {
        var service = new Recording();
        await using var host = await StartAsync(service);
        var user = host.SeedUser(host.AlphaId, "refund@test.local", role);
        using var client = host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(user.Email);
        client.Cookies[CookieRequestCultureProvider.DefaultCookieName] = Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture("tr-TR")));
        var token = await client.AntiforgeryTokenAsync("/orders");

        var response = await PostAsync(client, token, [new("accept", First.ToString()), new("reject", Second.ToString()), new("reasons", "5003"), new("note", " Kontrol edildi. "), new("amount", "120.50")]);

        if (!mayAnswer)
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Empty(service.Commands);
            return;
        }

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var answer = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(("Trendyol Go cevabınızı aldı.", "success"), (answer.GetProperty("message").GetString(), answer.GetProperty("tone").GetString()));
        var (tenant, command) = Assert.Single(service.Commands);
        Assert.Equal((host.AlphaId, Order, Request, user.Id), (tenant, command.OrderId, command.RequestId, command.AnsweredByUserId));
        // Turkish pages write 120,50; the amount is read with its point all the same.
        Assert.Equal((120.50m, "Kontrol edildi."), (command.AmountShown, command.Note));
        Assert.Equal([new OrderRefundItemAnswer(First, OrderRefundAnswer.Accept), new OrderRefundItemAnswer(Second, OrderRefundAnswer.Reject, 5003)], command.Items);
    }

    /// <summary>Each result has its own words and tells the page whether something was sent.</summary>
    [Fact]
    public async Task EveryResult_HasWords()
    {
        var service = new Recording();
        await using var host = await StartAsync(service);
        using var client = host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(host.SeedUser(host.AlphaId, "refund@test.local", UserRole.Cashier).Email);
        var token = await client.AntiforgeryTokenAsync("/orders");
        var said = new HashSet<string>(StringComparer.Ordinal);

        foreach (var outcome in Enum.GetValues<OrderRefundAnswerOutcome>())
        {
            service.Outcome = outcome;
            var response = await PostAsync(client, token, [new("accept", First.ToString()), new("amount", "1.00")]);
            var answer = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            var message = answer.GetProperty("message").GetString()!;

            Assert.DoesNotContain("Orders.Refund", message, StringComparison.Ordinal);
            Assert.DoesNotContain("{0}", message, StringComparison.Ordinal);
            Assert.True(said.Add(message), $"{outcome} says the same as another result.");
            Assert.Equal(outcome is OrderRefundAnswerOutcome.Done or OrderRefundAnswerOutcome.Partly or OrderRefundAnswerOutcome.Unclear, response.IsSuccessStatusCode);
            Assert.Equal(outcome is OrderRefundAnswerOutcome.NotReached or OrderRefundAnswerOutcome.Busy, answer.GetProperty("keepsChoices").GetBoolean());
        }
    }

    [Fact]
    public async Task AFormThatCannotBeRead_OrWithoutItsToken_OrForAnotherRestaurantsOrder_NeverReachesTheService()
    {
        var service = new Recording();
        await using var host = await StartAsync(service);
        using var client = host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(host.SeedUser(host.AlphaId, "refund@test.local", UserRole.Owner).Email);
        var token = await client.AntiforgeryTokenAsync("/orders");
        KeyValuePair<string, string> accept = new("accept", First.ToString());

        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(client, token, [accept, new("amount", "120,50")])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(client, token, [accept, new("amount", "-5")])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(client, token, [new("reject", First.ToString())])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(client, token, [new("accept", "7")])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(client, null, [accept])).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(client, token, [accept], Guid.NewGuid())).StatusCode);

        Assert.Empty(service.Commands);
    }

    private static async Task<TenantSessionWebHost> StartAsync(Recording service)
    {
        var host = await TenantSessionWebHost.StartAsync(configureServices: services =>
        {
            services.RemoveAll<IOrderRefundAnswerService>();
            services.AddSingleton<IOrderRefundAnswerService>(service);
        });
        host.Tenants.Seed(host.AlphaId, db =>
        {
            var order = PrintServices.Order(Order, host.AlphaId, "REFUND-1");
            order.Platform = FoodPlatform.TrendyolYemek;
            db.Orders.Add(order);
        });
        return host;
    }

    private static Task<HttpResponseMessage> PostAsync(TenantSessionClient client, string? token, IEnumerable<KeyValuePair<string, string>> form, Guid? order = null)
    {
        List<KeyValuePair<string, string>> headers = [new("X-Requested-With", "XMLHttpRequest")];
        if (token is not null)
            headers.Add(new("RequestVerificationToken", token));
        return client.SendAsync(HttpMethod.Post, $"/orders/{order ?? Order}/refunds/{Request}/answer", new FormUrlEncodedContent(form), headers);
    }

    private sealed class Recording : IOrderRefundAnswerService
    {
        public List<(Guid Tenant, OrderRefundAnswerCommand Command)> Commands { get; } = [];

        public OrderRefundAnswerOutcome Outcome { get; set; } = OrderRefundAnswerOutcome.Done;

        public Task<OrderRefundAnswerOutcome> AnswerAsync(Guid tenantId, OrderRefundAnswerCommand command, CancellationToken ct)
        {
            Commands.Add((tenantId, command));
            return Task.FromResult(Outcome);
        }
    }
}
