using System.Globalization;
using System.Text.Json.Nodes;
using Wasla.Application.Orders;
using Wasla.Application.Printing;
using Wasla.PrintBridge.Printing;

namespace Wasla.PrintBridge.Tests;

/// <summary>
/// The pre-order block near the top of the text receipt, which no setting hides, the door code under the address, while
/// <c>showDeliveryAddress</c> is on, and above the total the discount row, while <c>showDiscount</c> is on, and the VAT row,
/// while <c>showSubtotal</c> is on. The time is Turkey
/// time and "today" is the day the receipt is printed. The payloads are synthetic and shaped like
/// <c>ReceiptPayloadBuilder</c>'s output (<c>ReceiptPayloadPreOrderTests</c> in Wasla.UnitTests).
/// </summary>
public sealed class ReceiptPreOrderTests
{
    private const int LineWidth = 32;
    private const string Separator = "--------------------------------";
    private const string Frame = "################################";
    private const string Band = "#########  ÖN SİPARİŞ  #########";

    /// <summary>26 December 2026, 16:42 in Turkey.</summary>
    private const string Afternoon = "2026-12-26T13:42:00Z";

    private static readonly string[] HalfPastEleven =
    [
        "######  ######    ######  ######",
        "    ##      ## ##     ##  ##  ##",
        "######  ######    ######  ##  ##",
        "##          ## ##     ##  ##  ##",
        "######  ######    ######  ######"
    ];

    [Fact]
    public void APreOrderForToday_IsMarkedBeforeAnythingElseOfTheOrder()
    {
        var lines = Lines(Payload("2026-12-26T20:30:00Z", "CourierPickup"), Afternoon);

        Assert.Equal(
            [
                "        Deneme Restoran",
                Frame, Band, Frame, "",
                .. HalfPastEleven, "",
                "  Kuryenin alacağı saat: 23:30", Frame,
                "          Yemeksepeti", "Sipariş: 52", "Platform: a1b2-c3d4", Separator,
                "Müşteri: Deneme Müşteri", "Adres  Deneme Sokak 1", Separator,
                "1x Deneme Menü", "  Satır: 145.00", Separator,
                "Ara Toplam: 145.00", "TOPLAM: 145.00", "", "", "", ""
            ],
            lines);
    }

    [Fact]
    public void APreOrderForAnotherDay_HasItsDateAboveTheTime_AndInWords()
    {
        var lines = Lines(Payload("2026-12-27T20:30:00Z", "Delivery"), Afternoon);

        Assert.Equal(
            [
                Frame, Band, Frame, "",
                "######  ######      ##    ######",
                "    ##      ##     ###        ##",
                "######     ##       ##    ######",
                "##        ##        ##    ##",
                "######    ##   ## ######  ######", "",
                .. HalfPastEleven, "",
                "        27 Aralık Pazar",
                "    Beklenen teslimat: 23:30", Frame
            ],
            lines[1..20]);
    }

    /// <summary>
    /// The day is judged in Turkey when the receipt is printed. Half past midnight on the 27th is still the 26th in UTC, and
    /// so are both print times.
    /// </summary>
    [Theory]
    [InlineData("2026-12-26T21:30:00Z", "2026-12-26T20:59:59Z", "27 Aralık Pazar")]
    [InlineData("2026-12-26T21:30:00Z", "2026-12-26T21:00:00Z", null)]
    [InlineData("2026-12-26T20:30:00Z", "2026-12-26T20:59:59Z", null)]
    [InlineData("2026-12-26T20:30:00Z", "2026-12-26T21:00:00Z", "26 Aralık Cumartesi")]
    [InlineData("2027-12-26T09:00:00Z", "2026-12-26T09:00:00Z", "26 Aralık Pazar")]
    public void AroundMidnight_TheDateIsPrintedOnlyWhenTheTimeIsNotTodays(string requested, string printed, string? date)
    {
        var lines = Lines(Payload(requested, "Delivery"), printed).Select(l => l.Trim()).ToArray();

        var words = Array.FindIndex(lines, l => l.StartsWith("Beklenen teslimat", StringComparison.Ordinal)) - 1;
        Assert.Equal(date ?? "", lines[words]);
    }

