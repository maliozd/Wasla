using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.PlatformConnections;
using Wasla.Application.PlatformConnections.Yemeksepeti;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Email;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// The restaurant's store change requests (WAS-347). The connection lives in the tenant's database and the requests in
/// CentralDb, where the Wasla team sees every restaurant's. Every read and write is scoped to the tenant the caller names,
/// which comes from the server-side tenant context: another tenant's connection id finds nothing here.
/// </summary>
public sealed class StoreChangeRequestService(
    CentralDbContext central,
    ITenantDbContextFactory tenants,
    ITenantProductReader products,
    StoreChangeRequestEmailFactory emails,
    IEmailSender emailSender,
    TimeProvider time,
    ILogger<StoreChangeRequestService> logger) : IStoreChangeRequestService
{
    public const string ReasonRequiredKey = "PlatformConnections.StoreChange.Error.ReasonRequired";
    public const string ReasonTooLongKey = "PlatformConnections.StoreChange.Error.ReasonTooLong";

    public async Task<StoreChangeRequestView?> GetLatestAsync(Guid tenantId, Guid connectionId, CancellationToken ct)
    {
        if (!await products.IsOrdersTenantAsync(tenantId, ct))
            return null;

        return await LatestAsync(tenantId, connectionId, ct);
    }

    public async Task<StoreChangeContext?> GetContextAsync(Guid tenantId, Guid connectionId, CancellationToken ct)
    {
        if (!await products.IsOrdersTenantAsync(tenantId, ct))
            return null;

        var current = await CurrentAsync(tenantId, connectionId, ct);
        if (current is null)
            return null;

        return new StoreChangeContext(
            connectionId,
            current.Platform,
            current.Locked,
            current.Platform == FoodPlatform.Yemeksepeti ? string.Empty : current.StoreId,
            current.SupplierId,
            current.Reference,
            await LatestAsync(tenantId, connectionId, ct));
    }

    public async Task<StoreChangeRequestResult> RequestAsync(
        Guid tenantId, Guid connectionId, Guid? userId, StoreChangeRequestInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!await products.IsOrdersTenantAsync(tenantId, ct))
            return new StoreChangeRequestResult(StoreChangeRequestError.NotFound);

        var current = await CurrentAsync(tenantId, connectionId, ct);
        if (current is null)
            return new StoreChangeRequestResult(StoreChangeRequestError.NotFound);

        if (!current.Locked)
            return new StoreChangeRequestResult(StoreChangeRequestError.NotLocked);

        var reason = input.Reason?.Trim() ?? string.Empty;
        string requestedStoreId;
        string? requestedSupplierId = null;
        string? requestedReference = null;

        if (current.Platform == FoodPlatform.Yemeksepeti)
        {
            var referenceError = YemeksepetiRestaurantReference.TryParse(input.RestaurantReference, out var reference, out var vendorCode);
            if (referenceError != YemeksepetiReferenceError.None)
                return Invalid(ReferenceErrorKey(referenceError));
            if (ReasonError(reason) is { } reasonError)
                return Invalid(reasonError);
            if (string.Equals(vendorCode, current.VendorCode, StringComparison.OrdinalIgnoreCase))
                return new StoreChangeRequestResult(StoreChangeRequestError.SameStore);

            requestedStoreId = vendorCode;
            requestedReference = reference;
        }
        else
        {
            var storeId = input.StoreId?.Trim() ?? string.Empty;
            if (storeId.Length == 0)
                return Invalid("Validation.StoreIdRequired");
            if (storeId.Length > StoreChangeRequestRules.StoreIdMaxLength)
                return Invalid("Validation.StoreIdMaxLength");
            var supplierId = string.IsNullOrWhiteSpace(input.SupplierId) ? null : input.SupplierId.Trim();
            if (supplierId is { Length: > StoreChangeRequestRules.SupplierIdMaxLength })
                return Invalid("Validation.SupplierIdMaxLength");
            if (ReasonError(reason) is { } reasonError)
                return Invalid(reasonError);

            // A blank supplier keeps the current one, so only the store decides whether anything would change.
            var effectiveSupplier = supplierId ?? current.SupplierId;
            if (ProviderIdentifier.Same(storeId, current.StoreId) && SameSupplier(effectiveSupplier, current.SupplierId))
                return new StoreChangeRequestResult(StoreChangeRequestError.SameStore);

            requestedStoreId = storeId;
            requestedSupplierId = supplierId;
        }

        var now = time.GetUtcNow().UtcDateTime;

        // An open request of this platform about another connection belongs to a connection that was removed (its
        // withdrawal failed then): it is withdrawn, so it never blocks this connection's request.
        await central.StoreChangeRequests
            .Where(r => r.TenantId == tenantId
                        && r.Platform == current.Platform
                        && r.ConnectionId != connectionId
                        && r.Status == StoreChangeRequestStatus.Open)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, StoreChangeRequestStatus.Withdrawn)
                .SetProperty(r => r.WithdrawnAtUtc, now)
                .SetProperty(r => r.UpdatedAtUtc, now), ct);

        if (await central.StoreChangeRequests.AnyAsync(
                r => r.TenantId == tenantId && r.ConnectionId == connectionId && r.Status == StoreChangeRequestStatus.Open, ct))
            return new StoreChangeRequestResult(StoreChangeRequestError.AlreadyOpen);

        var request = new StoreChangeRequest
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Platform = current.Platform,
            ConnectionId = connectionId,
            CurrentStoreId = current.StoreId,
            CurrentSupplierId = current.SupplierId,
            CurrentReference = current.Reference,
            RequestedStoreId = requestedStoreId,
            RequestedSupplierId = requestedSupplierId,
            RequestedReference = requestedReference,
            Reason = reason,
            Status = StoreChangeRequestStatus.Open,
            RequestedByUserId = userId,
            RequestedAtUtc = now,
            UpdatedAtUtc = now
        };
        central.StoreChangeRequests.Add(request);
        try
        {
            await central.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // The open-request index refused it: another request of this connection was saved at the same moment.
            central.Entry(request).State = EntityState.Detached;
            if (await central.StoreChangeRequests.AnyAsync(
                    r => r.TenantId == tenantId && r.Platform == current.Platform && r.Status == StoreChangeRequestStatus.Open, ct))
                return new StoreChangeRequestResult(StoreChangeRequestError.AlreadyOpen);
            throw;
        }

        logger.LogInformation(
            "Store change requested. TenantId={TenantId} RequestId={RequestId} Platform={Platform}",
            tenantId, request.Id, request.Platform);

        await NotifyTeamAsync(request);
        return StoreChangeRequestResult.Success;
    }

    public async Task<StoreChangeRequestResult> WithdrawAsync(Guid tenantId, Guid connectionId, CancellationToken ct)
    {
        if (!await products.IsOrdersTenantAsync(tenantId, ct))
            return new StoreChangeRequestResult(StoreChangeRequestError.NotFound);

        var now = time.GetUtcNow().UtcDateTime;
        // One conditional update: a request the team decided meanwhile is not withdrawn, and the loser is told.
        var changed = await central.StoreChangeRequests
            .Where(r => r.TenantId == tenantId && r.ConnectionId == connectionId && r.Status == StoreChangeRequestStatus.Open)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, StoreChangeRequestStatus.Withdrawn)
                .SetProperty(r => r.WithdrawnAtUtc, now)
                .SetProperty(r => r.UpdatedAtUtc, now), ct);
        if (changed == 0)
            return new StoreChangeRequestResult(StoreChangeRequestError.NoOpenRequest);

        logger.LogInformation("Store change request withdrawn by the restaurant. TenantId={TenantId}", tenantId);
        return StoreChangeRequestResult.Success;
    }

    /// <summary>
    /// The connection's store as Wasla holds it, and whether it is locked. Yemeksepeti: the setup describes the connection
    /// only while both name the same Remote ID, as on its page; without such a setup nothing is locked.
    /// </summary>
    private async Task<CurrentStore?> CurrentAsync(Guid tenantId, Guid connectionId, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct);
        var connection = await db.PlatformConnections.AsNoTracking()
            .Where(c => c.Id == connectionId)
            .Select(c => new { c.Platform, c.StoreId, c.SupplierId, c.LastSuccessfulSync })
            .SingleOrDefaultAsync(ct);
        if (connection is null)
            return null;

        if (connection.Platform != FoodPlatform.Yemeksepeti)
        {
            return new CurrentStore(
                connection.Platform,
                connection.StoreId,
                connection.SupplierId,
                Reference: null,
                VendorCode: null,
                PlatformStoreLockRules.IsPolledConnectionLocked(connection.LastSuccessfulSync));
        }

        var link = await central.YemeksepetiRestaurantLinks.AsNoTracking()
            .Where(l => l.TenantId == tenantId && l.RetiredAtUtc == null)
            .Select(l => new { l.RemoteId, l.RestaurantReference, l.VendorCode, l.Status, l.Problem })
            .SingleOrDefaultAsync(ct);
        var setupIsThis = link is not null && string.Equals(link.RemoteId, connection.StoreId, StringComparison.Ordinal);
        var locked = setupIsThis && !YemeksepetiLinkRules.RestaurantMayCorrect(link!.Status, link.Problem);
        return new CurrentStore(
            connection.Platform,
            connection.StoreId,
            connection.SupplierId,
            setupIsThis ? link!.RestaurantReference : null,
            setupIsThis ? link!.VendorCode : null,
            locked);
    }

    private async Task<StoreChangeRequestView?> LatestAsync(Guid tenantId, Guid connectionId, CancellationToken ct)
    {
        var row = await central.StoreChangeRequests.AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.ConnectionId == connectionId)
            .OrderByDescending(r => r.RequestedAtUtc)
            .FirstOrDefaultAsync(ct);
        if (row is null)
            return null;

        return new StoreChangeRequestView(
            row.Id,
            row.Platform,
            row.Status,
            // The restaurant sees what it asked with; a Yemeksepeti Remote ID is never part of a request.
            row.Platform == FoodPlatform.Yemeksepeti ? row.RequestedReference ?? row.RequestedStoreId : row.RequestedStoreId,
            row.RequestedSupplierId,
            row.Reason,
            Utc(row.RequestedAtUtc),
            Utc(row.DecidedAtUtc),
            row.Status == StoreChangeRequestStatus.Declined ? row.DecisionNote : null,
            Utc(row.WithdrawnAtUtc));
    }

    /// <summary>
    /// Tells the team, once per recipient, after the request is saved and outside any transaction. A failed send is
    /// logged without an address and does not fail the request: the Central Admin list is the record.
    /// </summary>
    private async Task NotifyTeamAsync(StoreChangeRequest request)
    {
        try
        {
            var tenant = await central.Tenants.AsNoTracking()
                .Where(t => t.Id == request.TenantId)
                .Select(t => new { t.Name, t.Slug })
                .SingleOrDefaultAsync(CancellationToken.None);
            var messages = emails.BuildNotifications(request, tenant?.Name ?? string.Empty, tenant?.Slug ?? string.Empty);
            foreach (var message in messages)
            {
                try
                {
                    await emailSender.SendAsync(message, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Store change request e-mail to the Wasla team failed. RequestId={RequestId}", request.Id);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Store change request e-mail to the Wasla team could not be prepared. RequestId={RequestId}", request.Id);
        }
    }

    private static StoreChangeRequestResult Invalid(string key) => new(StoreChangeRequestError.Invalid, key);

    private static string? ReasonError(string reason) =>
        reason.Length == 0 ? ReasonRequiredKey
        : reason.Length > StoreChangeRequestRules.ReasonMaxLength ? ReasonTooLongKey
        : null;

    private static string ReferenceErrorKey(YemeksepetiReferenceError error) => error switch
    {
        YemeksepetiReferenceError.TooLong => "PlatformConnections.Yemeksepeti.Error.TooLong",
        YemeksepetiReferenceError.NotRecognised => "PlatformConnections.Yemeksepeti.Error.NotRecognised",
        _ => "PlatformConnections.Yemeksepeti.Error.Required"
    };

    private static bool SameSupplier(string? a, string? b)
    {
        var aMissing = string.IsNullOrWhiteSpace(a);
        var bMissing = string.IsNullOrWhiteSpace(b);
        if (aMissing || bMissing)
            return aMissing && bMissing;
        return ProviderIdentifier.Same(a!, b!);
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static DateTime? Utc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

    private sealed record CurrentStore(
        FoodPlatform Platform,
        string StoreId,
        string? SupplierId,
        string? Reference,
        string? VendorCode,
        bool Locked);
}

/// <summary>
/// Withdraws a connection's open store change request when the restaurant removes the connection (WAS-347). A failure is
/// logged, not thrown: the connection is already gone, and the tenant's next request for that platform withdraws it.
/// </summary>
public interface IStoreChangeRequestClosure
{
    Task WithdrawForRemovedConnectionAsync(Guid tenantId, Guid connectionId, CancellationToken ct);
}

/// <inheritdoc cref="IStoreChangeRequestClosure"/>
public sealed class StoreChangeRequestClosure(
    CentralDbContext central,
    TimeProvider time,
    ILogger<StoreChangeRequestClosure> logger) : IStoreChangeRequestClosure
{
    public async Task WithdrawForRemovedConnectionAsync(Guid tenantId, Guid connectionId, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        try
        {
            var withdrawn = await central.StoreChangeRequests
                .Where(r => r.TenantId == tenantId && r.ConnectionId == connectionId && r.Status == StoreChangeRequestStatus.Open)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, StoreChangeRequestStatus.Withdrawn)
                    .SetProperty(r => r.WithdrawnAtUtc, now)
                    .SetProperty(r => r.UpdatedAtUtc, now), ct);
            if (withdrawn > 0)
                logger.LogInformation("Store change request withdrawn with its removed connection. TenantId={TenantId}", tenantId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Store change request could not be withdrawn after its connection was removed. TenantId={TenantId}", tenantId);
        }
    }
}
