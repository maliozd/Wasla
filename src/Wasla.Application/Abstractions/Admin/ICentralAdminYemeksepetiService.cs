using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Admin;

/// <summary>
/// The Wasla operator's side of connecting restaurants to Yemeksepeti (WAS-328), in Central Admin: what to send to
/// Yemeksepeti for each restaurant (its code, country, Remote ID and flow), the steps the operator records, and the orders
/// that arrived with a Remote ID no restaurant holds. An operator connects a new restaurant without editing server
/// settings or restarting a service. Nothing here holds or shows a plugin credential.
/// </summary>
public interface ICentralAdminYemeksepetiService
{
    /// <summary>Every setup that is not retired, the ones that wait for an operator first.</summary>
    Task<IReadOnlyList<AdminYemeksepetiSetupRow>> ListAsync(CancellationToken ct);

    /// <summary>One setup, retired or not; null when there is none with this id.</summary>
    Task<AdminYemeksepetiSetupRow?> GetAsync(Guid setupId, CancellationToken ct);

    /// <summary>Records that the details were sent (again) to Yemeksepeti; the mapping is then awaited again.</summary>
    Task<AdminYemeksepetiActionResult> MarkSentAsync(Guid setupId, CancellationToken ct);

    /// <summary>Records that Yemeksepeti mapped the restaurant; the first order is then awaited.</summary>
    Task<AdminYemeksepetiActionResult> MarkMappedAsync(Guid setupId, CancellationToken ct);

    /// <summary>
    /// Reports the problem of the current step: before mapping, that Yemeksepeti found no restaurant for the link or code;
    /// after mapping, that the first order came with a Remote ID Wasla does not know.
    /// </summary>
    Task<AdminYemeksepetiActionResult> ReportProblemAsync(Guid setupId, CancellationToken ct);

    /// <summary>The latest orders that arrived with a Remote ID no setup holds, newest first, at most <paramref name="max"/>.</summary>
    Task<IReadOnlyList<AdminYemeksepetiUnroutedOrderRow>> ListUnroutedOrdersAsync(int max, CancellationToken ct);
}

/// <summary>A restaurant's setup as the operator sees it. The flow is always Direct.</summary>
public sealed record AdminYemeksepetiSetupRow(
    Guid Id,
    Guid TenantId,
    string TenantName,
    string TenantSlug,
    string RemoteId,
    string VendorCode,
    string CountryCode,
    string RestaurantReference,
    YemeksepetiLinkStatus Status,
    YemeksepetiLinkProblem? Problem,
    DateTime RequestedAtUtc,
    DateTime? SentAtUtc,
    DateTime? MappedAtUtc,
    DateTime? FirstOrderAtUtc,
    DateTime? ProblemAtUtc,
    DateTime? RetiredAtUtc)
{
    /// <summary>The integration flow the operator names to Yemeksepeti.</summary>
    public const string Flow = "Direct";
}

/// <summary>
/// An order for an unknown Remote ID: identifiers only. <paramref name="PossibleTenantName"/> names a restaurant whose
/// setup has the same Yemeksepeti code, a hint for the operator and never a route.
/// </summary>
public sealed record AdminYemeksepetiUnroutedOrderRow(
    string RemoteId,
    string ExternalOrderId,
    string? OrderCode,
    string? VendorCode,
    bool IsTest,
    DateTime FirstReceivedAtUtc,
    DateTime LastReceivedAtUtc,
    int Attempts,
    string? PossibleTenantName);

public enum AdminYemeksepetiActionResult
{
    Done = 0,
    NotFound = 1,

    /// <summary>The setup is no longer in a state this action applies to (for example another operator acted first).</summary>
    NotAllowed = 2
}
