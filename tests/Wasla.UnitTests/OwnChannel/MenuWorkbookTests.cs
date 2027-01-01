using System.Globalization;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Wasla.Application.OwnChannel.MenuImport;
using Wasla.Web.OwnChannel.MenuImport;
using static Wasla.UnitTests.OwnChannel.MenuWorkbookTestFiles;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>
/// WAS-426: what the template holds, what a filled one reads as, and which files are refused. The files are made in memory;
/// <see cref="ATemplateFilledInExcel_GivesWhatWasTyped"/> and the test after it read files that a real Excel saved.
/// </summary>
public sealed class MenuWorkbookTests
{
    private static readonly string[] Cultures = ["tr-TR", "en-US", "ar-SA", "ru-RU"];

    [Theory]
    [InlineData("tr-TR", "en-US")]
    [InlineData("en-US", "ru-RU")]
    [InlineData("ar-SA", "tr-TR")]
    [InlineData("ru-RU", "ar-SA")]
    public void TheTemplate_FilledAsItIs_GivesEveryProductPriceAndOption(string downloaded, string uploaded)
    {
        var file = Fill(
            Template(downloaded),
            [
                ["Pizzalar", "Karışık Pizza", "Sucuk, mantar", "200"],
                ["Pizzalar", "Margarita", null, "129,90"],
                ["İçecekler", "Ayran", "  ", "40.5"]
            ],
            [
                ["Karışık Pizza", "Boy", "Küçük", null, "1", "1"],
                ["Karışık Pizza", "Boy", "Büyük", "50", "1", "1"],
                ["karışık  PİZZA", "Ek", "Peynir", "15,50"],
                ["Margarita", "Boy", "Tek boy", "0", "1", "1"]
            ]);

        // Read in another language than it was downloaded in.
        var (list, problem) = Read(file, uploaded);

        Assert.Null(problem);
        Assert.Equal(["Pizzalar", "İçecekler"], list!.Categories.Select(c => c.Name));
        Assert.Equal(
            [(0, "Karışık Pizza", "Sucuk, mantar", 200m, 2), (0, "Margarita", null, 129.90m, 3), (1, "Ayran", null, 40.5m, 4)],
            list.Products.Select(p => (p.Category, p.Name, p.Description, p.Price.Value!.Value, p.Row!.Value)));
        Assert.Equal(["Boy 1-1: Küçük 0, Büyük 50", "Ek 0-1: Peynir 15.5", "Boy 1-1: Tek boy 0"], list.Groups.Select(Describe));
        Assert.Equal(["0,1", "2", ""], list.Products.Select(p => string.Join(',', p.Groups)));
        Assert.Empty(list.Unmatched);
        Assert.All(list.Products, p => Assert.True(p.Add));
        Assert.Empty(MenuImportRules.Check(list, new HashSet<string>()));
    }

    /// <summary>The template, opened, filled and saved by Excel: once the Turkish one with a comma, once the English one with a point.</summary>
    [Theory]
    [InlineData("menu-template-turkish-excel.xlsx")]
    [InlineData("menu-template-english-separators.xlsx")]
    public void ATemplateFilledInExcel_GivesWhatWasTyped(string name)
    {
        var (list, problem) = Read(SavedByExcel(name));

        Assert.Null(problem);
        Assert.Equal(
            [(2, "Karışık Pizza", 200m, "0"), (3, "Margarita", 129.90m, "1"), (4, "Ayran", 12.50m, "")],
            list!.Products.Select(p => (p.Row!.Value, p.Name, p.Price.Value!.Value, string.Join(',', p.Groups))));
        Assert.Equal(["Boy 1-1: Küçük 0, Büyük 50.5", "Ek 0-1: Peynir 15.25"], list.Groups.Select(Describe));
        Assert.Empty(MenuImportRules.Check(list, new HashSet<string>()));
    }

    /// <summary>
    /// A workbook of the restaurant's own, typed into plain cells of a Turkish Excel: a number, "12.50" that Excel made a date
    /// of, a formula and a price with a currency.
    /// </summary>
    [Fact]
    public void AWorkbookTypedInTurkishExcel_GivesItsNumbers_AndNamesTheDate()
    {
        var prices = Read(SavedByExcel("menu-own-turkish-excel.xlsx")).List!.Products.Select(p => p.Price).ToList();
        Assert.Equal([new(129.90m), new(null, "1.12.1950"), new(142.89m), new(1250.50m)], prices);
    }

