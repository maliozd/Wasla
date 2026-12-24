using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Admin;

/// <summary>
/// The Wasla team's side of store change requests (WAS-347), in Central Admin: every restaurant's requests, open ones
/// first; applying one, which changes the connection's store; or turning it down with a note the restaurant sees.
/// <para>
/// Applying keeps the store rules of WAS-241: earlier orders keep the store they were imported under, so Wasla sends no
/// action for them, and platform branch and menu commands recorded under the earlier store are cancelled as for any store
/// change. For Trendyol GO the connection gets the new store id (and supplier id, when one was asked for); its id, its
/// credentials and its order history stay. For Yemeksepeti the setup starts again for the new link or code with a new
/// Remote ID, and the team then sends it to Yemeksepeti and marks it mapped as for a new restaurant.
/// </para>
/// </summary>
public interface ICentralAdminStoreChangeRequestService
{
    /// <summary>The latest requests, open ones first, at most <paramref name="max"/>.</summary>
    Task<IReadOnlyList<AdminStoreChangeRequestRow>> ListAsync(int max, CancellationToken ct);

    /// <summary>One request; null when there is none with this id.</summary>
    Task<AdminStoreChangeRequestRow?> GetAsync(Guid id, CancellationToken ct);

    /// <summary>Applies an open request: the connection's store becomes the one asked for.</summary>
    Task<AdminStoreChangeResult> ApplyAsync(Guid id, Guid adminUserId, CancellationToken ct);

    /// <summary>Turns an open request down with a note the restaurant sees.</summary>
    Task<AdminStoreChangeResult> DeclineAsync(Guid id, Guid adminUserId, string? note, CancellationToken ct);
}

/// <summary>A request as the Wasla team sees it, with the restaurant it came from.</summary>
public sealed record AdminStoreChangeRequestRow(
    Guid Id,
    Guid TenantId,
    string TenantName,
    string TenantSlug,
    FoodPlatform Platform,
    Guid ConnectionId,
    string CurrentStoreId,
    string? CurrentSupplierId,
    string? CurrentReference,
    string RequestedStoreId,
    string? RequestedSupplierId,
    string? RequestedReference,
    string Reason,
    StoreChangeRequestStatus Status,
    DateTime RequestedAtUtc,
    DateTime? DecidedAtUtc,
    string? DecisionNote,
    DateTime? WithdrawnAtUtc);

public enum AdminStoreChangeResult
{
    Done = 0,

    NotFound = 1,

    /// <summary>The request is no longer open: applied, turned down or withdrawn meanwhile.</summary>
    NotOpen = 2,

    /// <summary>The restaurant no longer has the connection the request is about (removed, or connected again).</summary>
    ConnectionGone = 3,

    /// <summary>The connection's store is no longer the one the request was sent from.</summary>
    StoreMoved = 4,

    /// <summary>Turning down needs a note.</summary>
    NoteRequired = 5,

    NoteTooLong = 6
}
