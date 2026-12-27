using System.Text.Json;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// How a dispatched Yemeksepeti order is paid (WAS-378), read from the platform's free text through the mapper. Only
/// "Kapıda Kredi/Banka Kartı" is a real text; every meal card text here is invented, as Wasla's words are a guess.
/// </summary>
public sealed class YemeksepetiPaymentTextTests
{
    [Theory]
    [InlineData("Multinet", ProviderMealCardBrand.Multinet, null)]
    [InlineData("Kapıda Multinet", ProviderMealCardBrand.Multinet, null)]
    [InlineData("KAPIDA MULTİNET KARTI", ProviderMealCardBrand.Multinet, ProviderMealCardForm.Card)]
    [InlineData("MULTINET KARTI", ProviderMealCardBrand.Multinet, ProviderMealCardForm.Card)]
    [InlineData("multınet kod", ProviderMealCardBrand.Multinet, ProviderMealCardForm.Code)]
    [InlineData("Multi̇net-Mobil", ProviderMealCardBrand.Multinet, ProviderMealCardForm.Mobile)]
    [InlineData("Multinet'le ödeme", ProviderMealCardBrand.Multinet, null)]
    [InlineData("Multinet Yemek Kartı", ProviderMealCardBrand.Multinet, ProviderMealCardForm.Card)]
    [InlineData("Multinet Kart / Kod", ProviderMealCardBrand.Multinet, null)]
    [InlineData("Pluxee", ProviderMealCardBrand.Pluxee, null)]
    [InlineData("Sodexo (Pluxee) Card", ProviderMealCardBrand.Pluxee, ProviderMealCardForm.Card)]
    [InlineData("Edenred Code", ProviderMealCardBrand.Edenred, ProviderMealCardForm.Code)]
    [InlineData("TICKET RESTAURANT", ProviderMealCardBrand.Edenred, null)]
    [InlineData("Ticket Restaurant Edenred Kartı", ProviderMealCardBrand.Edenred, ProviderMealCardForm.Card)]
    [InlineData("Setcard", ProviderMealCardBrand.Setcard, null)]
    [InlineData("Set Card", ProviderMealCardBrand.Setcard, null)]
    [InlineData("SETCARD KARTI", ProviderMealCardBrand.Setcard, ProviderMealCardForm.Card)]
    [InlineData("Metropol", ProviderMealCardBrand.MetropolCard, null)]
    [InlineData("MetropolCard", ProviderMealCardBrand.MetropolCard, null)]
    [InlineData("Payekart", ProviderMealCardBrand.Paye, null)]
    [InlineData("Paye Kartı", ProviderMealCardBrand.Paye, ProviderMealCardForm.Card)]
    [InlineData("Tokenflex Mobile", ProviderMealCardBrand.Tokenflex, ProviderMealCardForm.Mobile)]
    [InlineData("IWALLET", ProviderMealCardBrand.IWallet, null)]
    public void ABrandAtTheDoor_IsAMealCard_WithTheFormOnlyWhenTheTextSaysIt(string type, ProviderMealCardBrand brand, ProviderMealCardForm? form)
    {
        var atTheDoor = Map("pending", type);
        Assert.Equal((ProviderPaymentMethod.MealCard, ProviderPaymentStatus.Pending), (atTheDoor.PaymentMethod, atTheDoor.PaymentStatus));
        Assert.Equal(new ProviderMealCard(brand, form), atTheDoor.MealCard);

        // Paid: an online payment that names the brand, and nothing is shown at the door.
        var online = Map("paid", type);
        Assert.Equal((ProviderPaymentMethod.OnlinePayment, ProviderPaymentStatus.Paid), (online.PaymentMethod, online.PaymentStatus));
        Assert.Equal(new ProviderMealCard(brand), online.MealCard);
    }

    [Theory]
    [InlineData("Yemek Kartı")]
    [InlineData("KAPIDA YEMEK KARTI")]
    [InlineData("Kapıda yemekkartı")]
    [InlineData("Meal Card")]
    [InlineData("Multinet / Sodexo / Edenred Kartı")]
    public void AMealCardWithoutOneBrand_IsNoCreditCard(string type)
    {
        var order = Map("pending", type);

        Assert.Equal(ProviderPaymentMethod.MealCard, order.PaymentMethod);
        Assert.Null(order.MealCard);
        Assert.Null(Logged("pending", type));
        Assert.Equal((ProviderPaymentMethod.OnlinePayment, null), (Map("paid", type).PaymentMethod, Map("paid", type).MealCard));
    }

