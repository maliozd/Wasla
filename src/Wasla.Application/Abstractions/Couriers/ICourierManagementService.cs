namespace Wasla.Application.Abstractions.Couriers;

/// <summary>
/// The restaurant's own couriers, as its Owner manages them in the panel (WAS-381): adding them, connecting a phone with
/// a one-time code, cutting that phone's access and removing them.
/// </summary>
/// <remarks>
/// The caller authorizes the user (the Owner, <c>TenantOwner</c>) and takes the tenant from the session. Every operation
/// asks <see cref="Deliveries.ICourierModuleGate"/> first and touches only that tenant's couriers.
/// </remarks>
public interface ICourierManagementService
{
    /// <summary>The couriers who were not removed, by name. Null when the tenant does not have the courier module.</summary>
    Task<IReadOnlyList<CourierSummary>?> ListAsync(Guid tenantId, CancellationToken ct);

    /// <summary>Adds a courier and makes their first connection code.</summary>
    Task<CourierCodeResult> AddAsync(Guid tenantId, string? name, string? phoneNumber, CancellationToken ct);

    /// <summary>
    /// Makes a new connection code; the one before it stops working at once. A phone that is already connected keeps
    /// working until another phone uses the new code.
    /// </summary>
    Task<CourierCodeResult> CreateCodeAsync(Guid tenantId, Guid courierId, CancellationToken ct);

    /// <summary>Whether the code named by <paramref name="codeId"/> was used, still waits or no longer works.</summary>
    Task<CourierCodeState> GetCodeStateAsync(Guid tenantId, Guid courierId, Guid codeId, CancellationToken ct);

    /// <summary>Cuts the connected phone's access, for example of a lost phone, and cancels a waiting code. The courier stays.</summary>
    Task<CourierOutcome> DisconnectPhoneAsync(Guid tenantId, Guid courierId, CancellationToken ct);

    /// <summary>
    /// Removes the courier. Their phone's access ends first; then, in one transaction, every package they hold goes back to
    /// the restaurant and they are marked removed. A package that had not left can be given again as before; one that was on
    /// the way is recorded as undelivered, so its order keeps its status and no platform is told. The courier's row and name
    /// stay for past deliveries; their phone number is deleted.
    /// </summary>
    Task<CourierRemoval> RemoveAsync(Guid tenantId, Guid courierId, Guid userId, CancellationToken ct);
}

/// <param name="PhoneNumber">Ten digits without the country code, or null.</param>
/// <param name="Connected">Whether a phone is connected now.</param>
/// <param name="DeliveredThisWeek">Packages handed over since Monday, in the restaurant's time zone.</param>
/// <param name="PackagesAtRestaurant">Packages given to the courier that have not left yet.</param>
/// <param name="PackagesOnTheWay">Packages the courier left with.</param>
public sealed record CourierSummary(
    Guid Id, string Name, string? PhoneNumber, bool Connected, int DeliveredThisWeek, int PackagesAtRestaurant, int PackagesOnTheWay);

/// <summary>
/// A connection code, shown once: only its hashes are stored. Never log it. <paramref name="QrText"/> is what the QR code
/// holds, <paramref name="Digits"/> what the courier types when they cannot scan it.
/// </summary>
public sealed record CourierConnectionCode(Guid CourierId, string CourierName, Guid CodeId, string QrText, string Digits, DateTime ExpiresAtUtc)
{
    /// <summary>Without the code, so that it cannot reach a log through a formatted value.</summary>
    public override string ToString() => $"{nameof(CourierConnectionCode)} {CodeId}";
}

/// <param name="Code">Set exactly when <paramref name="Outcome"/> is <see cref="CourierOutcome.Done"/>.</param>
public sealed record CourierCodeResult(CourierOutcome Outcome, CourierConnectionCode? Code = null);

/// <param name="ReturnedPackages">Packages that had not left and can be given again.</param>
/// <param name="PackagesOnTheWay">Packages that were on the way and are now recorded as undelivered.</param>
public sealed record CourierRemoval(CourierOutcome Outcome, int ReturnedPackages = 0, int PackagesOnTheWay = 0);

public enum CourierOutcome
{
    Done = 1,

    /// <summary>The tenant does not have the courier module, or Wasla Orders does not serve it.</summary>
    ModuleClosed = 2,

    /// <summary>No such courier in this tenant, or a removed one.</summary>
    NotFound = 3,

    NameRequired = 4,
    NameTooLong = 5,
    PhoneNumberInvalid = 6,

    /// <summary>
    /// A step of one of the courier's orders is running at this moment. Nothing changed except that the phone's access has
    /// ended; the removal can be repeated.
    /// </summary>
    Busy = 7
}

public enum CourierCodeState
{
    /// <summary>The code can still be used.</summary>
    Waiting = 1,

    /// <summary>A phone connected with this code.</summary>
    Used = 2,

    /// <summary>The code expired, a newer one replaced it, or the courier's access was cut.</summary>
    Ended = 3
}
