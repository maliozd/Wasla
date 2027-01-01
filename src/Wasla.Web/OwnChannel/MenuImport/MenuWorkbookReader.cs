using System.Globalization;
using DocumentFormat.OpenXml.Packaging;
using Wasla.Application.OwnChannel.MenuImport;

namespace Wasla.Web.OwnChannel.MenuImport;

public sealed record MenuWorkbookResult(MenuImportList? List, MenuWorkbookProblem? Problem);

/// <summary>
/// The filled template as a list for the review screen (WAS-426). The sheets are found by their headings, in any of the
/// panel's languages. A row that misses something stays on the list with what it has; amounts follow
/// <see cref="OwnChannelAmount"/>, whether the cell holds a number or a text.
/// </summary>
public sealed class MenuWorkbookReader(MenuWorkbookLabels labels)
{
    /// <summary>The longest text of a price that cannot be read, as the review screen shows it again.</summary>
    private const int UnreadableText = 40;

    public MenuWorkbookResult Read(Stream content, DateTime readAt)
    {
        var (file, problem) = MenuWorkbookFile.Open(content);
        if (file is null)
            return new MenuWorkbookResult(null, problem);

        using (file)
        {
            try
            {
                return ReadLists(file, readAt);
            }
            catch (Exception ex) when (MenuWorkbookFile.IsBrokenFile(ex))
            {
                return new MenuWorkbookResult(null, MenuWorkbookProblem.Damaged);
            }
        }
    }

    private MenuWorkbookResult ReadLists(MenuWorkbookFile file, DateTime readAt)
    {
        var headings = labels.AllHeadings();
        WorksheetPart? products = null, options = null;
        foreach (var sheet in file.Sheets)
        {
            if (file.Rows(sheet).FirstOrDefault() is not { } first)
                continue;
            var found = Columns(first, headings);
            if (products is null && Has(found, MenuWorkbookColumn.Category, MenuWorkbookColumn.Product, MenuWorkbookColumn.Price))
                products = sheet;
            else if (options is null && Has(found, MenuWorkbookColumn.Product, MenuWorkbookColumn.Group, MenuWorkbookColumn.Option))
                options = sheet;
        }

        if (products is null)
            return new MenuWorkbookResult(null, MenuWorkbookProblem.WrongLayout);

        var lists = new Lists();
        foreach (var row in DataRows(file, products, headings))
        {
            if (lists.Products.Count == MenuImportLimits.Products)
                return new MenuWorkbookResult(null, MenuWorkbookProblem.TooManyRows);
            lists.AddProduct(row);
        }

        if (lists.Products.Count == 0)
            return new MenuWorkbookResult(null, MenuWorkbookProblem.NoProducts);

        if (options is not null)
        {
            var count = 0;
            foreach (var row in DataRows(file, options, headings))
            {
                if (++count > MenuImportLimits.Options)
                    return new MenuWorkbookResult(null, MenuWorkbookProblem.TooManyRows);
                lists.AddOption(row);
            }
        }

        return new MenuWorkbookResult(lists.Build(readAt), null);
    }

    private static IEnumerable<Row> DataRows(MenuWorkbookFile file, WorksheetPart sheet, IReadOnlyDictionary<string, MenuWorkbookColumn> headings)
    {
        Dictionary<MenuWorkbookColumn, int>? columns = null;
        foreach (var row in file.Rows(sheet))
        {
            if (columns is null)
                columns = Columns(row, headings);
            else if (columns.Values.Any(row.Cells.ContainsKey))
                yield return new Row(row, columns);
        }
    }

    private static Dictionary<MenuWorkbookColumn, int> Columns(MenuSheetRow heading, IReadOnlyDictionary<string, MenuWorkbookColumn> headings)
    {
        var columns = new Dictionary<MenuWorkbookColumn, int>();
        foreach (var (place, cell) in heading.Cells.OrderBy(c => c.Key))
        {
            if (headings.TryGetValue(MenuImportNames.Key(cell.Text), out var column))
                columns.TryAdd(column, place);
        }

        return columns;
    }

    private static bool Has(Dictionary<MenuWorkbookColumn, int> columns, params MenuWorkbookColumn[] needed) => needed.All(columns.ContainsKey);

    private sealed record Row(MenuSheetRow Cells, IReadOnlyDictionary<MenuWorkbookColumn, int> Columns)
    {
        public int Number => Cells.Number;

        private MenuCell Cell(MenuWorkbookColumn column) =>
            Columns.TryGetValue(column, out var place) && Cells.Cells.TryGetValue(place, out var cell) ? cell : default;

        /// <summary>A name or a text. An Excel error is no text.</summary>
        public string Text(MenuWorkbookColumn column) => Cell(column) switch
        {
            { Kind: MenuCellKind.Error } => string.Empty,
            { Kind: MenuCellKind.Number } cell when Decimal(cell.Text) is { } number => number.ToString("0.###############", CultureInfo.CurrentCulture),
            { Kind: MenuCellKind.Date } cell => DateText(cell.Text),
            var cell => cell.Text?.Trim() ?? string.Empty
        };

