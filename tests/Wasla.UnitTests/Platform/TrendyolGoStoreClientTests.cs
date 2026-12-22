using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Security;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.Integrations.Platform.TrendyolGo;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The Trendyol GO branch client (WAS-270): the documented store-list read and status write, the paged lookup of the
/// connection's own store, working hours read for display, unknown statuses, the store family limiter and the rule that
/// a write goes only to a store a lookup found under the supplier. Fake handlers only: no request leaves the process,
/// and these tests prove nothing about the real provider (that is A3, WAS-275).
/// </summary>
public sealed class TrendyolGoStoreClientTests
{
    private const string Supplier = "9001";
    private const string Store = "4021";
    private const string OtherStore = "4022";
    private const string BaseUrl = "https://trendyol.example/";
    private const string StatusPath = "/integrator/store/meal/suppliers/9001/stores/4021/status";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string ListUri(int page) => $"{BaseUrl}integrator/store/meal/suppliers/{Supplier}/stores?page={page}&size=50";

    // ---- request shape (acceptance 1) ----

    [Fact]
    public async Task ReadBranch_SendsTheDocumentedGet_AndReadsOnlyTheConnectionsStore()
    {
        var fake = new FakeProvider(_ => Json(DocumentedPage()));
        var client = fake.Client();
        var credentials = new CountingCredentials();

        var result = await client.ReadBranchAsync(Connection(credentials: credentials), Ct);

        var request = Assert.Single(fake.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(ListUri(0), request.Uri.AbsoluteUri);
        AssertDocumentedHeaders(request);
        Assert.Null(request.Body);

        Assert.True(result.IsSuccess);
        Assert.Equal(200, result.StatusCode);
        Assert.Equal(Store, result.Value.StoreId);
        Assert.Equal("Restoran", result.Value.Name);
        // The other restaurant of the supplier comes first and is CLOSED; only the connection's store is read.
        Assert.Equal(PlatformBranchStatus.Open, result.Value.Status);
        var period = Assert.Single(result.Value.WorkingHours!.Periods);
        Assert.Equal(new PlatformWorkingPeriod(DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(12, 0)), period);
        Assert.Equal(1, credentials.Calls);
    }

    [Theory]
    [InlineData(PlatformBranchStatus.Open, """{"status":"OPEN"}""")]
    [InlineData(PlatformBranchStatus.Closed, """{"status":"CLOSED"}""")]
    public async Task SetBranchStatus_SendsTheDocumentedPut_Once(PlatformBranchStatus status, string body)
    {
        var fake = new FakeProvider(r => r.Method == HttpMethod.Get ? Json(DocumentedPage()) : new HttpResponseMessage(HttpStatusCode.OK));
        var client = fake.Client();
        Assert.True((await client.ReadBranchAsync(Connection(), Ct)).IsSuccess);

        var result = await client.SetBranchStatusAsync(Connection(), status, Ct);

        Assert.Equal(PlatformCallOutcome.Succeeded, result.Outcome);
        Assert.Equal(200, result.StatusCode);
        var put = Assert.Single(fake.Requests, r => r.Method == HttpMethod.Put);
        Assert.Equal(2, fake.Requests.Count);
        Assert.Equal(BaseUrl.TrimEnd('/') + StatusPath, put.Uri.AbsoluteUri);
        Assert.Equal(body, put.Body);
        Assert.Equal("application/json", put.ContentType);
        AssertDocumentedHeaders(put);
    }

    [Fact]
    public async Task Ids_AreEscapedInThePath_AndAnIdThatWouldLeaveTheStoreFamily_SendsNothing()
    {
        var fake = new FakeProvider(_ => Json(Page(1, StoreJson("store 1"))));
        var client = fake.Client();

        Assert.True((await client.ReadBranchAsync(Connection(supplier: "sup 1", store: "store 1"), Ct)).IsSuccess);
        Assert.Equal($"{BaseUrl}integrator/store/meal/suppliers/sup%201/stores?page=0&size=50", Assert.Single(fake.Requests).Uri.AbsoluteUri);

        await Assert.ThrowsAsync<ArgumentException>(() => client.ReadBranchAsync(Connection(supplier: ".."), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SetBranchStatusAsync(Connection(supplier: "a/b"), PlatformBranchStatus.Closed, Ct));
        Assert.Single(fake.Requests);
    }

    // ---- the connection's own store only (acceptance 3) ----

    [Theory]
    [InlineData("4021", true)]
    [InlineData("\"4021\"", true)]
    [InlineData("\" 4021 \"", true)]
    [InlineData("40210", false)]
    [InlineData("402", false)]
    [InlineData("\"04021\"", false)]
    [InlineData("null", false)]
    [InlineData("[4021]", false)]
    [InlineData("{\"id\":4021}", false)]
    public async Task OnlyARestaurantWhoseIdIsTheConnectionsStoreId_IsTheBranch(string idJson, bool matches)
    {
        var fake = new FakeProvider(_ => Json(Page(1, StoreJson(OtherStore, status: "CLOSED"), $$"""{"id":{{idJson}},"workingStatus":"OPEN"}""")));

        var result = await fake.Client().ReadBranchAsync(Connection(), Ct);

        if (matches)
        {
            Assert.Equal(PlatformBranchStatus.Open, result.Value!.Status);
            Assert.Equal(Store, result.Value.StoreId);
        }
        else
        {
            Assert.Equal(PlatformCallOutcome.Unknown, result.Outcome);
            Assert.Equal(PlatformCallFailure.StoreNotFound, result.Failure);
            Assert.Null(result.Value);
        }
    }

    [Fact]
    public async Task AnotherRestaurantOfTheSupplier_IsNeverReported_NorWritten()
    {
        var fake = new FakeProvider(r => r.Method == HttpMethod.Get
            ? Json(Page(1, StoreJson(OtherStore, status: "CLOSED"), StoreJson("4023", status: "OPEN")))
            : new HttpResponseMessage(HttpStatusCode.OK));
        var client = fake.Client();

        var read = await client.ReadBranchAsync(Connection(), Ct);
        var write = await client.SetBranchStatusAsync(Connection(), PlatformBranchStatus.Closed, Ct);

        Assert.Equal(PlatformCallOutcome.Unknown, read.Outcome);
        Assert.Equal(PlatformCallFailure.StoreNotFound, read.Failure);
        Assert.Null(read.Value);
        Assert.Equal(PlatformCallOutcome.Unknown, write.Outcome);
        Assert.Equal(PlatformCallFailure.StoreNotFound, write.Failure);
        Assert.All(fake.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        Assert.Equal(2, fake.Requests.Count);
        Assert.Contains(fake.Log.Entries, e => e.Level == LogLevel.Warning
                                               && e.Property("Reason") == "ListEnded"
                                               && e.Message.Contains("without the connection's store", StringComparison.Ordinal));
    }

    // ---- paging ----

    [Fact]
    public async Task Lookup_ReadsFromPageZero_AndStopsAtThePageThatHoldsTheStore()
    {
        var fake = new FakeProvider(r => Json(PageNumber(r) switch
        {
            0 => Page(3, StoreJson(OtherStore)),
            1 => Page(3, StoreJson("4023"), StoreJson(Store, status: "CLOSED")),
            _ => Page(3, StoreJson(Store, status: "OPEN"))
        }));

        var result = await fake.Client().ReadBranchAsync(Connection(), Ct);

        Assert.Equal(PlatformBranchStatus.Closed, result.Value!.Status);
        Assert.Equal([ListUri(0), ListUri(1)], fake.Requests.Select(r => r.Uri.AbsoluteUri));
    }

    [Fact]
    public async Task Lookup_EndsAtTheLastReportedPage_AsStoreNotFound()
    {
        var fake = new FakeProvider(_ => Json(Page(2, StoreJson(OtherStore))));

        var result = await fake.Client().ReadBranchAsync(Connection(), Ct);

        Assert.Equal(PlatformCallFailure.StoreNotFound, result.Failure);
        Assert.Equal(PlatformCallOutcome.Unknown, result.Outcome);
        Assert.Equal(200, result.StatusCode);
        Assert.Equal([ListUri(0), ListUri(1)], fake.Requests.Select(r => r.Uri.AbsoluteUri));
    }

    [Fact]
    public async Task Lookup_ReadsAtMostTwentyPages()
    {
        var fake = new FakeProvider(_ => Json(Page(100, StoreJson(OtherStore))));

        var result = await fake.Client().ReadBranchAsync(Connection(), Ct);

        Assert.Equal(PlatformCallFailure.StoreNotFound, result.Failure);
        Assert.Equal(Enumerable.Range(0, TrendyolGoStoreClient.MaxPages).Select(ListUri), fake.Requests.Select(r => r.Uri.AbsoluteUri));
        Assert.Contains(fake.Log.Entries, e => e.Level == LogLevel.Warning && e.Property("Reason") == "PageCapReached" && e.Property("PagesRead") == "20");
    }

    [Fact]
    public async Task Lookup_WithoutTotalPages_GoesOnAfterAFullPage_AndEndsAfterAShortOne()
    {
        var full = Enumerable.Range(0, TrendyolGoStoreClient.PageSize).Select(i => StoreJson((5000 + i).ToString())).ToArray();
        var fake = new FakeProvider(r => Json(PageNumber(r) switch
        {
            0 => PageWithoutTotal(full),
            _ => PageWithoutTotal(StoreJson(OtherStore))
        }));

        var result = await fake.Client().ReadBranchAsync(Connection(), Ct);

        Assert.Equal(PlatformCallFailure.StoreNotFound, result.Failure);
        Assert.Equal([ListUri(0), ListUri(1)], fake.Requests.Select(r => r.Uri.AbsoluteUri));
    }

    [Fact]
    public async Task Lookup_AnEmptyPage_EndsTheList()
    {
        var fake = new FakeProvider(_ => Json("""{"restaurants":[],"totalPages":5,"totalElements":0}"""));

        var result = await fake.Client().ReadBranchAsync(Connection(), Ct);

        Assert.Equal(PlatformCallFailure.StoreNotFound, result.Failure);
        Assert.Single(fake.Requests);
    }

    [Theory]
    [InlineData(500, PlatformCallOutcome.Unknown)]
    [InlineData(429, PlatformCallOutcome.Throttled)]
    [InlineData(401, PlatformCallOutcome.AuthFailed)]
    public async Task APageThatFails_EndsTheLookupWithItsResult_AndIsNotRepeated(int status, PlatformCallOutcome expected)
    {
        var fake = new FakeProvider(r => PageNumber(r) == 0
            ? Json(Page(3, StoreJson(OtherStore)))
            : new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("""{"error":"x"}""", Encoding.UTF8, "application/json") });

        var result = await fake.Client().ReadBranchAsync(Connection(), Ct);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(PlatformCallFailure.Status, result.Failure);
        Assert.Equal(status, result.StatusCode);
        Assert.Equal(2, fake.Requests.Count);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"restaurants":null,"totalPages":1}""")]
    [InlineData("""{"restaurants":[1],"totalPages":1}""")]
    [InlineData("""{"restaurants":{},"totalPages":1}""")]
    public async Task AStoreListThatCannotBeRead_IsUnknown(string body)
    {
        var fake = new FakeProvider(_ => Json(body));

        var result = await fake.Client().ReadBranchAsync(Connection(), Ct);

        Assert.Equal(PlatformCallOutcome.Unknown, result.Outcome);
        Assert.Equal(PlatformCallFailure.UnreadableResponse, result.Failure);
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task AnotherRestaurantsFieldsOfAnUnexpectedType_DoNotFailThePage()
    {
        var fake = new FakeProvider(_ => Json(Page(
            1,
            """{"id":4022,"name":17,"workingStatus":["OPEN"],"workingHours":"always","supplierId":"x"}""",
            StoreJson(Store, status: "CLOSED"))));

        var result = await fake.Client().ReadBranchAsync(Connection(), Ct);

        Assert.Equal(PlatformBranchStatus.Closed, result.Value!.Status);
    }

    // ---- unknown workingStatus (acceptance 4) ----

    [Theory]
    [InlineData("\"BUSY\"", "BUSY")]
    [InlineData("\"open\"", "open")]
    [InlineData("\"Closed\"", "Closed")]
    [InlineData("\"\"", "(text of 0 characters)")]
    [InlineData("\"OPEN NOW, call 0555\"", "(text of 19 characters)")]
    [InlineData("null", "(Null)")]
    [InlineData("1", "(Number)")]
    [InlineData(null, "(missing)")]
    public async Task AnUnknownWorkingStatus_IsUnknown_AndLoggedAsAWarning(string? statusJson, string logged)
    {
        var store = statusJson is null ? $$"""{"id":{{Store}}}""" : $$"""{"id":{{Store}},"workingStatus":{{statusJson}}}""";
        var fake = new FakeProvider(_ => Json(Page(1, store)));

        var result = await fake.Client().ReadBranchAsync(Connection(), Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(PlatformBranchStatus.Unknown, result.Value.Status);
        var warning = Assert.Single(fake.Log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("does not recognize", warning.Message, StringComparison.Ordinal);
        Assert.Equal(logged, warning.Property("WorkingStatus"));
        Assert.Equal(fake.ConnectionId.ToString(), warning.Property("ConnectionId"));
    }

    [Theory]
    [InlineData("\"OPEN\"", PlatformBranchStatus.Open)]
    [InlineData("\" CLOSED \"", PlatformBranchStatus.Closed)]
    public async Task OpenAndClosed_AreRecognized_WithoutAWarning(string statusJson, PlatformBranchStatus expected)
    {
        var fake = new FakeProvider(_ => Json(Page(1, $$"""{"id":{{Store}},"workingStatus":{{statusJson}}}""")));

        var result = await fake.Client().ReadBranchAsync(Connection(), Ct);

        Assert.Equal(expected, result.Value!.Status);
        Assert.DoesNotContain(fake.Log.Entries, e => e.Level >= LogLevel.Warning);
    }

    // ---- plain-text 404 (acceptance 5) ----

    [Fact]
    public async Task APlainText404_IsNotSupported_ForTheReadAndTheWrite()
    {
        var readFake = new FakeProvider(_ => PlainText404());
        var read = await readFake.Client().ReadBranchAsync(Connection(), Ct);

        Assert.Equal(PlatformCallOutcome.NotSupported, read.Outcome);
        Assert.Equal(404, read.StatusCode);
        Assert.Null(read.Value);
        Assert.Single(readFake.Requests);

        var writeFake = new FakeProvider(r => r.Method == HttpMethod.Get ? Json(DocumentedPage()) : PlainText404());
        var write = await writeFake.Client().SetBranchStatusAsync(Connection(), PlatformBranchStatus.Closed, Ct);

        Assert.Equal(PlatformCallOutcome.NotSupported, write.Outcome);
        Assert.Equal(404, write.StatusCode);
        Assert.Single(writeFake.Requests, r => r.Method == HttpMethod.Put);
    }

    // ---- the store family limiter only (acceptance 6) ----

    [Fact]
    public async Task StoreCalls_TakePermitsFromTheStoreFamilyOnly()
    {
        var fake = new FakeProvider(r => r.Method == HttpMethod.Get
            ? Json(PageNumber(r) == 0 ? Page(2, StoreJson(OtherStore)) : Page(2, StoreJson(Store)))
            : new HttpResponseMessage(HttpStatusCode.OK));
        var clock = new LimiterClock();
        var storeLimiter = clock.Limiter(3);
        var productLimiter = clock.Limiter(1);
        var client = fake.Client(clock, storeLimiter, productLimiter);

        // Two list pages and one write: exactly the store family's three permits, without waiting.
        Assert.True((await client.ReadBranchAsync(Connection(), Ct)).IsSuccess);
        Assert.True((await client.SetBranchStatusAsync(Connection(), PlatformBranchStatus.Closed, Ct)).IsSuccess);
        Assert.Equal(3, fake.Requests.Count);
        Assert.Empty(clock.Waits);

        // The product family's single permit is untouched; the store family has none left.
        await productLimiter.AcquireAsync(Ct);
        Assert.Empty(clock.Waits);
        await storeLimiter.AcquireAsync(Ct);
        Assert.Equal([TrendyolRequestRateLimiter.DefaultWindow], clock.Waits);
    }

    [Fact]
    public async Task RealMode_AThrottledStoreListRead_DefersOnlyTheStoreFamily()
    {
        await using var provider = RealModeServices("https://trendyol.example/", _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return response;
        });
        var client = provider.GetRequiredService<IPlatformStoreClient>();
        var transport = provider.GetRequiredService<TrendyolGoStoreMenuTransport>();
        var packageLimiter = provider.GetRequiredService<TrendyolRequestRateLimiter>();

        var result = await client.ReadBranchAsync(Connection(), Ct);

        Assert.Equal(PlatformCallOutcome.Throttled, result.Outcome);
        Assert.True(packageLimiter.AcquireAsync(Ct).IsCompletedSuccessfully);
        Assert.True(transport.ProductLimiter.AcquireAsync(Ct).IsCompletedSuccessfully);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var storeWait = transport.StoreLimiter.AcquireAsync(cts.Token);
        Assert.False(storeWait.IsCompleted);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => storeWait);
    }

    // ---- a write goes only to a store a lookup found ----

    [Fact]
    public async Task TheFirstWrite_LooksTheBranchUpFirst_AndLaterWritesDoNot()
    {
        var fake = new FakeProvider(r => r.Method == HttpMethod.Get ? Json(DocumentedPage()) : new HttpResponseMessage(HttpStatusCode.OK));
        var client = fake.Client();

        Assert.True((await client.SetBranchStatusAsync(Connection(), PlatformBranchStatus.Closed, Ct)).IsSuccess);
        Assert.True((await client.SetBranchStatusAsync(Connection(), PlatformBranchStatus.Open, Ct)).IsSuccess);

        Assert.Equal(
            [$"GET {ListUri(0)}", $"PUT {BaseUrl.TrimEnd('/')}{StatusPath}", $"PUT {BaseUrl.TrimEnd('/')}{StatusPath}"],
            fake.Requests.Select(r => $"{r.Method} {r.Uri.AbsoluteUri}"));
    }

    [Theory]
    [InlineData(401, PlatformCallOutcome.AuthFailed)]
    [InlineData(429, PlatformCallOutcome.Throttled)]
    [InlineData(500, PlatformCallOutcome.Unknown)]
    public async Task AWriteWhoseLookupFails_SendsNoWrite_AndReturnsTheLookupsResult(int status, PlatformCallOutcome expected)
    {
        var fake = new FakeProvider(r => r.Method == HttpMethod.Get
            ? new HttpResponseMessage((HttpStatusCode)status)
            : new HttpResponseMessage(HttpStatusCode.OK));

        var result = await fake.Client().SetBranchStatusAsync(Connection(), PlatformBranchStatus.Closed, Ct);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(status, result.StatusCode);
        Assert.Equal(HttpMethod.Get, Assert.Single(fake.Requests).Method);
    }

    [Fact]
    public async Task ALookupThatNoLongerFindsTheStore_MakesTheNextWriteLookItUpAgain()
    {
        var listed = true;
        var fake = new FakeProvider(r => r.Method == HttpMethod.Get
            ? Json(listed ? DocumentedPage() : Page(1, StoreJson(OtherStore)))
            : new HttpResponseMessage(HttpStatusCode.OK));
        var client = fake.Client();

        Assert.True((await client.ReadBranchAsync(Connection(), Ct)).IsSuccess);
        listed = false;
        Assert.Equal(PlatformCallFailure.StoreNotFound, (await client.ReadBranchAsync(Connection(), Ct)).Failure);
        var write = await client.SetBranchStatusAsync(Connection(), PlatformBranchStatus.Closed, Ct);

        Assert.Equal(PlatformCallFailure.StoreNotFound, write.Failure);
        Assert.Equal(3, fake.Requests.Count);
        Assert.DoesNotContain(fake.Requests, r => r.Method == HttpMethod.Put);
    }

    [Fact]
    public async Task AFoundBranch_CoversOnlyItsConnectionSupplierAndStore()
    {
        var fake = new FakeProvider(r => r.Method == HttpMethod.Get
            ? Json(Page(1, StoreJson(Store), StoreJson(OtherStore)))
            : new HttpResponseMessage(HttpStatusCode.OK));
        var client = fake.Client();
        Assert.True((await client.ReadBranchAsync(Connection(), Ct)).IsSuccess);

        // Another store, another supplier or another connection is looked up before its first write.
        await client.SetBranchStatusAsync(Connection(store: OtherStore), PlatformBranchStatus.Closed, Ct);
        await client.SetBranchStatusAsync(Connection(supplier: "9002"), PlatformBranchStatus.Closed, Ct);
        await client.SetBranchStatusAsync(Connection(connectionId: Guid.NewGuid()), PlatformBranchStatus.Closed, Ct);

        Assert.Equal(
            ["GET", "GET", "PUT", "GET", "PUT", "GET", "PUT"],
            fake.Requests.Select(r => r.Method.Method));
    }

    // ---- connections a store call cannot address ----

    [Theory]
    [InlineData(null, Store)]
    [InlineData("", Store)]
    [InlineData("  ", Store)]
    [InlineData(Supplier, "")]
    [InlineData(Supplier, "  ")]
    public async Task AStoreCall_NeedsTheConnectionsOwnSupplierAndStoreIds_AndUsesNoFallback(string? supplier, string store)
    {
        var fake = new FakeProvider(_ => Json(DocumentedPage()));
        var client = fake.Client();
        var connection = new ProviderConnectionContext(fake.ConnectionId, ProviderPlatform.TrendyolYemek, store, supplier, "executor@example.invalid", true, fake.Credentials);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadBranchAsync(connection, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SetBranchStatusAsync(connection, PlatformBranchStatus.Closed, Ct));

        Assert.Empty(fake.Requests);
        Assert.Equal(0, fake.Credentials.Calls);
    }

    [Fact]
    public async Task AnotherPlatformsConnection_OrAStatusOtherThanOpenOrClosed_IsRefusedBeforeAnything()
    {
        var fake = new FakeProvider(_ => Json(DocumentedPage()));
        var client = fake.Client();
        var yemeksepeti = new ProviderConnectionContext(fake.ConnectionId, ProviderPlatform.Yemeksepeti, Store, Supplier, "executor@example.invalid", true, fake.Credentials);

        await Assert.ThrowsAsync<ArgumentException>(() => client.ReadBranchAsync(yemeksepeti, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SetBranchStatusAsync(yemeksepeti, PlatformBranchStatus.Closed, Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.SetBranchStatusAsync(Connection(), PlatformBranchStatus.Unknown, Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.SetBranchStatusAsync(Connection(), (PlatformBranchStatus)7, Ct));

        Assert.Empty(fake.Requests);
        Assert.Equal(0, fake.Credentials.Calls);
        Assert.Equal(ProviderPlatform.TrendyolYemek, client.Platform);
    }

    [Fact]
    public async Task AWriteWhoseCallerStopsDuringTheLookup_SendsNoWrite()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var fake = new FakeProvider(r =>
        {
            cts.Cancel();
            return Json(DocumentedPage());
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fake.Client().SetBranchStatusAsync(Connection(), PlatformBranchStatus.Closed, cts.Token));

        Assert.DoesNotContain(fake.Requests, r => r.Method == HttpMethod.Put);
    }

    // ---- working hours, read for display ----

    [Fact]
    public async Task WorkingHours_AreReadAsAWeek()
    {
        const string hours = """
            [{"dayOfWeek":"MONDAY","openingTime":"10:00:00","closingTime":"22:00:00"},
             {"dayOfWeek":"SATURDAY","openingTime":"10:00","closingTime":"01:30"},
             {"dayOfWeek":"sunday","openingTime":"11:00:00","closingTime":"21:00:00"}]
            """;
        var fake = new FakeProvider(_ => Json(Page(1, StoreJson(Store, hours: hours))));

        var result = await fake.Client().ReadBranchAsync(Connection(), Ct);

        Assert.Equal(
            [
                new PlatformWorkingPeriod(DayOfWeek.Monday, new TimeOnly(10, 0), new TimeOnly(22, 0)),
                new PlatformWorkingPeriod(DayOfWeek.Saturday, new TimeOnly(10, 0), new TimeOnly(1, 30)),
                new PlatformWorkingPeriod(DayOfWeek.Sunday, new TimeOnly(11, 0), new TimeOnly(21, 0))
            ],
            result.Value!.WorkingHours!.Periods);
        Assert.DoesNotContain(fake.Log.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData(null)]
    public async Task NoWorkingHours_ReadAsNone_WithoutAWarning(string? hours)
    {
        var store = hours is null
            ? $$"""{"id":{{Store}},"workingStatus":"OPEN"}"""
            : $$"""{"id":{{Store}},"workingStatus":"OPEN","workingHours":{{hours}}}""";
        var fake = new FakeProvider(_ => Json(Page(1, store)));

        var result = await fake.Client().ReadBranchAsync(Connection(), Ct);

        Assert.Equal(PlatformBranchStatus.Open, result.Value!.Status);
        Assert.Null(result.Value.WorkingHours);
        Assert.DoesNotContain(fake.Log.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Theory]
    [InlineData("""[{"dayOfWeek":"MON","openingTime":"10:00:00","closingTime":"22:00:00"}]""")]
    [InlineData("""[{"dayOfWeek":"1","openingTime":"10:00:00","closingTime":"22:00:00"}]""")]
    [InlineData("""[{"dayOfWeek":"MONDAY","openingTime":"10am","closingTime":"22:00:00"}]""")]
    [InlineData("""[{"dayOfWeek":"MONDAY","openingTime":"10:00:00"}]""")]
    [InlineData("""[{"dayOfWeek":"MONDAY","openingTime":"10:00:00","closingTime":"24:00:00"}]""")]
    [InlineData("""[{"dayOfWeek":"MONDAY","openingTime":"10:00:00","closingTime":"22:00:00"},null]""")]
    [InlineData("""{"MONDAY":"10-22"}""")]
    [InlineData("\"always\"")]
    public async Task WorkingHoursInAnotherFormat_ReadAsNone_WithAWarning_AndTheStatusIsStillRead(string hours)
    {
        var fake = new FakeProvider(_ => Json(Page(1, StoreJson(Store, status: "CLOSED", hours: hours))));

        var result = await fake.Client().ReadBranchAsync(Connection(), Ct);

        Assert.Equal(PlatformBranchStatus.Closed, result.Value!.Status);
        Assert.Null(result.Value.WorkingHours);
        var warning = Assert.Single(fake.Log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("working hours", warning.Message, StringComparison.Ordinal);
    }

    // ---- composition ----

    /// <summary>
    /// Real mode registers this client once for the process, and a configured stage base URL is used as it is: the
    /// documented path is appended to it unchanged.
    /// </summary>
    [Fact]
    public async Task RealMode_RegistersTheBranchClient_AndUsesAConfiguredStageBaseUrlAsIs()
    {
        await using var provider = RealModeServices("https://stageapi.tgoapis.com", request =>
            request.Method == HttpMethod.Get ? Json(DocumentedPage()) : new HttpResponseMessage(HttpStatusCode.OK));

        var client = Assert.Single(provider.GetServices<IPlatformStoreClient>(), c => c.Platform == ProviderPlatform.TrendyolYemek);
        Assert.IsType<TrendyolGoStoreClient>(client);
        Assert.Same(client, provider.GetRequiredService<IPlatformStoreClient>());

        Assert.True((await client.ReadBranchAsync(Connection(), Ct)).IsSuccess);
        Assert.True((await client.SetBranchStatusAsync(Connection(), PlatformBranchStatus.Closed, Ct)).IsSuccess);

        var stub = provider.GetRequiredService<RecordedRequests>();
        Assert.Equal(
            [
                "GET https://stageapi.tgoapis.com/integrator/store/meal/suppliers/9001/stores?page=0&size=50",
                "PUT https://stageapi.tgoapis.com/integrator/store/meal/suppliers/9001/stores/4021/status"
            ],
            stub.Lines);
    }

    // ---- helpers ----

    private static void AssertDocumentedHeaders(SentRequest request)
    {
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("key-1:secret-1")), request.Header("Authorization"));
        Assert.Equal("Wasla", request.Header("x-agentname"));
        Assert.Equal("executor@example.invalid", request.Header("x-executor-user"));
        Assert.Equal($"{Supplier} - Wasla", request.Header("User-Agent"));
    }

    private static ProviderConnectionContext Connection(
        string? supplier = Supplier,
        string store = Store,
        Guid? connectionId = null,
        IProviderCredentialSource? credentials = null) =>
        new(
            connectionId ?? FakeProvider.SharedConnectionId,
            ProviderPlatform.TrendyolYemek,
            store,
            supplier,
            "executor@example.invalid",
            isActive: true,
            credentials ?? new CountingCredentials());

    /// <summary>The documented example answer, with the supplier's other restaurant listed before the connection's.</summary>
    private static string DocumentedPage() => $$"""
        {
          "restaurants": [
            {"id": {{OtherStore}}, "name": "Other", "supplierId": {{Supplier}}, "workingStatus": "CLOSED", "workingHours": []},
            {
              "id": {{Store}},
              "name": "Restoran",
              "supplierId": {{Supplier}},
              "workingStatus": "OPEN",
              "address": "Adres",
              "location": {"longitude": "29.00", "latitude": "41.00"},
              "averageOrderPreparationTimeInMin": 15,
              "deliveryType": "GO",
              "phoneNumber": "902120000000",
              "email": "iletisim@email.com",
              "creationDate": 1606397225000,
              "lastModifiedDate": 1606397225000,
              "workingHours": [{"dayOfWeek": "MONDAY", "openingTime": "08:00:00", "closingTime": "12:00:00"}]
            }
          ],
          "totalPages": 1,
          "totalElements": 2
        }
        """;

    private static string StoreJson(string id, string status = "OPEN", string hours = "[]")
    {
        var idJson = id.All(char.IsAsciiDigit) ? id : $"\"{id}\"";
        return $$"""{"id":{{idJson}},"name":"Store {{id}}","supplierId":{{Supplier}},"workingStatus":"{{status}}","workingHours":{{hours}}}""";
    }

    private static string Page(int totalPages, params string[] stores) =>
        $$"""{"restaurants":[{{string.Join(",", stores)}}],"totalPages":{{totalPages}},"totalElements":{{stores.Length}}}""";

    private static string PageWithoutTotal(params string[] stores) =>
        $$"""{"restaurants":[{{string.Join(",", stores)}}]}""";

    private static int PageNumber(HttpRequestMessage request)
    {
        var query = request.RequestUri!.Query.TrimStart('?').Split('&');
        return int.Parse(query.Single(p => p.StartsWith("page=", StringComparison.Ordinal))["page=".Length..]);
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage PlainText404() =>
        new(HttpStatusCode.NotFound) { Content = new StringContent("404 page not found {", Encoding.UTF8, "text/plain") };

    private static ServiceProvider RealModeServices(string baseUrl, Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Platforms:ProviderMode"] = "Real",
                ["ConnectionStrings:CentralDb"] = "Server=unused;Database=unused",
                ["Platform:TrendyolGo:BaseUrl"] = baseUrl,
                ["Platform:Yemeksepeti:BaseUrl"] = "https://yemeksepeti.example/"
            })
            .Build();
        var recorded = new RecordedRequests();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWaslaInfrastructure(configuration);
        services.AddSingleton<ISecretManager, PassthroughSecrets>();
        services.AddSingleton(recorded);
        services.AddHttpClient(TrendyolGoFoodPlatformClient.TrendyolGoHttpClientName)
            .AddHttpMessageHandler(() => new RecordingStubHandler(recorded, responder));
        return services.BuildServiceProvider();
    }

    private sealed record SentRequest(HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, string? Body, string? ContentType)
    {
        public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
    }

    /// <summary>A transport on a fake handler with test limiters, and the client on it, as Real mode composes them.</summary>
    private sealed class FakeProvider(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        public static readonly Guid SharedConnectionId = Guid.Parse("6f1d3c2a-0000-4000-8000-000000000270");

        private readonly List<SentRequest> _requests = [];
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder = responder;

        public Guid ConnectionId => SharedConnectionId;

        public CountingCredentials Credentials { get; } = new();

        public CapturingLogger<TrendyolGoStoreClient> Log { get; } = new();

        public IReadOnlyList<SentRequest> Requests
        {
            get { lock (_requests) return [.. _requests]; }
        }

        public TrendyolGoStoreClient Client(LimiterClock? clock = null, TrendyolRequestRateLimiter? storeLimiter = null, TrendyolRequestRateLimiter? productLimiter = null)
        {
            clock ??= new LimiterClock();
            var handler = new Handler(this);
            var transport = new TrendyolGoStoreMenuTransport(
                () => new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri(BaseUrl), Timeout = TimeSpan.FromSeconds(15) },
                Options.Create(new TrendyolGoOptions { AgentName = "Wasla", BaseUrl = BaseUrl }),
                new TrendyolGoDeploymentApiRouter(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<TrendyolGoStoreMenuTransport>.Instance,
                clock,
                storeLimiter ?? clock.Limiter(),
                productLimiter ?? clock.Limiter());
            return new TrendyolGoStoreClient(transport, Log);
        }

        private sealed class Handler(FakeProvider owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(' ', h.Value), StringComparer.OrdinalIgnoreCase);
                var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
                lock (owner._requests)
                    owner._requests.Add(new SentRequest(request.Method, request.RequestUri!, headers, body, request.Content?.Headers.ContentType?.MediaType));
                return owner._responder(request);
            }
        }
    }

    private sealed class RecordedRequests
    {
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines
        {
            get { lock (_lines) return [.. _lines]; }
        }

        public void Add(HttpRequestMessage request)
        {
            lock (_lines)
                _lines.Add($"{request.Method} {request.RequestUri!.AbsoluteUri}");
        }
    }

    /// <summary>Answers every request itself, so nothing reaches the primary handler or the network.</summary>
    private sealed class RecordingStubHandler(RecordedRequests recorded, Func<HttpRequestMessage, HttpResponseMessage> responder) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            recorded.Add(request);
            return Task.FromResult(responder(request));
        }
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

    private sealed record LogEntry(LogLevel Level, string Message, IReadOnlyList<KeyValuePair<string, object?>> Properties)
    {
        public string? Property(string name) => Properties.FirstOrDefault(p => p.Key == name).Value?.ToString();
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<LogEntry> _entries = [];

        public IReadOnlyList<LogEntry> Entries
        {
            get { lock (_entries) return [.. _entries]; }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var properties = state as IReadOnlyList<KeyValuePair<string, object?>> ?? [];
            lock (_entries)
                _entries.Add(new LogEntry(logLevel, formatter(state, exception), properties));
        }
    }
}
