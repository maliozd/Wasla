using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;
using Wasla.Application.Printing;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Printing;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// A meal card in the reads and on the receipt (WAS-354). The receipt's words are the order screens' words, and the server
/// writes them into the payload's existing <c>paymentMethod</c>, so a Print Bridge that never heard of meal cards prints
/// them too. The other payment methods reach the receipt as before.
/// </summary>
public sealed class MealCardPaymentTests
{
    [Theory]
    [InlineData("tr", "tr-TR")]
    [InlineData("en", "en-US")]
    [InlineData("ar", "ar-SA")]
    [InlineData("ru", "ru-RU")]
    public void TheReceiptSaysWhatTheScreensSay_InEveryLanguage(string language, string culture)
    {
        string Screen(string key) => ReceiptPayloadCustomerTextTests.Resource(culture, key)!;

        foreach (var brand in Enum.GetValues<MealCardBrand>())
        {
            foreach (var form in Enum.GetValues<MealCardForm>())
            {
                var expected = string.Format(CultureInfo.InvariantCulture, Screen($"PaymentMethod.MealCard.{form}"), MealCardNames.Get(brand));
                Assert.Contains(MealCardNames.Get(brand), expected, StringComparison.Ordinal);
                Assert.Equal(expected, ReceiptPaymentTexts.For(PaymentMethod.MealCard, brand, form, language));
            }
        }

        Assert.Equal(Screen("PaymentMethod.MealCard"), ReceiptPaymentTexts.For(PaymentMethod.MealCard, null, null, language));
    }

    /// <summary>
    /// A Print Bridge from before WAS-354 cuts the payment line at the paper's 32 characters: in Turkish nothing is lost, in
    /// the other languages at most the words after the brand.
    /// </summary>
    [Fact]
    public void AnOlderPrintBridge_LosesNeitherTheBrandNorTheTurkishText()
    {
        foreach (var language in ReceiptLanguageCodes.Supported)
        {
            var room = ReceiptPreOrderBlock.ReceiptWidth - (ReceiptLabelLocalizer.GetLabel(language, ReceiptLabelLocalizer.Payment) + ": ").Length;
            foreach (var brand in Enum.GetValues<MealCardBrand>())
            {
                foreach (var form in Enum.GetValues<MealCardForm>())
                {
                    var text = ReceiptPaymentTexts.For(PaymentMethod.MealCard, brand, form, language)!;
                    Assert.Contains(MealCardNames.Get(brand), text[..Math.Min(room, text.Length)], StringComparison.Ordinal);
                    if (language == ReceiptLanguageCodes.Turkish)
                        Assert.True(text.Length <= room, text);
                }
            }
        }
    }

    [Theory]
    [InlineData(PaymentMethod.MealCard, MealCardBrand.Multinet, MealCardForm.Card, "tr", "Kapıda Multinet kartı")]
    [InlineData(PaymentMethod.MealCard, MealCardBrand.IWallet, MealCardForm.Code, "tr", "Kapıda iWallet kodu")]
    [InlineData(PaymentMethod.MealCard, MealCardBrand.Tokenflex, MealCardForm.Mobile, "en", "Tokenflex mobile at the door")]
    // Unchanged: the enum name, as every Print Bridge printed it before. An online payment does not name the card there.
    [InlineData(PaymentMethod.Cash, null, null, "tr", "Cash")]
    [InlineData(PaymentMethod.CreditCard, null, null, "tr", "CreditCard")]
    [InlineData(PaymentMethod.OnlinePayment, null, null, "tr", "OnlinePayment")]
    [InlineData(PaymentMethod.OnlinePayment, MealCardBrand.Edenred, null, "tr", "OnlinePayment")]
    [InlineData(PaymentMethod.Unknown, null, null, "tr", null)]
    public void ThePayload_CarriesTheTextInItsExistingProperty(PaymentMethod method, MealCardBrand? brand, MealCardForm? form, string language, string? expected)
    {
        var order = NewOrder(method, brand, form);

        using var payload = JsonDocument.Parse(ReceiptPayloadBuilder.Build(order, "Deneme Restoran", new ReceiptTemplateSettings { ReceiptLanguage = language }));

        Assert.Equal(expected, payload.RootElement.TryGetProperty("paymentMethod", out var sent) ? sent.GetString() : null);
        Assert.DoesNotContain(payload.RootElement.EnumerateObject(), p => p.Name.StartsWith("mealCard", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A payload without a template is a Turkish receipt.</summary>
    [Fact]
    public void APayloadWithoutATemplate_IsTurkish()
    {
        using var payload = JsonDocument.Parse(ReceiptPayloadBuilder.Build(NewOrder(PaymentMethod.MealCard, MealCardBrand.Pluxee, MealCardForm.Code), null));

        Assert.Equal("Kapıda Pluxee kodu", payload.RootElement.GetProperty("paymentMethod").GetString());
    }

    [Fact]
    public async Task TheOrderDetail_CarriesTheCard()
    {
        var ct = TestContext.Current.CancellationToken;
        using var tenants = new RecordingTenantDbFactory();
        var tenantId = Guid.NewGuid();
        tenants.CreateTenantDatabase(tenantId);
        var card = NewOrder(PaymentMethod.MealCard, MealCardBrand.Setcard, MealCardForm.Card);
        var cash = NewOrder(PaymentMethod.Cash, null, null);
        await using (var db = await tenants.CreateAsync(tenantId, ct))
        {
            db.Orders.AddRange(card, cash);
            await db.SaveChangesAsync(ct);
        }

        var reader = new OrderReadService(tenants, TimeProvider.System, NullLogger<OrderReadService>.Instance);

        var read = (await reader.GetByIdAsync(tenantId, card.Id, ct))!;
        Assert.Equal((PaymentMethod.MealCard, MealCardBrand.Setcard, MealCardForm.Card), (read.PaymentMethod, read.MealCardBrand, read.MealCardForm));
        var plain = (await reader.GetByIdAsync(tenantId, cash.Id, ct))!;
        Assert.Equal((PaymentMethod.Cash, (MealCardBrand?)null, (MealCardForm?)null), (plain.PaymentMethod, plain.MealCardBrand, plain.MealCardForm));
    }

    private static Order NewOrder(PaymentMethod method, MealCardBrand? brand, MealCardForm? form)
    {
        var id = Guid.NewGuid();
        return new Order
        {
            Id = id,
            Platform = FoodPlatform.TrendyolYemek,
            ExternalOrderId = "pkg-" + id.ToString("N"),
            ExternalOrderCode = "9876543210",
            IdempotencyKey = "TrendyolYemek:" + id.ToString("N"),
            PlatformStatus = "Created",
            CustomerName = "Deneme Müşteri",
            CustomerPhone = string.Empty,
            CustomerAddress = "Deneme Sokak 1",
            TotalAmount = 100m,
            PaymentMethod = method,
            PaymentStatus = PaymentStatus.Pending,
            MealCardBrand = brand,
            MealCardForm = form,
            ReceivedAt = new DateTime(2026, 12, 27, 9, 0, 0, DateTimeKind.Utc),
            RawPayloadJson = "{}",
            Items = [new OrderItem { Id = Guid.NewGuid(), ProductName = "Deneme Menü", Quantity = 1, UnitPrice = 100m, TotalPrice = 100m }]
        };
    }
}
