using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Wasla.Application.Abstractions.Printing;
using Wasla.PrintBridge.Printing.Imaging;

namespace Wasla.PrintBridge.Tests;

/// <summary>
/// The receipt drawn as a picture (WAS-332), against stored pictures in <c>ReceiptImages</c>: a payload (<c>.json</c>) and the
/// picture it gives (<c>.png</c>, one bit for each printer dot), named with its paper. The first eleven are the states of the
/// drawing the owner approved on 2026-12-31; the <c>text-*</c> ones are the text sizes and weights the owner chose from the
/// same day. Every name, address and number in them is invented.
/// <para>
/// To accept a change of the layout, run these tests once with <c>WASLA_UPDATE_RECEIPT_IMAGES=1</c>, look at every changed
/// picture, and commit it.
/// </para>
/// </summary>
public sealed class ReceiptImageTests
{
    /// <summary>The evening of 31 December 2026 in Turkey: when the stored receipts are printed.</summary>
    private static readonly DateTimeOffset PrintedAt = new(2026, 12, 31, 17, 45, 0, TimeSpan.Zero);

    public static TheoryData<string> Stored() => new(Directory.GetFiles(Folder(), "*.json").Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal)!);

    [Theory]
    [MemberData(nameof(Stored))]
    public void AReceipt_LooksLikeItsStoredPicture(string name)
    {
        var drawn = Draw(File.ReadAllText(Path.Combine(Folder(), name + ".json")), PaperOf(name));
        var path = Path.Combine(Folder(), name + ".png");
        if (Environment.GetEnvironmentVariable("WASLA_UPDATE_RECEIPT_IMAGES") == "1")
            SavePng(drawn, path);

        var stored = LoadPng(path);
        var difference = Compare(stored, drawn);
        if (difference is not null)
        {
            var actual = Path.Combine(Path.GetTempPath(), "wasla-receipt-images", name + ".png");
            Directory.CreateDirectory(Path.GetDirectoryName(actual)!);
            SavePng(drawn, actual);
            Assert.Fail($"{name}: {difference} What was drawn: {actual}");
        }
    }

    [Theory]
    [InlineData("own-courier.80mm", 576)]
    [InlineData("own-courier.58mm", 384)]
    public void APicture_IsAsWideAsThePaperPrints(string name, int width) =>
        Assert.Equal((width, 0), (Draw(Stored(name), PaperOf(name)).Width, width % 8));

    /// <summary>The label is the text receipt's: under the address of the approved drawing the text stands by itself.</summary>
    [Fact]
    public void TheNoteForTheCourier_HasNoLabelOnThePicture()
    {
        var payload = JsonNode.Parse(Stored("everything.80mm"))!;
        payload["deliveryAddressDirectionsLabel"] = "Kuryeye not";

        AssertSame(Draw(Stored("everything.80mm"), ReceiptPaper.Mm80), Draw(payload.ToJsonString(), ReceiptPaper.Mm80));
    }

    /// <summary>Each switch of the template takes something away, alone and on both papers.</summary>
    [Theory]
    [InlineData("showWaslaLogo")]
    [InlineData("showRestaurantName")]
    [InlineData("showPlatformName")]
    [InlineData("showReceivedTime")]
    [InlineData("showCustomerName")]
    [InlineData("showCustomerPhone")]
    [InlineData("showDeliveryAddress")]
    [InlineData("showProductNotes")]
    [InlineData("showProductOptions")]
    [InlineData("showSubtotal")]
    [InlineData("showDiscount")]
    [InlineData("showDeliveryFee")]
    [InlineData("showPaymentMethod")]
    [InlineData("showFooterMessage")]
    public void EverySwitchOfTheTemplate_TakesItsPartAway(string setting)
    {
        foreach (var paper in new[] { ReceiptPaper.Mm80, ReceiptPaper.Mm58 })
        {
            var payload = JsonNode.Parse(Stored("everything.80mm"))!;
            payload["template"]![setting] = true;
            var shown = BlackDots(Draw(payload.ToJsonString(), paper));
            payload["template"]![setting] = false;

            Assert.True(BlackDots(Draw(payload.ToJsonString(), paper)) < shown, $"{setting} on {paper}");
        }
    }

    [Fact]
    public void TheLogo_IsPrintedUntilItIsSwitchedOff_AlsoForAServerThatDoesNotKnowIt()
    {
        var payload = JsonNode.Parse(Stored("own-courier.80mm"))!;
        Assert.Null(payload["template"]!["showWaslaLogo"]);
        var unknown = Draw(payload.ToJsonString(), ReceiptPaper.Mm80);
        payload["template"]!["showWaslaLogo"] = true;
        var on = Draw(payload.ToJsonString(), ReceiptPaper.Mm80);
        payload["template"]!["showWaslaLogo"] = false;
        var off = Draw(payload.ToJsonString(), ReceiptPaper.Mm80);

        Assert.True(on.Rows(0, on.Height).SequenceEqual(unknown.Rows(0, unknown.Height)));
        // The logo and the space below it.
        Assert.Equal(ReceiptLogo.Height + 12, on.Height - off.Height);
    }

    /// <summary>A size or weight this version does not know prints as Normal, and so does a payload that has neither.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("huge")]
    [InlineData("LARGE")]
    public void AnUnknownTextSizeOrWeight_IsNormal(string? value)
    {
        foreach (var name in new[] { "own-courier.80mm", "own-courier.58mm" })
            AssertSame(Draw(Stored(name), PaperOf(name)), WithText(name, value, value));
    }

    [Theory]
    [InlineData("own-courier.80mm")]
    [InlineData("own-courier.58mm")]
    [InlineData("everything-arabic.58mm")]
    public void ALargerText_MakesALongerReceipt_AndABoldOneDoesNot(string name)
    {
        var heights = ReceiptTextSizes.All.Select(size => WithText(name, size, null).Height).ToArray();

        Assert.Equal(heights.Order().Distinct(), heights);
        Assert.Equal(heights, ReceiptTextSizes.All.Select(size => WithText(name, size, ReceiptTextWeights.Bold).Height));
    }

    /// <summary>
    /// Bold: every stroke is one dot thicker than in Normal, also where the text ends at the paper's edge, as Arabic lines
    /// do: there it grows inwards. No dot of the letters is lost.
    /// </summary>
    [Theory]
    [InlineData("المجموع الفرعي", true)]
    [InlineData("شارع التجربة 12", true)]
    [InlineData("₺1.819,90", false)]
    [InlineData("Kapıda kredi kartı", false)]
    public void ABoldStroke_IsOneDotThicker_UpToTheEdgeOfThePaper(string text, bool rightToLeft)
    {
        const int width = 384;
        var shape = new ReceiptFonts().Shape(text, false, rightToLeft);
        ReceiptImage Paint(float left, bool thicker)
        {
            var image = new ReceiptImage(width, 60);
            shape.Paint(image, left, 40, 31, thicker);
            return image;
        }

        // Moved until the last letter touches the edge.
        var left = Enumerable.Range(0, 40).Select(step => width - shape.WidthAt(31) + step / 4f)
            .First(at => Enumerable.Range(0, 60).Any(y => Paint(at, false).IsBlack(width - 1, y)));
        var (normal, bold) = (Paint(left, false), Paint(left, true));

        for (var y = 0; y < normal.Height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (!normal.IsBlack(x, y))
                    continue;
                var start = x;
                while (x + 1 < width && normal.IsBlack(x + 1, y))
                    x++;
                Assert.All(Enumerable.Range(start, x - start + 1), dot => Assert.True(bold.IsBlack(dot, y)));
                Assert.True(x + 1 < width ? bold.IsBlack(x + 1, y) : bold.IsBlack(start - 1, y), $"The stroke {start}-{x} in row {y} is not thicker.");
            }
        }
    }

    [Fact]
    public void ABoldText_LeavesTheLogoAsItIs()
    {
        var (normal, bold) = (WithText("own-courier.80mm", null, null), WithText("own-courier.80mm", null, ReceiptTextWeights.Bold));

        Assert.True(bold.Rows(0, 44 + ReceiptLogo.Height).SequenceEqual(normal.Rows(0, 44 + ReceiptLogo.Height)));
        Assert.True(BlackDots(bold) > BlackDots(normal));
    }

    /// <summary>
    /// A word of a product's name is never broken for the amount beside it: the name takes the whole line then. A name whose
    /// words all fit beside the amount keeps it there, and 80 mm paper in Normal prints as it was approved.
    /// </summary>
    [Theory]
    [InlineData(ReceiptPaper.Mm58, "normal")]
    [InlineData(ReceiptPaper.Mm58, "small")]
    [InlineData(ReceiptPaper.Mm80, "small")]
    [InlineData(ReceiptPaper.Mm80, "extraLarge")]
    public void AWideAmount_DoesNotBreakAWordOfTheName(ReceiptPaper paper, string size)
    {
        ReceiptImage With(string name, decimal amount)
        {
            var payload = JsonNode.Parse(Stored("own-courier.80mm"))!;
            payload["items"] = new JsonArray(new JsonObject { ["quantity"] = 1, ["productName"] = name, ["lineTotal"] = amount });
            payload["template"]!["textSize"] = size;
            return Draw(payload.ToJsonString(), paper);
        }

        // The longest word that still stands beside the amount, and one letter more.
        const decimal amount = 10788.5m;
        var oneLine = With("n", amount).Height;
        var beside = Enumerable.Range(2, 40).TakeWhile(letters => With(new string('n', letters), amount).Height == oneLine).Last();
        var longer = new string('n', beside + 1);

        // The word stays on one line and the amount goes under it.
        Assert.Equal(With("n\nn", amount).Height, With(longer, amount).Height);
        Assert.Equal(With("n\nn\nn", amount).Height, With(longer + "\n" + longer, amount).Height);
        // A short last line has room for the amount, which stands on its baseline and so reaches a little lower.
        Assert.InRange(With(longer + "\nn", amount).Height - With("n\nn", amount).Height, 0, 4);
    }

    /// <summary>
    /// Two centred lines are made about equally long, but no word is broken for it. (One wider than the paper has to be: the
    /// very long texts of the stored pictures.)
    /// </summary>
    [Theory]
    [InlineData("small")]
    [InlineData("normal")]
    [InlineData("large")]
    [InlineData("extraLarge")]
    public void ACentredName_KeepsItsWordsWhole(string size)
    {
        ReceiptImage With(string name)
        {
            var payload = JsonNode.Parse(Stored("own-courier.58mm"))!;
            payload["tenantDisplayName"] = name;
            payload["template"]!["textSize"] = size;
            return Draw(payload.ToJsonString(), ReceiptPaper.Mm58);
        }

        AssertSame(With("Büyükkaraosmanoğlu\nLokantası"), With("Büyükkaraosmanoğlu Lokantası"));
    }

    [Theory]
    [InlineData("PlatformCourier", true)]
    [InlineData("CustomerPickup", true)]
    [InlineData("RestaurantCourier", false)]
    [InlineData("SomethingNew", false)]
    [InlineData(null, false)]
    public void WhoTakesTheOrder_IsSaidWhenItIsNotTheRestaurantItself(string? mode, bool isSaid)
    {
        var payload = JsonNode.Parse(Stored("own-courier.80mm"))!;
        payload["fulfillmentMode"] = "RestaurantCourier";
        var own = Draw(payload.ToJsonString(), ReceiptPaper.Mm80).Height;
        payload["fulfillmentMode"] = mode;

        Assert.Equal(isSaid, Draw(payload.ToJsonString(), ReceiptPaper.Mm80).Height > own);
    }

    /// <summary>
    /// The font library turns numbers around in some right-to-left texts and leaves letters out in others; a text in Latin
    /// letters has to be the same picture wherever it stands.
    /// </summary>
    [Theory]
    [InlineData("No:7 Kadıköy")]
    [InlineData("Tavuk Pilav (250 g) 12:45")]
    public void LatinLettersAndNumbers_AreTheSameInARightToLeftReceipt(string text)
    {
        foreach (var bold in new[] { false, true })
        {
            ReceiptImage Paint(bool rightToLeft)
            {
                var image = new ReceiptImage(576, 60);
                new ReceiptFonts().Shape(text, bold, rightToLeft).Paint(image, 4, 40, 31);
                return image;
            }

            Assert.Null(Compare(Paint(rightToLeft: false), Paint(rightToLeft: true)));
        }
    }

    /// <summary>In an Arabic text a number still reads from left to right: 07:42, never 24:70. (Its figures are the Arabic font's, a little smaller.)</summary>
    [Fact]
    public void ANumberInAnArabicText_KeepsItsDigitsInOrder()
    {
        var fonts = new ReceiptFonts();
        var text = new ReceiptImage(576, 60);
        var arabic = fonts.Shape("07:42 م", true, true);
        // The letter stands at the left end, the time at the right one.
        arabic.Paint(text, 400 - arabic.WidthAt(31), 40, 31);

        double Found(string time)
        {
            var image = new ReceiptImage(576, 60);
            var shape = fonts.Shape(time, true, false);
            shape.Paint(image, 400 - shape.WidthAt(31), 40, 31);
            var found = 0;
            for (var y = 0; y < image.Height; y++)
            {
                for (var x = 0; x < image.Width; x++)
                    found += image.IsBlack(x, y) && text.IsBlack(x, y) ? 1 : 0;
            }

            return (double)found / BlackDots(image);
        }

        Assert.True(Found("07:42") > 0.7 && Found("24:70") < 0.5, $"07:42: {Found("07:42"):0.00}, 24:70: {Found("24:70"):0.00}");
    }

    /// <summary>
    /// A picture neither font has is left out with the space beside it, wherever it stands; every letter stays, also one that
    /// is printed as a box because the fonts lack its script.
    /// </summary>
    [Theory]
    [InlineData("Tavuk 🍗 Pilav", "Tavuk Pilav")]
    [InlineData("🍕 Karışık Pizza 🔥🔥", "Karışık Pizza")]
    [InlineData("Acılı🌶️", "Acılı")]
    [InlineData("Tavuk🍗Pilav", "Tavuk Pilav")]
    [InlineData("Afiyet olsun 🙏🏽!", "Afiyet olsun!")]
    [InlineData("Adana (🌶️🌶️) büyük", "Adana büyük")]
    [InlineData("Adana (🌶️ acılı)", "Adana (acılı)")]
    [InlineData("👨‍👩‍👧 Aile Menüsü 🏴󠁧󠁢󠁥󠁮󠁧󠁿", "Aile Menüsü")]
    [InlineData("1️⃣ Menü", "1 Menü")]
    [InlineData("Not:\n🙏\nzili çalmayın", "Not:\nzili çalmayın")]
    [InlineData("🙏 😊", "")]
    [InlineData("漢字 ve שלום 🍜", "漢字 ve שלום")]
    [InlineData("Un 5㎏ ➊", "Un 5㎏ ➊")]
    [InlineData("Köfte (250 g) & Ayran ©", "Köfte (250 g) & Ayran ©")]
    [InlineData("كباب 🍢 حار", "كباب حار")]
    [InlineData(null, "")]
    public void PicturesNoFontHas_AreLeftOut_AndLettersNeverAre(string? text, string expected) =>
        Assert.Equal(expected, ReceiptText.Lines(text));

    /// <summary>
    /// Nothing a customer writes is left out: a "no" sign without its picture would say the opposite. The fonts have × and ✓;
    /// every other picture stays and is printed as a box.
    /// </summary>
    [Theory]
    [InlineData("Domates 🚫", "Domates ×")]
    [InlineData("Fıstık ⛔️, soğan ❌", "Fıstık ×, soğan ×")]
    [InlineData("🥜🚫", "🥜×")]
    [InlineData("Turşu 🙅🏻‍♀️ sos 👎🏽", "Turşu × sos ×")]
    [InlineData("✖️ ✗ ✘ ✕ ❎ 🛑", "× × × × × ×")]
    [InlineData("Zil 🔕", "Zil ×")]
    [InlineData("Soğan ✅ sos ✔️ ☑️ ✓", "Soğan ✓ sos ✓ ✓ ✓")]
    [InlineData("Teşekkürler 🙏🏽", "Teşekkürler 🙏")]
    [InlineData("🙏\n👨‍👩‍👧", "🙏\n👨")]
    [InlineData("بدون طماطم 🚫", "بدون طماطم ×")]
    [InlineData("漢字 5㎏", "漢字 5㎏")]
    [InlineData(" \n\u200B", "")]
    [InlineData(null, "")]
    public void WhatACustomerWrites_KeepsEverySign(string? text, string expected)
    {
        Assert.Equal(expected, ReceiptText.Written(text));
        Assert.Equal(expected.Replace('\n', ' '), ReceiptText.WrittenOnOneLine(text));
    }

    /// <summary>The same on the receipt, for every text a customer types.</summary>
    [Theory]
    [InlineData("customerNote")]
    [InlineData("deliveryAddress")]
    [InlineData("deliveryAddressDirections")]
    [InlineData("customerDoorCode")]
    [InlineData("customerName")]
    [InlineData("notes")]
    public void ACustomersNoSign_IsPrinted_AndNoTextOfPicturesIsDropped(string property)
    {
        ReceiptImage With(string? text)
        {
            var payload = JsonNode.Parse(Stored("everything.80mm"))!;
            (property == "notes" ? payload["items"]![0]! : payload)[property] = text;
            return Draw(payload.ToJsonString(), ReceiptPaper.Mm80);
        }

        AssertSame(With("Domates ×"), With("Domates 🚫"));
        Assert.True(BlackDots(With("Domates 🚫")) > BlackDots(With("Domates")), "The sign is missing.");
        Assert.True(BlackDots(With("🥜🚫")) > BlackDots(With("×")), "The picture beside the sign has no box.");
        Assert.True(BlackDots(With("🙏")) > BlackDots(With(null)), "A text of only a picture is missing.");
    }

    /// <summary>
    /// A line of nothing but pictures goes from what the restaurant writes, but a product keeps its line, its amount and a
    /// name, in boxes if need be.
    /// </summary>
    [Fact]
    public void ARestaurantsLineOfOnlyPictures_Goes_ButNeverAProduct()
    {
        ReceiptImage With(string? name = null, string? option = null, string? footer = null, string? header = null)
        {
            var payload = JsonNode.Parse(Stored("own-courier.80mm"))!;
            var item = payload["items"]![1]!;
            item["productName"] = name ?? "Ayran";
            if (option is not null)
                item["options"] = new JsonArray(new JsonObject { ["name"] = option, ["price"] = 0 });
            payload["template"]!["footerText"] = footer ?? "Afiyet olsun";
            payload["template"]!["headerText"] = header;
            return Draw(payload.ToJsonString(), ReceiptPaper.Mm80);
        }

        AssertSame(With(), With(option: "🔥", footer: "Afiyet olsun\n🙏🙏"));
        AssertSame(With("Tavuk Pilav", header: "Deneme"), With("Tavuk 🍗 Pilav", header: "🍔 Deneme"));

        Assert.Equal("🍕🔥", ReceiptText.Product("🍕🔥"));
        Assert.Equal(With().Height, With("🍕🔥").Height);
        Assert.True(BlackDots(With("🍕🔥")) > BlackDots(With("\u200B")), "The product has no name.");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[]")]
    public void APayloadThatIsNotAReceipts_GivesNoPicture(string payload) =>
        Assert.Null(new ReceiptImageRenderer().Render(payload, ReceiptPaper.Mm80));

    /// <summary>What the server sends for the picture changes nothing on the text receipt, which an older Print Bridge prints from the same payload.</summary>
    [Theory]
    [MemberData(nameof(Stored))]
    public void TheTextReceipt_IsTheSameWithAndWithoutWhatThePictureNeeds(string name)
    {
        var payload = JsonNode.Parse(Stored(name))!.AsObject();
        payload["fulfillmentMode"] = "PlatformCourier";
        if (payload["template"] is JsonObject template)
        {
            template["showWaslaLogo"] = false;
            template["textSize"] = "extraLarge";
            template["textWeight"] = "bold";
        }

        var with = new Printing.ReceiptFormatter(new Clock()).Format(payload.ToJsonString());
        payload.Remove("fulfillmentMode");
        foreach (var part in new[] { "showWaslaLogo", "textSize", "textWeight" })
            (payload["template"] as JsonObject)?.Remove(part);

        Assert.Equal(new Printing.ReceiptFormatter(new Clock()).Format(payload.ToJsonString()), with);
    }

    [Fact]
    public void AnEmptyPayload_StillGivesAPicture() => Assert.True(BlackDots(Draw("{}", ReceiptPaper.Mm58)) > 0);

    /// <summary>A word without a space, however long, breaks where the letters no longer fit, and nothing of it is lost.</summary>
    [Theory]
    [InlineData("W", ReceiptPaper.Mm80)]
    [InlineData("i", ReceiptPaper.Mm80)]
    [InlineData("a", ReceiptPaper.Mm58)]
    [InlineData("م", ReceiptPaper.Mm80)]
    public void AVeryLongWord_FillsItsLines(string letter, ReceiptPaper paper)
    {
        ReceiptImage With(string note)
        {
            var payload = JsonNode.Parse(Stored("own-courier.80mm"))!;
            payload["customerNote"] = note;
            return Draw(payload.ToJsonString(), paper);
        }

        string Letters(int count) => string.Concat(Enumerable.Repeat(letter, count));
        var oneLine = With(letter).Height;
        var inALine = Enumerable.Range(1, 200).TakeWhile(count => With(Letters(count)).Height == oneLine).Last();

        var word = With(Letters(5 * inALine + 1));

        AssertSame(With(string.Join('\n', Enumerable.Repeat(Letters(inALine), 5).Append(letter))), word);
    }

    /// <summary>The work grows with the word's length, not with its square: 2000 letters took 5 seconds and 700 MB before.</summary>
    [Fact]
    public void AVeryLongWord_CostsNoMoreThanItsLength()
    {
        long Cost(int letters)
        {
            var random = new Random(letters);
            var payload = JsonNode.Parse(Stored("own-courier.80mm"))!;
            payload["customerNote"] = string.Concat(Enumerable.Range(0, letters).Select(_ => (char)random.Next('a', 'z' + 1)));
            var json = payload.ToJsonString();
            var before = GC.GetAllocatedBytesForCurrentThread();
            Draw(json, ReceiptPaper.Mm80);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Cost(100);
        var (short_, long_) = (Cost(1000), Cost(4000));

        Assert.True(long_ < 6 * short_, $"1000 letters: {short_ / 1024} KB, 4000 letters: {long_ / 1024} KB.");
    }

    [Fact]
    public void AReceipt_IsTheSameWhateverTheCultureOfThePc()
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            var pictures = new[] { "tr-TR", "en-US", "ar-SA", "de-DE" }.Select(culture =>
            {
                System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(culture);
                return Draw(Stored("everything.80mm"), ReceiptPaper.Mm80);
            }).ToArray();

            Assert.All(pictures, picture => Assert.True(picture.Rows(0, picture.Height).SequenceEqual(pictures[0].Rows(0, pictures[0].Height))));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }

    /// <summary>
    /// Null when the pictures are the same to the eye: the same size, and every dot that differs has one like it right beside
    /// it. Letters are outlines whose edges fall between dots, so another processor may round a few of them the other way.
    /// </summary>
    internal static string? Compare(ReceiptImage expected, ReceiptImage actual)
    {
        if ((expected.Width, expected.Height) != (actual.Width, actual.Height))
            return $"The picture is {actual.Width}x{actual.Height} dots instead of {expected.Width}x{expected.Height}.";

        var (edges, moved) = (0, 0);
        for (var y = 0; y < expected.Height; y++)
        {
            for (var x = 0; x < expected.Width; x++)
            {
                if (expected.IsBlack(x, y) == actual.IsBlack(x, y))
                    continue;
                edges++;
                if (!HasBlackBeside(expected.IsBlack(x, y) ? actual : expected, x, y))
                    moved++;
            }
        }

        var allowed = BlackDots(expected) / 200;
        return moved > 0 || edges > allowed ? $"{edges} dots differ ({allowed} may), {moved} of them more than one dot away." : null;
    }

    private static bool HasBlackBeside(ReceiptImage image, int x, int y)
    {
        for (var row = Math.Max(0, y - 1); row <= Math.Min(image.Height - 1, y + 1); row++)
        {
            for (var column = Math.Max(0, x - 1); column <= Math.Min(image.Width - 1, x + 1); column++)
            {
                if (image.IsBlack(column, row))
                    return true;
            }
        }

        return false;
    }

    private static void AssertSame(ReceiptImage expected, ReceiptImage actual) =>
        Assert.True(expected.Height == actual.Height && expected.Rows(0, expected.Height).SequenceEqual(actual.Rows(0, actual.Height)));

    internal static string Stored(string name) => File.ReadAllText(Path.Combine(Folder(), name + ".json"));

    /// <summary>A stored receipt in another text size and weight.</summary>
    private static ReceiptImage WithText(string name, string? size, string? weight)
    {
        var payload = JsonNode.Parse(Stored(name))!;
        (payload["template"]!["textSize"], payload["template"]!["textWeight"]) = (size, weight);
        return Draw(payload.ToJsonString(), PaperOf(name));
    }

    internal static ReceiptImage Draw(string payload, ReceiptPaper paper) =>
        new ReceiptImageRenderer(new Clock()).Render(payload, paper) ?? throw new InvalidOperationException("Nothing was drawn.");

    private static int BlackDots(ReceiptImage image)
    {
        var dots = 0;
        foreach (var eight in image.Rows(0, image.Height))
            dots += System.Numerics.BitOperations.PopCount(eight);
        return dots;
    }

    private static ReceiptPaper PaperOf(string name) => name.EndsWith(".58mm", StringComparison.Ordinal) ? ReceiptPaper.Mm58 : ReceiptPaper.Mm80;

    private static string Folder([CallerFilePath] string source = "") => Path.Combine(Path.GetDirectoryName(source)!, "ReceiptImages");

    private static void SavePng(ReceiptImage image, string path)
    {
        using var bitmap = new Bitmap(image.Width, image.Height, PixelFormat.Format1bppIndexed);
        var bits = bitmap.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.WriteOnly, PixelFormat.Format1bppIndexed);
        for (var y = 0; y < image.Height; y++)
        {
            var row = image.Rows(y, 1).ToArray();
            for (var i = 0; i < row.Length; i++)
                row[i] = (byte)~row[i];
            Marshal.Copy(row, 0, bits.Scan0 + y * bits.Stride, row.Length);
        }

        bitmap.UnlockBits(bits);
        bitmap.Save(path, ImageFormat.Png);
    }

    private static ReceiptImage LoadPng(string path)
    {
        using var bitmap = new Bitmap(path);
        var image = new ReceiptImage(bitmap.Width, bitmap.Height);
        var bits = bitmap.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.ReadOnly, PixelFormat.Format1bppIndexed);
        var row = new byte[image.BytesPerRow];
        for (var y = 0; y < image.Height; y++)
        {
            Marshal.Copy(bits.Scan0 + y * bits.Stride, row, 0, row.Length);
            for (var x = 0; x < image.Width; x++)
            {
                if ((row[x >> 3] & (0x80 >> (x & 7))) == 0)
                    image.Blacken(x, y);
            }
        }

        bitmap.UnlockBits(bits);
        return image;
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => PrintedAt;
    }
}
