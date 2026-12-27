namespace Wasla.Domain.Enums;

public enum PaymentMethod
{
    Unknown = 0,
    Cash = 1,
    CreditCard = 2,
    OnlinePayment = 3,

    /// <summary>
    /// A meal card or its code, used at the door (WAS-354); <see cref="MealCardBrand"/> and <see cref="MealCardForm"/> beside
    /// it say whose and how. One paid online is <see cref="OnlinePayment"/>.
    /// </summary>
    MealCard = 4
}