    /// <summary>
    /// The heading row and the example are the template's own. The example has a sheet of its own, which is never read, so an
    /// untouched template holds no product. Prices are text cells: Excel then keeps what is typed.
    /// </summary>
    [Fact]
    public void TheTemplate_IsEmpty_InEveryLanguage_WithAnExampleThatIsNotRead()
    {
        foreach (var culture in Cultures)
        {
            var file = Template(culture);
            Assert.Equal(MenuWorkbookProblem.NoProducts, Read(file, culture).Problem);

            using var package = SpreadsheetDocument.Open(new MemoryStream(file), false);
            Assert.Empty(new DocumentFormat.OpenXml.Validation.OpenXmlValidator().Validate(package, TestContext.Current.CancellationToken));
            var workbook = package.WorkbookPart!;
            Assert.Null(workbook.VbaProjectPart);
            var sheets = workbook.Workbook!.Sheets!.Elements<Sheet>().Select(s => ((WorksheetPart)workbook.GetPartById(s.Id!)).Worksheet!).ToList();
            Assert.Equal(3, sheets.Count);
            Assert.Equal([1, 1], sheets.Take(2).Select(s => s.Descendants<Row>().Count()));
            Assert.Contains("Ayran", culture is "ar-SA" or "ru-RU" ? "Ayran" : sheets[2].InnerText, StringComparison.Ordinal);
            Assert.All(sheets, s => Assert.Empty(s.Descendants<CellFormula>()));
            Assert.Equal(culture == "ar-SA", sheets[0].Descendants<SheetView>().Single().RightToLeft?.Value ?? false);
            var formats = workbook.WorkbookStylesPart!.Stylesheet!.CellFormats!.Elements<CellFormat>().ToList();
            Assert.All(sheets[0].Descendants<Column>(), c => Assert.Equal(49U, formats[(int)c.Style!.Value].NumberFormatId!.Value));
        }

        // One heading never means two columns, whatever the languages.
        Assert.Equal(
            Cultures.SelectMany(c => In(c, () => Enum.GetValues<MenuWorkbookColumn>().Select(column => (Key: MenuImportNames.Key(Labels.Heading(column)), column)).ToList())).Distinct().Count(),
            Labels.AllHeadings().Count);
    }

    /// <summary>A number cell and a text follow the rule of a typed amount. What can mean two amounts is never guessed.</summary>
    [Theory]
    [InlineData("129,90", "129.90", null)]
    [InlineData(" 129.90 ₺", "129.90", null)]
    [InlineData("1.250", null, "1.250")]
    [InlineData("129,90 TL", null, "129,90 TL")]
    [InlineData("-5", null, "-5")]
    [InlineData("100000,01", null, "100000,01")]
    public void APriceAsText_IsReadLikeATypedOne(string cell, string? expected, string? shown)
    {
        var price = PriceOf(cell);
        Assert.Equal((expected, shown), (price.Value?.ToString(CultureInfo.InvariantCulture), price.Text));
    }

    [Fact]
    public void APriceAsANumber_IsReadLikeATypedOne()
    {
        Assert.Equal(new MenuImportAmount(129.9m), PriceOf(new RawNumber("129.9")));
        // What Excel stores for a calculated 129.90.
        Assert.Equal(new MenuImportAmount(129.9m), PriceOf(new RawNumber("129.90000000000001")));
        Assert.Equal(new MenuImportAmount(1250m), PriceOf(new RawNumber("1.25E3")));
        Assert.Equal(new MenuImportAmount(null, "12,345"), PriceOf(new RawNumber("12.345")));
        Assert.Equal(new MenuImportAmount(null, "-5"), PriceOf(new RawNumber("-5")));
        Assert.Equal(new MenuImportAmount(null, "100001"), PriceOf(new RawNumber("100001")));
        Assert.Null(PriceOf(new RawNumber("1E300")).Value);
        // "12.50" typed in a Turkish Excel becomes 1 December 1950. Its day number, 18598, is no price.
        Assert.Equal(new MenuImportAmount(null, "1.12.1950"), PriceOf(new DateCell(new DateTime(1950, 12, 1))));
        // A formula is not calculated: the value Excel stored counts, and without one there is no price.
        Assert.Equal(new MenuImportAmount(240m), PriceOf(new FormulaCell("B2*1.2", "240")));
        Assert.True(PriceOf(new FormulaCell("B2*1.2", null)).IsMissing);
        Assert.Equal(new MenuImportAmount(null, "#DIV/0!"), PriceOf(new ErrorCell("#DIV/0!")));
        Assert.True(PriceOf(null).IsMissing);
        Assert.Equal(40, PriceOf(new string('9', 500)).Text!.Length);
    }

