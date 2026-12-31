using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Printing;
using Wasla.Contracts.Printing;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Setup;
using ApiController = Wasla.Api.Controllers.PrintBridgeReceiptController;
using ApiPrintBridgeContext = Wasla.Api.Printing.PrintBridgeContext;
using WebController = Wasla.Web.Controllers.PrintBridgeReceiptApiController;
using WebPrintBridgeContext = Wasla.Web.PrintBridge.PrintBridgeContext;

namespace Wasla.UnitTests.Printing;

/// <summary>
/// The content of a receipt (WAS-362) and the receipt settings (WAS-363) for a Print Bridge device, through the Web and Api
/// controllers on the production tenant model in SQLite. The tenant is always the device's own.
/// </summary>
public sealed class PrintBridgeReceiptApiTests : IDisposable
{
    private readonly OperationalModeTestDatabases _tenants = new();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _otherTenant = Guid.NewGuid();
    private readonly ReceiptTemplateSettingsService _panel;
    private readonly PrintBridgeReceiptService _service;

    public PrintBridgeReceiptApiTests()
    {
        _panel = new ReceiptTemplateSettingsService(
            _tenants,
            new UpdateReceiptTemplateSettingsCommandValidator(),
            NullLogger<ReceiptTemplateSettingsService>.Instance);
        _service = new PrintBridgeReceiptService(_tenants, _panel);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _tenants.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Receipt_IsTheStoredPayload_ForTheDevicesOwnRestaurantOnly(bool api)
    {
        const string payload = """{"customerName":"Deneme"}""";
        var jobId = await SeedJobAsync(_tenant, payload);

        var http = Request(_tenant, api);
        var answer = await ReceiptAsync(http, api, jobId);

        Assert.Equal(payload, Assert.IsType<PrintBridgeReceiptResponse>(Assert.IsType<OkObjectResult>(answer).Value).PayloadJson);
        Assert.Equal("no-store", http.Response.Headers.CacheControl.ToString());
        Assert.IsType<NotFoundResult>(await ReceiptAsync(Request(_otherTenant, api), api, jobId));
        Assert.IsType<NotFoundResult>(await ReceiptAsync(Request(_tenant, api), api, Guid.NewGuid()));
        Assert.IsType<UnauthorizedResult>(await ReceiptAsync(new DefaultHttpContext(), api, jobId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Settings_AreThePanelsSettings_InBothDirections_AndOfTheDevicesOwnRestaurantOnly(bool api)
    {
        await _panel.UpdateAsync(_tenant, "QA", Command(phone: false, language: "en", header: "Panel"), Ct);

        var read = await ReadAsync(_tenant, api);
        Assert.Equal(("en", "Panel", false, true), (read.Language, read.HeaderText, read.Fields["customerPhone"], read.Fields["customerName"]));
        Assert.Equal(ReceiptFieldNames.All.Order(), read.Fields.Keys.Order());

        var fields = read.Fields.ToDictionary(f => f.Key, f => f.Key != "customerName");
        var saved = await SaveAsync(_tenant, api, new(read.Version, fields, "ru", "Bridge", "Son"));

        Assert.True(saved.Saved);
        Assert.NotEqual(read.Version, saved.Settings.Version);
        Assert.Equal(saved.Settings.Version, (await ReadAsync(_tenant, api)).Version);
        var panel = await _panel.GetAsync(_tenant, "QA", null, Ct);
        Assert.Equal(("ru", "Bridge", "Son"), (panel.ReceiptLanguage, panel.ReceiptHeaderText, panel.ReceiptFooterText));
        Assert.Equal((false, true, true, true), (panel.ShowCustomerName, panel.ShowCustomerPhone, panel.ShowPaymentMethod, panel.ShowDiscount));

        var other = await _panel.GetAsync(_otherTenant, "Other", null, Ct);
        Assert.Equal(("tr", true), (other.ReceiptLanguage, other.ShowCustomerName));
        Assert.IsType<UnauthorizedResult>(await SettingsAsync(new DefaultHttpContext(), api));
        Assert.IsType<UnauthorizedResult>(await UpdateAsync(new DefaultHttpContext(), api, new(read.Version, fields, "tr", null, null)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangeThatStartsFromOldSettings_SavesNothing_AndAnswersTheCurrentOnes(bool api)
    {
        var read = await ReadAsync(_tenant, api);
        await _panel.UpdateAsync(_tenant, "QA", Command(phone: false, language: "ar", header: null), Ct);

        var refused = await SaveAsync(_tenant, api, new(read.Version, read.Fields.ToDictionary(), "en", "x", null));
        var withoutVersion = await SaveAsync(_tenant, api, new(null, null, null, null, null));

        Assert.Equal((false, "ar", false), (refused.Saved, refused.Settings.Language, refused.Settings.Fields["customerPhone"]));
        Assert.False(withoutVersion.Saved);
        Assert.Equal("ar", (await _panel.GetAsync(_tenant, "QA", null, Ct)).ReceiptLanguage);
    }

    /// <summary>The app clears a text by sending it empty; that reaches the settings as an empty text and not as "nothing sent".</summary>
    [Fact]
    public async Task AnEmptyText_ClearsTheStoredOne()
    {
        await _panel.UpdateAsync(_tenant, "QA", Command(phone: true, language: "tr", header: "Panel"), Ct);
        var read = await ReadAsync(_tenant, api: false);

        var saved = await SaveAsync(_tenant, api: false, new(read.Version, null, null, "", ""));

        Assert.Equal((true, null, null), (saved.Saved, saved.Settings.HeaderText, saved.Settings.FooterText));
        var panel = new StoredSettings { Current = { ReceiptHeaderText = "Panel", ReceiptFooterText = "Alt" } };
        var service = new PrintBridgeReceiptService(_tenants, panel);
        await service.UpdateSettingsAsync(_tenant, "QA", new((await service.GetSettingsAsync(_tenant, "QA", Ct)).Version, null, null, "", ""), Ct);
        Assert.Equal(("", ""), (panel.Saved!.ReceiptHeaderText, panel.Saved.ReceiptFooterText));
    }

    /// <summary>The app sends all its choices; only the one that differs is written, so nothing else can be overwritten.</summary>
    [Fact]
    public async Task OnlyTheChangedChoice_IsWritten()
    {
        var panel = new StoredSettings();
        var service = new PrintBridgeReceiptService(_tenants, panel);
        var read = await service.GetSettingsAsync(_tenant, "QA", Ct);
        var fields = read.Fields.ToDictionary(f => f.Key, f => f.Key != "customerPhone" && f.Value);

        await service.UpdateSettingsAsync(_tenant, "QA", new(read.Version, fields, read.Language, read.HeaderText ?? "", read.FooterText), Ct);

        Assert.Equal(new UpdateReceiptTemplateSettingsCommand(ShowCustomerPhone: false), panel.Saved);
    }

    /// <summary>The discount row, on in the panel, stays on after a save from an app that does not know it, and is part of the version.</summary>
    [Fact]
    public async Task TheDiscountChoice_StaysOn_WhenTheAppDoesNotSendIt()
    {
        var panel = new StoredSettings { Current = { ShowDiscount = true } };
        var service = new PrintBridgeReceiptService(_tenants, panel);
        var read = await service.GetSettingsAsync(_tenant, "QA", Ct);

        Assert.True((await service.UpdateSettingsAsync(_tenant, "QA", new(read.Version, null, "en", null, null), Ct)).Saved);
        // Not sent on, so the settings keep it.
        Assert.Equal(new UpdateReceiptTemplateSettingsCommand(ReceiptLanguage: "en"), panel.Saved);

        // Switched in the panel meanwhile: that counts as a change.
        panel.Current.ShowDiscount = false;
        Assert.False((await service.UpdateSettingsAsync(_tenant, "QA", new(read.Version, null, "en", null, null), Ct)).Saved);
    }

    /// <summary>WAS-80: Print Bridge switches the logo off and on; one that does not know it leaves it as it is.</summary>
    [Fact]
    public async Task TheLogo_IsSwitchedFromPrintBridge_AndLeftAloneByAnOlderOne()
    {
        var panel = new StoredSettings();
        var service = new PrintBridgeReceiptService(_tenants, panel);
        var read = await service.GetSettingsAsync(_tenant, "QA", Ct);
        Assert.True(read.Fields[ReceiptFieldNames.WaslaLogo]);

        await service.UpdateSettingsAsync(_tenant, "QA", new(read.Version, new Dictionary<string, bool>(read.Fields) { [ReceiptFieldNames.WaslaLogo] = false }, null, null, null), Ct);
        Assert.Equal(new UpdateReceiptTemplateSettingsCommand(ShowWaslaLogo: false), panel.Saved);

        panel.Current.ShowWaslaLogo = false;
        var off = await service.GetSettingsAsync(_tenant, "QA", Ct);
        Assert.NotEqual(read.Version, off.Version);
        var older = off.Fields.Where(f => f.Key != ReceiptFieldNames.WaslaLogo).ToDictionary(f => f.Key, f => f.Key != "customerPhone" && f.Value);
        await service.UpdateSettingsAsync(_tenant, "QA", new(off.Version, older, null, null, null), Ct);
        Assert.Equal(new UpdateReceiptTemplateSettingsCommand(ShowCustomerPhone: false), panel.Saved);
    }

    /// <summary>
    /// The text size and weight are read and changed through both device APIs. A Print Bridge that does not send them, or
    /// sends a value the server does not know, leaves them as they are.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheTextSizeAndWeight_AreChosenFromPrintBridge_AndLeftAloneByAnOlderOne(bool api)
    {
        var read = await ReadAsync(_tenant, api);
        Assert.Equal(("normal", "normal"), (read.TextSize, read.TextWeight));

        var saved = (await SaveAsync(_tenant, api, new(read.Version, null, null, null, null, "extraLarge", "bold"))).Settings;
        Assert.Equal(("extraLarge", "bold"), (saved.TextSize, saved.TextWeight));
        Assert.NotEqual(read.Version, saved.Version);

        var older = (await SaveAsync(_tenant, api, new(saved.Version, null, "en", null, null))).Settings;
        Assert.Equal(("extraLarge", "bold", "en"), (older.TextSize, older.TextWeight, older.Language));

        var unknown = (await SaveAsync(_tenant, api, new(older.Version, null, null, null, null, "huge", "light"))).Settings;
        Assert.Equal((older.Version, "extraLarge", "bold"), (unknown.Version, unknown.TextSize, unknown.TextWeight));
    }

    private sealed class StoredSettings : IReceiptTemplateSettingsService
    {
        public ReceiptTemplateSettings Current { get; } = ReceiptTemplateSettings.CreateDefaults("QA");

        public UpdateReceiptTemplateSettingsCommand? Saved { get; private set; }

        public Task<ReceiptTemplateSettings> GetAsync(Guid tenantId, string? tenantDisplayName, string? defaultReceiptLanguage, CancellationToken ct) =>
            Task.FromResult(Current);

        public Task<ReceiptTemplateSettings> UpdateAsync(Guid tenantId, string? tenantDisplayName, UpdateReceiptTemplateSettingsCommand command, CancellationToken ct)
        {
            Saved = command;
            return Task.FromResult(Current);
        }
    }

    /// <summary>An older Print Bridge does not send a part it does not know; an unknown part or language changes nothing.</summary>
    [Fact]
    public async Task APartThatIsNotSent_KeepsItsValue()
    {
        await _panel.UpdateAsync(_tenant, "QA", Command(phone: false, language: "ar", header: null), Ct);
        var read = await ReadAsync(_tenant, api: false);

        var saved = await SaveAsync(_tenant, api: false, new(read.Version, new() { ["subtotal"] = false, ["later"] = true }, "de", null, null));

        Assert.True(saved.Saved);
        Assert.Equal((false, false, true, "ar"), (saved.Settings.Fields["subtotal"], saved.Settings.Fields["customerPhone"], saved.Settings.Fields["customerName"], saved.Settings.Language));
    }

    /// <summary>A Print Bridge that is not this server's age reads these names; a renamed property would read as nothing.</summary>
    [Fact]
    public async Task TheAnswers_HaveTheNamesPrintBridgeReads()
    {
        var read = await ReadAsync(_tenant, api: false);
        var json = JsonNode.Parse(JsonSerializer.Serialize(
            new UpdatePrintBridgeReceiptSettingsResponse(true, read),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)))!.AsObject();

        Assert.Equal(["saved", "settings"], json.Select(p => p.Key));
        Assert.Equal(["version", "fields", "language", "headerText", "footerText", "textSize", "textWeight"], json["settings"]!.AsObject().Select(p => p.Key));
        Assert.True((bool)json["settings"]!["fields"]!["restaurantName"]!);
    }

    // Helpers --------------------------------------------------------------------------------------------------------

    private static UpdateReceiptTemplateSettingsCommand Command(bool phone, string language, string? header) =>
        new(true, true, true, true, true, phone, true, true, true, true, false, true, false, true, language, header, "Alt");

    private async Task<Guid> SeedJobAsync(Guid tenant, string payload)
    {
        await using var db = await _tenants.CreateAsync(tenant, Ct);
        var order = new Order
        {
            Id = Guid.NewGuid(),
            Platform = FoodPlatform.Yemeksepeti,
            ExternalOrderId = "QA-1",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        var job = new PrintJob
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            Type = PrintJobType.Receipt,
            Status = PrintJobStatus.Printed,
            CopyCount = 1,
            PayloadJson = payload,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        db.Orders.Add(order);
        db.PrintJobs.Add(job);
        await db.SaveChangesAsync(Ct);
        return job.Id;
    }

    private static DefaultHttpContext Request(Guid tenant, bool api)
    {
        var http = new DefaultHttpContext();
        var device = new PrintBridgeAuthContext { DeviceId = Guid.NewGuid(), TenantId = tenant, TenantName = "QA", DeviceName = "Kasa" };
        if (api)
            ApiPrintBridgeContext.Set(http, device);
        else
            WebPrintBridgeContext.Set(http, device);
        return http;
    }

    private Task<IActionResult> ReceiptAsync(HttpContext http, bool api, Guid jobId) =>
        api ? Api(http).Receipt(jobId, Ct) : Web(http).Receipt(jobId, Ct);

    private Task<IActionResult> SettingsAsync(HttpContext http, bool api) =>
        api ? Api(http).Settings(Ct) : Web(http).Settings(Ct);

    private Task<IActionResult> UpdateAsync(HttpContext http, bool api, UpdatePrintBridgeReceiptSettingsRequest body) =>
        api ? Api(http).UpdateSettings(body, Ct) : Web(http).UpdateSettings(body, Ct);

    private async Task<PrintBridgeReceiptSettingsResponse> ReadAsync(Guid tenant, bool api) =>
        Assert.IsType<PrintBridgeReceiptSettingsResponse>(Assert.IsType<OkObjectResult>(await SettingsAsync(Request(tenant, api), api)).Value);

    private async Task<UpdatePrintBridgeReceiptSettingsResponse> SaveAsync(Guid tenant, bool api, UpdatePrintBridgeReceiptSettingsRequest body) =>
        Assert.IsType<UpdatePrintBridgeReceiptSettingsResponse>(Assert.IsType<OkObjectResult>(await UpdateAsync(Request(tenant, api), api, body)).Value);

    private WebController Web(HttpContext http) => new(_service, NullLogger<WebController>.Instance) { ControllerContext = new ControllerContext { HttpContext = http } };

    private ApiController Api(HttpContext http) => new(_service, NullLogger<ApiController>.Instance) { ControllerContext = new ControllerContext { HttpContext = http } };
}
