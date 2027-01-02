using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Api.Controllers;
using Wasla.Api.Couriers;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Couriers;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.Deliveries;

namespace Wasla.UnitTests.Couriers;

/// <summary>
/// WAS-428 over HTTP, through the real Api pipeline and registrations (<see cref="TenantSessionApiHost"/>): who is let in,
/// what a courier can reach, the limits, the version and the contract's codes (docs/orders/courier-app-api.md). The
/// platforms are the mocks. Names, numbers, addresses and codes are fictional.
/// </summary>
public sealed class CourierAppApiTests : IAsyncLifetime
{
    private const string AppHost = "courier-api.wasla.local";
    private const string Base = "/courier/v1";
    private const string VersionHeader = "X-Courier-App-Version";
    private static readonly Guid Nobody = Guid.Parse("42800000-0000-4000-8000-000000000428");

    private DirectoryInfo _keys = null!;
    private TenantSessionWebHost _web = null!;
    private TenantSessionApiHost _api = null!;
    private DeliveryTestKit _restaurant = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        _keys = Directory.CreateTempSubdirectory("wasla-courier-api-keys-");
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_api is not null)
            await _api.DisposeAsync();
        if (_web is not null)
            await _web.DisposeAsync();
        try { _keys.Delete(recursive: true); } catch (IOException) { }
    }

    private async Task StartAsync(Dictionary<string, string?>? configuration = null)
    {
        _web = await TenantSessionWebHost.StartAsync(_keys);
        var settings = new Dictionary<string, string?> { ["CourierApp:Hosts:0"] = AppHost };
        foreach (var (key, value) in configuration ?? [])
            settings[key] = value;
        _api = await TenantSessionApiHost.StartAsync(_web, _keys, settings, CourierTestKit.UseTestKey);
        _restaurant = new DeliveryTestKit(_web.Tenants) { TenantId = _web.AlphaId };
        ChangeTenant(_web.AlphaId, t => t.CourierPackage = CourierPackage.Basic);
    }

    // ---- One whole trip ------------------------------------------------------------------------------------------------

    /// <summary>The example of the contract: connect, refuse one, leave with one, a mistaken report taken back, then handed over.</summary>
    [Fact]
    public async Task OneTrip_FromTheCodeToTheDoor()
    {
        await StartAsync();
        var code = await AddCourierAsync(_web.AlphaId);
        var typed = new { code = $"{code.Digits[..3]} {code.Digits[3..]}" };

        var seen = await JsonAsync(await SendAsync(HttpMethod.Post, "/connection/preview", null, typed));
        var connected = await JsonAsync(await SendAsync(HttpMethod.Post, "/connection", null, typed));
        // Before the connection two names and nothing else.
        Assert.Equal(["courier.name", "restaurant.name"], seen.EnumerateObject().SelectMany(part => part.Value.EnumerateObject().Select(f => $"{part.Name}.{f.Name}")));
        foreach (var part in new[] { "courier", "restaurant" })
            Assert.Equal(connected.GetProperty(part).GetProperty("name").GetString(), seen.GetProperty(part).GetProperty("name").GetString());

        var token = connected.GetProperty("token").GetString()!;
        Assert.Equal("Okan Örnek", connected.GetProperty("courier").GetProperty("name").GetString());
        Assert.False(string.IsNullOrEmpty(connected.GetProperty("restaurant").GetProperty("name").GetString()));
        Assert.Equal(
            connected.GetProperty("restaurant").GetRawText(),
            (await JsonAsync(await SendAsync(HttpMethod.Get, "/connection", token))).GetProperty("restaurant").GetRawText());

        var refused = await _restaurant.AssignAsync(code.CourierId, await _restaurant.OrderAsync());
        var package = await _restaurant.AssignAsync(code.CourierId, await _restaurant.OrderAsync());
        var list = await JsonAsync(await SendAsync(HttpMethod.Get, "/packages", token));
        Assert.Equal(JsonValueKind.Null, list.GetProperty("trip").ValueKind);
        Assert.Equal(["given", "given"], list.GetProperty("packages").EnumerateArray().Select(p => p.GetProperty("state").GetString()));
        var first = list.GetProperty("packages")[0];
        Assert.Equal(("trendyol_go", "Kurgu M.", "Deneme Sokağı 1"), (
            first.GetProperty("platform").GetString(),
            first.GetProperty("customer").GetProperty("name").GetString(),
            first.GetProperty("customer").GetProperty("address").GetProperty("text").GetString()));
        Assert.EndsWith("Z", list.GetProperty("serverTime").GetString(), StringComparison.Ordinal);
        Assert.EndsWith("Z", first.GetProperty("assignedAt").GetString(), StringComparison.Ordinal);

        await StepAsync(token, $"/packages/{refused}/refuse", new { operationId = Guid.NewGuid(), reason = "vehicle_problem" });
        var trip = await StepAsync(token, "/trips", new { operationId = Guid.NewGuid(), packageIds = new[] { package, refused } });
        Assert.Equal(["left", "state_changed"], trip.GetProperty("packages").EnumerateArray().Select(p => p.GetProperty("result").GetString()));

        var mistake = Guid.NewGuid();
        var body = new { operationId = mistake, reason = "customer_unreachable" };
        var reported = await StepAsync(token, $"/packages/{package}/undelivered", body);
        // The server's own time is read after the step, so a slow machine leaves less than ten seconds, never more.
        Assert.InRange((reported.GetProperty("undoUntil").GetDateTime() - reported.GetProperty("serverTime").GetDateTime()).TotalSeconds, 0.1, 10);
        Assert.Equal(
            reported.GetProperty("undoUntil").GetString(),
            (await StepAsync(token, $"/packages/{package}/undelivered", body)).GetProperty("undoUntil").GetString());
        await AssertErrorAsync(
            HttpStatusCode.Conflict, "operation_reused",
            await SendAsync(HttpMethod.Post, $"/packages/{package}/undelivered", token, new { operationId = mistake, reason = "address_not_found" }));
        await StepAsync(token, $"/packages/{package}/undo", new { operationId = Guid.NewGuid(), undoOperationId = mistake });

        await StepAsync(token, $"/packages/{package}/delivered", new { operationId = Guid.NewGuid(), recipient = "left_at_door" });
        var waiting = await JsonAsync(await SendAsync(HttpMethod.Get, $"/packages/{package}", token));
        Assert.Equal(("on_the_way", "delivered"), (waiting.GetProperty("state").GetString(), waiting.GetProperty("report").GetProperty("kind").GetString()));

        // The Api counted the ten seconds on the real clock. The Worker looks after the end it stored, however long this
        // machine took until here.
        _restaurant.Clock.Now = waiting.GetProperty("report").GetProperty("undoUntil").GetDateTime().AddSeconds(1);
        Assert.Equal(1, await _restaurant.FinishReportsAsync());
        foreach (var path in new[] { "/packages", $"/packages/{package}", $"/packages/{refused}" })
        {
            var ended = await (await SendAsync(HttpMethod.Get, path, token)).Content.ReadAsStringAsync(Ct);
            Assert.DoesNotContain("Kurgu M", ended, StringComparison.Ordinal);
            Assert.DoesNotContain("Deneme", ended, StringComparison.Ordinal);
        }

        var end = (await JsonAsync(await SendAsync(HttpMethod.Get, $"/packages/{package}", token))).GetProperty("end");
        Assert.Equal(("courier", "left_at_door"), (end.GetProperty("by").GetString(), end.GetProperty("recipient").GetString()));
        Assert.Equal(
            "vehicle_problem",
            (await JsonAsync(await SendAsync(HttpMethod.Get, $"/packages/{refused}", token))).GetProperty("end").GetProperty("reason").GetString());

        // Neither the token, the code nor the customer reached a log.
        foreach (var secret in new[] { token, code.Digits, code.QrText, "Kurgu Müşteri", "Deneme Sokağı" })
            Assert.DoesNotContain(_api.Logs.Entries, line => line.Contains(secret, StringComparison.Ordinal));
    }

    /// <summary>
    /// "Not my restaurant" sends nothing: the code still works, on the phone of the courier it was made for. Their old phone
    /// works until "Connect" is pressed on the new one.
    /// </summary>
    [Fact]
    public async Task ACodeThatWasOnlyLookedAt_StillConnects()
    {
        await StartAsync();
        var (old, oldToken) = await ConnectedAsync(_web.AlphaId);
        var code = (await CouriersAsync(c => c.CreateCodeAsync(_web.AlphaId, old.CourierId, Ct))).Code!;
        foreach (var text in new[] { code.QrText, code.Digits, code.QrText })
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, "/connection/preview", null, new { code = text })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/packages", oldToken)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, "/connection", null, new { code = code.Digits })).StatusCode);

        await AssertErrorAsync(HttpStatusCode.Unauthorized, "not_connected", await SendAsync(HttpMethod.Get, "/packages", oldToken));
        foreach (var path in new[] { "/connection/preview", "/connection" })
            await AssertErrorAsync(HttpStatusCode.Conflict, "invalid_code", await SendAsync(HttpMethod.Post, path, null, new { code = code.Digits }));
        foreach (var secret in new[] { code.Digits, code.QrText })
            Assert.DoesNotContain(_api.Logs.Entries, line => line.Contains(secret, StringComparison.Ordinal));
    }

    /// <summary>"Sign out": the phone is out at once and the code does not work again.</summary>
    [Fact]
    public async Task APhoneThatCutsItself_IsOut_AndNeedsANewCode()
    {
        await StartAsync();
        var (code, token) = await ConnectedAsync(_web.AlphaId);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, "/connection", token)).StatusCode);

        await AssertErrorAsync(HttpStatusCode.Unauthorized, "not_connected", await SendAsync(HttpMethod.Get, "/packages", token));
        await AssertErrorAsync(HttpStatusCode.Conflict, "invalid_code", await SendAsync(HttpMethod.Post, "/connection", null, new { code = code.QrText }));
    }

    /// <summary>
    /// The courier has a new phone and signs out on the old one first. The code for the new one still works, and a sign-out
    /// that arrives only after it connected does not cut it.
    /// </summary>
    [Fact]
    public async Task SigningOutOnTheOldPhone_KeepsTheCodeForTheNewOne()
    {
        await StartAsync();
        var (old, oldToken) = await ConnectedAsync(_web.AlphaId);
        var code = (await CouriersAsync(c => c.CreateCodeAsync(_web.AlphaId, old.CourierId, Ct))).Code!;

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, "/connection", oldToken)).StatusCode);
        await AssertErrorAsync(HttpStatusCode.Unauthorized, "not_connected", await SendAsync(HttpMethod.Get, "/packages", oldToken));
        Assert.False(Assert.Single((await CouriersAsync(c => c.ListAsync(_web.AlphaId, Ct)))!).Connected);

        var connected = await JsonAsync(await SendAsync(HttpMethod.Post, "/connection", null, new { code = code.Digits }));
        var newToken = connected.GetProperty("token").GetString()!;
        await using (var scope = _api.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ICourierPhoneAccess>().SignOutAsync(oldToken, Ct);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/packages", newToken)).StatusCode);
    }

    // ---- Who is let in ---------------------------------------------------------------------------------------------------

    /// <summary>Every address of the API, as the controller declares them. All but looking at a code and connecting with it need a phone.</summary>
    private static IReadOnlyList<(HttpMethod Method, string Path, bool WithoutPhone)> Addresses(Guid package) =>
        typeof(CourierAppController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>().Select(a => (
                new HttpMethod(a.HttpMethods.Single()),
                "/" + a.Template!.Replace("{id:guid}", package.ToString(), StringComparison.Ordinal),
                m.GetCustomAttribute<CourierAppEndpointAttribute>()?.WithoutPhone ?? false)))
            .ToList();

    [Fact]
    public async Task WithoutAPhonesToken_OnlyACodeCanBeUsed()
    {
        await StartAsync();
        var addresses = Addresses(Nobody);
        Assert.Equal(11, addresses.Count);
        Assert.Equal(["/connection", "/connection/preview"], addresses.Where(a => a.WithoutPhone).Select(a => a.Path).Order());

        foreach (var (method, path, _) in addresses.Where(a => !a.WithoutPhone))
        {
            foreach (var token in new[] { null, "", "no-such-token" })
                await AssertErrorAsync(HttpStatusCode.Unauthorized, "not_connected", await SendAsync(method, path, token, method == HttpMethod.Post ? new { } : null));
        }

        // A restaurant's own session is no courier's phone either.
        var owner = _web.SeedUser(_web.AlphaId, "owner@alpha.test", UserRole.Owner);
        using var panel = _web.Client(TenantSessionWebHost.AlphaHost);
        await panel.LoginAsync(owner.Email);
        using var replay = panel.ReplayTo(_api.BaseAddress, AppHost);
        await AssertErrorAsync(
            HttpStatusCode.Unauthorized, "not_connected", await replay.SendAsync(HttpMethod.Get, Base + "/packages", null, [new(VersionHeader, "1.0.0")]));
    }

    public static TheoryData<string> WaysOut => ["removed", "disconnected", "package closed", "tenant inactive", "tenant on POS"];

    /// <summary>Whatever ends the connection, the very next request is refused, with one answer that does not say why.</summary>
    [Theory]
    [MemberData(nameof(WaysOut))]
    public async Task ACourierWhoIsOut_IsRefusedOnTheNextRequest(string way)
    {
        await StartAsync();
        var (code, token) = await ConnectedAsync(_web.AlphaId);
        var package = await _restaurant.AssignAsync(code.CourierId, await _restaurant.OrderAsync());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/packages", token)).StatusCode);

        switch (way)
        {
            case "removed":
                await CouriersAsync(c => c.RemoveAsync(_web.AlphaId, code.CourierId, Nobody, Ct));
                break;
            case "disconnected":
                await CouriersAsync(c => c.DisconnectPhoneAsync(_web.AlphaId, code.CourierId, Ct));
                break;
            case "package closed":
                ChangeTenant(_web.AlphaId, t => t.CourierPackage = CourierPackage.Closed);
                break;
            case "tenant inactive":
                ChangeTenant(_web.AlphaId, t => t.IsActive = false);
                break;
            default:
                ChangeTenant(_web.AlphaId, t => t.Product = TenantProduct.Pos);
                break;
        }

        foreach (var (method, path, _) in Addresses(package).Where(a => !a.WithoutPhone))
            await AssertErrorAsync(HttpStatusCode.Unauthorized, "not_connected", await SendAsync(method, path, token, method == HttpMethod.Post ? new { } : null));
    }

    /// <summary>With the package closed a code shows nobody and does not connect, and the answer is the one of a wrong code.</summary>
    [Fact]
    public async Task WithAClosedPackage_NobodyConnects()
    {
        await StartAsync();
        var code = await AddCourierAsync(_web.AlphaId);
        ChangeTenant(_web.AlphaId, t => t.CourierPackage = CourierPackage.Closed);

        foreach (var path in new[] { "/connection/preview", "/connection" })
        {
            foreach (var text in new[] { code.QrText, code.Digits, "no code at all" })
                await AssertErrorAsync(HttpStatusCode.Conflict, "invalid_code", await SendAsync(HttpMethod.Post, path, null, new { code = text }));
        }
    }

    /// <summary>A colleague's package and another restaurant's are not there: one answer, the same as for a made-up id.</summary>
    [Fact]
    public async Task SomebodyElsesPackage_IsNotFound_OnEveryAddress()
    {
        await StartAsync();
        ChangeTenant(_web.BetaId, t => t.CourierPackage = CourierPackage.Basic);
        var (_, token) = await ConnectedAsync(_web.AlphaId);
        var colleague = await _restaurant.CourierAsync("Emre Örnek");
        var colleagues = (await _restaurant.OnTheRoadAsync(colleague)).DeliveryId;
        var neighbour = new DeliveryTestKit(_web.Tenants) { TenantId = _web.BetaId };
        var neighbours = (await neighbour.OnTheRoadAsync(await neighbour.CourierAsync())).DeliveryId;

        foreach (var package in new[] { colleagues, neighbours, Nobody })
        {
            await AssertErrorAsync(HttpStatusCode.NotFound, "not_found", await SendAsync(HttpMethod.Get, $"/packages/{package}", token));
            await AssertErrorAsync(HttpStatusCode.NotFound, "not_found", await PostAsync(package, "refuse", new { operationId = Guid.NewGuid(), reason = "not_available_now" }));
            await AssertErrorAsync(HttpStatusCode.NotFound, "not_found", await PostAsync(package, "delivered", new { operationId = Guid.NewGuid() }));
            await AssertErrorAsync(HttpStatusCode.NotFound, "not_found", await PostAsync(package, "undelivered", new { operationId = Guid.NewGuid(), reason = "customer_declined" }));
            await AssertErrorAsync(HttpStatusCode.NotFound, "not_found", await PostAsync(package, "undo", new { operationId = Guid.NewGuid(), undoOperationId = Guid.NewGuid() }));
            await AssertErrorAsync(HttpStatusCode.NotFound, "not_found", await SendAsync(HttpMethod.Post, "/trips", token, new { operationId = Guid.NewGuid(), packageIds = new[] { package } }));
        }

        Assert.Empty((await JsonAsync(await SendAsync(HttpMethod.Get, "/packages", token))).GetProperty("packages").EnumerateArray());
        Assert.Equal(DeliveryStatus.OnTheWay, (await _restaurant.ReadDeliveryAsync(colleagues)).Status);
        Assert.Equal(DeliveryStatus.OnTheWay, (await neighbour.ReadDeliveryAsync(neighbours)).Status);

        Task<HttpResponseMessage> PostAsync(Guid package, string step, object body) => SendAsync(HttpMethod.Post, $"/packages/{package}/{step}", token, body);
    }

    /// <summary>
    /// An Api that has none of the courier services, or cannot make them because the master key is missing, answers every
    /// other address as before: printing, incoming platform orders, sign-in and the health checks. Only the couriers' own
    /// address fails.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutTheCourierServices_TheRestOfTheApiAnswersAsBefore(bool onlyTheKeyIsMissing)
    {
        await StartAsync();
        await using var without = await TenantSessionApiHost.StartAsync(_web, _keys, new Dictionary<string, string?> { ["CourierApp:Hosts:0"] = AppHost }, services =>
        {
            if (onlyTheKeyIsMissing)
            {
                services.Replace(ServiceDescriptor.Singleton<CourierCodes>(_ => throw new InvalidOperationException("no key")));
                return;
            }

            foreach (var service in services.Where(s => s.ServiceType.Name.Contains("Courier", StringComparison.Ordinal)).ToList())
                services.Remove(service);
        });

        foreach (var (method, host, path) in new[]
                 {
                     (HttpMethod.Get, AppHost, "/health/live"),
                     (HttpMethod.Get, TenantSessionWebHost.AlphaHost, "/api/print-bridge/health"),
                     (HttpMethod.Get, TenantSessionWebHost.AlphaHost, "/api/orders"),
                     (HttpMethod.Post, TenantSessionWebHost.AlphaHost, "/api/auth/validate"),
                     (HttpMethod.Post, AppHost, "/webhooks/trendyol-go/meal/created"),
                     (HttpMethod.Post, AppHost, "/webhooks/yemeksepeti/order/remote-1"),
                     (HttpMethod.Get, AppHost, "/no-such-address")
                 })
        {
            var expected = await StatusAsync(_api, method, host, path);
            Assert.NotEqual(HttpStatusCode.InternalServerError, expected);
            Assert.Equal((path, expected), (path, await StatusAsync(without, method, host, path)));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(_api, HttpMethod.Get, AppHost, Base + "/packages"));
        Assert.Equal(HttpStatusCode.InternalServerError, await StatusAsync(without, HttpMethod.Get, AppHost, Base + "/packages"));

        static async Task<HttpStatusCode> StatusAsync(TenantSessionApiHost api, HttpMethod method, string host, string path)
        {
            using var client = api.Client(host);
            return (await client.SendAsync(method, path, method == HttpMethod.Post ? JsonContent.Create(new { }) : null, [new(VersionHeader, "1.0.0")])).StatusCode;
        }
    }

    // ---- The address and the version ---------------------------------------------------------------------------------------

    /// <summary>Only the configured host answers. A restaurant's own host, any other one and an unknown path are one 404.</summary>
    [Fact]
    public async Task OnAnotherHost_AndOnAnUnknownPath_ThereIsNothing()
    {
        await StartAsync();
        var (_, token) = await ConnectedAsync(_web.AlphaId);

        foreach (var host in new[] { TenantSessionWebHost.AlphaHost, "wasla.local", "other.example.test" })
            await AssertErrorAsync(HttpStatusCode.NotFound, "not_found", await SendAsync(HttpMethod.Get, "/packages", token, host: host));
        foreach (var path in new[] { "", "/photos", "/packages/not-a-number", "/../v2/packages" })
            await AssertErrorAsync(HttpStatusCode.NotFound, "not_found", await SendAsync(HttpMethod.Get, path, token));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/packages", token, host: AppHost.ToUpperInvariant())).StatusCode);
    }

    [Fact]
    public async Task AnOldOrUnreadableVersion_IsToldToUpdate_BeforeAnythingElse()
    {
        await StartAsync(new() { ["CourierApp:MinimumVersion"] = "1.4.0" });
        var code = await AddCourierAsync(_web.AlphaId);

        foreach (var version in new[] { null, "", "1.3.9", "1", "-2.0.0", "2.0.0-beta" })
        {
            foreach (var (method, path, _) in Addresses(Nobody))
            {
                var answer = await SendAsync(method, path, "no-such-token", method == HttpMethod.Post ? new { code = code.QrText } : null, version: version);
                Assert.True(answer.StatusCode == HttpStatusCode.Forbidden, $"{version} {path}: {answer.StatusCode}");
                Assert.Equal("""{"error":"app_too_old","minimumVersion":"1.4.0"}""", await answer.Content.ReadAsStringAsync(Ct));
            }
        }

        // The code was not used up by the old app.
        foreach (var current in new[] { "1.4", "1.4.0", "1.10.0.7" })
            await AssertErrorAsync(HttpStatusCode.Unauthorized, "not_connected", await SendAsync(HttpMethod.Get, "/packages", "no-such-token", version: current));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, "/connection", null, new { code = code.QrText }, version: "1.4.0")).StatusCode);
    }

    // ---- The limits --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Scanned codes are not counted in CentralDb, so the network's own limit stops them, also with the right code at last.
    /// Looking and connecting are one count.
    /// </summary>
    [Fact]
    public async Task TooManyWrongScannedCodes_StopTheNetwork()
    {
        await StartAsync(new() { ["AuthenticationRateLimiting:CourierConnect:FailureLimit"] = "3" });
        var code = await AddCourierAsync(_web.AlphaId);
        for (var i = 0; i < 3; i++)
            await AssertErrorAsync(HttpStatusCode.Conflict, "invalid_code", await SendAsync(HttpMethod.Post, i == 1 ? "/connection" : "/connection/preview", null, new { code = code.QrText + i }));

        foreach (var path in new[] { "/connection/preview", "/connection" })
        {
            var limited = await SendAsync(HttpMethod.Post, path, null, new { code = code.QrText });
            Assert.InRange(RateLimitTestConfig.RetryAfterSeconds(limited), 1, 600);
            await AssertErrorAsync(HttpStatusCode.TooManyRequests, "too_many_requests", limited);
        }
    }

    [Fact]
    public async Task TooManyWrongTypedCodes_HaveTheirOwnAnswer()
    {
        await StartAsync();
        var code = await AddCourierAsync(_web.AlphaId);
        for (var i = 0; i < CourierLimits.TriesPerNetwork; i++)
            await AssertErrorAsync(HttpStatusCode.Conflict, "invalid_code", await SendAsync(HttpMethod.Post, i == 1 ? "/connection" : "/connection/preview", null, new { code = CourierTestKit.WrongDigits(code, i) }));

        foreach (var path in new[] { "/connection/preview", "/connection" })
        {
            var limited = await SendAsync(HttpMethod.Post, path, null, new { code = code.Digits });
            Assert.InRange(RateLimitTestConfig.RetryAfterSeconds(limited), 1, (int)CourierLimits.TriesWindow.TotalSeconds);
            await AssertErrorAsync(HttpStatusCode.TooManyRequests, "too_many_typed_codes", limited);
        }

        // Scanning still works: nobody guesses a QR code.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, "/connection", null, new { code = code.QrText })).StatusCode);
    }

    /// <summary>Somebody tries tokens from the address the couriers share. They are stopped; a phone that is connected is not.</summary>
    [Fact]
    public async Task TooManyWrongTokens_StopTheStranger_NotTheConnectedPhone()
    {
        await StartAsync(new() { ["AuthenticationRateLimiting:CourierPhone:FailureLimit"] = "3" });
        var (_, token) = await ConnectedAsync(_web.AlphaId);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/packages", token)).StatusCode);
        for (var i = 0; i < 3; i++)
            await AssertErrorAsync(HttpStatusCode.Unauthorized, "not_connected", await SendAsync(HttpMethod.Get, "/packages", $"guess-{i}"));

        var limited = await SendAsync(HttpMethod.Get, "/packages", "guess-4");

        Assert.InRange(RateLimitTestConfig.RetryAfterSeconds(limited), 1, 60);
        await AssertErrorAsync(HttpStatusCode.TooManyRequests, "too_many_requests", limited);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/packages", token)).StatusCode);
    }

    /// <summary>An app that repeats in a loop is stopped by its own token. A colleague's phone behind the same address goes on.</summary>
    [Fact]
    public async Task TooManyRequestsOfOnePhone_StopThatPhone_NotItsColleague()
    {
        await StartAsync(new() { ["AuthenticationRateLimiting:CourierPhoneRequests:PermitLimit"] = "3" });
        var (_, token) = await ConnectedAsync(_web.AlphaId);
        var (_, colleague) = await ConnectedAsync(_web.AlphaId);
        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/packages", token)).StatusCode);

        var limited = await SendAsync(HttpMethod.Get, "/packages", token);

        Assert.InRange(RateLimitTestConfig.RetryAfterSeconds(limited), 1, 60);
        await AssertErrorAsync(HttpStatusCode.TooManyRequests, "too_many_requests", limited);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/packages", colleague)).StatusCode);
        Assert.DoesNotContain(_api.Logs.Entries, line => line.Contains(token, StringComparison.Ordinal));
    }

    // ---- What is sent ------------------------------------------------------------------------------------------------------

    public static TheoryData<string, string> UnreadableBodies => new()
    {
        { "/connection", "" },
        { "/connection", "{}" },
        { "/connection", """{"code":" "}""" },
        { "/connection", """{"code":123456}""" },
        { "/connection/preview", "{}" },
        { "/connection/preview", """{"code":123456}""" },
        { "/packages/{id}/refuse", "not json" },
        { "/packages/{id}/refuse", """{"reason":"vehicle_problem"}""" },
        { "/packages/{id}/refuse", """{"operationId":"00000000-0000-0000-0000-000000000000","reason":"vehicle_problem"}""" },
        { "/packages/{id}/refuse", """{"operationId":"{op}"}""" },
        { "/packages/{id}/refuse", """{"operationId":"{op}","reason":"VehicleProblem"}""" },
        { "/packages/{id}/refuse", """{"operationId":"{op}","reason":"3"}""" },
        { "/packages/{id}/delivered", """{"operationId":"{op}","recipient":"neighbour"}""" },
        { "/packages/{id}/undelivered", """{"operationId":"{op}","reason":"courier_removed"}""" },
        { "/packages/{id}/undo", """{"operationId":"{op}"}""" },
        { "/packages/{id}/undo", """{"operationId":"{op}","undoOperationId":"{op}"}""" },
        { "/trips", """{"operationId":"{op}"}""" },
        { "/trips", """{"operationId":"{op}","packageIds":[]}""" },
        { "/trips", """{"operationId":"{op}","packageIds":["x"]}""" },
        { "/trips", "{many}" }
    };

    [Fact]
    public async Task ABodyThatCannotBeRead_IsRefused_AndChangesNothing()
    {
        await StartAsync();
        var (code, token) = await ConnectedAsync(_web.AlphaId);
        var package = await _restaurant.AssignAsync(code.CourierId, await _restaurant.OrderAsync());
        var many = JsonSerializer.Serialize(new { operationId = Nobody, packageIds = Enumerable.Range(0, CourierLimits.PackagesPerTrip + 1).Select(_ => Guid.NewGuid()) });

        foreach (var row in UnreadableBodies)
        {
            var (path, body) = row.Data;
            var answer = await SendTextAsync(
                path.Replace("{id}", package.ToString(), StringComparison.Ordinal), token,
                body.Replace("{many}", many, StringComparison.Ordinal).Replace("{op}", Nobody.ToString(), StringComparison.Ordinal));
            Assert.True(answer.StatusCode == HttpStatusCode.BadRequest, $"{path} {body}: {answer.StatusCode}");
            await AssertErrorAsync(HttpStatusCode.BadRequest, "invalid_request", answer);
        }

        var tooLarge = await SendTextAsync(
            $"/packages/{package}/refuse", token, $$"""{"operationId":"{{Nobody}}","reason":"vehicle_problem","more":"{{new string('x', 17 * 1024)}}"}""");
        await AssertErrorAsync(HttpStatusCode.RequestEntityTooLarge, "invalid_request", tooLarge);

        Assert.Equal(DeliveryStatus.Assigned, (await _restaurant.ReadDeliveryAsync(package)).Status);
        Assert.Empty(await _restaurant.OperationsAsync(code.CourierId));
    }

    /// <summary>
    /// How long ago the courier pressed, as a phone may send it. A number of seconds counts; whatever else stands there, the
    /// report is taken with the time it arrived.
    /// </summary>
    [Fact]
    public async Task ThePress_IsReadFromANumberOfSeconds_AndNeverFailsTheReport()
    {
        await StartAsync();
        var (code, token) = await ConnectedAsync(_web.AlphaId);
        _restaurant.Clock.Now = DateTimeOffset.UtcNow.AddHours(-1);

        foreach (var (sent, countsSecondsAgo) in new[]
                 {
                     ("600", 600), ("600.25", 600.25), ("6e2", 600), ("0", 0), ("null", 0), ("-5", 0), ("1e300", 0), ("1e999", 0),
                     ("\"600\"", 0), ("true", 0), ("{\"seconds\":600}", 0), ("[600]", 0)
                 })
        {
            foreach (var (step, reason) in new[] { ("delivered", ""), ("undelivered", "\"reason\":\"address_not_found\",") })
            {
                var (_, package) = await _restaurant.OnTheRoadAsync(code.CourierId);
                await _restaurant.LeftNowAsync(package);
                var before = DateTime.UtcNow;

                var answer = await SendTextAsync(
                    $"/packages/{package}/{step}", token, $$"""{"operationId":"{{Guid.NewGuid()}}",{{reason}}"pressedSecondsAgo":{{sent}}}""");

                Assert.True(answer.StatusCode == HttpStatusCode.OK, $"{step} {sent}: {answer.StatusCode}");
                var report = (await JsonAsync(await SendAsync(HttpMethod.Get, $"/packages/{package}", token))).GetProperty("report");
                var counted = report.GetProperty("reportedAt").GetDateTime().AddSeconds(countsSecondsAgo);
                Assert.True(counted >= before && counted <= DateTime.UtcNow, $"{step} {sent}: {counted:O}, sent at {before:O}");
                Assert.InRange(report.GetProperty("undoUntil").GetDateTime(), before + CourierLimits.UndoTime, DateTime.UtcNow + CourierLimits.UndoTime);
            }
        }
    }

    /// <summary>A new platform, reason or card needs its code, here and in the written contract, or the phone's list would fail.</summary>
    [Fact]
    public void EveryValue_HasItsCode_InTheContractToo()
    {
        var contract = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "orders", "courier-app-api.md"));
        var codes = typeof(CourierAppMiddleware).Assembly.GetType("Wasla.Api.Couriers.CourierAppCodes", throwOnError: true)!.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(m => m.Name == "Of" && m.ReturnType == typeof(string))
            .SelectMany(m => Enum.GetValues(m.GetParameters()[0].ParameterType).Cast<object>().Select(value => (string)m.Invoke(null, [value])!))
            .ToHashSet(StringComparer.Ordinal);

        Assert.InRange(codes.Count, 40, 100);
        Assert.DoesNotContain(codes.Where(c => c != "courier_removed"), c => !contract.Contains($"`{c}`", StringComparison.Ordinal));
    }

    private static string RepositoryRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "Wasla.sln")))
            folder = folder.Parent!;
        return folder.FullName;
    }

    // ---- Helpers -----------------------------------------------------------------------------------------------------------

    private async Task<(CourierConnectionCode Code, string Token)> ConnectedAsync(Guid tenantId)
    {
        var code = await AddCourierAsync(tenantId);
        var answer = await SendAsync(HttpMethod.Post, "/connection", null, new { code = code.QrText });
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        return (code, (await JsonAsync(answer)).GetProperty("token").GetString()!);
    }

    private async Task<CourierConnectionCode> AddCourierAsync(Guid tenantId) =>
        (await CouriersAsync(c => c.AddAsync(tenantId, "Okan Örnek", null, Ct))).Code!;

    private async Task<T> CouriersAsync<T>(Func<ICourierManagementService, Task<T>> call)
    {
        await using var scope = _api.Services.CreateAsyncScope();
        return await call(scope.ServiceProvider.GetRequiredService<ICourierManagementService>());
    }

    private void ChangeTenant(Guid tenantId, Action<Tenant> change)
    {
        using var db = _web.Central.CreateContext();
        change(db.Tenants.Single(t => t.Id == tenantId));
        db.SaveChanges();
    }

    private async Task<JsonElement> StepAsync(string token, string path, object body)
    {
        var answer = await SendAsync(HttpMethod.Post, path, token, body);
        Assert.True(answer.StatusCode == HttpStatusCode.OK, $"{path}: {answer.StatusCode} {await answer.Content.ReadAsStringAsync(Ct)}");
        return await JsonAsync(answer);
    }

    private Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, string? token, object? body = null, string? version = "1.0.0", string host = AppHost) =>
        SendAsync(method, path, token, body is null ? null : JsonContent.Create(body), version, host);

    private Task<HttpResponseMessage> SendTextAsync(string path, string? token, string body) =>
        SendAsync(HttpMethod.Post, path, token, new StringContent(body, Encoding.UTF8, "application/json"), "1.0.0", AppHost);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, HttpContent? content, string? version, string host)
    {
        using var client = _api.Client(host);
        var headers = new List<KeyValuePair<string, string>>();
        if (version is not null)
            headers.Add(new(VersionHeader, version));
        if (token is not null)
            headers.Add(new("Authorization", $"Bearer {token}"));
        var answer = await client.SendAsync(method, Base + path, content, headers);
        Assert.Equal("no-store", answer.Headers.CacheControl?.ToString());
        Assert.Empty(client.LastSetCookies);
        return answer;
    }

    private static async Task AssertErrorAsync(HttpStatusCode status, string code, HttpResponseMessage answer) =>
        Assert.Equal((status, $$"""{"error":"{{code}}"}"""), (answer.StatusCode, await answer.Content.ReadAsStringAsync(Ct)));

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage answer) =>
        JsonDocument.Parse(await answer.Content.ReadAsStringAsync(Ct)).RootElement.Clone();
}