    [Theory]
    [InlineData("#,##0.00\\ \"TL\"", false)]
    [InlineData("[$₺-41F]#,##0.00;[Red]dd", false)]
    [InlineData("General", false)]
    [InlineData("_-* #,##0.00_-", false)]
    [InlineData("dd.mm.yyyy", true)]
    [InlineData("[h]:mm", true)]
    public void ADateFormat_IsToldFromACurrency(string format, bool expected) => Assert.Equal(expected, MenuWorkbookFile.ShowsDate(format));

    /// <summary>A row that misses something stays on the list with what it has, and its reason names the row in the file.</summary>
    [Fact]
    public void RowsWithMistakes_AreKept_WithTheirRowNumbers()
    {
        var (list, problem) = Read(Workbook(
            [
                ProductHeadings,
                ["Pizzalar", "Margarita", null, 150],
                null,
                ["Pizzalar", "Karışık", null, null],
                [null, "Ayran", null, 40],
                ["İçecekler", null, "Adı yok", 30],
                ["İçecekler", new ErrorCell("#REF!"), null, 30],
                ["İçecekler", " ", "  ", null],
                ["Pizzalar", "Kola\nkutu", "Satır 1\nSatır 2", "35"]
            ],
            [
                OptionHeadings,
                ["Margarita", "Boy", "Küçük", null, 1, 3],
                ["Margarita", "Boy", "Büyük", "çok"],
                ["Lahmacun", "Boy", "Tek", 0, 1, 1],
                [null, "Boy", "Tek", 0],
                ["Margarita", "Sos", "Acı", 5, 0, 1],
                ["Margarita", "Sos", "Tatlı", 5, 1, 1],
                ["Kola kutu", null, "Buz", 0],
                ["Kola kutu", "Boy", "Dev", 0, "bir", 1]
            ]));

        Assert.Null(problem);
        Assert.Equal(["Pizzalar", "", "İçecekler"], list!.Categories.Select(c => c.Name));
        Assert.Equal(
            [(2, "Margarita"), (4, "Karışık"), (5, "Ayran"), (6, ""), (7, ""), (8, ""), (9, "Kola kutu")],
            list.Products.Select(p => (p.Row!.Value, p.Name)));
        Assert.Equal("Satır 1\nSatır 2", list.Products[^1].Description);
        Assert.Equal([(4, "Lahmacun"), (5, null)], list.Unmatched.Select(u => (u.Row, u.ProductName)));
        // A maximum above the number of options is lowered, rows that disagree leave the choice open, and so does a word.
        Assert.Equal(["Boy 1-2: Küçük 0, Büyük ?", "Sos ?-1: Acı 5, Tatlı 5", " 0-1: Buz 0", "Boy ?-1: Dev 0"], list.Groups.Select(Describe));
        Assert.Equal(3, list.Groups[0].LoweredFrom);
        Assert.Equal((2, 3), (list.Groups[0].Row!.Value, list.Groups[0].Options[1].Row!.Value));

        var issues = MenuImportRules.Check(list, new HashSet<string>());
        Assert.Equal(
            [
                (MenuImportProblem.NameMissing, new MenuImportPlace(Category: 1)),
                (MenuImportProblem.PriceInvalid, new MenuImportPlace(Group: 0, Option: 1)),
                (MenuImportProblem.ChoicesMissing, new MenuImportPlace(Group: 1)),
                (MenuImportProblem.NameMissing, new MenuImportPlace(Group: 2)),
                (MenuImportProblem.ChoicesMissing, new MenuImportPlace(Group: 3)),
                (MenuImportProblem.PriceMissing, new MenuImportPlace(Product: 1)),
                (MenuImportProblem.NameMissing, new MenuImportPlace(Product: 3)),
                (MenuImportProblem.NameMissing, new MenuImportPlace(Product: 4)),
                (MenuImportProblem.NameMissing, new MenuImportPlace(Product: 5)),
                (MenuImportProblem.PriceMissing, new MenuImportPlace(Product: 5))
            ],
            issues.Select(i => (i.Problem, i.Place)));
        Assert.All(issues, i => Assert.True(i.Blocks));
    }

