using System.Globalization;
using System.Text.RegularExpressions;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;
using Wasla.Application.Printing;
using Wasla.Application.Time;

namespace Wasla.PrintBridge.Printing.Imaging;

/// <summary>The two receipt papers, by the dots their printers print on a line (203 dpi, 8 dots to a millimetre).</summary>
public enum ReceiptPaper
{
    Mm80 = 576,
    Mm58 = 384
}

/// <summary>
/// Draws the receipt as a picture (WAS-332), in the layout the owner approved on 2026-12-31. It prints everything
/// <see cref="ReceiptFormatter"/> prints and follows the same template settings; besides that it says who takes the order to
/// the customer and carries the Wasla logo (WAS-80). All measures are printer dots, the same on both papers unless said.
/// Times are Turkey time, whatever the clock zone of the PC.
/// </summary>
public sealed partial class ReceiptImageRenderer
{
    private static readonly TextStyle Normal = new(31, 44);
    private static readonly TextStyle Strong = new(31, 44, Bold: true);
    private static readonly TextStyle Number = new(46, 56, Bold: true);
    private static readonly TextStyle NumberLabel = new(31, 56);
    private static readonly TextStyle Time = new(36, 44, Bold: true);
    private static readonly TextStyle Heading = new(36, 46, Bold: true);
    private static readonly TextStyle Day = new(46, 56, Bold: true);
    private static readonly TextStyle LargeTime = new(84, 92, Bold: true);
    private static readonly TextStyle Important = new(34, 46, Bold: true);
    private static readonly TextStyle Amount = new(31, 46);
    private static readonly TextStyle Total = new(38, 48, Bold: true);

    private const string Minus = "\u2212";
    private const int MaxCenteredWidth = 448;
    private const int FramePadding = 23;
    private const int OptionTextIndent = 27;
    private const int AddressIndent = 32;

    private readonly TimeProvider _time;

    /// <param name="timeProvider">Whose current time decides whether a pre-order's time is today's; the system's when null.</param>
    public ReceiptImageRenderer(TimeProvider? timeProvider = null) => _time = timeProvider ?? TimeProvider.System;

    /// <summary>Null for a payload that is not a receipt's: the text receipt says so then.</summary>
    public ReceiptImage? Render(string payloadJson, ReceiptPaper paper) =>
        ReceiptPayload.Read(payloadJson) is { } payload ? new Receipt(payload, paper, _time.GetUtcNow()).Draw() : null;

    /// <summary>The test print: the logo and the test text, across the whole width so a wrong paper choice shows.</summary>
    public static ReceiptImage RenderTestPrint(string text, ReceiptPaper paper)
    {
        var page = new ReceiptPage((int)paper, rightToLeft: false);
        page.Space(44);
        page.Logo();
        page.Gap(24);
        page.Frame(border: 3, paddingTop: 18, paddingBottom: 20, () =>
        {
            foreach (var line in ReceiptPayload.PrintableLines(text))
                page.Centered(page.Width - 2 * FramePadding, new TextPiece(line, Normal));
        });
        page.Space(56);
        return page.ToImage();
    }

    [GeneratedRegex(@"\u200D[\uD83C-\uD83E][\uDC00-\uDFFF]|\uD83C[\uDFFB-\uDFFF]|[\u00AD\u200B-\u200F\u202A-\u202E\u2060-\u2069\uFE0E\uFE0F\uFEFF]")]
    private static partial Regex Unseen();

    private sealed class Receipt(ReceiptPayload payload, ReceiptPaper paper, DateTimeOffset now)
    {
        private readonly string _language = payload.ResolveLanguage();
        private readonly ReceiptPage _page = new((int)paper, payload.ResolveLanguage() == ReceiptLanguageCodes.Arabic);
        private bool _separate;

        private bool IsNarrow => paper == ReceiptPaper.Mm58;

        public ReceiptImage Draw()
        {
            _page.Space(44);
            _separate = Head();
            Block(Order);
            Block(OrderNote);
            Block(Products);
            Block(TakenOut);
            Block(Amounts);
            Block(Customer);
            Block(Footer);
            _page.Space(56);
            return _page.ToImage();
        }

