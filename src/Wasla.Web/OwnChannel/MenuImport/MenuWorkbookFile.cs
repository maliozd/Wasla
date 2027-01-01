using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Wasla.Application.OwnChannel.MenuImport;

namespace Wasla.Web.OwnChannel.MenuImport;

/// <summary>Why a file was not read at all. Each has a text of its own, <c>OwnChannel.Import.File.{name}</c>.</summary>
public enum MenuWorkbookProblem
{
    Missing = 1,

    /// <summary>Larger than <see cref="MenuWorkbookFile.MaxBytes"/>, or it unpacks to more than <see cref="MenuWorkbookFile.MaxUnpackedBytes"/>.</summary>
    TooLarge = 2,

    /// <summary>No Excel workbook.</summary>
    NotExcel = 3,

    /// <summary>The old <c>.xls</c>, or a workbook with a password, which is wrapped the same way.</summary>
    OldOrLocked = 4,

    HasMacros = 5,
    Damaged = 6,

    /// <summary>No sheet has the template's headings.</summary>
    WrongLayout = 7,

    NoProducts = 8,

    /// <summary>More products or options than one list takes (<see cref="MenuImportLimits"/>).</summary>
    TooManyRows = 9
}

public enum MenuCellKind
{
    Text,
    Number,

    /// <summary>A number that Excel shows as a date. "12.50" typed in a Turkish Excel can become one.</summary>
    Date,

    /// <summary>An Excel error such as <c>#REF!</c>.</summary>
    Error
}

/// <summary>A cell as it is stored: for a formula the value Excel calculated last. Nothing is calculated here.</summary>
public readonly record struct MenuCell(MenuCellKind Kind, string Text)
{
    public bool IsBlank => string.IsNullOrWhiteSpace(Text);
}

/// <summary>A row with a value in at least one cell. <paramref name="Cells"/> has the column's place (A is 1) as its key.</summary>
public sealed record MenuSheetRow(int Number, IReadOnlyDictionary<int, MenuCell> Cells);

/// <summary>
/// Opens an uploaded workbook safely (WAS-426). The file is the restaurant's, so it is untrusted: its size, what it unpacks
/// to, its kind and its macros are checked first, and its XML is then read forward, one cell at a time, so neither a huge row
/// nor deeply nested elements take memory. No formula is calculated, no link is followed and nothing is written to disk.
/// </summary>
public sealed class MenuWorkbookFile : IDisposable
{
    public const int MaxBytes = 5 * 1024 * 1024;
    public const long MaxUnpackedBytes = 20L * 1024 * 1024;
    private const int MaxEntries = 1000;
    private const int MaxSheets = 50;
    private const int MaxStyles = 65_000;

    /// <summary>Cells to the right of this are not part of any list.</summary>
    private const int MaxColumns = 50;

    private static readonly byte[] ZipStart = [0x50, 0x4B, 0x03, 0x04];
    private static readonly byte[] OleStart = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    private readonly SpreadsheetDocument _document;
    private readonly List<string> _sharedTexts = [];
    private readonly List<bool> _isDateStyle = [];

    private MenuWorkbookFile(SpreadsheetDocument document) => _document = document;

    /// <summary>The worksheets in the workbook's order.</summary>
    public IReadOnlyList<WorksheetPart> Sheets { get; private set; } = [];

    public void Dispose() => _document.Dispose();

    /// <summary>The opened file, or why it is refused.</summary>
    public static (MenuWorkbookFile? File, MenuWorkbookProblem? Problem) Open(Stream content)
    {
        if (content.Length == 0)
            return (null, MenuWorkbookProblem.Missing);
        if (content.Length > MaxBytes)
            return (null, MenuWorkbookProblem.TooLarge);

        Span<byte> start = stackalloc byte[8];
        var read = content.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
        content.Position = 0;
        if (start[..read].SequenceEqual(OleStart))
            return (null, MenuWorkbookProblem.OldOrLocked);
        if (!start[..read].StartsWith(ZipStart))
            return (null, MenuWorkbookProblem.NotExcel);

        if (PackageProblem(content) is { } problem)
            return (null, problem);

        content.Position = 0;
        SpreadsheetDocument document;
        try
        {
            document = SpreadsheetDocument.Open(content, isEditable: false, new OpenSettings { MaxCharactersInPart = MaxUnpackedBytes });
        }
        catch (Exception ex) when (IsBrokenFile(ex))
        {
            return (null, MenuWorkbookProblem.Damaged);
        }

        var file = new MenuWorkbookFile(document);
        try
        {
            if (file.KindProblem() is { } kind)
            {
                file.Dispose();
                return (null, kind);
            }

            file.ReadSheetList();
            file.ReadSharedTexts();
            file.ReadStyles();
            return (file, null);
        }
        catch (Exception ex) when (IsBrokenFile(ex))
        {
            file.Dispose();
            return (null, MenuWorkbookProblem.Damaged);
        }
    }