    /// <summary>Sheets and columns are found by their headings: another order, more columns and more sheets do not matter.</summary>
    [Fact]
    public void OtherColumnsAndSheets_DoNotMatter()
    {
        var (list, _) = Read(Workbook(
            [["Notlar"], ["Kategori", "x"]],
            [["option", "Not", "PRODUCT NAME", "Option Group"], ["Küçük", "x", "Çay", "Boy"]],
            [["Fiyat", "Stok", "Ürün Adı", "kategori"], [12.5, 3, "Çay", "İçecekler"]]));

        var tea = Assert.Single(list!.Products);
        Assert.Equal(("Çay", 12.5m, "İçecekler"), (tea.Name, tea.Price.Value!.Value, list.Categories[tea.Category].Name));
        Assert.Equal("Boy 0-1: Küçük 0", Describe(Assert.Single(list.Groups)));
        // A formula's text stays a text, and one that looks like a formula too.
        var (texts, _) = Read(Workbook([ProductHeadings, ["A", "=1+1", new FormulaCell("CONCATENATE(\"a\")", "a_x000D_b", IsText: true), 5], ["A", 1881, null, 5]]));
        Assert.Equal(["=1+1", "1881"], texts!.Products.Select(p => p.Name));
        Assert.Equal("a\rb", texts.Products[0].Description);
    }

    [Fact]
    public void WhatIsNoMenuWorkbook_IsRefused_ByItsReason()
    {
        var sheet = Workbook([ProductHeadings, ["A", "B", null, 5]]);
        var macroType = "application/vnd.ms-excel.sheet.macroEnabled.main+xml";
        var cells = "<worksheet><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>Kategori</t></is></c></row></sheetData></worksheet>";

        Assert.Equal(MenuWorkbookProblem.Missing, Read([]).Problem);
        Assert.Equal(MenuWorkbookProblem.NotExcel, Read("Kategori;Ürün adı;Fiyat"u8.ToArray()).Problem);
        Assert.Equal(MenuWorkbookProblem.NotExcel, Read([0x50]).Problem);
        // .xls, and a workbook with a password: both are an OLE file.
        Assert.Equal(MenuWorkbookProblem.OldOrLocked, Read([0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, .. new byte[1000]]).Problem);
        Assert.Equal(MenuWorkbookProblem.HasMacros, Read(Workbook(SpreadsheetDocumentType.MacroEnabledWorkbook, [ProductHeadings])).Problem);
        Assert.Equal(MenuWorkbookProblem.HasMacros, Read(Package(cells, workbookType: macroType)).Problem);
        // Renamed to look harmless: the macro's own part still tells.
        Assert.Equal(MenuWorkbookProblem.HasMacros, Read(Package(cells, more: ("xl/vbaProject.bin", [1, 2, 3]))).Problem);
        Assert.Equal(MenuWorkbookProblem.NotExcel, Read(Workbook(SpreadsheetDocumentType.Template, [ProductHeadings])).Problem);
        Assert.Equal(MenuWorkbookProblem.WrongLayout, Read(Package(cells)).Problem);
        Assert.Equal(MenuWorkbookProblem.WrongLayout, Read(Workbook([["Bir", "İki"], ["A", "B"]])).Problem);
        Assert.Equal(MenuWorkbookProblem.NoProducts, Read(Workbook([ProductHeadings])).Problem);

        // Cut, overwritten and ill-formed files.
        for (var length = 30; length < sheet.Length; length += sheet.Length / 7)
            Assert.Equal(MenuWorkbookProblem.Damaged, Read(sheet[..length]).Problem);
        Assert.Equal(MenuWorkbookProblem.Damaged, Read(Package("<worksheet><sheetData><row>")).Problem);
        Assert.Equal(MenuWorkbookProblem.Damaged, Read(Package(cells, sharedXml: "no xml")).Problem);
        // An entity could name a file of the server or grow without end; a document type is not read at all.
        Assert.Equal(MenuWorkbookProblem.Damaged, Read(Package("<!DOCTYPE x [<!ENTITY a \"aaaaaaaaaa\"><!ENTITY b \"&a;&a;&a;&a;\">]>" + cells)).Problem);
    }