        /// <summary>Sets a block with a dashed line above it, unless it has nothing to say or nothing stands before it.</summary>
        private void Block(Func<Action?> content)
        {
            if (content() is not { } set)
                return;

            if (_separate)
            {
                _page.Gap(26);
                _page.Dashes();
                _page.Gap(24);
            }

            set();
            _separate = true;
        }

        /// <summary>Logo, name and the frame that marks a changed order or a pre-order. True when a dashed line follows.</summary>
        private bool Head()
        {
            var logo = payload.Shows(t => t.ShowWaslaLogo);
            if (logo)
            {
                _page.Logo();
                _page.Gap(12);
            }

            var name = payload.ResolveHeader();
            if (name is not null)
                _page.Centered(MaxCenteredWidth, new TextPiece(Clean(name), Strong));

            if (payload.Changed is null && payload.PreOrder is null)
                return logo || name is not null;

            _page.Gap(24);
            _page.Frame(border: 3, paddingTop: 18, paddingBottom: 20, () =>
            {
                if (payload.Changed is { } changed)
                {
                    Framed(new TextPiece(L(ReceiptLabelLocalizer.ChangedOrder), Heading, PieceDirection.Receipt));
                    if (changed.ChangedAtUtc is { } changedAt)
                        Framed([Label(L(ReceiptLabelLocalizer.ChangedAt)), .. TimeOf(InTurkey(changedAt), Strong, withDate: InTurkey(changedAt).Date != InTurkey(payload.ReceivedAtUtc).Date)]);
                }

                if (payload.Changed is not null && payload.PreOrder is not null)
                {
                    _page.Gap(16);
                    _page.Dashes(FramePadding);
                    _page.Gap(14);
                }

                if (payload.PreOrder is { } preOrder)
                    PreOrder(preOrder);
            });
            _page.Gap(24);
            return false;
        }

        private void PreOrder(PreOrderPayload preOrder)
        {
            Framed(new TextPiece(L(ReceiptLabelLocalizer.PreOrder), Heading, PieceDirection.Receipt));
            if (preOrder.RequestedAtUtc is not { } requestedAt)
                return;

            var at = TimeZoneInfo.ConvertTime(requestedAt, TimeZoneHelper.ResolveTurkeyTimeZone());
            if (at.Date != TimeZoneInfo.ConvertTime(now, TimeZoneHelper.ResolveTurkeyTimeZone()).Date)
                Framed(new TextPiece(ReceiptPreOrderBlock.DayInWords(_language, at.DateTime), Day, PieceDirection.Receipt));
            Framed(new TextPiece(at.ToString("HH:mm", CultureInfo.InvariantCulture), LargeTime, PieceDirection.LeftToRight));
            if (preOrder.KnownKind() is { } kind)
                Framed(new TextPiece(L(ReceiptPreOrderBlock.KindLabel(kind)), Normal, PieceDirection.Receipt));
        }

        private void Framed(params TextPiece[] pieces) => _page.Centered(_page.Width - 2 * FramePadding, pieces);

        private Action? Order()
        {
            var codes = OrderCodeDisplay.For(payload.WaslaOrderNumber, OneLine(payload.ExternalOrderCode) is { Length: > 0 } code ? code : OneLine(payload.ExternalOrderId), OneLine(payload.ShortOrderCode));
            TextPiece[] number = payload.WaslaOrderNumber is not null
                ? [new TextPiece(L(ReceiptLabelLocalizer.Order), NumberLabel, PieceDirection.Receipt), LeftToRight(" " + codes.Main, Number)]
                : codes.Main.Length > 0 ? [LeftToRight(codes.Main, Number)] : [];

            var received = payload.Shows(t => t.ShowReceivedTime) && payload.ReceivedAtUtc != default ? InTurkey(payload.ReceivedAtUtc) : (DateTime?)null;
            // Smaller and named on a pre-order, so it is not taken for the time the order is wanted for.
            TextPiece[] time = received is not { } at
                ? []
                : payload.PreOrder is null
                    ? TimeOf(at, Time)
                    : [new TextPiece(L(ReceiptLabelLocalizer.Received) + " ", Normal, PieceDirection.Receipt), .. TimeOf(at, Normal)];

            var platform = payload.Shows(t => t.ShowPlatformName) ? payload.ResolvePlatformName() : null;
            TextPiece[] name = platform is null ? [] : [new TextPiece(Clean(platform), Normal)];
            TextPiece[] date = received is { } day ? [LeftToRight(DateOf(day), Normal)] : [];

            var platformCodes = string.Join(" / ", codes.PlatformCodes);
            if (number.Length + time.Length + name.Length + date.Length + platformCodes.Length == 0)
                return null;

            return () =>
            {
                _page.Row(number, time);
                _page.Row(name, date);
                if (platformCodes.Length == 0)
                    return;
                if (platform is null)
                    _page.Text(0, 0, Label(L(ReceiptLabelLocalizer.PlatformCodes)), LeftToRight(platformCodes, Strong));
                else
                    _page.Text(0, 0, LeftToRight(platformCodes, Strong));
            };
        }

