using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;
using Wasla.Infrastructure.Services;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// <see cref="IPlatformProductPriceCommandService"/> (WAS-295): one product's selling price on the connection's own
/// branch, through the same checks, idempotency, connection lock, store snapshot and single write as a status command.
/// Where it differs (decision record, "Product price (WAS-295)"):
/// <list type="bullet">
/// <item>Before anything is recorded, under the lock: the branch is confirmed by one branch lookup, and one fresh menu
/// read must list the product. A price the read already shows records nothing and sends nothing.</item>
/// <item>An earlier price command of the product that is still under way answers instead of a new one: the same price
/// gets that command, another price <see cref="PlatformCommandAnswer.TargetCommandUnderWay"/>. Two queued price
/// requests of one product are never in flight at once.</item>
/// <item>The request does not read back: the provider queues the write. An accepted write becomes <c>Unknown</c> with
/// the provider's request id and its first verification read 15 seconds later; the Worker verifies it
/// (<see cref="PlatformCommandVerifier"/>). A write without a usable request id can never be verified: it becomes
/// <c>Unknown</c> with no read due.</item>
/// </list>
/// </summary>
public sealed partial class PlatformCommandService
{
    public async Task<PlatformPriceCommandResult> SetProductPriceAsync(PlatformProductPriceCommandRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // 1. Checks: the gate and the Orders assignment before the database, the idempotency lookup and any provider call.
        var access = await _gate.CheckTenantAsync(request.TenantId, ct).ConfigureAwait(false);
        if (access != PlatformManagementTenantAccess.Allowed)
        {
            _logger.LogInformation(
                "Platform price command refused: {Access}. TenantId={TenantId} ConnectionId={ConnectionId}",
                access,
                request.TenantId,
                request.ConnectionId);
            return new PlatformPriceCommandResult(PlatformCommandAnswer.NotAvailable);
        }

        if (!IsValid(request))
            return new PlatformPriceCommandResult(PlatformCommandAnswer.InvalidRequest);

        await using var db = await _dbFactory.CreateAsync(request.TenantId, ct).ConfigureAwait(false);

        var connection = await LoadConnectionAsync(db, request.ConnectionId, ct).ConfigureAwait(false);
        if (RefuseConnection(connection) is { } refusal)
            return new PlatformPriceCommandResult(refusal.Answer);

        var platform = connection!.Platform.ToProviderPlatform();
        var clients = PriceClientsFor(platform);
        if (clients is null)
        {
            _logger.LogInformation(
                "Platform price command refused: the platform does not offer price management. ConnectionId={ConnectionId} Platform={Platform}",
                request.ConnectionId,
                connection.Platform);
            return new PlatformPriceCommandResult(PlatformCommandAnswer.CapabilityNotSupported);
        }

        var productId = request.ProductId.Trim();
        var targetPrice = request.TargetPrice;

        // 2. Idempotency: a repeated press returns its command and does nothing else.
        var key = StoredPriceIdempotencyKey(request);
        if (await PriceRepeatAsync(db, key, ct).ConfigureAwait(false) is { } repeat)
            return repeat;

        // 3. The connection lock, shared with branch and product status commands. Held: refuse, record nothing.
        await using var held = await PlatformCommandLock.TryAcquireAsync(db, request.ConnectionId, ct).ConfigureAwait(false);
        if (held is null)
        {
            if (await PriceRepeatAsync(db, key, ct).ConfigureAwait(false) is { } recorded)
                return recorded;

            _logger.LogInformation(
                "Platform price command refused: another operation is running on the connection. ConnectionId={ConnectionId}",
                request.ConnectionId);
            return new PlatformPriceCommandResult(PlatformCommandAnswer.Busy);
        }

        if (await PriceRepeatAsync(db, key, ct).ConfigureAwait(false) is { } finished)
            return finished;

        connection = await LoadConnectionAsync(db, request.ConnectionId, ct).ConfigureAwait(false);
        if (RefuseConnection(connection) is { } changed)
            return new PlatformPriceCommandResult(changed.Answer);

        // An earlier price request of the product that is still under way answers: no second queued write.
        if (await UnderWayPriceCommandAsync(db, connection!, productId, ct).ConfigureAwait(false) is { } underWay)
        {
            if (underWay.TargetPrice == targetPrice)
            {
                _logger.LogInformation(
                    "Platform price command not recorded: the same price is already under way. CommandId={CommandId} ConnectionId={ConnectionId}",
                    underWay.Id,
                    underWay.ConnectionId);
                return await PriceResultForAsync(db, underWay, isRepeat: true, PlatformCommandAnswer.CommandRecorded, ct).ConfigureAwait(false);
            }

            _logger.LogInformation(
                "Platform price command refused: another price of the product is under way. CommandId={CommandId} ConnectionId={ConnectionId}",
                underWay.Id,
                underWay.ConnectionId);
            return await PriceResultForAsync(db, underWay, isRepeat: false, PlatformCommandAnswer.TargetCommandUnderWay, ct).ConfigureAwait(false);
        }

        var context = connection!.ToProviderContext(_secretManager);

        // 4a. The branch: without a store and supplier, or a lookup that finds the store, nothing is sent. Without the
        //     store as restaurantId Trendyol GO applies a price to every restaurant of the supplier.
        if (!await BranchConfirmedAsync(clients.Value.Store, connection!, context, ct).ConfigureAwait(false))
            return new PlatformPriceCommandResult(PlatformCommandAnswer.BranchNotVerified);

        // 4b. A fresh menu read: the product must be on the branch's menu, and a price it already shows is not written.
        PlatformPriceRead check;
        try
        {
            check = await PlatformTargetReader.ReadProductPriceAsync(clients.Value.Menu, context, productId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Platform price command check read failed; nothing is sent. ConnectionId={ConnectionId}", connection!.Id);
            return new PlatformPriceCommandResult(PlatformCommandAnswer.TargetReadFailed);
        }

        var checkedAt = Now();
        if (!check.Call.IsSuccess)
        {
            _logger.LogWarning(
                "Platform price command check read failed ({Detail}); nothing is sent. ConnectionId={ConnectionId}",
                DetailKey("CheckRead", check.Call),
                connection!.Id);
            return new PlatformPriceCommandResult(PlatformCommandAnswer.TargetReadFailed);
        }

        if (!check.Listed)
        {
            _logger.LogInformation(
                "Platform price command refused: the branch's menu does not list the product. ConnectionId={ConnectionId}",
                connection!.Id);
            return new PlatformPriceCommandResult(PlatformCommandAnswer.ProductNotFound);
        }

        if (check.Price == targetPrice)
        {
            await RecordCheckedPriceAsync(db, connection!, productId, targetPrice, checkedAt, ct).ConfigureAwait(false);
            _logger.LogInformation(
                "Platform price command not needed: the provider already shows the price. ConnectionId={ConnectionId}",
                connection!.Id);
            return new PlatformPriceCommandResult(
                PlatformCommandAnswer.AlreadyInTarget,
                Observed: new PlatformPriceObservation(targetPrice, checkedAt));
        }

        // 5. Record: raise DesiredVersion, insert the Pending command.
        var command = await RecordPriceAsync(db, request.UserId, connection!, productId, targetPrice, key, check.Price, checkedAt, ct).ConfigureAwait(false);
        if (command.Repeat is { } raced)
            return raced;

        // 6. Send once. From here the command owns its write and the result it records: an aborted request stops neither.
        return await SendPriceAsync(db, command.Command!, clients.Value.Price, CancellationToken.None).ConfigureAwait(false);
    }

    // ---- Checks -----------------------------------------------------------------------------------------------------

    private static bool IsValid(PlatformProductPriceCommandRequest request) =>
        request.UserId != Guid.Empty
        && request.ConnectionId != Guid.Empty
        && !string.IsNullOrWhiteSpace(request.IdempotencyKey)
        && request.IdempotencyKey.Length <= PlatformCommandRequestLimits.IdempotencyKeyMaxLength
        && !request.IdempotencyKey.Any(char.IsControl)
        && IsProviderId(request.ProductId)
        && PlatformPriceLimits.IsValidPrice(request.TargetPrice);

    /// <summary>The platform's price, menu and branch clients, or null unless it offers all three.</summary>
    private (IPlatformProductPriceClient Price, IPlatformMenuClient Menu, IPlatformStoreClient Store)? PriceClientsFor(ProviderPlatform platform) =>
        _reader.PriceClient(platform) is { } price && _reader.MenuClient(platform) is { } menu && _reader.StoreClient(platform) is { } store
            ? (price, menu, store)
            : null;

    /// <summary>
    /// The stored key of one price press: the caller's key bound to the user, the connection, the product and the price,
    /// apart from every status command's key. Base64 of SHA-256, 44 characters.
    /// </summary>
    internal static string StoredPriceIdempotencyKey(PlatformProductPriceCommandRequest request)
    {
        var material = string.Join(
            '\n',
            "Wasla.PlatformPriceCommand",
            request.UserId.ToString("D"),
            request.ConnectionId.ToString("D"),
            ((int)PlatformTargetKind.ProductPrice).ToString(CultureInfo.InvariantCulture),
            request.ProductId.Trim(),
            request.TargetPrice.ToString("F2", CultureInfo.InvariantCulture),
            request.IdempotencyKey);
        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    private async Task<PlatformPriceCommandResult?> PriceRepeatAsync(TenantDbContext db, string key, CancellationToken ct)
    {
        var command = await db.PlatformCommands.AsNoTracking().FirstOrDefaultAsync(c => c.IdempotencyKey == key, ct).ConfigureAwait(false);
        if (command is null)
            return null;

        _logger.LogInformation(
            "Platform price command repeated: returning the recorded command. CommandId={CommandId} ConnectionId={ConnectionId} Status={Status}",
            command.Id,
            command.ConnectionId,
            command.Status);
        return await PriceResultForAsync(db, command, isRepeat: true, PlatformCommandAnswer.CommandRecorded, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The product's latest price command of the connection's current store while it is under way as the screens follow
    /// it (<see cref="PlatformCommandWindow.IsInProgress"/>): being sent, or awaiting a verification read that is due.
    /// </summary>
    private async Task<PlatformCommand?> UnderWayPriceCommandAsync(TenantDbContext db, PlatformConnection connection, string productId, CancellationToken ct)
    {
        var latest = await db.PlatformCommands
            .AsNoTracking()
            .Where(c => c.ConnectionId == connection.Id
                        && c.TargetKind == PlatformTargetKind.ProductPrice
                        && c.ProviderTargetId == productId)
            .OrderByDescending(c => c.CreatedAt)
            .ThenByDescending(c => c.DesiredVersion)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return latest is not null
               && OrderStoreIdentity.SameStore(latest.StoreIdSnapshot, latest.SupplierIdSnapshot, connection)
               && PlatformCommandWindow.IsInProgress(latest.Status, latest.CreatedAt, latest.NextReadAt, Now())
            ? latest
            : null;
    }

    /// <summary>
    /// One branch lookup of the connection's own store. Confirmed only when the connection has a store and a supplier and
    /// the lookup finds that store; a failed lookup is not a confirmation.
    /// </summary>
    private async Task<bool> BranchConfirmedAsync(
        IPlatformStoreClient store,
        PlatformConnection connection,
        ProviderConnectionContext context,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(connection.StoreId) || string.IsNullOrWhiteSpace(connection.SupplierId))
        {
            _logger.LogWarning(
                "Platform price command refused: the connection has no store or supplier; nothing is sent. ConnectionId={ConnectionId} HasStoreId={HasStoreId} HasSupplierId={HasSupplierId}",
                connection.Id,
                !string.IsNullOrWhiteSpace(connection.StoreId),
                !string.IsNullOrWhiteSpace(connection.SupplierId));
            return false;
        }

        PlatformCallResult<PlatformBranch> lookup;
        try
        {
            lookup = await store.ReadBranchAsync(context, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Platform price command branch lookup failed; nothing is sent. ConnectionId={ConnectionId}", connection.Id);
            return false;
        }

        if (lookup.IsSuccess && ProviderIdentifier.Same(lookup.Value.StoreId, connection.StoreId))
            return true;

        _logger.LogWarning(
            "Platform price command refused: the branch lookup did not confirm the connection's store ({Detail}); nothing is sent. ConnectionId={ConnectionId}",
            lookup.IsSuccess ? "PlatformCommand.Branch.OtherStore" : DetailKey("Branch", lookup.Call),
            connection.Id);
        return false;
    }

    /// <summary>The fresh read showed the asked price: update the observation of an existing row of the current store.</summary>
    private async Task RecordCheckedPriceAsync(
        TenantDbContext db,
        PlatformConnection connection,
        string productId,
        decimal price,
        DateTime readAt,
        CancellationToken ct)
    {
        await db.PlatformTargetStates
            .Where(s => s.ConnectionId == connection.Id
                        && s.TargetKind == PlatformTargetKind.ProductPrice
                        && s.ProviderTargetId == productId
                        && s.StoreIdSnapshot == connection.StoreId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.ObservedPrice, price)
                .SetProperty(x => x.ObservedAt, readAt)
                .SetProperty(x => x.UpdatedAt, readAt), ct)
            .ConfigureAwait(false);
    }

    // ---- Step 5: record ---------------------------------------------------------------------------------------------

    private async Task<(PlatformCommand? Command, PlatformPriceCommandResult? Repeat)> RecordPriceAsync(
        TenantDbContext db,
        Guid userId,
        PlatformConnection connection,
        string productId,
        decimal targetPrice,
        string key,
        decimal? observedPrice,
        DateTime observedAt,
        CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            db.ChangeTracker.Clear();
            var nowUtc = Now();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            var state = await db.PlatformTargetStates
                .FirstOrDefaultAsync(s => s.ConnectionId == connection.Id
                                          && s.TargetKind == PlatformTargetKind.ProductPrice
                                          && s.ProviderTargetId == productId, ct)
                .ConfigureAwait(false);
            if (state is null)
            {
                state = new PlatformTargetState
                {
                    ConnectionId = connection.Id,
                    TargetKind = PlatformTargetKind.ProductPrice,
                    ProviderTargetId = productId,
                    StoreIdSnapshot = connection.StoreId,
                    CreatedAt = nowUtc,
                    UpdatedAt = nowUtc
                };
                db.PlatformTargetStates.Add(state);
            }

            // The check read is the newest observation of this store; a row of an earlier store loses its own.
            state.StoreIdSnapshot = connection.StoreId;
            state.ObservedPrice = observedPrice;
            state.ObservedAt = observedPrice is null ? null : observedAt;
            state.DesiredVersion += 1;
            state.DesiredPrice = targetPrice;
            state.DesiredByUserId = userId;
            state.DesiredAt = nowUtc;
            state.Reconciliation = PlatformTargetReconciliation.Pending;

            // Older open commands of the product's price stop. None is under way (checked above under the lock), so this
            // reaches only a Pending command of a stopped request or an Unknown one whose reads are overdue.
            await db.PlatformCommands
                .Where(c => c.ConnectionId == connection.Id
                            && c.TargetKind == PlatformTargetKind.ProductPrice
                            && c.ProviderTargetId == productId
                            && (c.Status == PlatformCommandStatus.Pending
                                || (c.Status == PlatformCommandStatus.Unknown && c.NextReadAt != null)))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Status, PlatformCommandStatus.Superseded)
                    .SetProperty(c => c.Outcome, PlatformCommandOutcomes.Superseded)
                    .SetProperty(c => c.NextReadAt, (DateTime?)null)
                    .SetProperty(c => c.LockedUntil, (DateTime?)null)
                    .SetProperty(c => c.UpdatedAt, nowUtc), ct)
                .ConfigureAwait(false);

            var command = new PlatformCommand
            {
                ConnectionId = connection.Id,
                TargetKind = PlatformTargetKind.ProductPrice,
                ProviderTargetId = productId,
                TargetStatus = null,
                TargetPrice = targetPrice,
                DesiredVersion = state.DesiredVersion,
                IdempotencyKey = key,
                StoreIdSnapshot = connection.StoreId,
                SupplierIdSnapshot = connection.SupplierId,
                Status = PlatformCommandStatus.Pending,
                RequestedByUserId = userId,
                CreatedAt = nowUtc,
                UpdatedAt = nowUtc
            };
            db.PlatformCommands.Add(command);

            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
            catch (DbUpdateException ex) when (BillingSubscriptionStore.IsUniqueViolation(ex))
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                db.ChangeTracker.Clear();
                if (await PriceRepeatAsync(db, key, ct).ConfigureAwait(false) is { } repeat)
                    return (null, repeat);
                if (attempt >= 2)
                    throw;
                continue;
            }

            db.ChangeTracker.Clear();
            _logger.LogInformation(
                "Platform price command recorded. CommandId={CommandId} ConnectionId={ConnectionId} DesiredVersion={DesiredVersion}",
                command.Id,
                command.ConnectionId,
                command.DesiredVersion);
            return (command, null);
        }
    }

    // ---- Step 6: send once and record what the provider answered ------------------------------------------------------

    private async Task<PlatformPriceCommandResult> SendPriceAsync(
        TenantDbContext db,
        PlatformCommand command,
        IPlatformProductPriceClient priceClient,
        CancellationToken ct)
    {
        var version = await db.PlatformTargetStates
            .AsNoTracking()
            .Where(s => s.ConnectionId == command.ConnectionId && s.TargetKind == command.TargetKind && s.ProviderTargetId == command.ProviderTargetId)
            .Select(s => (int?)s.DesiredVersion)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (version != command.DesiredVersion)
        {
            await EndPendingAsync(db, command, PlatformCommandStatus.Superseded, PlatformCommandOutcomes.Superseded, ct).ConfigureAwait(false);
            return await ReloadPriceResultAsync(db, command.Id, ct).ConfigureAwait(false);
        }

        var connection = await LoadConnectionAsync(db, command.ConnectionId, ct).ConfigureAwait(false);
        var notSendable = connection switch
        {
            null => PlatformCommandOutcomes.ConnectionRemoved,
            { IsActive: false } => PlatformCommandOutcomes.ConnectionInactive,
            _ when !OrderStoreIdentity.SameStore(command.StoreIdSnapshot, command.SupplierIdSnapshot, connection) => PlatformCommandOutcomes.StoreChanged,
            _ => null
        };
        if (notSendable is not null)
        {
            _logger.LogWarning(
                "Platform price command cancelled before sending: {Outcome}. Nothing was sent. CommandId={CommandId} ConnectionId={ConnectionId}",
                notSendable,
                command.Id,
                command.ConnectionId);
            await EndPendingAsync(db, command, PlatformCommandStatus.Cancelled, notSendable, ct).ConfigureAwait(false);
            return await ReloadPriceResultAsync(db, command.Id, ct).ConfigureAwait(false);
        }

        var sendingAt = Now();
        var marked = await db.PlatformCommands
            .Where(c => c.Id == command.Id && c.Status == PlatformCommandStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.Status, PlatformCommandStatus.Sending)
                .SetProperty(c => c.UpdatedAt, sendingAt), ct)
            .ConfigureAwait(false);
        if (marked <= 0)
            return await ReloadPriceResultAsync(db, command.Id, ct).ConfigureAwait(false);

        // Exactly one write, bounded by the client's request timeout and never repeated.
        PlatformPriceSubmission? submission = null;
        try
        {
            submission = await priceClient
                .SubmitProductPriceAsync(connection!.ToProviderContext(_secretManager), command.ProviderTargetId, command.TargetPrice!.Value, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (OrderAutoApprovePolicy.CertainlyNotSent(ex))
        {
            _logger.LogWarning(
                ex,
                "Platform price command write refused by the client before sending; nothing was sent. CommandId={CommandId} ConnectionId={ConnectionId}",
                command.Id,
                command.ConnectionId);
            return await CompletePriceAsync(db, command, connection!.Platform, PriceCompletion.NotSent(), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Platform price command write ended with an exception; whether it left is unknown. CommandId={CommandId} ConnectionId={ConnectionId}",
                command.Id,
                command.ConnectionId);
        }

        var write = submission?.Call;
        var detail = write is null ? "PlatformCommand.Write.Exception" : DetailKey("Write", write);
        var completion = (write?.Outcome ?? PlatformCallOutcome.Unknown) switch
        {
            PlatformCallOutcome.Throttled => PriceCompletion.Failed(PlatformCommandOutcomes.Throttled, write, detail),
            PlatformCallOutcome.AuthFailed => PriceCompletion.Failed(PlatformCommandOutcomes.AuthFailed, write, detail),
            PlatformCallOutcome.NotSupported => PriceCompletion.Failed(PlatformCommandOutcomes.NotSupported, write, detail),
            PlatformCallOutcome.Rejected => PriceCompletion.Failed(PlatformCommandOutcomes.Rejected, write, detail),
            // Accepted and queued: the Worker reads the outcome under the request id.
            PlatformCallOutcome.Succeeded when submission!.RequestId is { } requestId => PriceCompletion.Accepted(write, requestId),
            // Accepted without a reference: its outcome can never be read, so it is never verified.
            PlatformCallOutcome.Succeeded => PriceCompletion.Unverifiable(write, "PlatformCommand.Write.NoRequestId"),
            // Timeout, dropped connection, 5xx, 409 or an exception: the write may have been queued, without a reference.
            _ => PriceCompletion.Unverifiable(write, detail)
        };
        return await CompletePriceAsync(db, command, connection!.Platform, completion, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Records the write's result and its target's reconciliation in one transaction, while the command is still Sending,
    /// with one <see cref="IntegrationError"/> for a failure, a write not sent, or an accepted write that cannot be
    /// verified. An accepted write with a request id is the expected path and writes none.
    /// </summary>
    private async Task<PlatformPriceCommandResult> CompletePriceAsync(
        TenantDbContext db,
        PlatformCommand command,
        FoodPlatform platform,
        PriceCompletion completion,
        CancellationToken ct)
    {
        var nowUtc = Now();
        var unknownAt = completion.Status == PlatformCommandStatus.Unknown ? nowUtc : (DateTime?)null;
        var nextReadAt = completion.RequestId is not null
            ? PlatformCommandWindow.NextReadAt(PlatformTargetKind.ProductPrice, nowUtc, 0)
            : null;
        var statusCode = completion.Write?.StatusCode;

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var rows = await db.PlatformCommands
            .Where(c => c.Id == command.Id && c.Status == PlatformCommandStatus.Sending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.Status, completion.Status)
                .SetProperty(c => c.Outcome, completion.Outcome)
                .SetProperty(c => c.ProviderStatusCode, statusCode)
                .SetProperty(c => c.ProviderRequestId, completion.RequestId)
                .SetProperty(c => c.LastError, completion.Detail)
                .SetProperty(c => c.UnknownAt, unknownAt)
                .SetProperty(c => c.VerificationAttempts, 0)
                .SetProperty(c => c.NextReadAt, nextReadAt)
                .SetProperty(c => c.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false);
        if (rows <= 0)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            _logger.LogWarning(
                "Platform price command result not recorded: the command left Sending meanwhile. CommandId={CommandId} Result={Status}",
                command.Id,
                completion.Status);
            return await ReloadPriceResultAsync(db, command.Id, ct).ConfigureAwait(false);
        }

        await PlatformCommandTargets
            .MarkLatestPriceAsync(db, command, PlatformCommandTargets.ReconciliationFor(completion.Status), null, default, nowUtc, ct)
            .ConfigureAwait(false);

        if (completion.RequestId is null)
        {
            db.IntegrationErrors.Add(new IntegrationError
            {
                Platform = platform,
                PlatformConnectionId = command.ConnectionId,
                ErrorType = completion.Outcome,
                ErrorMessage = completion.Detail ?? completion.Outcome,
                IsResolved = false,
                CreatedAt = nowUtc,
                UpdatedAt = nowUtc
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            db.ChangeTracker.Clear();
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);

        _logger.Log(
            completion.RequestId is not null ? LogLevel.Information : LogLevel.Warning,
            "Platform price command ended its request {Status}: {Outcome} ({Detail}). Next verification read at {NextReadAt}. CommandId={CommandId} ConnectionId={ConnectionId} ProviderStatusCode={ProviderStatusCode} HasProviderRequest={HasProviderRequest}",
            completion.Status,
            completion.Outcome,
            completion.Detail,
            nextReadAt,
            command.Id,
            command.ConnectionId,
            statusCode,
            completion.RequestId is not null);

        return await ReloadPriceResultAsync(db, command.Id, ct).ConfigureAwait(false);
    }

    private async Task<PlatformPriceCommandResult> ReloadPriceResultAsync(TenantDbContext db, Guid commandId, CancellationToken ct)
    {
        var command = await db.PlatformCommands.AsNoTracking().FirstAsync(c => c.Id == commandId, ct).ConfigureAwait(false);
        return await PriceResultForAsync(db, command, isRepeat: false, PlatformCommandAnswer.CommandRecorded, ct).ConfigureAwait(false);
    }

    private static async Task<PlatformPriceCommandResult> PriceResultForAsync(
        TenantDbContext db,
        PlatformCommand command,
        bool isRepeat,
        PlatformCommandAnswer answer,
        CancellationToken ct)
    {
        var state = await db.PlatformTargetStates
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.ConnectionId == command.ConnectionId
                                      && s.TargetKind == command.TargetKind
                                      && s.ProviderTargetId == command.ProviderTargetId, ct)
            .ConfigureAwait(false);

        // The last observed price of the command's store only, never the desired one.
        var observed = state is { ObservedPrice: { } price, ObservedAt: { } at }
                       && ProviderIdentifier.Same(state.StoreIdSnapshot, command.StoreIdSnapshot)
            ? new PlatformPriceObservation(price, at)
            : null;

        return new PlatformPriceCommandResult(answer, ToPriceSummary(command), observed, isRepeat);
    }

    internal static PlatformPriceCommandSummary ToPriceSummary(PlatformCommand command) => new(
        command.Id,
        command.ConnectionId,
        command.ProviderTargetId,
        command.TargetPrice ?? throw new InvalidOperationException("A price command has a target price."),
        command.Status,
        command.Outcome,
        command.ReadBackPrice,
        command.ReadBackAt,
        command.CreatedAt,
        command.NextReadAt,
        command.ProviderRequestId is not null);

    private sealed record PriceCompletion(
        PlatformCommandStatus Status,
        string Outcome,
        PlatformCallResult? Write,
        string? RequestId,
        string? Detail)
    {
        public static PriceCompletion NotSent() =>
            new(PlatformCommandStatus.Cancelled, PlatformCommandOutcomes.NotSent, null, null, "PlatformCommand.Write.NotSent");

        public static PriceCompletion Failed(string outcome, PlatformCallResult? write, string detail) =>
            new(PlatformCommandStatus.Failed, outcome, write, null, detail);

        public static PriceCompletion Accepted(PlatformCallResult? write, string requestId) =>
            new(PlatformCommandStatus.Unknown, PlatformCommandOutcomes.Unconfirmed, write, requestId, "PlatformCommand.Write.Accepted");

        public static PriceCompletion Unverifiable(PlatformCallResult? write, string detail) =>
            new(PlatformCommandStatus.Unknown, PlatformCommandOutcomes.Unconfirmed, write, null, detail);
    }
}