    /// <summary>A small file that unpacks to a huge one, and files that are large in every other way, end early.</summary>
    [Fact]
    public void AFileThatIsTooLarge_IsRefused_ByWhatItReallyHolds()
    {
        Assert.Equal(MenuWorkbookProblem.TooLarge, Read(new byte[MenuWorkbookFile.MaxBytes + 1]).Problem);

        var blank = new byte[MenuWorkbookFile.MaxUnpackedBytes + 1];
        Array.Fill(blank, (byte)' ');
        var bomb = Package("<worksheet/>", more: ("xl/media/image1.png", blank));
        Assert.InRange(bomb.Length, 1, 200_000);
        Assert.Equal(MenuWorkbookProblem.TooLarge, Read(bomb).Problem);

        var many = Enumerable.Range(0, 1100).Select(i => ($"xl/media/{i}.png", Array.Empty<byte>())).ToArray();
        Assert.Equal(MenuWorkbookProblem.TooLarge, Read(Package("<worksheet/>", more: many)).Problem);

        object?[][] Products(int count) => [ProductHeadings, .. Enumerable.Range(0, count).Select(i => new object?[] { "A", $"Ürün {i}", null, 5 })];
        Assert.Equal(MenuImportLimits.Products, Read(Workbook(Products(MenuImportLimits.Products))).List!.Products.Count);
        Assert.Equal(MenuWorkbookProblem.TooManyRows, Read(Workbook(Products(MenuImportLimits.Products + 1))).Problem);
        object?[][] options = [OptionHeadings, .. Enumerable.Range(0, MenuImportLimits.Options + 1).Select(i => new object?[] { "Ürün 0", $"Grup {i / 50}", $"S {i}", 1 })];
        Assert.Equal(MenuWorkbookProblem.TooManyRows, Read(Workbook(Products(1), options)).Problem);
    }

    /// <summary>Elements nested a hundred thousand deep and a row of a million cells take neither the stack nor the memory.</summary>
    [Fact]
    public void AnXmlNoProgramWrites_IsReadForward()
    {
        const int depth = 100_000;
        var nested = new StringBuilder("<worksheet><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is>");
        nested.Insert(nested.Length, "<r>", depth).Append("<t>x</t>").Insert(nested.Length, "</r>", depth).Append("</is></c></row></sheetData></worksheet>");
        Assert.Equal(MenuWorkbookProblem.WrongLayout, Read(Package(nested.ToString())).Problem);

        var wide = new StringBuilder("<worksheet><sheetData><row>").Insert(27, "<c><v>1</v></c>", 1_000_000).Append("</row></sheetData></worksheet>");
        var before = GC.GetAllocatedBytesForCurrentThread();
        var file = Package(wide.ToString());
        var written = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(MenuWorkbookProblem.WrongLayout, Read(file).Problem);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - written, 0, 400L * 1024 * 1024);
        Assert.True(written > before);
    }

    private static MenuImportAmount PriceOf(object? cell) =>
        Assert.Single(Read(Workbook([ProductHeadings, ["A", "B", null, cell]])).List!.Products).Price;

    private static string Describe(MenuImportGroup group) => string.Create(CultureInfo.InvariantCulture,
        $"{group.Name} {group.Min?.ToString(CultureInfo.InvariantCulture) ?? "?"}-{group.Max?.ToString(CultureInfo.InvariantCulture) ?? "?"}: {string.Join(", ", group.Options.Select(o => $"{o.Name} {o.ExtraPrice.Value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "?"}"))}");
}