        /// <summary>A name is one line, whatever Excel kept in the cell.</summary>
        public string Name(MenuWorkbookColumn column) =>
            string.Join(' ', Text(column).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        public MenuImportAmount Amount(MenuWorkbookColumn column)
        {
            var cell = Cell(column);
            if (cell.IsBlank)
                return new MenuImportAmount(null);

            // A number cell is read by the same rule as a typed amount: at most two decimals, never rounded.
            var text = cell.Kind switch
            {
                MenuCellKind.Number when Decimal(cell.Text) is { } number => number.ToString("0.###############", CultureInfo.InvariantCulture),
                MenuCellKind.Date => DateText(cell.Text),
                _ => cell.Text.Trim()
            };
            if (cell.Kind is MenuCellKind.Number or MenuCellKind.Text && OwnChannelAmount.TryParse(text, out var amount))
                return new MenuImportAmount(amount);

            var shown = cell.Kind == MenuCellKind.Number && Decimal(cell.Text) is { } unread ? unread.ToString("0.###############", CultureInfo.CurrentCulture) : text;
            return new MenuImportAmount(null, shown.Length > UnreadableText ? shown[..UnreadableText] : shown);
        }

        /// <summary>A number of choices: null when the cell holds something else, <paramref name="blank"/> when it holds nothing.</summary>
        public int? Count(MenuWorkbookColumn column, int blank)
        {
            var amount = Amount(column);
            if (amount.IsMissing)
                return blank;
            return amount.Value is { } value && value <= 1000m && decimal.Truncate(value) == value ? (int)value : null;
        }

        public bool IsBlank(MenuWorkbookColumn column) => Cell(column).IsBlank;

        /// <summary>
        /// The number Excel means. It stores 129.90 as 129.90000000000001 when it was calculated; the conversion to decimal keeps
        /// the 15 digits Excel works with.
        /// </summary>
        private static decimal? Decimal(string text) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && Math.Abs(number) < 1e15 ? (decimal)number : null;

        private static string DateText(string text)
        {
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var day) && day is >= 1 and < 2_958_466)
                return DateTime.FromOADate(day).ToString("d", CultureInfo.CurrentCulture);
            return text.Trim();
        }
    }

    /// <summary>The list as the rows build it: categories and groups in the order they appear.</summary>
    private sealed class Lists
    {
        private readonly List<MenuImportCategory> _categories = [];
        private readonly Dictionary<string, int> _categoryPlaces = new(StringComparer.Ordinal);
        private readonly HashSet<string> _productNames = new(StringComparer.Ordinal);
        private readonly List<GroupRows> _groups = [];
        private readonly Dictionary<(string Product, string Group), GroupRows> _groupPlaces = [];
        private readonly List<MenuImportUnmatchedRow> _unmatched = [];

        public List<MenuImportProduct> Products { get; } = [];

        public void AddProduct(Row row)
        {
            var category = row.Name(MenuWorkbookColumn.Category);
            var key = MenuImportNames.Key(category);
            if (!_categoryPlaces.TryGetValue(key, out var place))
            {
                _categoryPlaces[key] = place = _categories.Count;
                _categories.Add(new MenuImportCategory(category));
            }

            var name = row.Name(MenuWorkbookColumn.Product);
            _productNames.Add(MenuImportNames.Key(name));
            var description = row.Text(MenuWorkbookColumn.Description);
            Products.Add(new MenuImportProduct(
                place, name, description.Length == 0 ? null : description, row.Amount(MenuWorkbookColumn.Price), IsSoldOut: false, [], row.Number));
        }

        public void AddOption(Row row)
        {
            var product = row.Name(MenuWorkbookColumn.Product);
            var productKey = MenuImportNames.Key(product);
            if (productKey.Length == 0 || !_productNames.Contains(productKey))
            {
                _unmatched.Add(new MenuImportUnmatchedRow(row.Number, product.Length == 0 ? null : product));
                return;
            }

            var name = row.Name(MenuWorkbookColumn.Group);
            var key = (productKey, MenuImportNames.Key(name));
            if (!_groupPlaces.TryGetValue(key, out var group))
            {
                _groupPlaces[key] = group = new GroupRows(productKey, name, row.Number);
                _groups.Add(group);
            }

            group.Min.Read(row, MenuWorkbookColumn.Min, blank: 0);
            group.Max.Read(row, MenuWorkbookColumn.Max, blank: 1);
            var extra = row.Amount(MenuWorkbookColumn.ExtraPrice);
            // An empty extra price costs nothing, as in the product form and as the template says.
            group.Options.Add(new MenuImportOption(row.Name(MenuWorkbookColumn.Option), extra.IsMissing ? new MenuImportAmount(0m) : extra, row.Number));
        }

        public MenuImportList Build(DateTime readAt)
        {
            var groups = _groups
                .Select(g => MenuImportRules.LowerMaximum(new MenuImportGroup(g.Name, g.Min.Value(0), g.Max.Value(1), g.Options, g.Row)))
                .ToList();
            var byProduct = _groups.Select((group, place) => (group.Product, place)).ToLookup(x => x.Product, x => x.place, StringComparer.Ordinal);
            // The sheets are joined by the product's name, so products of the same name all get its options.
            var products = Products.Select(p => p with { Groups = byProduct[MenuImportNames.Key(p.Name)].ToList() }).ToList();
            return new MenuImportList(Guid.NewGuid(), MenuImportSource.Excel, readAt, _categories, products, groups, _unmatched);
        }
    }

    private sealed record GroupRows(string Product, string Name, int Row)
    {
        public Choice Min { get; } = new();
        public Choice Max { get; } = new();
        public List<MenuImportOption> Options { get; } = [];
    }

    /// <summary>
    /// How many choices the rows of a group give. One row is enough. Rows that differ, or a cell without a number, leave it
    /// open, so the restaurant writes it.
    /// </summary>
    private sealed class Choice
    {
        private bool _given;
        private bool _unclear;
        private int? _value;

        public void Read(Row row, MenuWorkbookColumn column, int blank)
        {
            if (row.IsBlank(column))
                return;
            var value = row.Count(column, blank);
            _unclear |= value is null || (_given && value != _value);
            (_given, _value) = (true, value);
        }

        public int? Value(int blank) => _unclear ? null : _given ? _value : blank;
    }
}
