using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// Serializes verification sends across every Web process (WAS-192): a transaction-owned SQL Server application lock in
/// CentralDb (<see cref="CentralTransactionLock"/>), taken before the draft, number and global send counts are read and
/// released when the transaction that records the send ends. Simultaneous sends therefore cannot all pass a limit that
/// only one of them may use.
/// </summary>
/// <remarks>SQLite backs single-process unit tests only and runs without the lock.</remarks>
internal static class RegistrationPhoneVerificationSendLock
{
    public const string Resource = "Wasla.RegistrationPhoneVerification.Send";

    /// <summary>True when the lock is held (or not needed); false when it was not granted within <paramref name="timeout"/>.</summary>
    public static Task<bool> TryAcquireAsync(CentralDbContext central, TimeSpan timeout, CancellationToken ct) =>
        CentralTransactionLock.TryAcquireAsync(central, Resource, timeout, ct);
}
