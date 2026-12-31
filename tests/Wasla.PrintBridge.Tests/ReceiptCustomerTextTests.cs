using System.Text.Json.Nodes;
using Wasla.PrintBridge.Printing;

namespace Wasla.PrintBridge.Tests;

/// <summary>
/// The order note, the address directions and the call code on the text receipt: the directions right under the address
/// with their own label, while <c>showDeliveryAddress</c> is on; the call code right under the phone, while
/// <c>showCustomerPhone</c> is on; the note for the whole order in a block of its own above the products, while
/// <c>showProductNotes</c> is on. The formatter has one layout, 32 characters wide, which fits 58 mm and 80 mm paper.
/// The payloads are synthetic and shaped like <c>ReceiptPayloadBuilder</c>'s camelCase output
/// (<c>ReceiptPayloadCustomerTextTests</c> in Wasla.UnitTests).
/// </summary>
public sealed class ReceiptCustomerTextTests
{
    private const int LineWidth = 32;
    private const string Separator = "--------------------------------";
    private const string Address = "Deneme Sokak 1 / Moda, İstanbul";
    private const string Directions = "Zil bozuk, gelince lütfen arayın";
    private const string Note = "Fıstık alerjim var, lütfen dikkat edin";
    private const string Phone = "0850 000 00 00";

    [Fact]
    public void ANoteAndDirections_StandWhereTheKitchenAndTheCourierLook()
    {
        var lines = Lines(Payload(note: Note, directions: Directions));

        Assert.Equal(
            [
                "        Deneme Restoran", Separator,
                "          Yemeksepeti", "Sipariş: 47", "Platform: a1b2-c3d4", Separator,
                "Müşteri: Deneme Müşteri",
                "Adres  Deneme Sokak 1 / Moda,", "  İstanbul",
                "Adres tarifi:  Zil bozuk,", "  gelince lütfen arayın", Separator,
                "Sipariş notu:", "Fıstık alerjim var, lütfen", "dikkat edin", Separator,
                "1x Deneme Menü", "  Satır: 145.00", "  Not  Az acılı", Separator,
                "TOPLAM: 145.00", "", "", "", ""
            ],
            lines);
    }

    /// <summary>Neither text: line for line the receipt printed before the two were added.</summary>
    [Fact]
    public void WithoutANoteAndDirections_TheReceiptIsUnchanged()
    {
        string[] expected =
        [
            "        Deneme Restoran", Separator,
            "          Yemeksepeti", "Sipariş: 47", "Platform: a1b2-c3d4", Separator,
            "Müşteri: Deneme Müşteri",
            "Adres  Deneme Sokak 1 / Moda,", "  İstanbul", Separator,
            "1x Deneme Menü", "  Satır: 145.00", "  Not  Az acılı", Separator,
            "TOPLAM: 145.00", "", "", "", ""
        ];

        Assert.Equal(string.Join(Environment.NewLine, expected), Format(Payload()));
    }