    /// <summary>The first is the only text at the door seen in real orders; the English ones are the contract's examples.</summary>
    [Theory]
    [InlineData("pending", "Kapıda Kredi/Banka Kartı", ProviderPaymentMethod.CreditCard)]
    [InlineData("pending", "KAPIDA KREDİ/BANKA KARTI", ProviderPaymentMethod.CreditCard)]
    [InlineData("pending", "card on delivery", ProviderPaymentMethod.CreditCard)]
    [InlineData("paid", "credit-card", ProviderPaymentMethod.OnlinePayment)]
    [InlineData("pending", "Kapıda nakit", ProviderPaymentMethod.Cash)]
    [InlineData("pending", "NAKİT", ProviderPaymentMethod.Cash)]
    [InlineData("pending", "Cash", ProviderPaymentMethod.Cash)]
    [InlineData("pending", "online", ProviderPaymentMethod.OnlinePayment)]
    [InlineData("paid", "online", ProviderPaymentMethod.OnlinePayment)]
    [InlineData("paid", "Kapıda Kredi/Banka Kartı", ProviderPaymentMethod.OnlinePayment)]
    [InlineData("paid", "", ProviderPaymentMethod.OnlinePayment)]
    [InlineData("pending", "", ProviderPaymentMethod.Unknown)]
    [InlineData("pending", null, ProviderPaymentMethod.Unknown)]
    public void TheOtherPayments_StayAsTheyWere_AndAreNotLogged(string status, string? type, ProviderPaymentMethod expected)
    {
        var order = Map(status, type);

        Assert.Equal(expected, order.PaymentMethod);
        Assert.Null(order.MealCard);
        Assert.Null(Logged(status, type));
    }

    /// <summary>A part of a longer word is no brand, and "ticket" alone is none. What is not known is there for the log.</summary>
    [Theory]
    [InlineData("pending", "Ticket", ProviderPaymentMethod.Unknown, "Ticket")]
    [InlineData("pending", "Ticket Kartı", ProviderPaymentMethod.CreditCard, "Ticket Kartı")]
    [InlineData("pending", "Metropolitan Kart", ProviderPaymentMethod.CreditCard, "Metropolitan Kart")]
    [InlineData("pending", "Multinetwork", ProviderPaymentMethod.Unknown, "Multinetwork")]
    [InlineData("pending", "Restaurant Ticket", ProviderPaymentMethod.Unknown, "Restaurant Ticket")]
    [InlineData("pending", "Yemek", ProviderPaymentMethod.Unknown, "Yemek")]
    [InlineData("pending", " Örnek\\n1234 ", ProviderPaymentMethod.Unknown, "Örnek ####")]
    [InlineData("paid", "Örnekpay", ProviderPaymentMethod.OnlinePayment, "Örnekpay")]
    [InlineData("pending", "Multinet Örnek", ProviderPaymentMethod.MealCard, "Multinet Örnek")]
    public void AnUnknownWord_IsLoggedAsItCame_WithoutDigits(string status, string type, ProviderPaymentMethod expected, string logged)
    {
        Assert.Equal(expected, Map(status, type.Replace("\\n", "\n", StringComparison.Ordinal)).PaymentMethod);
        Assert.Equal(logged, Logged(status, type.Replace("\\n", "\n", StringComparison.Ordinal)));
    }

    [Fact]
    public void ALongText_IsCutInTheLog() =>
        Assert.Equal(new string('x', 38) + "😀x", Logged("pending", new string('x', 38) + "😀" + new string('x', 500)));

    /// <summary>A payment of another shape never refuses the order.</summary>
    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{ \"status\": 1, \"type\": { \"name\": \"Multinet\" } }")]
    [InlineData("{ \"status\": \"pending\", \"type\": \"\\ud83d Multinet\" }")]
    public void AnUnreadablePayment_IsUnknown(string payment)
    {
        var order = YemeksepetiDispatchMapper.TryMap("wasla-test", Body(payment), out var problem);

        Assert.Null(problem);
        Assert.Equal((ProviderPaymentMethod.Unknown, null), (order!.PaymentMethod, order.MealCard));
        Assert.Null(YemeksepetiDispatchMapper.UnrecognisedPaymentType(Body(payment)));
    }

    private static ExternalOrderDto Map(string status, string? type) =>
        YemeksepetiDispatchMapper.TryMap("wasla-test", Body(JsonSerializer.Serialize(new { status, type })), out _)!;

    private static string? Logged(string status, string? type) =>
        YemeksepetiDispatchMapper.UnrecognisedPaymentType(Body(JsonSerializer.Serialize(new { status, type })));

    private static string Body(string payment) =>
        $$"""{"token":"tok-1","payment":{{payment}},"products":[{"id":"p1","name":"A","quantity":"1","unitPrice":"90","paidPrice":"90"}]}""";
}
