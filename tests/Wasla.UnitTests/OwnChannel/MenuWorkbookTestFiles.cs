using System.Globalization;
using System.IO.Compression;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Web;
using Wasla.Web.OwnChannel.MenuImport;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>Workbooks for the menu import (WAS-426), written the way Excel saves them and the ways it never does. All menus are invented.</summary>
internal static class MenuWorkbookTestFiles
{
    /// <summary>A number cell Excel shows as a date, as "12.50" typed in a Turkish Excel can become.</summary>
    public sealed record DateCell(DateTime Day);

    /// <summary>A formula and the value Excel calculated last; null when the program that wrote it calculated nothing.</summary>
    public sealed record FormulaCell(string Formula, string? Value, bool IsText = false);

    /// <summary>An Excel error, such as <c>#DIV/0!</c>.</summary>
    public sealed record ErrorCell(string Text);

    /// <summary>A cell's value exactly as it stands in the file.</summary>
    public sealed record RawNumber(string Text);

    public static readonly object?[] ProductHeadings = ["Kategori", "Ürün adı", "Açıklama", "Fiyat"];
    public static readonly object?[] OptionHeadings = ["Ürün adı", "Seçenek grubu", "Seçenek", "Ek fiyat", "En az seçim", "En çok seçim"];

    public static IStringLocalizer<SharedResource> Localizer { get; } = new StringLocalizer<SharedResource>(new ResourceManagerStringLocalizerFactory(
        Options.Create(new LocalizationOptions { ResourcesPath = "Resources" }), NullLoggerFactory.Instance));

    public static MenuWorkbookLabels Labels { get; } = new(Localizer);

    public static byte[] Template(string culture) => In(culture, () => new MenuWorkbookTemplate(Labels, Localizer).Write());

    public static MenuWorkbookResult Read(byte[] file, string culture = "tr-TR") =>
        In(culture, () => new MenuWorkbookReader(Labels).Read(new MemoryStream(file), new DateTime(2027, 1, 1, 9, 0, 0, DateTimeKind.Utc)));