    /// <summary>What the zip and XML readers and the Open XML SDK throw for a file that does not follow its format.</summary>
    public static bool IsBrokenFile(Exception ex) =>
        ex is InvalidDataException or XmlException or OpenXmlPackageException or IOException or FormatException or ArgumentException
            or InvalidOperationException or KeyNotFoundException or OverflowException or NotSupportedException;

    /// <summary>The sheet's rows that hold anything, one at a time.</summary>
    public IEnumerable<MenuSheetRow> Rows(WorksheetPart sheet)
    {
        using var reader = Reader(sheet);
        var rowNumber = 0;
        while (reader.Read())
        {
            if (!IsStart(reader, "row"))
                continue;

            rowNumber = int.TryParse(reader.GetAttribute("r"), NumberStyles.None, CultureInfo.InvariantCulture, out var given) ? given : rowNumber + 1;
            if (reader.IsEmptyElement)
                continue;

            var cells = new Dictionary<int, MenuCell>();
            var depth = reader.Depth;
            var column = 0;
            while (reader.Read() && reader.Depth > depth)
            {
                if (!IsStart(reader, "c") || reader.Depth != depth + 1)
                    continue;

                column = ColumnOf(reader.GetAttribute("r")) ?? column + 1;
                var cell = ReadCell(reader);
                if (!cell.IsBlank && column <= MaxColumns)
                    cells[column] = cell;
            }

            if (cells.Count > 0)
                yield return new MenuSheetRow(rowNumber, cells);
        }
    }

