namespace Wasla.Domain.Enums;

/// <summary>What the customer gets when a refund request is accepted (WAS-379).</summary>
public enum OrderRefundSettlement
{
    Unknown = 0,
    Money = 1,

    /// <summary>The product is sent again and no money goes back.</summary>
    ProductSentAgain = 2
}