    public static T In<T>(string culture, Func<T> action)
    {
        var (before, beforeUi) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            return action();
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (before, beforeUi);
        }
    }

    /// <summary>A file in <c>Files</c> that Excel for Windows saved, without its author's name.</summary>
    public static byte[] SavedByExcel(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Wasla.sln")))
            directory = directory.Parent;
        return File.ReadAllBytes(Path.Combine(directory!.FullName, "tests", "Wasla.UnitTests", "OwnChannel", "Files", name));
    }

    /// <summary>The template as a restaurant sends it back: only its two lists were typed in, below the headings.</summary>
    public static byte[] Fill(byte[] template, IReadOnlyList<object?[]> products, IReadOnlyList<object?[]> options)
    {
        using var stream = new MemoryStream();
        stream.Write(template);
        using (var package = SpreadsheetDocument.Open(stream, true))
        {
            var sheets = package.WorkbookPart!.Workbook!.Sheets!.Elements<Sheet>().ToList();
            Append(sheets[0], products);
            Append(sheets[1], options);

            void Append(Sheet sheet, IReadOnlyList<object?[]> rows)
            {
                var data = ((WorksheetPart)package.WorkbookPart.GetPartById(sheet.Id!)).Worksheet!.GetFirstChild<SheetData>()!;
                for (var i = 0; i < rows.Count; i++)
                    data.Append(Row(rows[i], i + 2, shared: null));
            }
        }

        return stream.ToArray();
    }

    /// <summary>A workbook of one sheet per list of rows. Texts are shared strings, as Excel writes them. A null row stays empty.</summary>
    public static byte[] Workbook(params object?[]?[][] sheets) => Workbook(SpreadsheetDocumentType.Workbook, sheets);

    public static byte[] Workbook(SpreadsheetDocumentType type, params object?[]?[][] sheets)
    {
        using var stream = new MemoryStream();
        using (var package = SpreadsheetDocument.Create(stream, type))
        {
            var workbook = package.AddWorkbookPart();
            var list = new Sheets();
            workbook.Workbook = new Workbook(list);
            workbook.AddNewPart<WorkbookStylesPart>().Stylesheet = new Stylesheet(
                new NumberingFormats(new NumberingFormat { NumberFormatId = 170U, FormatCode = "#,##0.00\\ \"TL (gün)\"" }) { Count = 1U },
                new Fonts(new Font()), new Fills(new Fill()), new Borders(new Border()),
                new CellStyleFormats(new CellFormat()),
                new CellFormats(new CellFormat { NumberFormatId = 0U }, new CellFormat { NumberFormatId = 14U }, new CellFormat { NumberFormatId = 170U }));
            var shared = new SharedStringTable();
            workbook.AddNewPart<SharedStringTablePart>().SharedStringTable = shared;
            for (var s = 0; s < sheets.Length; s++)
            {
                var part = workbook.AddNewPart<WorksheetPart>();
                part.Worksheet = new Worksheet(new SheetData(sheets[s].Select((row, i) => row is null ? null : Row(row, i + 1, shared)).OfType<Row>()));
                list.Append(new Sheet { Id = workbook.GetIdOfPart(part), SheetId = (uint)s + 1, Name = $"Sayfa{s + 1}" });
            }
        }

        return stream.ToArray();
    }

    /// <summary>A package of the given parts, for files no program would write.</summary>
    public static byte[] Package(string sheetXml, string? sharedXml = null, string workbookType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml", params (string Name, byte[] Content)[] more)
    {
        const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string relationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        var parts = new List<(string Name, byte[] Content)>
        {
            ("[Content_Types].xml", Utf8($"""
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Default Extension="bin" ContentType="application/octet-stream"/>
                <Override PartName="/xl/workbook.xml" ContentType="{workbookType}"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                <Override PartName="/xl/sharedStrings.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml"/></Types>
                """)),
            ("_rels/.rels", Utf8($"""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="r1" Type="{relationships}/officeDocument" Target="xl/workbook.xml"/></Relationships>""")),
            ("xl/workbook.xml", Utf8($"""<workbook xmlns="{main}" xmlns:r="{relationships}"><sheets><sheet name="A" sheetId="1" r:id="r1"/></sheets></workbook>""")),
            ("xl/_rels/workbook.xml.rels", Utf8($"""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="r1" Type="{relationships}/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="r2" Type="{relationships}/sharedStrings" Target="sharedStrings.xml"/></Relationships>""")),
            ("xl/worksheets/sheet1.xml", Utf8(sheetXml.Replace("<worksheet>", $"<worksheet xmlns=\"{main}\">", StringComparison.Ordinal))),
            ("xl/sharedStrings.xml", Utf8(sharedXml ?? $"<sst xmlns=\"{main}\"/>"))
        };
        parts.AddRange(more);

        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in parts)
            {
                using var entry = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
                entry.Write(content);
            }
        }

        return stream.ToArray();
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static Row Row(object?[] values, int number, SharedStringTable? shared)
    {
        var row = new Row { RowIndex = (uint)number };
        for (var c = 0; c < values.Length; c++)
        {
            if (values[c] is not { } value)
                continue;
            var cell = value switch
            {
                string text when shared is null => new Cell { DataType = CellValues.InlineString, InlineString = new InlineString(new Text(text)) },
                string text => new Cell { DataType = CellValues.SharedString, CellValue = new CellValue(Share(shared, text)) },
                DateCell date => new Cell { StyleIndex = 1U, CellValue = new CellValue(date.Day.ToOADate().ToString(CultureInfo.InvariantCulture)) },
                RawNumber raw => new Cell { StyleIndex = 2U, CellValue = new CellValue(raw.Text) },
                ErrorCell error => new Cell { DataType = CellValues.Error, CellValue = new CellValue(error.Text) },
                FormulaCell { Value: null } formula => new Cell { CellFormula = new CellFormula(formula.Formula) },
                FormulaCell formula => new Cell { DataType = formula.IsText ? CellValues.String : null, CellFormula = new CellFormula(formula.Formula), CellValue = new CellValue(formula.Value!) },
                _ => new Cell { CellValue = new CellValue(Convert.ToString(value, CultureInfo.InvariantCulture)!) }
            };
            cell.CellReference = $"{(char)('A' + c)}{number}";
            row.Append(cell);
        }

        return row;
    }

    private static string Share(SharedStringTable shared, string text)
    {
        shared.Append(new SharedStringItem(new Text(text)));
        return (shared.ChildElements.Count - 1).ToString(CultureInfo.InvariantCulture);
    }
}
