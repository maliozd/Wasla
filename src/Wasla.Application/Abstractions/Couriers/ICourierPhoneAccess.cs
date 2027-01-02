namespace Wasla.Application.Abstractions.Couriers;

/// <summary>
/// A courier's phone (WAS-381): showing whose a one-time code is, connecting the phone with it, and finding out whose the
/// phone is afterwards. Called by the courier app's own API in Wasla.Api (WAS-428).
/// </summary>
public interface ICourierPhoneAccess
{
    /// <summary>
    /// Whose a connection code is, so the courier sees the restaurant and their own name before they connect (owner's
    /// decision, 2027-01-02). Nothing changes: the code still works, for this phone or another one, and a phone that is
    /// connected stays connected. A code that would not connect gets the one answer of <see cref="ConnectAsync"/>, and a
    /// wrong typed one counts against the same limits, so looking finds a code no more cheaply than connecting.
    /// </summary>
    /// <inheritdoc cref="ConnectAsync" path="/param"/>
    Task<CourierCodeLook> LookAsync(string? code, string clientNetwork, CancellationToken ct);

    /// <summary>
    /// Uses a connection code and connects the phone that sent it. Of several phones with one code exactly one connects, and
    /// the phone that was connected before stops working. A wrong, used, replaced or expired code, a removed courier and a
    /// closed module get the same answer.
    /// </summary>
    /// <param name="code">The text of the QR code, or the six digits, with or without spaces.</param>
    /// <param name="clientNetwork">
    /// The client network partition of the request (<c>ClientNetworkPartition</c>), never a value from the request body.
    /// Wrong typed codes are counted per network.
    /// </param>
    Task<CourierPhoneConnection> ConnectAsync(string? code, string clientNetwork, CancellationToken ct);

    /// <summary>
    /// The courier whose phone holds <paramref name="token"/>, read again on every call: null once the access was cut,
    /// another phone took over, the courier was removed, or the tenant's courier module closed.
    /// </summary>
    Task<ConnectedCourier?> FindCourierAsync(string? token, CancellationToken ct);

    /// <summary>
    /// The phone that holds <paramref name="token"/> signs out. Only that: a code that waits for another phone, and a phone
    /// that connected meanwhile, stay. The restaurant's own cut is <see cref="ICourierManagementService.DisconnectPhoneAsync"/>.
    /// </summary>
    Task SignOutAsync(string? token, CancellationToken ct);
}

/// <param name="Name">The courier's name, to greet them.</param>
public sealed record ConnectedCourier(Guid TenantId, Guid CourierId, string Name);

/// <summary>The two names a code shows before it connects, and nothing else. Both are set exactly when the code works.</summary>
/// <param name="RetryAfter">Set when <paramref name="Outcome"/> is <see cref="CourierConnectOutcome.TooManyTries"/>.</param>
public sealed record CourierCodeLook(
    CourierConnectOutcome Outcome, string? CourierName = null, string? RestaurantName = null, TimeSpan? RetryAfter = null);

/// <param name="Token">The phone's secret, handed over once. Never log it. Set exactly when the phone connected.</param>
/// <param name="RetryAfter">Set when <paramref name="Outcome"/> is <see cref="CourierConnectOutcome.TooManyTries"/>.</param>
public sealed record CourierPhoneConnection(
    CourierConnectOutcome Outcome, ConnectedCourier? Courier = null, string? Token = null, TimeSpan? RetryAfter = null)
{
    /// <summary>Without the token, so that it cannot reach a log through a formatted value.</summary>
    public override string ToString() => $"{nameof(CourierPhoneConnection)} {Outcome}";
}

public enum CourierConnectOutcome
{
    /// <summary>The phone is connected, or for a <see cref="CourierCodeLook"/>: it would be.</summary>
    Connected = 1,

    /// <summary>The code does not work, whatever the reason.</summary>
    InvalidCode = 2,

    /// <summary>Too many wrong typed codes. The QR code still works.</summary>
    TooManyTries = 3
}
