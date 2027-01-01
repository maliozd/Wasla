using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wasla.Application.Abstractions.Security;
using Wasla.Cli;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Cli;

/// <summary>
/// The operator's command for the Trendyol GO webhook registration (WAS-175), run against a fake Trendyol GO that keeps one
/// registration per API, checks the token and each seller's key, and records every call. SQLite; every seller, key, token and
/// secret is invented, and nothing leaves the process.
/// </summary>
[Collection(nameof(CliConsoleCollection))]
public sealed class CliMealWebhookRegistrationTests : IDisposable
{
    private const string Receiver = "https://hooks.example.invalid/webhooks/trendyol-go/meal";
    private const string Token = "fake-registration-token";

    private readonly CentralTestDatabase _central = new();
    private readonly RecordingTenantDbFactory _tenants = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("wasla-registration-").FullName;
    private readonly FakeTrendyolGo _live = new("api.tgoapis.com");
    private readonly FakeTrendyolGo _stage = new("stageapi.tgoapis.com");
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Platforms:ProviderMode"] = "Real",
        ["Platform:TrendyolGo:BaseUrl"] = "https://api.tgoapis.com",
        ["TrendyolGoMealWebhook:Enabled"] = "true",
        ["TrendyolGoMealWebhook:SecretSha256:0"] = new string('0', 64),
        ["TrendyolGoMealWebhook:PublicBaseUrl"] = Receiver
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string TokenFile => Path.Combine(_folder, "token");

    private string SecretFile => Path.Combine(_folder, "secret");

    public CliMealWebhookRegistrationTests() => File.WriteAllText(TokenFile, Token + "\n");

