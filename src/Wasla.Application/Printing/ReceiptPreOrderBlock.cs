using System.Globalization;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;
using Wasla.Application.Time;

namespace Wasla.Application.Printing;

/// <summary>
/// The block near the top of the text receipt that marks a pre-order. Such a receipt prints when the order is accepted,
/// which may be hours or a day before its time, so the block has to keep the kitchen from starting early. It is as loud as
/// plain text allows: its name in a dark band, and the time (with the date before it when that is not today) in figures
/// five lines high, drawn with '#'. It holds no printer command, because not every printer understands the ones for large type.
/// Print Bridge prints it and the receipt settings' preview shows it.
/// </summary>
public static class ReceiptPreOrderBlock
{
    /// <summary>The width of the receipt's layout in characters; the figures need all of it.</summary>
    public const int ReceiptWidth = 32;

    private const int FigureHeight = 5;

    private static readonly IReadOnlyDictionary<char, string[]> Figures = new Dictionary<char, string[]>
    {
        ['0'] = ["######", "##  ##", "##  ##", "##  ##", "######"],
        ['1'] = ["  ##  ", " ###  ", "  ##  ", "  ##  ", "######"],
        ['2'] = ["######", "    ##", "######", "##    ", "######"],
        ['3'] = ["######", "    ##", "######", "    ##", "######"],
        ['4'] = ["##  ##", "##  ##", "######", "    ##", "    ##"],
        ['5'] = ["######", "##    ", "######", "    ##", "######"],
        ['6'] = ["######", "##    ", "######", "##  ##", "######"],
        ['7'] = ["######", "    ##", "   ## ", "  ##  ", "  ##  "],
        ['8'] = ["######", "##  ##", "######", "##  ##", "######"],
        ['9'] = ["######", "##  ##", "######", "    ##", "######"],
        [':'] = ["  ", "##", "  ", "##", "  "],
        ['.'] = ["  ", "  ", "  ", "  ", "##"]
    };

    /// <summary>
    /// The block's lines, none wider than <see cref="ReceiptWidth"/>. The time and the day are Turkey time, whatever the
    /// clock zone of the PC, and in every language a 24-hour time and the day before the month.
    /// </summary>
    /// <param name="requestedAt">The time the order is wanted for; null when the platform stated none.</param>
    /// <param name="kind">What happens at that time; null when it is not known.</param>
    /// <param name="now">When the receipt is printed: decides whether the time is today's.</param>
    public static IReadOnlyList<string> Lines(
        string? language, DateTimeOffset? requestedAt, OrderRequestedTimeKind? kind, DateTimeOffset now)
    {
        string L(string key) => ReceiptLabelLocalizer.GetLabel(ReceiptLanguageCodes.Normalize(language), key);
        string Centered(string line) => (new string(' ', Math.Max(0, (ReceiptWidth - line.Length) / 2)) + line).TrimEnd();

        var frame = new string('#', ReceiptWidth);
        var lines = new List<string>(Band(L(ReceiptLabelLocalizer.PreOrder)));

        if (requestedAt is { } at)
        {
            var turkey = TimeZoneHelper.ResolveTurkeyTimeZone();
            var local = TimeZoneInfo.ConvertTime(at, turkey);
            var isToday = local.Date == TimeZoneInfo.ConvertTime(now, turkey).Date;
            var time = local.ToString("HH:mm", CultureInfo.InvariantCulture);

            lines.Add(string.Empty);
            if (!isToday)
            {
                lines.AddRange(InFigures(local.ToString("dd.MM", CultureInfo.InvariantCulture)).Select(Centered));
                lines.Add(string.Empty);
            }

            lines.AddRange(InFigures(time).Select(Centered));
            lines.Add(string.Empty);

            // The day in words beside the figures, so that 05.01 cannot be read as the first of May.
            if (!isToday)
                lines.Add(Centered(DayInWords(language, local.DateTime)));
            lines.Add(Centered(kind is { } known ? $"{L(KindLabel(known))}: {time}" : time));
            lines.Add(frame);
        }

        return lines;
    }

    /// <summary>A name in a dark band, <see cref="ReceiptWidth"/> characters wide; also for a changed order (WAS-375).</summary>
    public static IReadOnlyList<string> Band(string text)
    {
        var frame = new string('#', ReceiptWidth);
        var name = $"  {text}  ";
        return [frame, name.PadLeft((ReceiptWidth + name.Length) / 2, '#').PadRight(ReceiptWidth, '#'), frame];
    }

    /// <summary>A pre-order's day in the receipt's language, without the year.</summary>
    public static string DayInWords(string? language, DateTime day) => day.ToString(
        ReceiptLanguageCodes.Normalize(language) == ReceiptLanguageCodes.Turkish ? "d MMMM dddd" : "dddd d MMMM",
        ReceiptLabelLocalizer.GetCulture(language));

    /// <summary>The label of what happens at the time.</summary>
    public static string KindLabel(OrderRequestedTimeKind kind) => kind switch
    {
        OrderRequestedTimeKind.CourierPickup => ReceiptLabelLocalizer.RequestedCourierPickup,
        OrderRequestedTimeKind.CustomerPickup => ReceiptLabelLocalizer.RequestedCustomerPickup,
        _ => ReceiptLabelLocalizer.RequestedDelivery
    };

    /// <summary>
    /// Two digits, a separator and two digits, <see cref="ReceiptWidth"/> characters wide. All rows are equally wide until they are centred, so the
    /// parts of a figure stay above each other.
    /// </summary>
    private static IEnumerable<string> InFigures(string text) =>
        Enumerable.Range(0, FigureHeight).Select(row =>
        {
            string Part(int index) => Figures[text[index]][row];
            return $"{Part(0)}  {Part(1)} {Part(2)} {Part(3)}  {Part(4)}";
        });
}
