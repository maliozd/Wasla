using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.OwnChannel.MenuImport;

namespace Wasla.Application.Abstractions.OwnChannel;

/// <summary>
/// Fills the own channel's menu from a list the restaurant approved (WAS-425, WAS-426). The caller checks the right and the
/// role. Nothing is stored before <see cref="AddAsync"/>.
/// </summary>
public interface IMenuImportService
{
    /// <summary>
    /// Whether this restaurant is offered the copy from Trendyol Go: the deployment allows it
    /// (<c>Wasla:OwnChannel:MenuImport:TrendyolGoCopyEnabled</c>) and the restaurant has an active connection. No provider call.
    /// </summary>
    Task<bool> CanCopyFromTrendyolGoAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// The restaurant's Trendyol Go menu as a list, through the menu screen's own read (<see cref="IPlatformMenuQuery"/>). The
    /// connection is the tenant's, never one from the request. It changes nothing on Trendyol Go and stores nothing.
    /// </summary>
    Task<MenuCopyResult> CopyFromTrendyolGoAsync(Guid tenantId, CancellationToken ct);

    /// <summary>What the list and the menu as it is now say about each other. Reads only.</summary>
    Task<MenuImportCheck> CheckAsync(Guid tenantId, MenuImportList list, CancellationToken ct);

    /// <summary>
    /// Adds the selected products in one transaction, or nothing. Products that are in the menu stay as they are. A list that
    /// was added is not added again, also when two requests come at the same moment.
    /// </summary>
    Task<MenuImportResult> AddAsync(Guid tenantId, MenuImportList list, CancellationToken ct);
}

public enum MenuCopyAnswer
{
    /// <summary>Not offered to this restaurant: the switch is off or there is no active connection.</summary>
    NotAvailable = 0,

    /// <summary>The menu was not read; <see cref="MenuCopyResult.Failure"/> says why.</summary>
    ReadFailed = 1,

    /// <summary>It was read and holds no product.</summary>
    Empty = 2,

    /// <summary>It holds more than one list takes (<see cref="MenuImportLimits"/>).</summary>
    TooLarge = 3,

    Read = 4
}

public sealed record MenuCopyResult(MenuCopyAnswer Answer, MenuImportList? List = null, PlatformMenuReadFailure Failure = PlatformMenuReadFailure.Unknown);

/// <param name="MenuProducts">How many products the menu holds now.</param>
/// <param name="MenuCategories">How many categories the menu holds now.</param>
/// <param name="ExistingCategories">The places of the list's categories that are in the menu: their products join them.</param>
public sealed record MenuImportCheck(
    IReadOnlyList<MenuImportIssue> Issues,
    int MenuProducts,
    int MenuCategories,
    IReadOnlySet<int> ExistingCategories);

public enum MenuImportAnswer
{
    /// <summary>Nothing was stored; <see cref="MenuImportResult.Check"/> names what blocks it.</summary>
    Refused = 0,

    Added = 1,

    /// <summary>This list was added before. Nothing was stored now.</summary>
    AlreadyAdded = 2,

    /// <summary>Another list is being added to this menu. Nothing was stored.</summary>
    Busy = 3
}

/// <param name="Products">How many products were added.</param>
/// <param name="Check">Set when the answer is <see cref="MenuImportAnswer.Refused"/>.</param>
public sealed record MenuImportResult(MenuImportAnswer Answer, int Products = 0, MenuImportCheck? Check = null);
