using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.PlatformConnections;

/// <summary>
/// The restaurant's side of a store change (WAS-347): once a connection's store is locked, the restaurant asks the Wasla
/// team for another store, follows the request, and may withdraw it while it is open. Every call is scoped to the tenant
/// it names, which the caller takes from the server-side tenant context, and to that tenant's own connection: a request
/// id or connection id of another tenant is never found. A tenant that is not assigned to Wasla Orders is answered as not
/// found.
/// </summary>
public interface IStoreChangeRequestService
{
    /// <summary>
    /// The connection's latest request, open or decided, as the restaurant may see it; null when it has none, or the
    /// tenant has no such connection.
    /// </summary>
    Task<StoreChangeRequestView?> GetLatestAsync(Guid tenantId, Guid connectionId, CancellationToken ct);

    /// <summary>
    /// What the request form needs: the connection's platform, its current store as the restaurant knows it, whether
    /// its store is locked, and its latest request. Null when the tenant has no such connection.
    /// </summary>
    Task<StoreChangeContext?> GetContextAsync(Guid tenantId, Guid connectionId, CancellationToken ct);

    /// <summary>
    /// Sends a request for the connection. Only while its store is locked and it has no open request. The Wasla team is
    /// told by e-mail after the request is saved; a failed e-mail does not fail the request.
    /// </summary>
    Task<StoreChangeRequestResult> RequestAsync(
        Guid tenantId, Guid connectionId, Guid? userId, StoreChangeRequestInput input, CancellationToken ct);

    /// <summary>Withdraws the connection's open request.</summary>
    Task<StoreChangeRequestResult> WithdrawAsync(Guid tenantId, Guid connectionId, CancellationToken ct);
}

/// <summary>
/// What the restaurant asks for. Trendyol GO (and other polled platforms): <paramref name="StoreId"/> and optionally
/// <paramref name="SupplierId"/> (blank keeps the current one). Yemeksepeti: <paramref name="RestaurantReference"/>, the
/// restaurant's new Yemeksepeti link or code.
/// </summary>
public sealed record StoreChangeRequestInput(string? StoreId, string? SupplierId, string? RestaurantReference, string? Reason);

/// <summary>A connection's store as the request form shows it, with its latest request.</summary>
/// <param name="CurrentStoreId">The store id the restaurant sees: empty for Yemeksepeti, whose Remote ID is Wasla's.</param>
/// <param name="CurrentReference">Yemeksepeti: the link or code the current setup was made with.</param>
public sealed record StoreChangeContext(
    Guid ConnectionId,
    FoodPlatform Platform,
    bool StoreLocked,
    string CurrentStoreId,
    string? CurrentSupplierId,
    string? CurrentReference,
    StoreChangeRequestView? Latest);

/// <summary>
/// A request as the restaurant sees it. It never holds a Remote ID: for Yemeksepeti it shows the link or code the
/// restaurant gave.
/// </summary>
public sealed record StoreChangeRequestView(
    Guid Id,
    FoodPlatform Platform,
    StoreChangeRequestStatus Status,
    string RequestedStore,
    string? RequestedSupplierId,
    string Reason,
    DateTime RequestedAtUtc,
    DateTime? DecidedAtUtc,
    string? DecisionNote,
    DateTime? WithdrawnAtUtc)
{
    public bool IsOpen => Status == StoreChangeRequestStatus.Open;
}

public enum StoreChangeRequestError
{
    None = 0,

    /// <summary>The tenant has no such connection, or is not served by Wasla Orders.</summary>
    NotFound = 1,

    /// <summary>The connection's store is not locked: the restaurant changes it on the connection's own page.</summary>
    NotLocked = 2,

    /// <summary>The connection already has an open request.</summary>
    AlreadyOpen = 3,

    /// <summary>The store asked for is the one already connected.</summary>
    SameStore = 4,

    /// <summary>A field is missing or too long; <see cref="StoreChangeRequestResult.MessageKey"/> names which.</summary>
    Invalid = 5,

    /// <summary>Withdraw: the connection has no open request (decided or withdrawn meanwhile).</summary>
    NoOpenRequest = 6
}

/// <param name="MessageKey">The resource key of the message for <see cref="StoreChangeRequestError.Invalid"/>.</param>
public sealed record StoreChangeRequestResult(StoreChangeRequestError Error, string? MessageKey = null)
{
    public bool Succeeded => Error == StoreChangeRequestError.None;

    public static StoreChangeRequestResult Success { get; } = new(StoreChangeRequestError.None);
}
