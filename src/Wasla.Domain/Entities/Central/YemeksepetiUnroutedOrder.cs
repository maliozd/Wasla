namespace Wasla.Domain.Entities.Central;

/// <summary>
/// An order the Delivery Hero middleware sent for a Remote ID that no Yemeksepeti setup in Wasla holds (WAS-328). It belongs
/// to no known restaurant, so Wasla stores no part of it in a tenant database and refuses it; operators see it here in
/// one general list. Only identifiers are kept: never the customer, the address, the items or the body. A repeated
/// delivery of the same order (the middleware retries) counts on the same row.
/// </summary>
public class YemeksepetiUnroutedOrder
{
    public const int RemoteIdMaxLength = 128;
    public const int ExternalOrderIdMaxLength = 128;
    public const int OrderCodeMaxLength = 64;
    public const int VendorCodeMaxLength = 32;

    public Guid Id { get; set; }

    /// <summary>The Remote ID in the request path, at most <see cref="RemoteIdMaxLength"/> characters.</summary>
    public string RemoteId { get; set; } = string.Empty;

    /// <summary>The middleware's order id (<c>token</c>); empty when the body named none.</summary>
    public string ExternalOrderId { get; set; } = string.Empty;

    /// <summary>The order code the restaurant and the customer see (<c>code</c> or <c>shortCode</c>), when present.</summary>
    public string? OrderCode { get; set; }

    /// <summary>The Yemeksepeti restaurant code the order names (<c>platformRestaurant.id</c>), when present.</summary>
    public string? VendorCode { get; set; }

    /// <summary>Whether the middleware marked the order as a test order.</summary>
    public bool IsTest { get; set; }

    public DateTime FirstReceivedAtUtc { get; set; }

    public DateTime LastReceivedAtUtc { get; set; }

    /// <summary>How many times the middleware delivered this order.</summary>
    public int Attempts { get; set; }
}