        private Action? OrderNote()
        {
            var note = Clean(payload.CustomerNote);
            return payload.Shows(t => t.ShowProductNotes) && note.Length > 0
                ? () =>
                {
                    _page.Text(0, 0, new TextPiece(L(ReceiptLabelLocalizer.OrderNote) + ":", Normal, PieceDirection.Receipt));
                    foreach (var line in note.Split('\n'))
                        _page.Text(0, 0, new TextPiece(line, Important));
                }
                : null;
        }

        private Action? Products()
        {
            if (payload.Items is not { Count: > 0 } items)
                return null;

            // The quantities' column fits the longest of them, so every name starts at the same place.
            var digits = items.Max(i => QuantityOf(i).Length - 1);
            var quantityWidth = (IsNarrow ? 48 : 50) + 22 * (digits - 1);
            var indent = quantityWidth + 8;
            return () =>
            {
                foreach (var item in items)
                {
                    _page.Product(
                        LeftToRight(QuantityOf(item), Heading),
                        quantityWidth,
                        new TextPiece(Clean(item.ProductName), Heading),
                        item.LineTotal > 0 ? Money(item.LineTotal, Amount) : null,
                        IsNarrow ? 16 : 24);

                    if (payload.Shows(t => t.ShowProductOptions))
                    {
                        foreach (var option in item.Options ?? [])
                        {
                            var isRemoved = OrderItemOptionText.IsRemoved(option.Name);
                            var style = isRemoved ? Strong : Normal;
                            var price = option.Price > 0 ? $" ({option.Price.ToString("0.00", CultureInfo.InvariantCulture)})" : string.Empty;
                            _page.Hanging(
                                indent,
                                indent + OptionTextIndent,
                                new TextPiece(isRemoved ? Minus : "+", style, PieceDirection.Receipt),
                                new TextPiece(Clean(option.Name) + price, style));
                        }
                    }

                    if (payload.Shows(t => t.ShowProductNotes) && Clean(item.Notes) is { Length: > 0 } note)
                        _page.Text(indent, 0, new TextPiece(L(ReceiptLabelLocalizer.Note) + ": ", Strong, PieceDirection.Receipt), new TextPiece(note, Strong));

                    _page.Gap(22);
                }
            };
        }

        private Action? TakenOut() => payload.Changed?.RemovedItems is { Count: > 0 } removed
            ? () =>
            {
                _page.Text(0, 0, new TextPiece(L(ReceiptLabelLocalizer.TakenOut), Strong, PieceDirection.Receipt));
                foreach (var item in removed)
                {
                    _page.Hanging(
                        0,
                        OptionTextIndent,
                        new TextPiece(Minus, Strong, PieceDirection.Receipt),
                        LeftToRight(QuantityOf(item) + " ", Strong),
                        new TextPiece(Clean(item.ProductName), Strong));
                }
            }
            : null;

