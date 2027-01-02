using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Microsoft.Extensions.Localization;
using Wasla.Application.OwnChannel;
using Wasla.Web.Reports.Export;

namespace Wasla.Web.OwnChannel.MenuImport;

/// <summary>
/// The empty workbook a restaurant fills with its menu (WAS-426), in the panel's language: a sheet for the products, one for
/// their options, and one with a filled example and the rules. The example has a sheet of its own, so nobody has to delete it
/// before the upload, and it is never read. Every cell is in Text format, the prices too: Excel then keeps "12.50" as it was
/// typed instead of making a date of it. No formulas, macros or links.
/// </summary>
public sealed class MenuWorkbookTemplate(MenuWorkbookLabels labels, IStringLocalizer<SharedResource> localizer)
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private const uint StyleText = 1;
    private const uint StyleHeading = 2;
    private const uint StyleAmount = 3;
    private const uint StyleTitle = 4;
    private const uint StyleNote = 5;

    public byte[] Write()
    {
        var rightToLeft = CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft;
        var names = ReportXlsxWriter.SheetNames([Text("Sheet.Products"), Text("Sheet.Options"), Text("Sheet.Example")]);

        using var stream = new MemoryStream();
        using (var package = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook))
        {
            var workbook = package.AddWorkbookPart();
            var sheets = new Sheets();
            workbook.Workbook = new Workbook(new BookViews(new WorkbookView { ActiveTab = 0U }), sheets);
            workbook.AddNewPart<WorkbookStylesPart>().Stylesheet = Styles();

            AddSheet(workbook, sheets, names[0], List(MenuWorkbookLabels.ProductColumns, rightToLeft, selected: true));
            AddSheet(workbook, sheets, names[1], List(MenuWorkbookLabels.OptionColumns, rightToLeft, selected: false));
            AddSheet(workbook, sheets, names[2], Example(rightToLeft, names));

            package.PackageProperties.Title = Text("TemplateTitle");
            package.PackageProperties.Creator = "Wasla";
            package.PackageProperties.Language = CultureInfo.CurrentUICulture.Name;
        }

        return stream.ToArray();
    }

    private string Text(string key, params object[] arguments) => localizer[$"OwnChannel.Import.{key}", arguments].Value;

    private static void AddSheet(WorkbookPart workbook, Sheets sheets, string name, Worksheet worksheet)
    {
        var part = workbook.AddNewPart<WorksheetPart>();
        part.Worksheet = worksheet;
        sheets.Append(new Sheet { Id = workbook.GetIdOfPart(part), SheetId = (uint)sheets.ChildElements.Count + 1, Name = name });
    }

    /// <summary>An empty list: its heading stays in sight, and its columns are ready for typing.</summary>
    private Worksheet List(IReadOnlyList<MenuWorkbookColumn> columns, bool rightToLeft, bool selected)
    {
        var lastColumn = ReportXlsxWriter.ColumnName(columns.Count);
        return new Worksheet(
            new SheetViews(new SheetView(
                new Pane { VerticalSplit = 1D, TopLeftCell = "A2", ActivePane = PaneValues.BottomLeft, State = PaneStateValues.Frozen },
                new Selection { Pane = PaneValues.BottomLeft, ActiveCell = "A2", SequenceOfReferences = new ListValue<StringValue> { InnerText = "A2" } })
            {
                WorkbookViewId = 0U,
                TabSelected = selected,
                RightToLeft = rightToLeft
            }),
            new Columns(columns.Select((column, i) => Column(i + 1, Width(column), IsNumber(column) ? StyleAmount : StyleText))),
            new SheetData(Heading(columns, 1)),
            // A price typed in a text cell is meant; without this Excel marks every one of them.
            new IgnoredErrors(new IgnoredError { SequenceOfReferences = new ListValue<StringValue> { InnerText = $"A1:{lastColumn}6000" }, NumberStoredAsText = true }));
    }

    private Worksheet Example(bool rightToLeft, IReadOnlyList<string> names)
    {
        var rows = new List<Row>();
        uint Next() => (uint)rows.Count + 1;
        void Line(string text, uint style) => rows.Add(new Row(Cell(1, Next(), text, style)) { RowIndex = Next() });
        void Table(IReadOnlyList<MenuWorkbookColumn> columns, string[][] lines)
        {
            rows.Add(Heading(columns, Next()));
            foreach (var line in lines)
                rows.Add(new Row(line.Select((text, i) => Cell(i + 1, Next(), text, IsNumber(columns[i]) ? StyleAmount : StyleText))) { RowIndex = Next() });
        }

        string Sample(string key) => Text($"Sample.{key}");
        var (pizzas, drinks, pizza, ayran) = (Sample("Pizzas"), Sample("Drinks"), Sample("Pizza"), Sample("Ayran"));

        Line(Text("ExampleTitle"), StyleTitle);
        Line(Text("Rule.ExampleNotRead"), StyleNote);
        Line(string.Empty, StyleText);
        Line(names[0], StyleTitle);
        Table(MenuWorkbookLabels.ProductColumns,
        [
            [pizzas, pizza, Sample("PizzaDescription"), OwnChannelAmount.Format(200m)],
            [drinks, ayran, string.Empty, OwnChannelAmount.Format(40m)]
        ]);
        Line(string.Empty, StyleText);
        Line(names[1], StyleTitle);
        Table(MenuWorkbookLabels.OptionColumns,
        [
            [pizza, Sample("Size"), Sample("Small"), string.Empty, "1", "1"],
            [pizza, Sample("Size"), Sample("Large"), OwnChannelAmount.Format(50m), "1", "1"],
            [pizza, Sample("Extras"), Sample("Cheese"), OwnChannelAmount.Format(30m), "0", "2"],
            [pizza, Sample("Extras"), Sample("Olives"), OwnChannelAmount.Format(15.50m), "0", "2"]
        ]);
        Line(string.Empty, StyleText);
        Line(Text("RulesTitle"), StyleTitle);
        Line(Text("Rule.Product"), StyleNote);
        Line(Text("Rule.Price", OwnChannelAmount.Format(129.90m)), StyleNote);
        Line(Text("Rule.Options", names[0]), StyleNote);
        Line(Text("Rule.Choices"), StyleNote);
        Line(Text("Rule.Limits", OwnChannelLimits.Categories, OwnChannelLimits.Products, OwnChannelLimits.OptionGroups, OwnChannelLimits.OptionsPerGroup), StyleNote);

        return new Worksheet(
            new SheetViews(new SheetView { WorkbookViewId = 0U, RightToLeft = rightToLeft }),
            new Columns(Enumerable.Range(1, 6).Select(i => Column(i, i <= 3 ? 30 : 16, StyleText))),
            new SheetData(rows));
    }

    private Row Heading(IReadOnlyList<MenuWorkbookColumn> columns, uint row) =>
        new(columns.Select((column, i) => Cell(i + 1, row, labels.Heading(column), StyleHeading))) { RowIndex = row };

    private static bool IsNumber(MenuWorkbookColumn column) =>
        column is MenuWorkbookColumn.Price or MenuWorkbookColumn.ExtraPrice or MenuWorkbookColumn.Min or MenuWorkbookColumn.Max;

    private static double Width(MenuWorkbookColumn column) => column switch
    {
        MenuWorkbookColumn.Description => 48,
        MenuWorkbookColumn.Product => 34,
        _ when IsNumber(column) => 16,
        _ => 26
    };

    private static Column Column(int index, double width, uint style) =>
        new() { Min = (uint)index, Max = (uint)index, Width = width, CustomWidth = true, Style = style };

    private static Cell Cell(int column, uint row, string text, uint style) => new()
    {
        CellReference = ReportXlsxWriter.ColumnName(column) + row.ToString(CultureInfo.InvariantCulture),
        DataType = CellValues.InlineString,
        StyleIndex = style,
        InlineString = new InlineString(new Text(text) { Space = SpaceProcessingModeValues.Preserve })
    };

    private static Stylesheet Styles()
    {
        static CellFormat Format(uint font = 0U, uint fill = 0U, Alignment? alignment = null)
        {
            // 49 is Excel's Text format.
            var format = new CellFormat { NumberFormatId = 49U, FontId = font, FillId = fill, BorderId = 0U, FormatId = 0U, ApplyNumberFormat = true, ApplyFont = true, ApplyFill = true };
            if (alignment is not null)
            {
                format.Append(alignment);
                format.ApplyAlignment = true;
            }

            return format;
        }

        return new Stylesheet(
            new Fonts(
                new Font(new FontSize { Val = 11D }, new FontName { Val = "Calibri" }),
                new Font(new Bold(), new FontSize { Val = 11D }, new FontName { Val = "Calibri" }),
                new Font(new Bold(), new FontSize { Val = 13D }, new FontName { Val = "Calibri" }))
            { Count = 3U },
            new Fills(
                new Fill(new PatternFill { PatternType = PatternValues.None }),
                new Fill(new PatternFill { PatternType = PatternValues.Gray125 }),
                new Fill(new PatternFill(new ForegroundColor { Rgb = "FFF4F0E9" }, new BackgroundColor { Indexed = 64U }) { PatternType = PatternValues.Solid }))
            { Count = 3U },
            new Borders(new Border(new LeftBorder(), new RightBorder(), new TopBorder(), new BottomBorder(), new DiagonalBorder())) { Count = 1U },
            new CellStyleFormats(new CellFormat { NumberFormatId = 0U, FontId = 0U, FillId = 0U, BorderId = 0U }) { Count = 1U },
            new CellFormats(
                new CellFormat { NumberFormatId = 0U, FontId = 0U, FillId = 0U, BorderId = 0U, FormatId = 0U },
                Format(),
                Format(font: 1U, fill: 2U, new Alignment { Vertical = VerticalAlignmentValues.Center }),
                Format(alignment: new Alignment { Horizontal = HorizontalAlignmentValues.Right }),
                Format(font: 2U),
                Format())
            { Count = 6U },
            new CellStyles(new CellStyle { Name = "Normal", FormatId = 0U, BuiltinId = 0U }) { Count = 1U });
    }
}