    public void Dispose()
    {
        _tenants.Dispose();
        _central.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task WithoutAnAction_ItTellsEveryDifference_AndChangesNothing()
    {
        AddRestaurant("alpha", "900001");
        AddRestaurant("beta", "900002");
        _live.Sellers = [900002, 900009];
        _live.Enabled = true;
        _live.Address = "https://elsewhere.example.invalid/webhooks/trendyol-go/meal";

        var (code, text) = await RunAsync(new());

        Assert.Equal(CliMealWebhookCommands.Differs, code);
        Assert.Contains("WaslaMeal: on, last changed 2026-12-31", text, StringComparison.Ordinal);
        Assert.Contains("is not the configured receiver", text, StringComparison.Ordinal);
        Assert.Contains("+ Seller 900001 (alpha) is to be added.", text, StringComparison.Ordinal);
        Assert.Contains("- Seller 900009 is used by no restaurant and is to be removed.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("As wanted", text, StringComparison.Ordinal);
        Assert.Equal(["GET"], _live.Calls);
        Assert.Empty(_tenants.Opened);
    }

    [Fact]
    public async Task ItsExitCode_TellsAsWanted_SwitchedOff_AndCouldNotRead_Apart()
    {
        AddRestaurant("alpha", "900001");
        _live.Sellers = [900001];
        _live.Enabled = true;
        var asWanted = await RunAsync(new());

        _live.Enabled = false;
        var off = await RunAsync(new());

        _live.Refusal = (HttpStatusCode.InternalServerError, "synthetic");
        var refused = await RunAsync(new());
        _live.Refusal = (HttpStatusCode.OK, "not a registration");
        var unreadable = await RunAsync(new());
        _live.Refusal = null;
        await File.WriteAllTextAsync(TokenFile, "another-token", Ct);
        var wrongToken = await RunAsync(new());
        var noFile = await RunAsync(new() { TokenFile = TokenFile + ".missing" });

        Assert.Equal((CliMealWebhookCommands.AsWanted, CliMealWebhookCommands.Differs), (asWanted.Code, off.Code));
        Assert.Contains("As wanted.", asWanted.Text, StringComparison.Ordinal);
        Assert.StartsWith("WaslaMeal: OFF, last changed 2026-12-31", off.Text, StringComparison.Ordinal);
        Assert.Contains("orders arrive by polling", off.Text, StringComparison.Ordinal);
        Assert.All(new[] { refused, unreadable, wrongToken, noFile }, r => Assert.Equal(CliMealWebhookCommands.NotDone, r.Code));
        Assert.Equal(3, new[] { asWanted.Code, off.Code, refused.Code }.Distinct().Count());
        Assert.DoesNotContain("another-token", wrongToken.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Apply_AddsWithTheRestaurantsOwnKey_AndRemovesWithoutAny()
    {
        AddRestaurant("alpha", "00900001");
        AddRestaurant("beta", "900002");
        AddRestaurant("gamma", "900002");
        _live.Sellers = [900009];
        _live.Enabled = true;

        var (code, text) = await RunAsync(new() { Apply = true });

        // Two restaurants of one seller are one entry.
        Assert.Equal(["GET", "add 900001 with key-alpha", "add 900002 with key-beta", "remove 900009", "GET"], _live.Calls);
        Assert.Equal([900001, 900002], _live.Sellers.Order());
        Assert.Equal(CliMealWebhookCommands.AsWanted, code);
        Assert.Contains("Seller 900009 removed.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("key-", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, text, StringComparison.Ordinal);

        // It goes only with the last of them.
        await LeaveAsync("beta");
        Assert.Equal(CliMealWebhookCommands.AsWanted, (await RunAsync(new())).Code);
        await LeaveAsync("gamma");
        await RunAsync(new() { Apply = true });
        Assert.Equal([900001], _live.Sellers);
    }

    [Fact]
    public async Task ARefusedKey_IsReported_AnotherRestaurantsKeyIsTried_AndTheOthersGoOn()
    {
        AddRestaurant("alpha", "900001", key: "expired");
        AddRestaurant("beta", "900002", key: "expired");
        AddRestaurant("gamma", "900002");
        AddRestaurant("delta", "900003");
        _live.Sellers = [900003, 900009];
        _live.Enabled = true;

        var (code, text) = await RunAsync(new() { Apply = true });

        Assert.Equal([900002, 900003], _live.Sellers.Order());
        Assert.Equal(CliMealWebhookCommands.Differs, code);
        Assert.Contains("Seller 900001 NOT added. alpha: Trendyol GO answered 401", text, StringComparison.Ordinal);
        Assert.Contains("Seller 900002 added.", text, StringComparison.Ordinal);
        Assert.Contains("+ Seller 900001 (alpha) is to be added.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("expired", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhileATenantsDatabaseCannotBeRead_ItsSellerStays_AndOneNotYetRegisteredIsOnlyReported()
    {
        var registered = AddRestaurant("registered", "900001");
        var joining = AddRestaurant("joining", "900002");
        AddRestaurant("third", "900003");
        foreach (var tenantId in new[] { registered, joining })
            _tenants.Override(tenantId, _ => throw new InvalidOperationException("Synthetic: server-name is away."));
        _live.Sellers = [900001];
        _live.Enabled = true;

        // The Worker's next round cannot read them either and keeps their routes.
        await PublishRoutesAsync();
        var (code, text) = await RunAsync(new() { Apply = true });

        Assert.Equal([900001, 900003], _live.Sellers.Order());
        Assert.Equal(CliMealWebhookCommands.Differs, code);
        Assert.Contains("Seller 900002 NOT added. joining: its stored key could not be read", text, StringComparison.Ordinal);
        Assert.DoesNotContain("server-name", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheLastSeller_IsNeverRemoved_AlsoWhenItsReplacementIsRefused(bool replaced)
    {
        if (replaced)
            AddRestaurant("newcomer", "900001", key: "expired");
        _live.Sellers = [900008, 900009];
        _live.Enabled = true;

        var (code, text) = await RunAsync(new() { Apply = true });

        Assert.Equal([900009], _live.Sellers);
        Assert.True(_live.Enabled);
        Assert.Equal(CliMealWebhookCommands.Differs, code);
        Assert.Contains("Seller 900009 stays: it is the last one.", text, StringComparison.Ordinal);
        if (!replaced)
            Assert.Contains("Use --disable.", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARemovalWithoutAnAnswer_MayHaveWorked_SoTheNextOneIsNotRisked()
    {
        _live.Sellers = [900008, 900009];
        _live.Enabled = true;
        _live.LoseTheAnswerTo = "remove 900008";

        await RunAsync(new() { Apply = true });

        Assert.Equal([900009], _live.Sellers);
        Assert.DoesNotContain("remove 900009", _live.Calls);
    }

    [Fact]
    public async Task AConnectionThatChangedSinceItsRoute_LendsItsKeyToNoOtherSeller()
    {
        var tenantId = AddRestaurant("alpha", "900001");
        _tenants.Seed(tenantId, db => db.PlatformConnections.Single().SupplierId = "900005");
        _live.Sellers = [900003];

        var (_, text) = await RunAsync(new() { Apply = true });

        Assert.Contains("its connection has just changed", text, StringComparison.Ordinal);
        Assert.DoesNotContain(_live.Calls, call => call.StartsWith("add", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhileNoRestaurantUsesTrendyolGo_OffIsAsWanted_AndOnIsNot()
    {
        _live.Sellers = [900009];
        _live.Enabled = true;
        Assert.Equal(CliMealWebhookCommands.Differs, (await RunAsync(new())).Code);

        // Switching off works also after Wasla's own receiver was switched off.
        _settings["TrendyolGoMealWebhook:Enabled"] = "false";
        _settings["TrendyolGoMealWebhook:PublicBaseUrl"] = null;
        Assert.Equal(CliMealWebhookCommands.AsWanted, (await RunAsync(new() { Disable = true })).Code);
        Assert.False(_live.Enabled);

        _settings["TrendyolGoMealWebhook:Enabled"] = "true";
        _settings["TrendyolGoMealWebhook:PublicBaseUrl"] = Receiver;
        Assert.Equal(CliMealWebhookCommands.AsWanted, (await RunAsync(new())).Code);
    }

    [Fact]
    public async Task ASellerThatIsNotANumber_IsReported()
    {
        AddRestaurant("alpha", "900001");
        AddRestaurant("odd", "not-a-number");
        _live.Sellers = [900001];
        _live.Enabled = true;

        var (code, text) = await RunAsync(new());

        Assert.Equal(CliMealWebhookCommands.Differs, code);
        Assert.Contains("The seller of odd is not a number", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Enable_WorksOnlyForTheExpectedAddress_AndARestaurantsSeller()
    {
        AddRestaurant("alpha", "900001");
        _live.Sellers = [900009];
        var nobodys = await RunAsync(new() { Enable = true });
        _live.Sellers = [900001];
        _live.Address = "https://elsewhere.example.invalid/webhooks/trendyol-go/meal";
        var elsewhere = await RunAsync(new() { Enable = true });
        // As Trendyol GO makes it from the printed text: everything is right but the secret.
        _live.Address = Receiver;
        _live.HeaderSecret = TrendyolGoMealIntegratorExpectation.PlaceholderHeaderSecret;
        var tooEarly = await RunAsync(new() { Enable = true });
        Assert.Equal(CliMealWebhookCommands.NotDone, tooEarly.Code);
        Assert.Contains("still the placeholder", tooEarly.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("enable", _live.Calls);

        _live.HeaderSecret = "fake-registered-secret";
        var enabled = await RunAsync(new() { Enable = true });
        var again = await RunAsync(new() { Enable = true });
        _live.Enabled = false;
        _live.IgnoresEnable = true;
        var ignored = await RunAsync(new() { Enable = true });

        Assert.Equal(
            (CliMealWebhookCommands.NotDone, CliMealWebhookCommands.NotDone, CliMealWebhookCommands.AsWanted, CliMealWebhookCommands.AsWanted, CliMealWebhookCommands.Differs),
            (nobodys.Code, elsewhere.Code, enabled.Code, again.Code, ignored.Code));
        Assert.Equal(2, _live.Calls.Count(call => call == "enable"));
    }

    [Fact]
    public async Task ANewHeaderSecret_IsSentOnlyOnceWaslaAcceptsIt_AndIsNeverShown()
    {
        AddRestaurant("alpha", "900001");
        _live.Sellers = [900001];
        _live.Address = "https://elsewhere.example.invalid/webhooks/trendyol-go/meal";

        var written = await RunAsync(new() { NewSecretFile = SecretFile });
        var secret = await File.ReadAllTextAsync(SecretFile, Ct);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();
        Assert.Contains($"TrendyolGoMealWebhook__SecretSha256__0=\"{hash}\"", written.Text, StringComparison.Ordinal);
        Assert.Equal(CliMealWebhookCommands.NotDone, (await RunAsync(new() { NewSecretFile = SecretFile })).Code);
        Assert.Equal(secret, await File.ReadAllTextAsync(SecretFile, Ct));

        // The services do not know it yet: every event would be refused.
        var tooEarly = await RunAsync(new() { SendSecretFile = SecretFile });
        Assert.Equal(CliMealWebhookCommands.NotDone, tooEarly.Code);
        Assert.Empty(_live.Calls);

        _settings["TrendyolGoMealWebhook:SecretSha256:1"] = hash;
        _live.LoseTheAnswerTo = "update";
        var unanswered = await RunAsync(new() { SendSecretFile = SecretFile });
        Assert.Equal(CliMealWebhookCommands.NotDone, unanswered.Code);
        Assert.True(File.Exists(SecretFile));

        _live.LoseTheAnswerTo = null;
        var sent = await RunAsync(new() { SendSecretFile = SecretFile });

        Assert.Equal(CliMealWebhookCommands.AsWanted, sent.Code);
        Assert.Equal((Receiver, secret), (_live.Address, _live.HeaderSecret));
        Assert.Equal([900001], _live.Sellers);
        Assert.False(File.Exists(SecretFile));
        Assert.All(new[] { written, tooEarly, unanswered, sent }, r => Assert.DoesNotContain(secret, r.Text, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RefreshToken_ReplacesTheFile_AndAFailureLeavesIt()
    {
        _live.Refusal = (HttpStatusCode.InternalServerError, "synthetic");
        Assert.Equal(CliMealWebhookCommands.NotDone, (await RunAsync(new() { RefreshToken = true })).Code);
        Assert.Equal(Token, (await File.ReadAllTextAsync(TokenFile, Ct)).Trim());
        _live.Refusal = null;

        var (code, text) = await RunAsync(new() { RefreshToken = true });

        Assert.Equal(CliMealWebhookCommands.AsWanted, code);
        Assert.Equal(_live.Token, await File.ReadAllTextAsync(TokenFile, Ct));
        Assert.NotEqual(Token, _live.Token);
        Assert.DoesNotContain(_live.Token, text, StringComparison.Ordinal);
        Assert.Equal([TokenFile], Directory.GetFiles(_folder));
        Assert.NotEqual(CliMealWebhookCommands.NotDone, (await RunAsync(new())).Code);
    }

    [Fact]
    public async Task ThePrintedRequest_IsTheTextForTrendyolGo_AndNothingIsAsked()
    {
        AddRestaurant("alpha", "900001");

        // There is no token yet.
        var (code, text) = await RunAsync(new() { PrintRequestForSlug = "alpha", Name = "WaslaMeal" }, asGiven: true);
        var unknown = await RunAsync(new() { PrintRequestForSlug = "nobody" });

        Assert.Equal((CliMealWebhookCommands.AsWanted, CliMealWebhookCommands.NotDone), (code, unknown.Code));
        using var json = JsonDocument.Parse(text);
        Assert.Equal(("WaslaMeal", 900001), (json.RootElement.GetProperty("name").GetString(), json.RootElement.GetProperty("sellerId").GetInt64()));
        Assert.Contains(TrendyolGoMealIntegratorExpectation.PlaceholderHeaderSecret, text, StringComparison.Ordinal);
        Assert.DoesNotContain("key-", text, StringComparison.Ordinal);
        Assert.Empty(_live.Calls);
        Assert.Empty(_tenants.Opened);
    }

    [Fact]
    public async Task TheTestShop_IsOnlyInTheStageRegistration_AndEveryOtherOnlyInTheLiveOne()
    {
        AddRestaurant("alpha", "900001");
        AddRestaurant("test-shop", "900077", store: "1331", testShop: true);
        _live.Sellers = [900009];
        _stage.Sellers = [900009];
        _stage.Enabled = true;

        var live = await RunAsync(new() { Apply = true });
        var stage = await RunAsync(new() { Apply = true, Stage = true });

        Assert.Equal(["GET", "add 900001 with key-alpha", "remove 900009", "GET"], _live.Calls);
        Assert.Equal(["GET", "add 900077 with key-test-shop", "remove 900009", "GET"], _stage.Calls);
        Assert.Equal((CliMealWebhookCommands.Differs, CliMealWebhookCommands.AsWanted), (live.Code, stage.Code));

        var order = await RunAsync(new() { TestOrder = true, Stage = true });
        var liveOrder = await RunAsync(new() { TestOrder = true });
        Assert.Contains("OrderNumber=123456", order.Text, StringComparison.Ordinal);
        Assert.Equal("test order 900077/1331 with key-test-shop", _stage.Calls[^1]);
        Assert.Equal(CliMealWebhookCommands.NotDone, liveOrder.Code);

        _stage.Enabled = false;
        Assert.Equal(CliMealWebhookCommands.NotDone, (await RunAsync(new() { TestOrder = true, Stage = true })).Code);
        Assert.DoesNotContain(_live.Calls.Concat(_stage.Calls[^1..]), call => call.StartsWith("test order", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Platforms:ProviderMode", "Mock")]
    [InlineData("Platforms:ProviderMode", null)]
    [InlineData("TrendyolGoMealWebhook:Enabled", "false")]
    [InlineData("TrendyolGoMealWebhook:PublicBaseUrl", null)]
    [InlineData("TrendyolGoMealWebhook:PublicBaseUrl", "https://hooks.example.invalid/elsewhere")]
    [InlineData("Platform:TrendyolGo:BaseUrl", "https://stageapi.tgoapis.com")]
    public async Task AWrongSetting_StopsIt_BeforeTrendyolGoIsAsked(string key, string? value)
    {
        AddRestaurant("alpha", "900001");
        _settings[key] = value;

        foreach (var request in new MealWebhookRegistrationRequest[] { new(), new() { Apply = true }, new() { Enable = true } })
            Assert.Equal(CliMealWebhookCommands.NotDone, (await RunAsync(request)).Code);

        Assert.Empty(_live.Calls);
        Assert.Empty(_stage.Calls);
    }

    [Fact]
    public async Task AWrongCommandLine_StopsIt_BeforeTrendyolGoIsAsked()
    {
        foreach (var request in new MealWebhookRegistrationRequest[]
                 {
                     new(), new() { Name = "WaslaMeal" }, new() { TokenFile = TokenFile }, new() { Name = "a/../b", TokenFile = TokenFile },
                     new() { Name = "WaslaMeal", TokenFile = TokenFile, Apply = true, Enable = true },
                     // No test shop is configured here.
                     new() { Name = "WaslaMeal", TokenFile = TokenFile, Stage = true }
                 })
        {
            Assert.Equal(CliMealWebhookCommands.NotDone, (await RunAsync(request, asGiven: true)).Code);
        }

        Assert.Empty(_live.Calls);
        Assert.Empty(_stage.Calls);
    }

    /// <summary>A restaurant with an active connection, and its route as the Worker writes it.</summary>
    private Guid AddRestaurant(string slug, string seller, string? key = null, string store = "7001", bool testShop = false)
    {
        var tenant = _central.AddTenant(slug);
        _tenants.CreateTenantDatabase(tenant.Id);
        var connection = new PlatformConnection
        {
            Id = Guid.NewGuid(), Platform = FoodPlatform.TrendyolYemek, SupplierId = seller, StoreId = store, IsActive = true,
            EncryptedApiKey = key ?? "key-" + slug, EncryptedApiSecret = "secret"
        };
        _tenants.Seed(tenant.Id, db => db.PlatformConnections.Add(connection));
        if (testShop)
        {
            _settings["TrendyolGoMealWebhookPilot:PlatformConnectionId"] = connection.Id.ToString();
            _settings["TrendyolGoMealWebhookPilot:SellerId"] = seller;
            _settings["TrendyolGoMealWebhookPilot:StoreId"] = store;
            _settings["TrendyolGoMealWebhookPilot:ProviderApiBaseUrl"] = "https://stageapi.tgoapis.com";
        }

        using var central = _central.CreateContext();
        central.TrendyolGoWebhookRoutes.Add(new TrendyolGoWebhookRoute
        {
            TenantId = tenant.Id, ConnectionId = connection.Id, SellerId = seller.TrimStart('0'), StoreId = store, UpdatedAtUtc = DateTime.UtcNow
        });
        central.SaveChanges();
        return tenant.Id;
    }

    /// <summary>The restaurant removes its connection, and the Worker sees it.</summary>
    private async Task LeaveAsync(string slug)
    {
        await using (var central = _central.CreateContext())
        {
            var tenantId = (await central.Tenants.SingleAsync(t => t.Slug == slug, Ct)).Id;
            _tenants.Seed(tenantId, db => db.PlatformConnections.Remove(db.PlatformConnections.Single()));
        }

        await PublishRoutesAsync();
    }

    private async Task PublishRoutesAsync()
    {
        await using var central = _central.CreateContext();
        await new TrendyolGoWebhookRoutePublisher(
                central, _tenants, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<TrendyolGoWebhookRoutePublisher>.Instance)
            .PublishAsync(Ct);
    }

    /// <summary>Runs the command, with the registration's name and token file filled in unless <paramref name="asGiven"/>.</summary>
    private async Task<(int Code, string Text)> RunAsync(MealWebhookRegistrationRequest request, bool asGiven = false)
    {
        var complete = asGiven ? request : request with { Name = request.Name ?? "WaslaMeal", TokenFile = request.TokenFile ?? TokenFile };
        using var host = new HostBuilder()
            .ConfigureAppConfiguration(builder => builder.AddInMemoryCollection(_settings))
            .ConfigureServices(services =>
            {
                services.AddDbContext<CentralDbContext>(options => options.UseSqlite(_central.ConnectionString));
                services.AddSingleton<ITenantDbContextFactory>(_tenants);
                services.AddSingleton<ISecretManager, PassthroughSecrets>();
            })
            .Build();
        var (originalOut, originalError) = (Console.Out, Console.Error);
        await using var writer = new StringWriter();
        try
        {
            Console.SetOut(writer);
            Console.SetError(writer);
            var code = await CliMealWebhookCommands.RegistrationAsync(host, complete, Ct, new BothApis(_live, _stage));
            return (code, writer.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    private sealed class PassthroughSecrets : ISecretManager
    {
        public Task<string> DecryptAsync(string encryptedBase64, int keyVersion, CancellationToken ct) => Task.FromResult(encryptedBase64);
        public Task<(string EncryptedBase64, int KeyVersion)> EncryptAsync(string plaintext, CancellationToken ct) => Task.FromResult((plaintext, 1));
    }

    /// <summary>Gives each request to the fake of the host it names, as the network would; any other host fails the test.</summary>
    private sealed class BothApis(params FakeTrendyolGo[] apis) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            apis.Single(api => api.Host == request.RequestUri!.Host).Answer(request, request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
    }

    /// <summary>One registration at one API. A seller's key is accepted unless it is "expired".</summary>
    private sealed class FakeTrendyolGo(string host)
    {
        public string Host => host;
        public List<string> Calls { get; } = [];
        public List<long> Sellers { get; set; } = [];
        public bool Enabled { get; set; }
        public string Address { get; set; } = Receiver;
        public string HeaderSecret { get; set; } = "fake-registered-secret";
        public string Token { get; private set; } = CliMealWebhookRegistrationTests.Token;
        public bool IgnoresEnable { get; set; }

        /// <summary>What every call gets instead of its answer, and nothing is done.</summary>
        public (HttpStatusCode Status, string Body)? Refusal { get; set; }

        /// <summary>The call that is carried out while its answer is lost.</summary>
        public string? LoseTheAnswerTo { get; set; }

        public HttpResponseMessage Answer(HttpRequestMessage request, string? body)
        {
            if (Refusal is { } refusal)
                return Json(refusal.Status, refusal.Body);
            var (path, prefix) = (request.RequestUri!.AbsolutePath, "/integrator/order/meal/webhook/WaslaMeal");
            Assert.StartsWith(prefix, path, StringComparison.Ordinal);
            if (!request.Headers.GetValues("Authorization-int").SequenceEqual(["Bearer " + Token]))
                return Json(HttpStatusCode.Unauthorized, """{ "exception": "ClientApiAuthenticationException" }""");

            var key = request.Headers.Authorization is { } basic ? Encoding.UTF8.GetString(Convert.FromBase64String(basic.Parameter!)).Split(':')[0] : null;
            using var json = body is null ? null : JsonDocument.Parse(body);
            long Seller() => json!.RootElement.GetProperty("sellerId").GetInt64();
            var (call, answer) = (request.Method.Method, path[prefix.Length..]) switch
            {
                ("GET", "") => ("GET", Json(HttpStatusCode.OK, View())),
                ("PATCH", "/seller/add") => ($"add {Seller()} with {key}", key == "expired" ? Json(HttpStatusCode.Unauthorized, $"key {key} refused") : Do(() => Sellers.Add(Seller()))),
                ("PATCH", "/seller/remove") when key is null => ($"remove {Seller()}", Do(() =>
                {
                    Sellers.Remove(Seller());
                    Enabled &= Sellers.Count > 0;
                })),
                ("PATCH", "/enable") => ("enable", Do(() => Enabled = !IgnoresEnable)),
                ("PATCH", "/disable") => ("disable", Do(() => Enabled = false)),
                ("PUT", "/update") => ("update", Do(() =>
                {
                    Address = json!.RootElement.GetProperty("httpConfigs").GetProperty("baseUrl").GetString()!;
                    HeaderSecret = json.RootElement.GetProperty("secrets").GetProperty("httpHeaders").GetProperty("X-Wasla-Webhook-Key").GetString()!;
                })),
                ("POST", "/token/refresh") => ("refresh", Refreshed()),
                ("POST", "/order/test") => ($"test order {Seller()}/{json!.RootElement.GetProperty("storeId").GetInt64()} with {key}", Json(HttpStatusCode.Created, """{ "orderNumber": "123456" }""")),
                _ => throw new InvalidOperationException($"Not a documented call: {request.Method} {path}")
            };
            Calls.Add(call);
            return call == LoseTheAnswerTo ? throw new HttpRequestException("synthetic: the answer is lost") : answer;
        }

        private HttpResponseMessage Refreshed()
        {
            Token = "fake-next-token";
            return Json(HttpStatusCode.OK, $$"""{ "token": "{{Token}}" }""");
        }

        private static HttpResponseMessage Do(Action change)
        {
            change();
            return new HttpResponseMessage(HttpStatusCode.OK);
        }

        private string View() => JsonSerializer.Serialize(new
        {
            httpConfigs = new { baseUrl = Address, timeout = 5000 },
            sellerIds = Sellers,
            eventTypes = TrendyolGoMealWebhookEvents.Documented.ToDictionary(type => type, type => new { destinationUrl = "/" + type }),
            secrets = new { httpHeaders = new Dictionary<string, string> { ["X-Wasla-Webhook-Key"] = HeaderSecret } },
            lastModifiedDate = new DateTimeOffset(2026, 12, 31, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            enabled = Enabled
        });

        private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
