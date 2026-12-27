namespace Wasla.Domain.Enums;

/// <summary>
/// How a meal card is used at the door (WAS-354), stored on <c>Order.MealCardForm</c>: it decides whether the courier
/// needs the brand's terminal. Null for an online payment and when the platform did not say. Numbers are stored and never reused.
/// </summary>
public enum MealCardForm
{
    /// <summary>The card itself, on a terminal.</summary>
    Card = 1,

    /// <summary>A code the customer gives.</summary>
    Code = 2,

    /// <summary>The brand's mobile application.</summary>
    Mobile = 3
}