        /// <summary>The rows and their order are <see cref="ReceiptFormatter"/>'s: those above the total add up to it.</summary>
        private Action? Amounts()
        {
            var rows = new List<Action>();
            void Row(string label, decimal amount) =>
                rows.Add(() => _page.Row([new TextPiece(WithoutBreakInBrackets(L(label)), Normal, PieceDirection.Receipt)], [Money(amount, Normal)], wrapFirst: true));

            if (payload.Shows(t => t.ShowSubtotal) && payload.Subtotal is > 0)
                Row(ReceiptLabelLocalizer.Subtotal, payload.Subtotal.Value);
            if (payload.Shows(t => t.ShowDeliveryFee) && payload.DeliveryFee is > 0)
                Row(ReceiptLabelLocalizer.Delivery, payload.DeliveryFee.Value);
            if (payload.Shows(t => t.ShowDiscount) && payload.DiscountAmount is > 0)
                Row(ReceiptLabelLocalizer.Discount, -payload.DiscountAmount.Value);
            if (payload.Shows(t => t.ShowSubtotal) && payload.VatAmount is > 0)
                Row(ReceiptLabelLocalizer.Vat, payload.VatAmount.Value);
            if (payload.TotalAmount > 0)
            {
                rows.Add(() =>
                {
                    _page.Gap(8);
                    _page.Row([new TextPiece(L(ReceiptLabelLocalizer.Total), Total, PieceDirection.Receipt)], [Money(payload.TotalAmount, Total)], wrapFirst: true);
                });
            }

            if (payload.Shows(t => t.ShowDeliveryFee) && payload.DeliveryFeeOutsideTotal is > 0)
                Row(ReceiptLabelLocalizer.DeliveryOutsideTotal, payload.DeliveryFeeOutsideTotal.Value);
            if (payload.Shows(t => t.ShowPaymentMethod) && Clean(payload.PaymentMethod) is { Length: > 0 } payment)
                rows.Add(() => _page.Row([new TextPiece(L(ReceiptLabelLocalizer.Payment), Normal, PieceDirection.Receipt)], [new TextPiece(payment, Strong)]));

            return rows.Count == 0 ? null : () => rows.ForEach(row => row());
        }

        private Action? Customer()
        {
            var groups = new List<Action>();
            var delivery = Delivery();
            var showAddress = payload.Shows(t => t.ShowDeliveryAddress);
            var address = showAddress ? Clean(payload.DeliveryAddressWithoutDirections ?? payload.DeliveryAddress) : string.Empty;
            var directions = showAddress ? OneLine(payload.DeliveryAddressDirections) : string.Empty;
            var doorCode = showAddress ? OneLine(payload.CustomerDoorCode) : string.Empty;
            if (address.Length + directions.Length + doorCode.Length > 0)
            {
                groups.Add(() =>
                {
                    if (address.Length > 0)
                        _page.Text(0, 0, new TextPiece(address, Important));
                    if (directions.Length > 0)
                        _page.Text(AddressIndent, 0, new TextPiece(directions, Normal));
                    if (doorCode.Length > 0)
                        _page.Text(AddressIndent, 0, Label(L(ReceiptLabelLocalizer.DoorCode)), new TextPiece(doorCode, Strong));
                });
            }

            var name = payload.Shows(t => t.ShowCustomerName) ? OneLine(payload.CustomerName) : string.Empty;
            var phone = payload.Shows(t => t.ShowCustomerPhone) ? OneLine(payload.CustomerPhone) : string.Empty;
            var callCode = payload.Shows(t => t.ShowCustomerPhone) ? OneLine(payload.CustomerCallCode) : string.Empty;
            if (callCode.Length > 0)
            {
                groups.Add(() =>
                {
                    _page.Text(0, 0, new TextPiece(name, Normal));
                    // The number to call and the code to enter after it, one under the other.
                    var call = new TextPiece(L(ReceiptLabelLocalizer.Call) + ":", Normal, PieceDirection.Receipt);
                    var code = new TextPiece(L(ReceiptLabelLocalizer.CallCode) + ":", Normal, PieceDirection.Receipt);
                    var column = (int)MathF.Ceiling(Math.Max(phone.Length > 0 ? _page.WidthOf(call) : 0, _page.WidthOf(code))) + 10;
                    if (phone.Length > 0)
                        _page.Hanging(0, column, call, LeftToRight(phone, Strong));
                    _page.Hanging(0, column, code, LeftToRight(callCode, Strong));
                });
            }
            else if (name.Length + phone.Length > 0)
            {
                groups.Add(() =>
                {
                    if (name.Length > 0)
                        _page.Row([new TextPiece(name, Normal)], [LeftToRight(phone, Normal)]);
                    else
                        _page.Text(0, 0, LeftToRight(phone, Normal));
                });
            }

            if (delivery is null && groups.Count == 0)
                return null;

            return () =>
            {
                delivery?.Invoke();
                for (var i = 0; i < groups.Count; i++)
                {
                    if (i > 0 || delivery is not null)
                        _page.Gap(12);
                    groups[i]();
                }
            };
        }

