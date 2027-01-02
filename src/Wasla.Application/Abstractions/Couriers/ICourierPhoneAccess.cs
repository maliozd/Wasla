namespace Wasla.Application.Abstractions.Couriers;

/// <summary>
/// A courier's phone (WAS-381): connecting it with a one-time code, and finding out whose it is afterwards. Called by the
/// courier app's own API in Wasla.Api (WAS-428).
/// </summary>
public interface ICourierPhoneAccess
{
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
    Connected = 1,

    /// <summary>The code does not work, whatever the reason.</summary>
    InvalidCode = 2,

    /// <summary>Too many wrong typed codes. The QR code still works.</summary>
    TooManyTries = 3
}
