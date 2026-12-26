using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.Central;

/// <summary>
/// One restaurant's Yemeksepeti setup (WAS-328): what the restaurant gave (its Yemeksepeti link or code), the Remote ID
/// Wasla generated for it, and where the setup stands. The Yemeksepeti Direct receiver finds the tenant of an order by
/// the Remote ID here; the tenant's Yemeksepeti connection must carry the same Remote ID as its store id.
/// <para>
/// A Remote ID belongs to one tenant for good: it is unique across every row, retired ones included, so it is never
/// given to another restaurant. A tenant has at most one link that is not retired. Removing the restaurant's Yemeksepeti
/// connection retires its link; connecting again starts a new link with a new Remote ID. No plugin credential is stored
/// here or anywhere else per restaurant: they are Wasla's, in the server's secrets.
/// </para>
/// </summary>
public class YemeksepetiRestaurantLink
{
    public const int RemoteIdMaxLength = 64;
    public const int RestaurantReferenceMaxLength = 300;
    public const int VendorCodeMaxLength = 32;
    public const int CountryCodeLength = 2;

    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    /// <summary>The vendor id Wasla gives Delivery Hero for this restaurant, e.g. <c>wasla-ornek-lokanta</c>. Unique.</summary>
    public string RemoteId { get; set; } = string.Empty;

    /// <summary>The restaurant's Yemeksepeti link or code as it gave it (trimmed). Shown back to the restaurant.</summary>
    public string RestaurantReference { get; set; } = string.Empty;

    /// <summary>The Yemeksepeti restaurant code read from the link or code, which the operator sends to Yemeksepeti.</summary>
    public string VendorCode { get; set; } = string.Empty;

    /// <summary>ISO 3166-1 alpha-2 country of the restaurant on Yemeksepeti: <c>TR</c>.</summary>
    public string CountryCode { get; set; } = "TR";

    public YemeksepetiLinkStatus Status { get; set; }

    /// <summary>Set only while <see cref="Status"/> is <see cref="YemeksepetiLinkStatus.Problem"/>.</summary>
    public YemeksepetiLinkProblem? Problem { get; set; }

    /// <summary>When the restaurant asked, or last corrected its link or code.</summary>
    public DateTime RequestedAtUtc { get; set; }

    /// <summary>When an operator last recorded that the details were sent to Yemeksepeti.</summary>
    public DateTime? SentAtUtc { get; set; }

    /// <summary>When an operator marked the restaurant mapped.</summary>
    public DateTime? MappedAtUtc { get; set; }

    /// <summary>When Wasla stored the first order for this Remote ID, which completed the connection. Set once.</summary>
    public DateTime? FirstOrderAtUtc { get; set; }

    /// <summary>When an operator reported the current <see cref="Problem"/>.</summary>
    public DateTime? ProblemAtUtc { get; set; }

    /// <summary>
    /// When Wasla last failed to take an order for this Remote ID (WAS-344), or null while the latest one was taken. The
    /// next order Wasla takes clears it. Only a time: the reason is in the Api's log.
    /// </summary>
    public DateTime? LastOrderFailureAtUtc { get; set; }

    /// <summary>When the restaurant's Yemeksepeti connection was removed. A retired link routes no order.</summary>
    public DateTime? RetiredAtUtc { get; set; }

    public DateTime UpdatedAtUtc { get; set; }
}
