using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>
/// The cash a customer said they will hand over, and the change to bring for it (WAS-410). The change is never stored: it is
/// worked out from the order's total each time, so it follows when the total changes.
/// </summary>
public sealed record CashHandover(decimal Given, decimal Change)
{
    /// <summary>
    /// Null when there is nothing to say: no amount was named, the order is not cash still to be collected, its total is not
    /// known, or the total became more than the amount, which then says nothing about what the customer will hand over.
    /// </summary>
    /// <param name="total">Null when the order's total is not known.</param>
    public static CashHandover? For(PaymentMethod method, PaymentStatus status, decimal? given, decimal? total) =>
        method == PaymentMethod.Cash && OrderPaymentWordings.IsToCollect(method, status) && given is { } cash && total is { } due && cash >= due
            ? new CashHandover(cash, cash - due)
            : null;
}