    /// <summary>
    /// The size a file unpacks to is counted by unpacking it, because the size it states is its own claim. The entries' names
    /// already tell a macro and a binary workbook.
    /// </summary>
    private static MenuWorkbookProblem? PackageProblem(Stream content)
    {
        try
        {
            using var zip = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.Count > MaxEntries)
                return MenuWorkbookProblem.TooLarge;

            var buffer = new byte[81920];
            var total = 0L;
            foreach (var entry in zip.Entries)
            {
                using var stream = entry.Open();
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > MaxUnpackedBytes)
                        return MenuWorkbookProblem.TooLarge;
                }
            }

            bool Has(string end) => zip.Entries.Any(e => e.FullName.EndsWith(end, StringComparison.OrdinalIgnoreCase));
            if (Has("vbaProject.bin"))
                return MenuWorkbookProblem.HasMacros;
            return Has("[Content_Types].xml") ? null : MenuWorkbookProblem.NotExcel;
        }
        catch (Exception ex) when (IsBrokenFile(ex))
        {
            return MenuWorkbookProblem.Damaged;
        }
    }

    private MenuWorkbookProblem? KindProblem()
    {
        if (_document.DocumentType is SpreadsheetDocumentType.MacroEnabledWorkbook or SpreadsheetDocumentType.MacroEnabledTemplate or SpreadsheetDocumentType.AddIn)
            return MenuWorkbookProblem.HasMacros;
        if (_document.DocumentType != SpreadsheetDocumentType.Workbook || _document.WorkbookPart is not { } workbook)
            return MenuWorkbookProblem.NotExcel;
        return workbook.VbaProjectPart is not null || workbook.MacroSheetParts.Any() || workbook.InternationalMacroSheetParts.Any()
            ? MenuWorkbookProblem.HasMacros
            : null;
    }

    private void ReadSheetList()
    {
        var sheets = new List<WorksheetPart>();
        using var reader = Reader(_document.WorkbookPart!);
        while (reader.Read() && sheets.Count < MaxSheets)
        {
            if (!IsStart(reader, "sheet"))
                continue;

            // r:id, whatever the prefix; sheetId has another name.
            string? relationship = null;
            while (reader.MoveToNextAttribute())
            {
                if (reader.LocalName == "id" && reader.Prefix.Length > 0)
                    relationship = reader.Value;
            }

            reader.MoveToElement();
            // A chart sheet is no worksheet.
            if (relationship is not null && _document.WorkbookPart!.TryGetPartById(relationship, out var part) && part is WorksheetPart sheet)
                sheets.Add(sheet);
        }

        Sheets = sheets;
    }

    private void ReadSharedTexts()
    {
        if (_document.WorkbookPart!.SharedStringTablePart is not { } part)
            return;

        using var reader = Reader(part);
        while (reader.Read())
        {
            if (IsStart(reader, "si"))
                _sharedTexts.Add(ReadText(reader));
        }
    }

    /// <summary>Which cell styles show a date, so that a price Excel turned into one is not read as its day number.</summary>
    private void ReadStyles()
    {
        if (_document.WorkbookPart!.WorkbookStylesPart is not { } part)
            return;

        var formats = new Dictionary<int, bool>();
        using var reader = Reader(part);
        var inCellFormats = false;
        while (reader.Read())
        {
            if (reader.LocalName == "cellXfs")
                inCellFormats = reader.NodeType == XmlNodeType.Element && !reader.IsEmptyElement;
            else if (IsStart(reader, "numFmt") && Number(reader.GetAttribute("numFmtId")) is { } id && formats.Count < MaxStyles)
                formats[id] = ShowsDate(reader.GetAttribute("formatCode") ?? string.Empty);
            else if (inCellFormats && IsStart(reader, "xf") && _isDateStyle.Count < MaxStyles)
            {
                var format = Number(reader.GetAttribute("numFmtId")) ?? 0;
                _isDateStyle.Add(formats.TryGetValue(format, out var own) ? own : format is (>= 14 and <= 22) or (>= 27 and <= 36) or (>= 45 and <= 47) or (>= 50 and <= 58));
            }
        }
    }

    /// <summary>Whether a number format shows a date or a time: one of its own letters for them, outside quotes, colours and currencies.</summary>
    public static bool ShowsDate(string format)
    {
        for (var i = 0; i < format.Length; i++)
        {
            switch (format[i])
            {
                case ';':
                    return false;
                case '"':
                    i = format.IndexOf('"', i + 1) is var quote and >= 0 ? quote : format.Length;
                    break;
                case '[':
                    i = format.IndexOf(']', i + 1) is var bracket and >= 0 ? bracket : format.Length;
                    break;
                case '\\' or '_' or '*':
                    i++;
                    break;
                case 'd' or 'D' or 'm' or 'M' or 'y' or 'Y' or 'h' or 'H' or 's' or 'S':
                    return true;
            }
        }

        return false;
    }

    private MenuCell ReadCell(XmlReader reader)
    {
        var type = reader.GetAttribute("t");
        var style = Number(reader.GetAttribute("s"));
        if (reader.IsEmptyElement)
            return default;

        var depth = reader.Depth;
        var value = string.Empty;
        var inline = string.Empty;
        // The caller's reader stays at the cell's end, never beyond it.
        while (reader.Read() && reader.Depth > depth)
        {
            if (reader.Depth != depth + 1)
                continue;
            if (IsStart(reader, "v"))
                value = ReadPlain(reader);
            else if (IsStart(reader, "is"))
                inline = ReadText(reader);
        }

        return type switch
        {
            "s" => new MenuCell(MenuCellKind.Text, Number(value) is { } place && place < _sharedTexts.Count ? _sharedTexts[place] : string.Empty),
            "inlineStr" => new MenuCell(MenuCellKind.Text, inline),
            "str" => new MenuCell(MenuCellKind.Text, Unescape(value)),
            "e" => new MenuCell(MenuCellKind.Error, value),
            "b" => new MenuCell(MenuCellKind.Text, value),
            "d" => new MenuCell(MenuCellKind.Date, value),
            _ => new MenuCell(style is { } s && s < _isDateStyle.Count && _isDateStyle[s] ? MenuCellKind.Date : MenuCellKind.Number, value)
        };
    }

    /// <summary>The text of a string item: its own text or that of its formatted runs, without the reading aids (rPh).</summary>
    private static string ReadText(XmlReader reader)
    {
        if (reader.IsEmptyElement)
            return string.Empty;

        var depth = reader.Depth;
        var text = new StringBuilder();
        var skipFrom = int.MaxValue;
        while (reader.Read() && reader.Depth > depth)
        {
            if (reader.Depth <= skipFrom)
                skipFrom = IsStart(reader, "rPh") && !reader.IsEmptyElement ? reader.Depth : int.MaxValue;
            if (skipFrom == int.MaxValue && IsStart(reader, "t"))
                text.Append(ReadPlain(reader));
        }

        return Unescape(text.ToString());
    }

    /// <summary>The characters inside the element; the reader ends at its end tag.</summary>
    private static string ReadPlain(XmlReader reader)
    {
        if (reader.IsEmptyElement)
            return string.Empty;

        var depth = reader.Depth;
        var text = new StringBuilder();
        while (reader.Read() && reader.Depth > depth)
        {
            if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
                text.Append(reader.Value);
        }

        return text.ToString();
    }

    /// <summary>Excel writes a character XML cannot hold as <c>_x000D_</c>.</summary>
    private static string Unescape(string text)
    {
        if (!text.Contains("_x", StringComparison.Ordinal))
            return text;

        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (i + 6 < text.Length && text[i] == '_' && text[i + 1] == 'x' && text[i + 6] == '_'
                && ushort.TryParse(text.AsSpan(i + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code))
            {
                result.Append((char)code);
                i += 6;
            }
            else
            {
                result.Append(text[i]);
            }
        }

        return result.ToString();
    }

    private static XmlReader Reader(OpenXmlPart part) => XmlReader.Create(
        part.GetStream(FileMode.Open, FileAccess.Read),
        new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxUnpackedBytes,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            CloseInput = true
        });

    private static bool IsStart(XmlReader reader, string name) => reader.NodeType == XmlNodeType.Element && reader.LocalName == name;

    private static int? Number(string? text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    /// <summary>The column of a reference such as <c>C14</c>: 3.</summary>
    private static int? ColumnOf(string? reference)
    {
        var column = 0;
        foreach (var c in reference ?? string.Empty)
        {
            if (!char.IsAsciiLetter(c) || column > 20_000)
                break;
            column = column * 26 + (char.ToUpperInvariant(c) - 'A' + 1);
        }

        return column == 0 ? null : column;
    }
}