    /// <summary>The PC's clock zone changes neither the time nor the day.</summary>
    [Theory]
    [InlineData(-11)]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(14)]
    public void TheTimeIsTurkeysWhateverTheClockZoneOfThePc(int hours)
    {
        var printed = DateTimeOffset.Parse("2026-12-26T21:00:00Z", CultureInfo.InvariantCulture);
        var payload = Payload("2026-12-26T21:30:00Z", "Delivery");

        var receipt = new ReceiptFormatter(new Clock(printed, TimeSpan.FromHours(hours))).Format(payload, normalizeTurkishChars: false);

        Assert.Contains("Beklenen teslimat: 00:30", receipt, StringComparison.Ordinal);
        Assert.DoesNotContain("Aralık", receipt, StringComparison.Ordinal);
        Assert.Equal(
            ReceiptPreOrderBlock.Lines("tr", printed.AddMinutes(30), OrderRequestedTimeKind.Delivery, printed),
            ReceiptPreOrderBlock.Lines(
                "tr", printed.AddMinutes(30).ToOffset(TimeSpan.FromHours(hours)), OrderRequestedTimeKind.Delivery, printed.ToOffset(TimeSpan.FromHours(hours))));
    }

    /// <summary>Every switch off, a header of the restaurant's own or none at all: the block stays.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("Kendi başlığım")]
    public void NoSettingHidesTheBlock(string? header)
    {
        var payload = JsonNode.Parse(Payload("2026-12-26T20:30:00Z", "Delivery"))!.AsObject();
        payload["template"] = new JsonObject
        {
            ["headerText"] = header,
            ["language"] = "tr",
            ["showRestaurantName"] = false, ["showPlatformName"] = false, ["showReceivedTime"] = false, ["showCustomerName"] = false,
            ["showCustomerPhone"] = false, ["showDeliveryAddress"] = false, ["showProductNotes"] = false, ["showProductOptions"] = false,
            ["showSubtotal"] = false, ["showDeliveryFee"] = false, ["showPaymentMethod"] = false, ["showFooterMessage"] = false
        };

        var lines = Lines(payload.ToJsonString(), Afternoon);

        Assert.Equal(header is null ? 1 : 2, Array.IndexOf(lines, Band));
        Assert.Contains("    Beklenen teslimat: 23:30", lines);
    }

    [Fact]
    public void APreOrderWithoutAStatedTime_IsStillMarked()
    {
        var lines = Lines(Payload(null, null), Afternoon);

        Assert.Equal([Frame, Band, Frame, "          Yemeksepeti"], lines[1..5]);
    }

    /// <summary>Sent by a server newer than this Print Bridge.</summary>
    [Theory]
    [InlineData("SomethingNew")]
    [InlineData("99")]
    [InlineData(null)]
    public void AnUnknownKindOfTime_StillPrintsTheTime(string? kind)
    {
        var lines = Lines(Payload("2026-12-26T20:30:00Z", kind), Afternoon);

        Assert.Equal([.. HalfPastEleven, "", "             23:30", Frame], lines[5..13]);
    }

    [Theory]
    [InlineData("tr", "ÖN SİPARİŞ", "Müşterinin alacağı saat: 12:15", "27 Aralık Pazar")]
    [InlineData("en", "PRE-ORDER", "Customer pickup: 12:15", "Sunday 27 December")]
    [InlineData("ar", "طلب مسبق", "موعد استلام العميل: 12:15", "الأحد 27 ديسمبر")]
    [InlineData("ru", "ПРЕДЗАКАЗ", "Клиент заберёт: 12:15", "воскресенье 27 декабря")]
    public void TheBlockFollowsTheReceiptLanguage(string language, string name, string time, string date)
    {
        var lines = Lines(Payload("2026-12-27T09:15:00Z", "CustomerPickup", language: language), Afternoon);

        Assert.Matches($"^#+  {name}  #+$", lines[2]);
        Assert.Contains(time, lines.Select(l => l.Trim()));
        Assert.Contains(date, lines.Select(l => l.Trim()));
    }

    /// <summary>Every figure, day name, month name and label, on 58 mm paper: nothing is wrapped by the printer.</summary>
    [Fact]
    public void TheBlockIsNeverWiderThanThePaper()
    {
        var start = DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture);
        foreach (var language in new[] { "tr", "en", "ar", "ru" })
        foreach (var kind in new OrderRequestedTimeKind?[] { null, OrderRequestedTimeKind.Delivery, OrderRequestedTimeKind.CourierPickup, OrderRequestedTimeKind.CustomerPickup })
        for (var day = 0; day < 365; day++)
        {
            var lines = ReceiptPreOrderBlock.Lines(language, start.AddDays(day).AddMinutes(day * 7), kind, start.AddDays(-9));
            Assert.All(lines, l => Assert.True(l.Length <= LineWidth, $"{language}: {l}"));
        }
    }

    /// <summary>Printers that do not know the commands for large type must print the block too, so it holds none.</summary>
    [Fact]
    public void TheBlockIsPlainText()
    {
        var receipt = Format(Payload("2026-12-27T20:30:00Z", "Delivery"), Afternoon);

        Assert.DoesNotContain(receipt, c => char.IsControl(c) && c is not ('\r' or '\n'));
    }

    [Theory]
    [InlineData("tr", "Kapı kodu / zil: 4512", "KDV: 14.50")]
    [InlineData("en", "Door code / bell: 4512", "VAT: 14.50")]
    [InlineData("ar", "رمز الباب / الجرس: 4512", "ضريبة القيمة المضافة: 14.50")]
    [InlineData("ru", "Домофон / звонок: 4512", "НДС: 14.50")]
    public void TheDoorCodeStandsUnderTheAddress_AndTheVatRowAboveTheTotal(string language, string doorCode, string vat)
    {
        var lines = Lines(Payload(preOrder: false, doorCode: "4512", vat: 14.5m, directions: "Arka kapı", language: language), Afternoon);

        var code = Array.IndexOf(lines, doorCode);
        Assert.EndsWith("Deneme Sokak 1", lines[code - 1], StringComparison.Ordinal);
        Assert.EndsWith("Arka kapı", lines[code + 1], StringComparison.Ordinal);
        var row = Array.IndexOf(lines, vat);
        Assert.EndsWith(": 145.00", lines[row - 1], StringComparison.Ordinal);
        Assert.EndsWith(": 159.50", lines[row + 1], StringComparison.Ordinal);
    }

    [Fact]
    public void TheAddressSettingHidesTheDoorCode_AndTheSubtotalSettingTheVatRow()
    {
        var hidden = Format(Payload(preOrder: false, doorCode: "4512", vat: 14.5m, showAddress: false, showSubtotal: false), Afternoon);

        Assert.DoesNotContain("4512", hidden, StringComparison.Ordinal);
        Assert.DoesNotContain("KDV", hidden, StringComparison.Ordinal);
        Assert.Contains("TOPLAM: 159.50", hidden, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tr", "İndirim: -50.00", "KDV: 9.50")]
    [InlineData("en", "Discount: -50.00", "VAT: 9.50")]
    [InlineData("ar", "الخصم: -50.00", "ضريبة القيمة المضافة: 9.50")]
    [InlineData("ru", "Скидка: -50.00", "НДС: 9.50")]
    public void TheDiscountStandsBeforeTheVatRow(string language, string discount, string vat)
    {
        var both = Lines(Payload(preOrder: false, vat: 9.5m, discount: 50m, language: language), Afternoon);
        var row = Array.IndexOf(both, discount);
        Assert.EndsWith(": 145.00", both[row - 1], StringComparison.Ordinal);
        Assert.Equal(vat, both[row + 1]);
        Assert.EndsWith(": 104.50", both[row + 2], StringComparison.Ordinal);

        var alone = Lines(Payload(preOrder: false, discount: 50m, language: language), Afternoon);
        Assert.EndsWith(": 95.00", alone[Array.IndexOf(alone, discount) + 1], StringComparison.Ordinal);
    }

    /// <summary>It does not go with the subtotal like the VAT row. A template that does not name the setting prints it.</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void OnlyItsOwnSettingHidesTheDiscount(bool? setting, bool printed)
    {
        var payload = JsonNode.Parse(Payload(preOrder: false, vat: 9.5m, discount: 50m, showSubtotal: false))!;
        if (setting is not null)
            payload["template"]!["showDiscount"] = setting;

        var receipt = Format(payload.ToJsonString(), Afternoon);

        Assert.Equal(printed, receipt.Contains("İndirim: -50.00", StringComparison.Ordinal));
        Assert.DoesNotContain("KDV", receipt, StringComparison.Ordinal);
        Assert.Contains("TOPLAM: 104.50", receipt, StringComparison.Ordinal);
    }

    /// <summary>The order screens show a door code without an address too.</summary>
    [Fact]
    public void ADoorCodeWithoutAnAddress_IsPrinted_EvenAsTheOnlyCustomerLine()
    {
        var payload = JsonNode.Parse(Payload(preOrder: false, doorCode: "4512"))!.AsObject();
        payload["customerName"] = null;
        payload["deliveryAddress"] = null;

        var lines = Lines(payload.ToJsonString(), Afternoon);

        var code = Array.IndexOf(lines, "Kapı kodu / zil: 4512");
        Assert.Equal((Separator, Separator), (lines[code - 1], lines[code + 1]));
    }

    /// <summary>The field holds a code or the name on the bell, so it can be long; it is wrapped and never cut.</summary>
    [Fact]
    public void ALongDoorCode_IsWrapped_AndItsControlCharactersAreNotSentToThePrinter()
    {
        var words = Enumerable.Range(1, 40).Select(i => $"z{i:000}").ToArray();

        var receipt = Format(Payload(preOrder: false, doorCode: "\u001B" + string.Join("\n", words)), Afternoon);

        var printed = receipt.Split((char[])[' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(words, printed.Where(w => w.Length == 4 && char.IsAsciiDigit(w[1])));
        Assert.All(receipt.Split(Environment.NewLine), l => Assert.True(l.Length <= LineWidth, l));
        Assert.DoesNotContain(receipt, c => char.IsControl(c) && c is not ('\r' or '\n'));
    }

    /// <summary>Line for line the receipt printed before any of them was added.</summary>
    [Fact]
    public void WithoutTheData_TheReceiptIsUnchanged()
    {
        Assert.Equal(
            [
                "        Deneme Restoran", Separator,
                "          Yemeksepeti", "Sipariş: 52", "Platform: a1b2-c3d4", Separator,
                "Müşteri: Deneme Müşteri", "Adres  Deneme Sokak 1", Separator,
                "1x Deneme Menü", "  Satır: 145.00", Separator,
                "Ara Toplam: 145.00", "TOPLAM: 145.00", "", "", "", ""
            ],
            Lines(Payload(preOrder: false), Afternoon));
    }

    private static string Format(string payload, string printedAtUtc) =>
        new ReceiptFormatter(new Clock(DateTimeOffset.Parse(printedAtUtc, CultureInfo.InvariantCulture), TimeSpan.Zero))
            .Format(payload, normalizeTurkishChars: false);

    private static string[] Lines(string payload, string printedAtUtc) => Format(payload, printedAtUtc).Split(Environment.NewLine);

    private static string Payload(string? requestedAtUtc, string? kind, string language = "tr") =>
        Payload(preOrder: true, requestedAtUtc, kind, language: language);

    private static string Payload(
        bool preOrder, string? requestedAtUtc = null, string? kind = null, string? doorCode = null, decimal? vat = null, string? directions = null, decimal? discount = null,
        bool showAddress = true, bool showSubtotal = true, string language = "tr")
    {
        var payload = new JsonObject
        {
            ["tenantDisplayName"] = "Deneme Restoran",
            ["platform"] = "Yemeksepeti",
            ["platformDisplayName"] = "Yemeksepeti",
            ["externalOrderCode"] = "a1b2-c3d4",
            ["waslaOrderNumber"] = 52,
            ["customerName"] = "Deneme Müşteri",
            ["deliveryAddress"] = "Deneme Sokak 1",
            ["subtotal"] = 145.0m,
            ["totalAmount"] = 145.0m + (vat ?? 0) - (discount ?? 0),
            ["template"] = new JsonObject { ["showDeliveryAddress"] = showAddress, ["showSubtotal"] = showSubtotal, ["language"] = language },
            ["items"] = new JsonArray
            {
                new JsonObject { ["productName"] = "Deneme Menü", ["quantity"] = 1, ["unitPrice"] = 145.0m, ["lineTotal"] = 145.0m }
            }
        };
        if (preOrder)
        {
            var mark = new JsonObject();
            if (requestedAtUtc is not null)
                mark["requestedAtUtc"] = requestedAtUtc;
            if (kind is not null)
                mark["kind"] = kind;
            payload["preOrder"] = mark;
        }

        if (doorCode is not null)
            payload["customerDoorCode"] = doorCode;
        if (vat is not null)
            payload["vatAmount"] = vat;
        if (discount is not null)
            payload["discountAmount"] = discount;
        if (directions is not null)
            payload["deliveryAddressDirections"] = directions;
        return payload.ToJsonString();
    }

    private sealed class Clock(DateTimeOffset now, TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;

        public override TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.CreateCustomTimeZone("Deneme", offset, "Deneme", "Deneme");
    }
}
