using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Domain.Entities.Central;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Couriers;

/// <summary>
/// <see cref="ICourierPhoneAccess"/> (WAS-381). The access is one CentralDb row per courier and every change of it is one
/// conditional write, so a code is used once in every process. The tenant's database has the last word on the courier: a
/// phone of a removed courier is nobody's, whatever CentralDb still holds.
/// </summary>
internal sealed class CourierPhoneAccess(
    CentralDbContext central,
    ICourierModuleGate module,
    ITenantDbContextFactory dbFactory,
    CourierCodes codes,
    CourierCodeTryLimiter tries,
    TimeProvider time,
    ILogger<CourierPhoneAccess> logger) : ICourierPhoneAccess
{
    public async Task<CourierCodeLook> LookAsync(string? code, string clientNetwork, CancellationToken ct)
    {
        var (look, wait) = await WithCodeAsync(code, clientNetwork, ReadNamesAsync, ct).ConfigureAwait(false);
        return look ?? new CourierCodeLook(wait is null ? CourierConnectOutcome.InvalidCode : CourierConnectOutcome.TooManyTries, RetryAfter: wait);
    }

    public async Task<CourierPhoneConnection> ConnectAsync(string? code, string clientNetwork, CancellationToken ct)
    {
        var (connection, wait) = await WithCodeAsync(code, clientNetwork, UseAsync, ct).ConfigureAwait(false);
        return connection ?? new CourierPhoneConnection(wait is null ? CourierConnectOutcome.InvalidCode : CourierConnectOutcome.TooManyTries, RetryAfter: wait);
    }

    /// <summary>
    /// The one way a code is looked up, for looking and for connecting: typed digits count as a try before they are looked
    /// up, and the try is given back when <paramref name="read"/> found them right.
    /// </summary>
    private async Task<(T? Found, TimeSpan? Wait)> WithCodeAsync<T>(
        string? code, string clientNetwork, Func<IQueryable<CourierPhone>, CancellationToken, Task<T?>> read, CancellationToken ct)
        where T : class
    {
        var text = code?.Trim() ?? string.Empty;
        if (CourierCodes.SecretOf(text) is { } secret)
        {
            // 256 random bits cannot be guessed, so they are not counted; the courier app's API limits its requests.
            var secretHash = CourierCodes.HashSecret(secret);
            return (await read(central.CourierPhones.Where(p => p.QrSecretHash == secretHash), ct).ConfigureAwait(false), null);
        }

        if (CourierCodes.DigitsOf(text) is not { } digits)
            return default;

        if (await tries.TakeAsync(clientNetwork, ct).ConfigureAwait(false) is { } wait)
        {
            logger.LogWarning("A typed courier code was refused without a check: too many wrong codes. RetryAfterSeconds={RetryAfterSeconds}", (int)wait.TotalSeconds);
            return (null, wait);
        }

        var digitsHash = codes.HashDigits(digits);
        if (await read(central.CourierPhones.Where(p => p.DigitsHash == digitsHash), ct).ConfigureAwait(false) is not { } found)
            return default;

        await tries.GiveBackAsync(clientNetwork).ConfigureAwait(false);
        return (found, null);
    }

    private async Task<CourierCodeLook?> ReadNamesAsync(IQueryable<CourierPhone> withCode, CancellationToken ct)
    {
        var nowUtc = time.GetUtcNow().UtcDateTime;
        var found = await withCode.AsNoTracking()
            .Where(p => p.CodeExpiresAtUtc > nowUtc)
            .Select(p => new { p.TenantId, p.CourierId, Restaurant = central.Tenants.Where(t => t.Id == p.TenantId).Select(t => t.Name).FirstOrDefault() })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (found is null || await ReadCourierAsync(found.TenantId, found.CourierId, ct).ConfigureAwait(false) is not { } courier)
            return null;

        logger.LogInformation("A courier's connection code was looked at. TenantId={TenantId} CourierId={CourierId}", found.TenantId, found.CourierId);
        return new CourierCodeLook(CourierConnectOutcome.Connected, courier.Name, found.Restaurant);
    }

    private async Task<CourierPhoneConnection?> UseAsync(IQueryable<CourierPhone> withCode, CancellationToken ct)
    {
        var nowUtc = time.GetUtcNow().UtcDateTime;
        var waiting = withCode.Where(p => p.CodeExpiresAtUtc > nowUtc);
        var found = await waiting.AsNoTracking()
            .Select(p => new { p.Id, p.TenantId, p.CourierId })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (found is null || await ReadCourierAsync(found.TenantId, found.CourierId, ct).ConfigureAwait(false) is not { } courier)
            return null;

        var token = CourierCodes.NewSecret();
        var tokenHash = CourierCodes.HashSecret(token);

        // The hash of the code is part of the condition: it was used, replaced or cancelled meanwhile, or this phone is the
        // one that gets it. The phone connected before loses its token in the same write.
        var connected = await waiting
            .Where(p => p.Id == found.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.QrSecretHash, (string?)null)
                .SetProperty(p => p.DigitsHash, (byte[]?)null)
                .SetProperty(p => p.TokenHash, tokenHash)
                .SetProperty(p => p.ConnectedAtUtc, (DateTime?)nowUtc)
                .SetProperty(p => p.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false);
        if (connected != 1)
            return null;

        logger.LogInformation("Courier phone connected. TenantId={TenantId} CourierId={CourierId}", found.TenantId, found.CourierId);
        return new CourierPhoneConnection(CourierConnectOutcome.Connected, courier, token);
    }

    public async Task<ConnectedCourier?> FindCourierAsync(string? token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;

        var tokenHash = CourierCodes.HashSecret(token);
        var found = await central.CourierPhones.AsNoTracking()
            .Where(p => p.TokenHash == tokenHash)
            .Select(p => new { p.TenantId, p.CourierId })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return found is null ? null : await ReadCourierAsync(found.TenantId, found.CourierId, ct).ConfigureAwait(false);
    }

    public async Task SignOutAsync(string? token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token))
            return;

        // Both statements ask for this phone's token, so neither touches a phone that connected with the next code meanwhile.
        var tokenHash = CourierCodes.HashSecret(token);
        var nowUtc = time.GetUtcNow().UtcDateTime;
        var mine = central.CourierPhones.Where(p => p.TokenHash == tokenHash);
        var ended = await mine.Where(p => p.QrSecretHash == null && p.DigitsHash == null).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        if (ended == 0)
        {
            ended = await mine
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.TokenHash, (string?)null)
                    .SetProperty(p => p.ConnectedAtUtc, (DateTime?)null)
                    .SetProperty(p => p.UpdatedAt, nowUtc), ct)
                .ConfigureAwait(false);
        }

        if (ended > 0)
            logger.LogInformation("A courier's phone signed out.");
    }

    /// <summary>The courier while they work for a tenant whose module is open. The tenant's database is not opened otherwise.</summary>
    private async Task<ConnectedCourier?> ReadCourierAsync(Guid tenantId, Guid courierId, CancellationToken ct)
    {
        if (!await module.IsOpenAsync(tenantId, ct).ConfigureAwait(false))
            return null;

        await using var db = await dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var name = await db.Couriers.AsNoTracking()
            .Where(c => c.Id == courierId && c.RemovedAt == null)
            .Select(c => c.Name)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return name is null ? null : new ConnectedCourier(tenantId, courierId, name);
    }
}
