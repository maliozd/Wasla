using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Printing;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Orders;

/// <summary>A save of the receipt settings writes what it carries and leaves every other setting as it is saved now.</summary>
public sealed class ReceiptTemplateSettingsServiceTests : IDisposable
{
    private readonly RecordingTenantDbFactory _db = new();
    private readonly Guid _tenantId = Guid.NewGuid();

    public ReceiptTemplateSettingsServiceTests() => _db.CreateTenantDatabase(_tenantId);

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ASave_WritesOnlyWhatItCarries()
    {
        await SaveAsync(new(ShowCustomerPhone: false, ShowDiscount: false, ReceiptLanguage: "ar", ReceiptHeaderText: "Header", ReceiptFooterText: "Footer"));

        // From a page that still shows the older settings.
        var answer = await SaveAsync(new(ShowProductNotes: false));

        foreach (var settings in new[] { answer, await ReadAsync() })
        {
            Assert.Equal((false, false, false, true), (settings.ShowProductNotes, settings.ShowCustomerPhone, settings.ShowDiscount, settings.ShowCustomerName));
            Assert.Equal(("ar", "Header", "Footer"), (settings.ReceiptLanguage, settings.ReceiptHeaderText, settings.ReceiptFooterText));
        }
    }

    /// <summary>WAS-80: the logo is on for everybody, also where settings were saved before it existed, until it is switched off.</summary>
    [Fact]
    public async Task TheWaslaLogo_IsOnUntilItIsSwitchedOff()
    {
        Assert.True((await ReadAsync()).ShowWaslaLogo);
        Assert.True(System.Text.Json.JsonSerializer.Deserialize<ReceiptTemplateSettings>("{\"ShowSubtotal\":false}")!.ShowWaslaLogo);

        Assert.False((await SaveAsync(new(ShowWaslaLogo: false))).ShowWaslaLogo);
        await SaveAsync(new(ShowCustomerPhone: false));

        var settings = await ReadAsync();
        Assert.Equal((false, false, true), (settings.ShowWaslaLogo, settings.ShowCustomerPhone, settings.ShowRestaurantName));
    }

    /// <summary>Settings saved before the text size existed, and a value this version does not know, are Normal.</summary>
    [Theory]
    [InlineData("{\"showSubtotal\":false}")]
    [InlineData("{\"showSubtotal\":false,\"receiptTextSize\":\"huge\",\"receiptTextWeight\":\"light\"}")]
    [InlineData("{\"showSubtotal\":false,\"receiptTextSize\":null,\"receiptTextWeight\":null}")]
    public async Task TheTextSizeAndWeight_AreNormalUntilTheyAreChosen(string stored)
    {
        await using (var db = await _db.CreateAsync(_tenantId, Ct))
        {
            db.TenantOperationalSettings.Add(new() { Id = Guid.Parse("00000000-0000-0000-0000-000000000001"), ReceiptTemplateSettingsJson = stored });
            await db.SaveChangesAsync(Ct);
        }

        var settings = await ReadAsync();

        Assert.Equal(("normal", "normal", false), (settings.ReceiptTextSize, settings.ReceiptTextWeight, settings.ShowSubtotal));
    }

    [Fact]
    public async Task TheTextSizeAndWeight_AreSavedEachByItself()
    {
        Assert.Equal("normal", (await ReadAsync()).ReceiptTextSize);

        await SaveAsync(new(ReceiptTextSize: "extraLarge"));
        await SaveAsync(new(ReceiptTextWeight: "bold"));
        await SaveAsync(new(ShowCustomerPhone: false));

        var settings = await ReadAsync();
        Assert.Equal(("extraLarge", "bold", false), (settings.ReceiptTextSize, settings.ReceiptTextWeight, settings.ShowCustomerPhone));
    }

    [Theory]
    [InlineData("huge", null)]
    [InlineData("", null)]
    [InlineData(null, "Bold")]
    public async Task AnUnknownTextSizeOrWeight_IsRefused(string? size, string? weight)
    {
        var refused = await Assert.ThrowsAsync<FluentValidation.ValidationException>(() => SaveAsync(new(ReceiptTextSize: size, ReceiptTextWeight: weight)));

        Assert.Equal("Settings.ReceiptText.Invalid", Assert.Single(refused.Errors).ErrorMessage);
    }

    [Fact]
    public async Task AnEmptyText_ClearsIt()
    {
        await SaveAsync(new(ReceiptHeaderText: "Header", ReceiptFooterText: "Footer"));

        await SaveAsync(new(ReceiptFooterText: ""));

        var settings = await ReadAsync();
        Assert.Equal(("Header", null), (settings.ReceiptHeaderText, settings.ReceiptFooterText));
    }

    /// <summary>The first save starts from the defaults the page showed, so the language it showed is the one that is saved.</summary>
    [Theory]
    [InlineData("en", "en")]
    [InlineData(null, "tr")]
    public async Task TheFirstSave_KeepsTheLanguageThePageShowed(string? shown, string saved)
    {
        await SaveAsync(new(ShowCustomerPhone: false) { DefaultReceiptLanguage = shown });

        var settings = await ReadAsync();
        Assert.Equal((saved, false, true), (settings.ReceiptLanguage, settings.ShowCustomerPhone, settings.ShowDiscount));
        Assert.Equal(ReceiptLabelLocalizer.GetDefaultFooter(saved), settings.ReceiptFooterText);
    }

    private Task<ReceiptTemplateSettings> SaveAsync(UpdateReceiptTemplateSettingsCommand command) =>
        Service(_db).UpdateAsync(_tenantId, "Test Tenant", command, Ct);

    private Task<ReceiptTemplateSettings> ReadAsync() => Service(_db).GetAsync(_tenantId, "Test Tenant", null, Ct);

    internal static ReceiptTemplateSettingsService Service(ITenantDbContextFactory contexts) =>
        new(contexts, new UpdateReceiptTemplateSettingsCommandValidator(), NullLogger<ReceiptTemplateSettingsService>.Instance);
}