    [Theory]
    [InlineData("tr", "Sipariş notu:", "Adres tarifi:")]
    [InlineData("en", "Order note:", "Address directions:")]
    [InlineData("ar", "ملاحظة الطلب:", "إرشادات العنوان:")]
    [InlineData("ru", "Примечание к заказу:", "Указания к адресу:")]
    public void TheLabelsFollowTheReceiptLanguage_AndTheCustomersTextDoesNot(string language, string noteLabel, string directionsLabel)
    {
        var lines = Lines(Payload(note: "Soğansız", directions: "Zil bozuk", language: language));

        Assert.Equal("Soğansız", lines[Array.IndexOf(lines, noteLabel) + 1]);
        Assert.Contains(directionsLabel + "  Zil bozuk", string.Join(' ', lines), StringComparison.Ordinal);
        Assert.All(lines, l => Assert.True(l.Length <= LineWidth, l));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" \r\n\t\n ")]
    public void ABlankText_PrintsNothingOfItsOwn(string blank) =>
        Assert.Equal(Format(Payload()), Format(Payload(note: blank, directions: blank)));

    [Fact]
    public void AVeryLongNote_IsWrappedAndNeverCut()
    {
        // 2,000 characters is the longest note Wasla stores.
        var words = Enumerable.Range(1, 400).Select(i => $"n{i:000}").ToArray();
        var note = string.Join(' ', words);
        Assert.InRange(note.Length, 1990, 2000);

        var lines = Lines(Payload(note: note));

        var start = Array.IndexOf(lines, "Sipariş notu:") + 1;
        var end = Array.IndexOf(lines, Separator, start);
        Assert.Equal(words, lines[start..end].SelectMany(l => l.Split(' ')));
        Assert.All(lines, l => Assert.True(l.Length <= LineWidth, l));
    }

    [Fact]
    public void AWordWiderThanThePaper_IsBrokenAtTheLineWidth()
    {
        var wide = new string('A', LineWidth) + "BB";
        var lines = Lines(Payload(note: wide, directions: wide));

        var note = Array.IndexOf(lines, "Sipariş notu:");
        Assert.Equal([new string('A', LineWidth), "BB"], lines[(note + 1)..(note + 3)]);
        Assert.Contains("BB", lines[..note]);
        Assert.All(lines, l => Assert.True(l.Length <= LineWidth, l));
    }

    /// <summary>The note keeps the customer's lines; the directions stay one text under the address.</summary>
    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void LineBreaks_AreKeptInTheNote_AndJoinedInTheDirections(string lineBreak)
    {
        var lines = Lines(Payload(
            note: string.Join(lineBreak, "Soğansız", "", "  Az acılı ", "Zili çalmayın"),
            directions: string.Join(lineBreak, "Mavi kapı", "3. kat")));

        var note = Array.IndexOf(lines, "Sipariş notu:");
        Assert.Equal(["Soğansız", "Az acılı", "Zili çalmayın", Separator], lines[(note + 1)..(note + 5)]);
        Assert.Contains("Adres tarifi:  Mavi kapı 3. kat", lines);
    }

    /// <summary>A Yemeksepeti order's text is a note for the courier, and the server says so with a label of its own (WAS-394).</summary>
    [Theory]
    [InlineData("tr", "Kuryeye not", "Kuryeye not:  Zili çalmayın")]
    [InlineData("ru", "Комментарий для курьера", "Комментарий для курьера:  Zili")]
    [InlineData("tr", null, "Adres tarifi:  Zili çalmayın")]
    [InlineData("tr", " ", "Adres tarifi:  Zili çalmayın")]
    public void TheDirections_HaveTheLabelTheServerSends(string language, string? label, string line)
    {
        var payload = JsonNode.Parse(Payload(directions: "Zili çalmayın", language: language))!.AsObject();
        payload["deliveryAddressDirectionsLabel"] = label;

        var lines = Lines(payload.ToJsonString());

        Assert.Contains(line, lines);
        Assert.Equal(string.IsNullOrWhiteSpace(label), lines.Any(l => l.StartsWith("Adres tarifi", StringComparison.Ordinal)));
        Assert.Contains("çalmayın", string.Concat(lines), StringComparison.Ordinal);
    }

    /// <summary>The receipt is RAW data: what a customer typed never reaches the printer as a command.</summary>
    [Fact]
    public void ControlCharacters_AreNotSentToThePrinter()
    {
        var receipt = Format(Payload(note: "Bol\u001Bsos\u001DV\u0000", directions: "Arka\tkapı\u001B@"));

        Assert.Contains("Bol sos V" + Environment.NewLine, receipt, StringComparison.Ordinal);
        Assert.Contains("Adres tarifi:  Arka kapı @" + Environment.NewLine, receipt, StringComparison.Ordinal);
        Assert.DoesNotContain(receipt, c => char.IsControl(c) && c is not ('\r' or '\n'));
    }

    [Fact]
    public void TheAddressSetting_HidesTheDirectionsToo()
    {
        var hidden = Payload(directions: Directions, showAddress: false);

        Assert.DoesNotContain("Zil bozuk", Format(hidden), StringComparison.Ordinal);
        Assert.Equal(Format(Payload(showAddress: false)), Format(hidden));
    }

    [Fact]
    public void TheNotesSetting_HidesTheOrderNoteAndTheProductsNote()
    {
        var receipt = Format(Payload(note: Note, showNotes: false));

        Assert.DoesNotContain("Fıstık", receipt, StringComparison.Ordinal);
        Assert.DoesNotContain("Az acılı", receipt, StringComparison.Ordinal);
        Assert.Equal(Format(Payload(showNotes: false)), receipt);
    }

    [Fact]
    public void DirectionsWithoutAnAddress_ArePrintedOnce()
    {
        var payload = JsonNode.Parse(Payload(directions: Directions))!.AsObject();
        payload["deliveryAddress"] = Directions;
        payload["deliveryAddressWithoutDirections"] = "";
        payload["customerName"] = null;

        var lines = Lines(payload.ToJsonString());

        var directions = Array.IndexOf(lines, "Adres tarifi:  Zil bozuk,");
        Assert.Equal(Separator, lines[directions - 1]);
        Assert.DoesNotContain(lines, l => l.StartsWith("Adres  ", StringComparison.Ordinal));
        Assert.Single(lines, l => l.Contains("Zil bozuk", StringComparison.Ordinal));
    }

    /// <summary>Stored by a server that sent the directions apart and the address without them.</summary>
    [Fact]
    public void APayloadWithoutTheAddressAlone_PrintsTheSameReceipt()
    {
        var stored = JsonNode.Parse(Payload(directions: Directions))!.AsObject();
        stored["deliveryAddress"] = Address;
        stored.Remove("deliveryAddressWithoutDirections");

        Assert.Equal(Format(Payload(directions: Directions)), Format(stored.ToJsonString()));
    }

    /// <summary>
    /// A Print Bridge from before this change skips the properties it does not know and prints <c>deliveryAddress</c>: the
    /// directions stay on its receipts, once, and the address setting still hides them.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadByAnOlderPrintBridge_TheDirectionsStayInTheAddress(bool showAddress)
    {
        var known = JsonNode.Parse(Payload(note: Note, directions: Directions, showAddress: showAddress))!.AsObject();
        foreach (var unknown in new[] { "customerNote", "deliveryAddressDirections", "deliveryAddressWithoutDirections" })
            Assert.True(known.Remove(unknown));

        var receipt = Format(known.ToJsonString());

        Assert.Equal(showAddress, receipt.Contains("Adres  Deneme Sokak 1 / Moda,", StringComparison.Ordinal));
        Assert.Equal(showAddress ? 2 : 1, receipt.Split("Zil bozuk").Length);
        Assert.DoesNotContain("Fıstık", receipt, StringComparison.Ordinal);
    }

    /// <summary>
    /// Trendyol GO's number reaches the customer only with the code: 8 digits for an Uber order, the 11-digit order number
    /// for a TGO order.
    /// </summary>
    [Theory]
    [InlineData("73941205")]
    [InlineData("10000032505")]
    public void TheCallCode_StandsRightUnderThePhone(string code)
    {
        var payload = JsonNode.Parse(Payload(phone: Phone, callCode: code))!.AsObject();
        payload["platform"] = "TrendyolYemek";
        payload["platformDisplayName"] = "Trendyol Go by Uber Eats";

        var lines = Lines(payload.ToJsonString());

        Assert.Equal(
            [
                "        Deneme Restoran", Separator,
                "    Trendyol Go by Uber Eats", "Sipariş: 47", "Platform: a1b2-c3d4", Separator,
                "Müşteri: Deneme Müşteri", "Telefon: 0850 000 00 00", $"Kod: {code}",
                "Adres  Deneme Sokak 1 / Moda,", "  İstanbul", Separator,
                "1x Deneme Menü", "  Satır: 145.00", "  Not  Az acılı", Separator,
                "TOPLAM: 145.00", "", "", "", ""
            ],
            lines);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" \r\n\t ")]
    public void WithoutACallCode_ThePhoneStandsAloneAsBefore(string? code)
    {
        string[] expected =
        [
            "        Deneme Restoran", Separator,
            "          Yemeksepeti", "Sipariş: 47", "Platform: a1b2-c3d4", Separator,
            "Müşteri: Deneme Müşteri", "Telefon: 0850 000 00 00",
            "Adres  Deneme Sokak 1 / Moda,", "  İstanbul", Separator,
            "1x Deneme Menü", "  Satır: 145.00", "  Not  Az acılı", Separator,
            "TOPLAM: 145.00", "", "", "", ""
        ];

        Assert.Equal(string.Join(Environment.NewLine, expected), Format(Payload(phone: Phone, callCode: code)));
    }

    /// <summary>The order screens show a code without a phone too.</summary>
    [Fact]
    public void ACallCodeWithoutAPhone_IsPrinted_EvenAsTheOnlyCustomerLine()
    {
        var payload = JsonNode.Parse(Payload(callCode: "73941205"))!.AsObject();
        payload["customerName"] = null;
        payload["deliveryAddress"] = null;

        var lines = Lines(payload.ToJsonString());

        var code = Array.IndexOf(lines, "Kod: 73941205");
        Assert.Equal((Separator, Separator), (lines[code - 1], lines[code + 1]));
        Assert.DoesNotContain(lines, l => l.StartsWith("Telefon", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Phone)]
    [InlineData(null)]
    public void ThePhoneSetting_HidesTheCallCodeToo(string? phone)
    {
        var receipt = Format(Payload(phone: phone, callCode: "73941205", showPhone: false));

        Assert.DoesNotContain("73941205", receipt, StringComparison.Ordinal);
        Assert.Equal(Format(Payload(showPhone: false)), receipt);
    }

    [Theory]
    [InlineData("tr", "Kod")]
    [InlineData("en", "Code")]
    [InlineData("ar", "الرمز")]
    [InlineData("ru", "Код")]
    public void TheCallCodesLabel_FollowsTheReceiptLanguage(string language, string label)
    {
        var lines = Lines(Payload(phone: Phone, callCode: "10000032505", language: language));

        var code = Array.IndexOf(lines, $"{label}: 10000032505");
        Assert.EndsWith(": " + Phone, lines[code - 1], StringComparison.Ordinal);
        Assert.All(lines, l => Assert.True(l.Length <= LineWidth, l));
    }

    /// <summary>32 characters is the longest code Wasla stores; with the label it is wider than the paper line.</summary>
    [Theory]
    [InlineData(27)]
    [InlineData(28)]
    [InlineData(LineWidth)]
    public void ALongCallCode_IsNeverCut(int length)
    {
        var code = string.Concat(Enumerable.Range(1, length).Select(i => i % 10));

        var lines = Lines(Payload(phone: Phone, callCode: code));

        var label = Array.FindIndex(lines, l => l.StartsWith("Kod:", StringComparison.Ordinal));
        Assert.Equal(length <= 27 ? [$"Kod: {code}"] : ["Kod:", code], lines[label..(label + (length <= 27 ? 1 : 2))]);
        Assert.All(lines, l => Assert.True(l.Length <= LineWidth, l));
    }

    [Fact]
    public void ControlCharactersInTheCallCode_AreNotSentToThePrinter()
    {
        var receipt = Format(Payload(phone: Phone, callCode: "\u001B@7394\n1205\u0000"));

        Assert.Contains("Kod: @7394 1205" + Environment.NewLine, receipt, StringComparison.Ordinal);
        Assert.DoesNotContain(receipt, c => char.IsControl(c) && c is not ('\r' or '\n'));
    }

    /// <summary>
    /// A Print Bridge from before this change skips the property: it prints the phone without a code, and the phone line
    /// says nothing of one.
    /// </summary>
    [Fact]
    public void ReadByAnOlderPrintBridge_ThePhoneIsPrintedWithoutTheCallCode()
    {
        var known = JsonNode.Parse(Payload(phone: Phone, callCode: "73941205"))!.AsObject();
        Assert.True(known.Remove("customerCallCode"));

        var receipt = Format(known.ToJsonString());

        Assert.Equal(Format(Payload(phone: Phone)), receipt);
        Assert.Contains("Telefon: 0850 000 00 00" + Environment.NewLine, receipt, StringComparison.Ordinal);
    }

    private static string Format(string payload) => new ReceiptFormatter().Format(payload, normalizeTurkishChars: false);

    private static string[] Lines(string payload) => Format(payload).Split(Environment.NewLine);

    private static string Payload(
        string? note = null, string? directions = null, bool showAddress = true, bool showNotes = true, string language = "tr",
        string? phone = null, string? callCode = null, bool showPhone = true)
    {
        var payload = new JsonObject
        {
            ["tenantDisplayName"] = "Deneme Restoran",
            ["platform"] = "Yemeksepeti",
            ["platformDisplayName"] = "Yemeksepeti",
            ["externalOrderCode"] = "a1b2-c3d4",
            ["waslaOrderNumber"] = 47,
            ["customerName"] = "Deneme Müşteri",
            ["deliveryAddress"] = directions is null ? Address : $"{Address} / {directions}",
            ["totalAmount"] = 145.0m,
            ["template"] = new JsonObject
            {
                ["showCustomerPhone"] = showPhone,
                ["showDeliveryAddress"] = showAddress,
                ["showProductNotes"] = showNotes,
                ["language"] = language
            },
            ["items"] = new JsonArray
            {
                new JsonObject { ["productName"] = "Deneme Menü", ["quantity"] = 1, ["unitPrice"] = 145.0m, ["lineTotal"] = 145.0m, ["notes"] = "Az acılı" }
            }
        };
        if (directions is not null)
        {
            payload["deliveryAddressWithoutDirections"] = Address;
            payload["deliveryAddressDirections"] = directions;
        }

        if (note is not null)
            payload["customerNote"] = note;
        if (phone is not null)
            payload["customerPhone"] = phone;
        if (callCode is not null)
            payload["customerCallCode"] = callCode;
        return payload.ToJsonString();
    }
}
