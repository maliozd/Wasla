using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Security;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.Integrations.Platform.TrendyolGo;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The Trendyol GO menu client (WAS-271): the documented menu read and product status write, the mapping of the
/// documented answer, unknown statuses, prices that were not reported, the classification it passes on and the
/// <c>/product/meal</c> limiter. A loopback origin and fake handlers only: no request leaves the machine, and these tests
/// prove nothing about the real provider contract (B3, WAS-276).
/// </summary>
public sealed class TrendyolGoMenuClientTests
{
    private const string MenuPath = "/integrator/product/meal/suppliers/supplier-1/stores/store-1/products";

    /// <summary>The documentation's example answer ("Menülerin Alınması", read 2026-12-01), unchanged.</summary>
    private const string DocumentedMenu = """
        {
          "ingredients": [
            { "id": 2, "name": "Soğan salatası", "price": 0, "status": "ACTIVE" }
          ],
          "modifierGroups": [
            {
              "id": 4,
              "max": 2,
              "min": 0,
              "modifierProducts": [ { "id": 5, "position": 1, "price": 10 } ],
              "name": "Çorbalar"
            }
          ],
          "products": [
            {
              "id": 1,
              "description": "Mevsim salata ile servis edilir.",
              "ingredients": [ 2 ],
              "extraIngredients": [ 3 ],
              "modifierGroups": [ { "id": 4, "position": 1 } ],
              "name": "Adana Kebap",
              "originalPrice": 30,
              "sellingPrice": 25,
              "storePrice": 25,
              "status": "ACTIVE"
            },
            {
              "id": 3,
              "description": "Biberiye Turşusu",
              "ingredients": [],
              "extraIngredients": [],
              "modifierGroups": [],
              "name": "Turşu",
              "originalPrice": 0,
              "sellingPrice": 0,
              "storePrice": 0,
              "status": "ACTIVE"
            },
            {
              "id": 4,
              "description": "Mercimek çorbası",
              "ingredients": [],
              "extraIngredients": [],
              "modifierGroups": [],
              "name": "Çorba",
              "originalPrice": 0,
              "sellingPrice": 5,
              "storePrice": 5,
              "status": "ACTIVE"
            }
          ],
          "sections": [
            {
              "id": 4567,
              "name": "Kebaplar",
              "position": 1,
              "status": "ACTIVE",
              "products": [ { "id": 1, "position": 1 } ]
            }
          ]
        }
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- Request shape (acceptance 1) ----

    [Fact]
    public async Task ReadMenu_SendsTheDocumentedGet_OverLoopback()
    {
        await using var origin = await LoopbackProviderOrigin.StartAsync();
        origin.Fail = request => request.Method == "GET" ? (200, DocumentedMenu) : null;
        await using var services = RealModeServices(origin.BaseAddress);
        var client = Assert.IsType<TrendyolGoMenuClient>(Assert.Single(services.GetServices<IPlatformMenuClient>()));

        var result = await client.ReadMenuAsync(Connection(), Ct);

        Assert.True(result.IsSuccess);
        var request = Assert.Single(origin.Requests);
        Assert.Equal("GET", request.Method);
        Assert.Equal(MenuPath, request.Path);
        Assert.Equal(string.Empty, request.Body);
        Assert.Null(request.Header("Content-Type"));
        AssertTrendyolGoHeaders(request);
    }

    [Theory]
    [InlineData(PlatformSaleStatus.Active, """{"status":"ACTIVE"}""")]
    [InlineData(PlatformSaleStatus.Passive, """{"status":"PASSIVE"}""")]
    public async Task SetProductSaleStatus_SendsTheDocumentedPut_OverLoopback(PlatformSaleStatus status, string expectedBody)
    {
        await using var origin = await LoopbackProviderOrigin.StartAsync();
        await using var services = RealModeServices(origin.BaseAddress);
        var client = services.GetRequiredService<IPlatformMenuClient>();

        var result = await client.SetProductSaleStatusAsync(Connection(), "1", status, Ct);

        Assert.Equal(PlatformCallOutcome.Succeeded, result.Outcome);
        var request = Assert.Single(origin.Requests);
        Assert.Equal("PUT", request.Method);
        Assert.Equal(MenuPath + "/1/status", request.Path);
        Assert.Equal(expectedBody, request.Body);
        Assert.Equal("application/json; charset=utf-8", request.Header("Content-Type"));
        AssertTrendyolGoHeaders(request);
    }

    [Fact]
    public async Task Requests_HaveNoQuery_AndEscapeTheIds()
    {
        var sent = new ConcurrentQueue<Uri>();
        var handler = new AsyncHandler((request, _) =>
        {
            sent.Enqueue(request.RequestUri!);
            return Task.FromResult(Json(HttpStatusCode.OK, """{"products":[],"sections":[]}"""));
        });
        var harness = Create(handler);

        Assert.True((await harness.Client.ReadMenuAsync(Connection(), Ct)).IsSuccess);
        await harness.Client.SetProductSaleStatusAsync(Connection(), "p 1", PlatformSaleStatus.Passive, Ct);
        await harness.Client.SetProductSaleStatusAsync(Connection(store: "store 2"), "9", PlatformSaleStatus.Active, Ct);

        Assert.Equal(
            [
                "https://trendyol.example" + MenuPath,
                "https://trendyol.example" + MenuPath + "/p%201/status",
                "https://trendyol.example/integrator/product/meal/suppliers/supplier-1/stores/store%202/products/9/status"
            ],
            sent.Select(u => u.AbsoluteUri));
    }

    // ---- Mapping ----

    [Fact]
    public async Task ReadMenu_MapsTheDocumentedAnswer()
    {
        var logger = new RecordingLogger();
        var harness = Create(Answering(DocumentedMenu), logger: logger);

        var result = await harness.Client.ReadMenuAsync(Connection(), Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(200, result.StatusCode);
        var menu = result.Value;
        Assert.Equivalent(
            new[] { new PlatformMenuSection("4567", "Kebaplar", PlatformSaleStatus.Active, ["1"], 1) },
            menu.Sections,
            strict: true);
        Assert.Equivalent(
            new[]
            {
                new PlatformMenuProduct("1", "Adana Kebap", PlatformSaleStatus.Active, ["2"], ["4"], "Mevsim salata ile servis edilir.", 25m, ["3"]),
                new PlatformMenuProduct("3", "Turşu", PlatformSaleStatus.Active, [], [], "Biberiye Turşusu", 0m, []),
                new PlatformMenuProduct("4", "Çorba", PlatformSaleStatus.Active, [], [], "Mercimek çorbası", 5m, [])
            },
            menu.Products,
            strict: true);
        Assert.Equivalent(
            new[] { new PlatformMenuIngredient("2", "Soğan salatası", PlatformSaleStatus.Active) },
            menu.Ingredients,
            strict: true);

        // The example's option 5 is not among its products, so its status is not known and it has no name.
        var group = Assert.Single(menu.ModifierGroups);
        Assert.Equal(("4", "Çorbalar", PlatformSaleStatus.Unknown), (group.Id, group.Name, group.Status));
        Assert.Equal(0, group.Min);
        Assert.Equal(2, group.Max);
        Assert.Equivalent(new[] { new PlatformMenuModifierOption("5", "", PlatformSaleStatus.Unknown, 10m) }, group.Options, strict: true);

        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("OptionsWithoutProduct=1", warning.Message, StringComparison.Ordinal);
        Assert.Contains("MissingStatus=none", warning.Message, StringComparison.Ordinal);
        Assert.Contains("UnrecognizedStatus=none", warning.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A modifier option is a product: it takes that product's name and sale status, and its own price inside the group.
    /// Only a reported 0 is a 0 TL option; a price the platform did not report stays null, so a caller can never count it
    /// as free. The same holds for a product's selling price.
    /// </summary>
    [Fact]
    public async Task ModifierOptions_TakeTheirProductsStatus_AndAMissingPriceIsNullNeverZero()
    {
        const string body = """
            {
              "sections": [],
              "products": [
                { "id": 10, "name": "Pilav", "status": "PASSIVE", "sellingPrice": 0, "originalPrice": null },
                { "id": 11, "name": "Bulgur", "status": "ACTIVE", "sellingPrice": 0 },
                { "id": 12, "name": "Patates", "status": "ACTIVE" },
                { "id": 13, "name": "Salata", "status": "ACTIVE", "sellingPrice": 7.5 }
              ],
              "modifierGroups": [
                {
                  "id": 20, "name": "Garnitür", "min": 1, "max": 1,
                  "modifierProducts": [
                    { "id": 10, "position": 1, "price": 0 },
                    { "id": 11, "position": 2, "price": 0 },
                    { "id": 12, "position": 3 },
                    { "id": 13, "position": 4, "price": 7.5 },
                    { "id": 99, "position": 5, "price": 0 }
                  ]
                },
                { "id": 21, "name": "Sos", "modifierProducts": [] }
              ]
            }
            """;
        var logger = new RecordingLogger();
        var harness = Create(Answering(body), logger: logger);

        var menu = (await harness.Client.ReadMenuAsync(Connection(), Ct)).Value!;

        var group = menu.ModifierGroups[0];
        Assert.Equal(1, group.Min);
        Assert.Equal(1, group.Max);
        Assert.Equivalent(
            new[]
            {
                new PlatformMenuModifierOption("10", "Pilav", PlatformSaleStatus.Passive, 0m),
                new PlatformMenuModifierOption("11", "Bulgur", PlatformSaleStatus.Active, 0m),
                new PlatformMenuModifierOption("12", "Patates", PlatformSaleStatus.Active, null),
                new PlatformMenuModifierOption("13", "Salata", PlatformSaleStatus.Active, 7.5m),
                new PlatformMenuModifierOption("99", "", PlatformSaleStatus.Unknown, 0m)
            },
            group.Options,
            strict: true);
        Assert.Null(group.Options[2].Price);
        Assert.NotEqual(0m, group.Options[2].Price);

        // No min or max reported: null, not 0.
        Assert.Null(menu.ModifierGroups[1].Min);
        Assert.Null(menu.ModifierGroups[1].Max);
        Assert.Empty(menu.ModifierGroups[1].Options);

        Assert.Equal(new decimal?[] { 0m, 0m, null, 7.5m }, menu.Products.Select(p => p.Price));
        Assert.All(menu.Products, p => Assert.Null(p.Description));
        Assert.All(menu.Products, p => Assert.Null(p.ExtraIngredientIds));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("OptionsWithoutProduct=1", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("\"ACTIVE\"", PlatformSaleStatus.Active)]
    [InlineData("\"PASSIVE\"", PlatformSaleStatus.Passive)]
    [InlineData("\"active\"", PlatformSaleStatus.Active)]
    [InlineData("\"Passive\"", PlatformSaleStatus.Passive)]
    public async Task KnownStatuses_AreMapped_AndNotLogged(string status, PlatformSaleStatus expected)
    {
        var logger = new RecordingLogger();
        var harness = Create(Answering(MenuWithStatus($"\"status\": {status}")), logger: logger);

        var menu = (await harness.Client.ReadMenuAsync(Connection(), Ct)).Value!;

        Assert.Equal(expected, Assert.Single(menu.Products).Status);
        Assert.Equal(expected, Assert.Single(menu.Sections).Status);
        Assert.Equal(expected, Assert.Single(menu.Ingredients).Status);
        Assert.Equal(expected, Assert.Single(menu.ModifierGroups).Status);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
    }

    /// <summary>Acceptance 3: a status that is not ACTIVE or PASSIVE is Unknown and logged, never active or passive.</summary>
    [Theory]
    [InlineData("\"status\": \"DELETED\"", "DELETED")]
    [InlineData("\"status\": \"\"", "(other)")]
    [InlineData("\"status\": \"ACT IVE\\nforged=1\"", "(other)")]
    [InlineData("\"status\": \"ACTIVE_SOON\"", "ACTIVE_SOON")]
    public async Task UnrecognizedStatuses_AreUnknown_AndLogged(string status, string loggedValue)
    {
        var logger = new RecordingLogger();
        var harness = Create(Answering(MenuWithStatus(status)), logger: logger);

        var menu = (await harness.Client.ReadMenuAsync(Connection(), Ct)).Value!;

        Assert.Equal(PlatformSaleStatus.Unknown, Assert.Single(menu.Products).Status);
        Assert.Equal(PlatformSaleStatus.Unknown, Assert.Single(menu.Sections).Status);
        Assert.Equal(PlatformSaleStatus.Unknown, Assert.Single(menu.Ingredients).Status);
        Assert.Equal(PlatformSaleStatus.Unknown, Assert.Single(menu.ModifierGroups).Status);
        Assert.Equal(PlatformSaleStatus.Unknown, Assert.Single(menu.ModifierGroups[0].Options).Status);
        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("UnrecognizedStatus=Ingredients=1,ModifierGroups=1,Products=1,Sections=1", warning.Message, StringComparison.Ordinal);
        Assert.Contains($"UnrecognizedValues={loggedValue} ", warning.Message, StringComparison.Ordinal);
        Assert.Contains("MissingStatus=none", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("forged", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Kebap", warning.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A missing status is Unknown and logged where the documentation shows one (products, sections, ingredients). A
    /// modifier group has none in the documentation, so its missing status is Unknown without a log entry.
    /// </summary>
    [Fact]
    public async Task MissingStatuses_AreUnknown_AndLoggedWhereTheDocumentationShowsOne()
    {
        var logger = new RecordingLogger();
        var harness = Create(Answering(MenuWithStatus("\"status\": null")), logger: logger);

        var menu = (await harness.Client.ReadMenuAsync(Connection(), Ct)).Value!;

        Assert.Equal(PlatformSaleStatus.Unknown, Assert.Single(menu.Products).Status);
        Assert.Equal(PlatformSaleStatus.Unknown, Assert.Single(menu.Sections).Status);
        Assert.Equal(PlatformSaleStatus.Unknown, Assert.Single(menu.Ingredients).Status);
        Assert.Equal(PlatformSaleStatus.Unknown, Assert.Single(menu.ModifierGroups).Status);
        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("MissingStatus=Ingredients=1,Products=1,Sections=1 ", warning.Message, StringComparison.Ordinal);
        Assert.Contains("UnrecognizedStatus=none", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ids_AreReadAsNumbersOrStrings_WithoutLosingDigits()
    {
        const string body = """
            {
              "sections": [ { "id": "s-1", "name": "A", "status": "ACTIVE", "products": [ { "id": 9007199254740993 }, { "id": "p-2" } ] } ],
              "products": [
                { "id": 9007199254740993, "name": "Big", "status": "ACTIVE", "ingredients": [ 18446744073709551617, "i-2" ] },
                { "id": "p-2", "name": "Text", "status": "ACTIVE" }
              ]
            }
            """;
        var harness = Create(Answering(body));

        var menu = (await harness.Client.ReadMenuAsync(Connection(), Ct)).Value!;

        Assert.Equal(["9007199254740993", "p-2"], menu.Products.Select(p => p.Id));
        Assert.Equal(["18446744073709551617", "i-2"], menu.Products[0].IngredientIds);
        Assert.Equal(["9007199254740993", "p-2"], menu.Sections[0].ProductIds);
        Assert.Equal("s-1", menu.Sections[0].Id);
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("-1")]
    [InlineData("1e3")]
    [InlineData("true")]
    [InlineData("{}")]
    public async Task AnIdThatIsNeitherAWholeNumberNorAString_MakesTheAnswerUnreadable(string id)
    {
        var harness = Create(Answering($$"""{"sections":[],"products":[{"id":{{id}},"name":"X","status":"ACTIVE"}]}"""));

        var result = await harness.Client.ReadMenuAsync(Connection(), Ct);

        Assert.Equal(PlatformCallOutcome.Unknown, result.Outcome);
        Assert.Equal(PlatformCallFailure.UnreadableResponse, result.Failure);
        Assert.Null(result.Value);
    }

    [Fact]
    public async Task EntriesWithoutAnId_AreLeftOut_AndLogged()
    {
        const string body = """
            {
              "sections": [ { "name": "No id", "status": "ACTIVE" }, { "id": 1, "name": "S", "status": "ACTIVE", "products": [ { "position": 1 }, null, { "id": 5 } ] } ],
              "products": [ null, { "id": null, "name": "Null id", "status": "ACTIVE" }, { "id": "  ", "status": "ACTIVE" }, { "id": 5, "name": "Kept", "status": "ACTIVE", "ingredients": [ null, 2 ] } ],
              "ingredients": [ { "name": "No id", "status": "ACTIVE" } ],
              "modifierGroups": [ { "name": "No id" }, { "id": 7, "modifierProducts": [ { "price": 0 }, { "id": 5, "price": 0 } ] } ]
            }
            """;
        var logger = new RecordingLogger();
        var harness = Create(Answering(body), logger: logger);

        var menu = (await harness.Client.ReadMenuAsync(Connection(), Ct)).Value!;

        Assert.Equal(["5"], menu.Products.Select(p => p.Id));
        Assert.Equal(["2"], menu.Products[0].IngredientIds);
        Assert.Equal(["1"], menu.Sections.Select(s => s.Id));
        Assert.Equal(["5"], menu.Sections[0].ProductIds);
        Assert.Empty(menu.Ingredients);
        Assert.Equal(["5"], Assert.Single(menu.ModifierGroups).Options.Select(o => o.Id));
        // Sections 3 (one entry, two product references), products 4 (null entry, null id, blank id, null ingredient),
        // ingredients 1, modifier groups 2 (one group, one option).
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("WithoutId=10", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Lists_AreOrderedByPosition_EntriesWithoutOneLastInTheAnswersOrder()
    {
        const string body = """
            {
              "sections": [
                { "id": "c", "position": 3, "status": "ACTIVE", "products": [ { "id": "z", "position": 2 }, { "id": "y" }, { "id": "x", "position": 1 } ] },
                { "id": "none-1", "status": "ACTIVE" },
                { "id": "a", "position": 1, "status": "ACTIVE" },
                { "id": "none-2", "status": "ACTIVE" },
                { "id": "b", "position": 2, "status": "ACTIVE" }
              ],
              "products": [ { "id": "x", "status": "ACTIVE", "modifierGroups": [ { "id": "g2", "position": 2 }, { "id": "g1", "position": 1 } ] } ],
              "modifierGroups": [ { "id": "g1", "modifierProducts": [ { "id": "x", "position": 2 }, { "id": "y", "position": 1 } ] } ]
            }
            """;
        var harness = Create(Answering(body));

        var menu = (await harness.Client.ReadMenuAsync(Connection(), Ct)).Value!;

        Assert.Equal(["a", "b", "c", "none-1", "none-2"], menu.Sections.Select(s => s.Id));
        Assert.Equal(new int?[] { 1, 2, 3, null, null }, menu.Sections.Select(s => s.Position));
        Assert.Equal(["x", "z", "y"], menu.Sections[2].ProductIds);
        Assert.Equal(["g1", "g2"], menu.Products[0].ModifierGroupIds);
        Assert.Equal(["y", "x"], menu.ModifierGroups[0].Options.Select(o => o.Id));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"products":[]}""")]
    [InlineData("""{"sections":[]}""")]
    [InlineData("""{"page":0,"size":50,"content":[]}""")]
    public async Task AnAnswerWithoutProductsOrSections_IsUnreadable_NeverAnEmptyMenu(string body)
    {
        var logger = new RecordingLogger();
        var harness = Create(Answering(body), logger: logger);

        var result = await harness.Client.ReadMenuAsync(Connection(), Ct);

        Assert.Equal(PlatformCallOutcome.Unknown, result.Outcome);
        Assert.Equal(PlatformCallFailure.UnreadableResponse, result.Failure);
        Assert.Equal(200, result.StatusCode);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Reason=MissingProductsOrSections", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnEmptyMenu_WithProductsAndSections_IsASuccess()
    {
        var harness = Create(Answering("""{"products":[],"sections":[]}"""));

        var result = await harness.Client.ReadMenuAsync(Connection(), Ct);

        Assert.True(result.IsSuccess);
        Assert.Empty(result.Value.Products);
        Assert.Empty(result.Value.Sections);
        Assert.Empty(result.Value.Ingredients);
        Assert.Empty(result.Value.ModifierGroups);
    }

    // ---- Classification (acceptance 4) ----

    [Theory]
    [InlineData(409, "application/json", PlatformCallOutcome.Conflict)]
    [InlineData(400, "application/json", PlatformCallOutcome.Rejected)]
    [InlineData(404, "text/plain", PlatformCallOutcome.NotSupported)]
    [InlineData(404, "application/json", PlatformCallOutcome.Rejected)]
    [InlineData(401, "application/json", PlatformCallOutcome.AuthFailed)]
    [InlineData(403, null, PlatformCallOutcome.AuthFailed)]
    [InlineData(429, null, PlatformCallOutcome.Throttled)]
    [InlineData(500, "application/json", PlatformCallOutcome.Unknown)]
    [InlineData(503, null, PlatformCallOutcome.Unknown)]
    public async Task ProviderAnswers_AreClassified_AndSentOnce(int status, string? mediaType, PlatformCallOutcome expected)
    {
        var handler = new AsyncHandler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = mediaType is null
                ? new ByteArrayContent("""{"products":[],"sections":[]}"""u8.ToArray())
                : new StringContent("""{"errors":[{"key":"store.notfound.error"}],"products":[],"sections":[]}""", Encoding.UTF8, mediaType)
        }));
        var harness = Create(handler);

        var write = await harness.Client.SetProductSaleStatusAsync(Connection(), "1", PlatformSaleStatus.Passive, Ct);
        var read = await harness.Client.ReadMenuAsync(Connection(), Ct);

        Assert.Equal((expected, PlatformCallFailure.Status, (int?)status), (write.Outcome, write.Failure, write.StatusCode));
        Assert.Equal((expected, PlatformCallFailure.Status, (int?)status), (read.Outcome, read.Failure, read.StatusCode));
        Assert.Null(read.Value);
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task Write_Timeout_IsUnknown_AndNotRepeated()
    {
        var handler = new AsyncHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        var harness = Create(handler, timeout: TimeSpan.FromMilliseconds(200));

        var result = await harness.Client.SetProductSaleStatusAsync(Connection(), "1", PlatformSaleStatus.Active, Ct);

        Assert.Equal((PlatformCallOutcome.Unknown, PlatformCallFailure.Timeout), (result.Outcome, result.Failure));
        Assert.Equal(1, handler.Requests);
    }

    // ---- Limiter (acceptance 5) ----

    [Fact]
    public async Task MenuCalls_TakePermitsFromTheProductFamilyOnly()
    {
        var clock = new LimiterClock();
        var handler = Answering("""{"products":[],"sections":[]}""");
        var harness = Create(handler, clock, storeLimit: 1, productLimit: 2);

        await harness.Client.ReadMenuAsync(Connection(), Ct);
        await harness.Client.SetProductSaleStatusAsync(Connection(), "1", PlatformSaleStatus.Passive, Ct);
        Assert.Empty(clock.Waits);

        // The store family still has its one permit: no menu call took it.
        await harness.Transport.StoreLimiter.AcquireAsync(Ct);
        Assert.Empty(clock.Waits);

        // A third menu call waits for the product window.
        await harness.Client.ReadMenuAsync(Connection(), Ct);
        Assert.Equal([TrendyolRequestRateLimiter.DefaultWindow], clock.Waits);
    }

    [Fact]
    public async Task AThrottledMenuCall_DefersTheProductFamilyOnly()
    {
        var clock = new LimiterClock();
        var handler = new AsyncHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)));
        var harness = Create(handler, clock);

        var result = await harness.Client.SetProductSaleStatusAsync(Connection(), "1", PlatformSaleStatus.Passive, Ct);

        Assert.Equal(PlatformCallOutcome.Throttled, result.Outcome);
        await harness.Transport.StoreLimiter.AcquireAsync(Ct);
        Assert.Empty(clock.Waits);
        await harness.Transport.ProductLimiter.AcquireAsync(Ct);
        Assert.Equal([TrendyolGoFoodPlatformClient.DefaultThrottleDelay], clock.Waits);
    }

    // ---- Refusals before anything is sent ----

    [Theory]
    [InlineData(PlatformSaleStatus.Unknown)]
    [InlineData((PlatformSaleStatus)7)]
    public async Task Write_OnlyActiveOrPassive_AnythingElseThrowsBeforeSending(PlatformSaleStatus status)
    {
        var handler = Answering("{}");
        var credentials = new CountingCredentials();
        var harness = Create(handler);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            harness.Client.SetProductSaleStatusAsync(Connection(credentials: credentials), "1", status, Ct));

        Assert.Equal(0, handler.Requests);
        Assert.Equal(0, credentials.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    public async Task Write_AProductIdThatCannotBeAPathSegment_ThrowsBeforeSending(string? productId)
    {
        var handler = Answering("{}");
        var credentials = new CountingCredentials();
        var harness = Create(handler);

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            harness.Client.SetProductSaleStatusAsync(Connection(credentials: credentials), productId!, PlatformSaleStatus.Passive, Ct));

        Assert.Equal(0, handler.Requests);
        Assert.Equal(0, credentials.Calls);
    }

    public static TheoryData<string, ProviderPlatform, string, string?, string?, Type> UnusableConnections() => new()
    {
        { "another platform", ProviderPlatform.Yemeksepeti, "store-1", "supplier-1", "executor@example.invalid", typeof(ArgumentException) },
        { "no store", ProviderPlatform.TrendyolYemek, " ", "supplier-1", "executor@example.invalid", typeof(InvalidOperationException) },
        { "no supplier or store", ProviderPlatform.TrendyolYemek, "", null, "executor@example.invalid", typeof(InvalidOperationException) },
        { "no executor", ProviderPlatform.TrendyolYemek, "store-1", "supplier-1", null, typeof(InvalidOperationException) }
    };

    [Theory]
    [MemberData(nameof(UnusableConnections))]
    public async Task AConnectionThatCannotBeCalled_ThrowsBeforeSendingOrReadingCredentials(
        string reason, ProviderPlatform platform, string store, string? supplier, string? executor, Type exception)
    {
        _ = reason;
        var handler = Answering("{}");
        var credentials = new CountingCredentials();
        var harness = Create(handler);
        var connection = new ProviderConnectionContext(Guid.NewGuid(), platform, store, supplier, executor, isActive: true, credentials);

        Assert.IsType(exception, await Record.ExceptionAsync(() => harness.Client.ReadMenuAsync(connection, Ct)));
        Assert.IsType(exception, await Record.ExceptionAsync(() =>
            harness.Client.SetProductSaleStatusAsync(connection, "1", PlatformSaleStatus.Active, Ct)));

        Assert.Equal(0, handler.Requests);
        Assert.Equal(0, credentials.Calls);
    }

    [Fact]
    public async Task Read_CancelledBeforeSending_Throws_AndSendsNothing()
    {
        var handler = Answering("{}");
        var harness = Create(handler);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.Client.ReadMenuAsync(Connection(), cts.Token));

        Assert.Equal(0, handler.Requests);
    }

    // ---- Registration ----

    [Fact]
    public async Task RealMode_RegistersOneTrendyolGoMenuClient_ForTheProcess()
    {
        await using var services = RealModeServices(new Uri("https://trendyol.example/"));

        var client = Assert.IsType<TrendyolGoMenuClient>(Assert.Single(services.GetServices<IPlatformMenuClient>()));
        Assert.Same(client, services.GetRequiredService<IPlatformMenuClient>());
        Assert.Equal(ProviderPlatform.TrendyolYemek, client.Platform);
    }

    // ---- Helpers ----

    private static void AssertTrendyolGoHeaders(LoopbackRequest request)
    {
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("key-1:secret-1")), request.Header("Authorization"));
        Assert.Equal("Wasla", request.Header("x-agentname"));
        Assert.Equal("executor@example.invalid", request.Header("x-executor-user"));
        Assert.Equal("supplier-1 - Wasla", request.Header("User-Agent"));
    }

    /// <summary>One product, section, ingredient and modifier group (with that product as its option), all with <paramref name="statusMember"/>.</summary>
    private static string MenuWithStatus(string statusMember) => $$"""
        {
          "sections": [ { "id": 1, "name": "Kebaplar", {{statusMember}}, "products": [ { "id": 2, "position": 1 } ] } ],
          "products": [ { "id": 2, "name": "Adana Kebap", {{statusMember}}, "ingredients": [ 3 ], "modifierGroups": [ { "id": 4, "position": 1 } ] } ],
          "ingredients": [ { "id": 3, "name": "Soğan", {{statusMember}} } ],
          "modifierGroups": [ { "id": 4, "name": "Ek", {{statusMember}}, "min": 1, "modifierProducts": [ { "id": 2, "position": 1, "price": 0 } ] } ]
        }
        """;

    private static ServiceProvider RealModeServices(Uri baseAddress)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Platforms:ProviderMode"] = "Real",
                ["ConnectionStrings:CentralDb"] = "Server=unused;Database=unused",
                ["Platform:TrendyolGo:BaseUrl"] = baseAddress.AbsoluteUri,
                ["Platform:Yemeksepeti:BaseUrl"] = baseAddress.AbsoluteUri
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWaslaInfrastructure(configuration);
        services.AddSingleton<ISecretManager, PassthroughSecrets>();
        return services.BuildServiceProvider();
    }

    private static Harness Create(
        HttpMessageHandler handler,
        LimiterClock? clock = null,
        RecordingLogger? logger = null,
        TimeSpan? timeout = null,
        int storeLimit = TrendyolRequestRateLimiter.DefaultPermitLimit,
        int productLimit = TrendyolRequestRateLimiter.DefaultPermitLimit)
    {
        clock ??= new LimiterClock();
        var transport = new TrendyolGoStoreMenuTransport(
            () => new HttpClient(handler, disposeHandler: false)
            {
                BaseAddress = new Uri("https://trendyol.example/"),
                Timeout = timeout ?? TimeSpan.FromSeconds(15)
            },
            Options.Create(new TrendyolGoOptions { AgentName = "Wasla", BaseUrl = "https://trendyol.example/" }),
            new TrendyolGoDeploymentApiRouter(),
            NullLogger<TrendyolGoStoreMenuTransport>.Instance,
            clock,
            clock.Limiter(storeLimit),
            clock.Limiter(productLimit));
        return new Harness(new TrendyolGoMenuClient(transport, logger ?? new RecordingLogger()), transport);
    }

    private static ProviderConnectionContext Connection(string store = "store-1", IProviderCredentialSource? credentials = null) =>
        new(
            Guid.NewGuid(),
            ProviderPlatform.TrendyolYemek,
            store,
            "supplier-1",
            "executor@example.invalid",
            isActive: true,
            credentials ?? new CountingCredentials());

    private static AsyncHandler Answering(string body) =>
        new((_, _) => Task.FromResult(Json(HttpStatusCode.OK, body)));

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed record Harness(TrendyolGoMenuClient Client, TrendyolGoStoreMenuTransport Transport);

    private sealed record LogEntry(LogLevel Level, string Message);

    private sealed class RecordingLogger : ILogger<TrendyolGoMenuClient>
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public IReadOnlyList<LogEntry> Entries => _entries.ToArray();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue(new LogEntry(logLevel, formatter(state, exception)));
    }

    private sealed class CountingCredentials : IProviderCredentialSource
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<ProviderCredentials> GetCredentialsAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new ProviderCredentials("key-1", "secret-1"));
        }
    }

    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return responder(request, cancellationToken);
        }
    }
}