        /// <summary>Who takes the order, when that is not the restaurant's own courier. No setting hides it.</summary>
        private Action? Delivery() => payload.FulfillmentMode switch
        {
            nameof(Wasla.Domain.Enums.OrderFulfillmentMode.PlatformCourier) when payload.ResolvePlatformName() is { } platform =>
                () => _page.Text(0, 0, Label(L(ReceiptLabelLocalizer.Courier)), new TextPiece(Clean(platform), Strong)),
            nameof(Wasla.Domain.Enums.OrderFulfillmentMode.CustomerPickup) =>
                () => _page.Text(0, 0, new TextPiece(L(ReceiptLabelLocalizer.Pickup), Heading, PieceDirection.Receipt)),
            _ => null
        };

        private Action? Footer()
        {
            var footer = Clean(payload.ResolveFooter());
            return payload.Shows(t => t.ShowFooterMessage) && footer.Length > 0
                ? () =>
                {
                    foreach (var line in footer.Split('\n'))
                        _page.Centered(MaxCenteredWidth, new TextPiece(line, Normal));
                }
                : null;
        }

        private string L(string key) => ReceiptLabelLocalizer.GetLabel(_language, key);

        /// <summary>"Teslimat (toplam dışı)" wraps before the bracket, not inside it.</summary>
        private static string WithoutBreakInBrackets(string label) =>
            label.IndexOf('(') is var bracket and >= 0 ? label[..bracket] + label[bracket..].Replace(' ', '\u00A0') : label;

        private static TextPiece Label(string label) => new(label + ": ", Normal, PieceDirection.Receipt);

        private static TextPiece LeftToRight(string text, TextStyle style) => new(text, style, PieceDirection.LeftToRight);

        private static TextPiece Money(decimal amount, TextStyle style) =>
            LeftToRight((amount < 0 ? Minus : string.Empty) + Math.Abs(amount).ToString("0.00", CultureInfo.InvariantCulture), style);

        private static string QuantityOf(ReceiptItem item) =>
            (item.Quantity > 0 ? item.Quantity : 1).ToString(CultureInfo.InvariantCulture) + "x";

        /// <summary>The server sends UTC; a time without a zone is one too.</summary>
        private static DateTime InTurkey(DateTime at) => TimeZoneInfo.ConvertTimeFromUtc(
            at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : DateTime.SpecifyKind(at, DateTimeKind.Utc),
            TimeZoneHelper.ResolveTurkeyTimeZone());

        /// <summary>Written out for each language, so a receipt does not change with the PC's language data.</summary>
        private TextPiece[] TimeOf(DateTime at, TextStyle style, bool withDate = false)
        {
            var date = withDate ? DateOf(at) + " " : string.Empty;
            return _language switch
            {
                // The figures by themselves: beside Arabic letters they would come from the Arabic font, a little smaller.
                ReceiptLanguageCodes.Arabic =>
                [
                    LeftToRight(date + at.ToString("hh:mm", CultureInfo.InvariantCulture), style),
                    new TextPiece(at.Hour < 12 ? " ص" : " م", style)
                ],
                ReceiptLanguageCodes.English => [LeftToRight(date + at.ToString("h:mm tt", CultureInfo.InvariantCulture), style)],
                _ => [LeftToRight(date + at.ToString("HH:mm", CultureInfo.InvariantCulture), style)]
            };
        }

        private string DateOf(DateTime at) => at.ToString(
            _language switch
            {
                ReceiptLanguageCodes.Arabic => "dd/MM/yyyy",
                ReceiptLanguageCodes.English => "M/d/yyyy",
                _ => "dd.MM.yyyy"
            },
            CultureInfo.InvariantCulture);

        /// <summary>The printable lines of a text, or an empty text.</summary>
        private static string Clean(string? text) => string.Join('\n', ReceiptPayload.PrintableLines(WithoutUnseen(text)));

        private static string OneLine(string? text) => string.Join(' ', ReceiptPayload.PrintableLines(WithoutUnseen(text)));

        /// <summary>
        /// Without the characters nobody sees, which would each be printed as a box: direction marks copied along with a phone
        /// number, soft hyphens, and what only changes an emoji (a joined second one, a skin colour, a style).
        /// </summary>
        private static string? WithoutUnseen(string? text) => text is null ? null : Unseen().Replace(text, string.Empty);
    }
}
