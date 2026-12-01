using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Security;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;
using Wasla.Infrastructure.Services;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// <see cref="IPlatformCommandService"/>: one branch or product write per command, read back once, recorded before the
/// connection lock is released (decision record <c>docs/integrations/platform-store-management.md</c>, "Rule for every
/// write"). Order sync state (<c>ConsecutiveFailures</c>, <c>CircuitOpenUntil</c>, <c>SyncLog</c>) is never touched;
/// failures are written as <see cref="IntegrationError"/> rows with dotted keys only.
/// </summary>
public sealed class PlatformCommandService : IPlatformCommandService
{
    private readonly IPlatformManagementGate _gate;
    private readonly ITenantDbContextFactory _dbFactory;
    private readonly IEnumerable<IPlatformStoreClient> _storeClients;
    private readonly IEnumerable<IPlatformMenuClient> _menuClients;
    private readonly ISecretManager _secretManager;
    private readonly TimeProvider _time;
    private readonly ILogger<PlatformCommandService> _logger;

    public PlatformCommandService(
        IPlatformManagementGate gate,
        ITenantDbContextFactory dbFactory,
        IEnumerable<IPlatformStoreClient> storeClients,
        IEnumerable<IPlatformMenuClient> menuClients,
        ISecretManager secretManager,
        TimeProvider time,
        ILogger<PlatformCommandService> logger)
    {
        _gate = gate;
        _dbFactory = dbFactory;
        _storeClients = storeClients;
        _menuClients = menuClients;
        _secretManager = secretManager;
        _time = time;
        _logger = logger;
    }

    public Task<PlatformCommandResult> SetBranchStatusAsync(PlatformBranchCommandRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ExecuteAsync(
            new CommandInput(request.TenantId, request.ConnectionId, request.UserId, PlatformTargetKind.Store, null, request.TargetStatus, request.IdempotencyKey),
            ct);
    }

    public Task<PlatformCommandResult> SetProductSaleStatusAsync(PlatformProductCommandRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ExecuteAsync(
            new CommandInput(request.TenantId, request.ConnectionId, request.UserId, PlatformTargetKind.Product, request.ProductId, request.TargetStatus, request.IdempotencyKey),
            ct);
    }

    private async Task<PlatformCommandResult> ExecuteAsync(CommandInput input, CancellationToken ct)
    {
        // 1. Checks before anything else: the gate and the Orders assignment first (WAS-268), before the database, the
        //    idempotency lookup, the lock and any provider call.
        var access = await _gate.CheckTenantAsync(input.TenantId, ct).ConfigureAwait(false);
        if (access != PlatformManagementTenantAccess.Allowed)
        {
            _logger.LogInformation(
                "Platform command refused: {Access}. TenantId={TenantId} ConnectionId={ConnectionId} TargetKind={TargetKind}",
                access,
                input.TenantId,
                input.ConnectionId,
                input.Kind);
            return new PlatformCommandResult(PlatformCommandAnswer.NotAvailable);
        }

        if (!IsValid(input))
            return new PlatformCommandResult(PlatformCommandAnswer.InvalidRequest);

        await using var db = await _dbFactory.CreateAsync(input.TenantId, ct).ConfigureAwait(false);

        var connection = await LoadConnectionAsync(db, input.ConnectionId, ct).ConfigureAwait(false);
        if (RefuseConnection(connection) is { } refusal)
            return refusal;

        var target = ResolveTarget(input, connection!.Platform.ToProviderPlatform());
        if (target is null)
        {
            _logger.LogInformation(
                "Platform command refused: the platform does not offer {TargetKind} management. ConnectionId={ConnectionId} Platform={Platform}",
                input.Kind,
                input.ConnectionId,
                connection.Platform);
            return new PlatformCommandResult(PlatformCommandAnswer.CapabilityNotSupported);
        }

        // 2. Idempotency: a repeated request returns its command and does nothing else.
        var key = StoredIdempotencyKey(input);
        if (await RepeatAsync(db, key, ct).ConfigureAwait(false) is { } repeat)
            return repeat;

        // 3. The connection lock, before anything is recorded. Held: refuse at once, record nothing, queue nothing.
        await using var held = await PlatformCommandLock.TryAcquireAsync(db, input.ConnectionId, ct).ConfigureAwait(false);
        if (held is null)
        {
            // The same press may have recorded its command meanwhile; then that is the answer, not "busy".
            if (await RepeatAsync(db, key, ct).ConfigureAwait(false) is { } recorded)
                return recorded;

            _logger.LogInformation(
                "Platform command refused: another operation is running on the connection. ConnectionId={ConnectionId} TargetKind={TargetKind}",
                input.ConnectionId,
                input.Kind);
            return new PlatformCommandResult(PlatformCommandAnswer.Busy);
        }

        // Under the lock: a request with the same key may have finished between the first lookup and the lock.
        if (await RepeatAsync(db, key, ct).ConfigureAwait(false) is { } finished)
            return finished;

        // The connection as it is now: its store is the snapshot every later step checks against.
        connection = await LoadConnectionAsync(db, input.ConnectionId, ct).ConfigureAwait(false);
        if (RefuseConnection(connection) is { } changed)
            return changed;

        var targetId = input.Kind == PlatformTargetKind.Store ? connection!.StoreId : input.ProductId!;

        // 4. Already there? Only a fresh provider read can skip the write; the stored observation can be minutes old.
        var checkRead = await CheckAlreadyInTargetAsync(db, connection!, target, targetId, input.TargetStatus, ct).ConfigureAwait(false);
        if (checkRead.AlreadyThere is { } already)
            return already;

        // 5. Record: raise DesiredVersion, insert the Pending command, supersede older open commands of the target.
        var recordedCommand = await RecordAsync(db, input, connection!, targetId, key, checkRead.Observed, ct).ConfigureAwait(false);
        if (recordedCommand.Repeat is { } raced)
            return raced;
        var command = recordedCommand.Command!;

        // From here the command owns its one write and the result it records: an aborted request stops neither.
        return await SendAndVerifyAsync(db, command, target, CancellationToken.None).ConfigureAwait(false);
    }

    // ---- Checks -----------------------------------------------------------------------------------------------------

    private static bool IsValid(CommandInput input)
    {
        if (input.UserId == Guid.Empty || input.ConnectionId == Guid.Empty)
            return false;

        if (string.IsNullOrWhiteSpace(input.IdempotencyKey)
            || input.IdempotencyKey.Length > PlatformCommandRequestLimits.IdempotencyKeyMaxLength
            || input.IdempotencyKey.Any(char.IsControl))
            return false;

        return input.Kind switch
        {
            PlatformTargetKind.Store => input.TargetStatus is PlatformTargetStatus.Open or PlatformTargetStatus.Closed,
            PlatformTargetKind.Product => input.TargetStatus is PlatformTargetStatus.Active or PlatformTargetStatus.Passive
                                          && IsProviderId(input.ProductId),
            _ => false
        };
    }

    /// <summary>
    /// A product id goes into a provider path, so one that could change the path is refused before anything is recorded:
    /// whitespace or control characters, a path or query separator, an escape, or a dot segment.
    /// </summary>
    private static bool IsProviderId(string? id) =>
        !string.IsNullOrEmpty(id)
        && id.Length <= PlatformCommandRequestLimits.ProductIdMaxLength
        && id is not ("." or "..")
        && !id.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or '%' or '?' or '#');

    private static Task<PlatformConnection?> LoadConnectionAsync(TenantDbContext db, Guid connectionId, CancellationToken ct) =>
        db.PlatformConnections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == connectionId, ct);

    /// <summary>
    /// The tenant's own connection only. The tenant database holds no other tenant's connections, so another tenant's id
    /// gets the same answer as an unknown one.
    /// </summary>
    private static PlatformCommandResult? RefuseConnection(PlatformConnection? connection) => connection switch
    {
        null => new PlatformCommandResult(PlatformCommandAnswer.ConnectionNotFound),
        { IsActive: false } => new PlatformCommandResult(PlatformCommandAnswer.ConnectionInactive),
        _ => null
    };

    /// <summary>The platform's write and read for the target, or null when no client offers the capability.</summary>
    private CommandTarget? ResolveTarget(CommandInput input, ProviderPlatform platform)
    {
        if (input.Kind == PlatformTargetKind.Store)
        {
            var store = _storeClients.FirstOrDefault(c => c.Platform == platform);
            if (store is null)
                return null;

            var branchStatus = input.TargetStatus == PlatformTargetStatus.Open ? PlatformBranchStatus.Open : PlatformBranchStatus.Closed;
            return new CommandTarget(
                platform.ToFoodPlatform(),
                PlatformTargetKind.Store,
                input.TargetStatus,
                (connection, ct) => store.SetBranchStatusAsync(connection, branchStatus, ct),
                async (connection, ct) =>
                {
                    var read = await store.ReadBranchAsync(connection, ct).ConfigureAwait(false);
                    return new TargetRead(read.Call, read.IsSuccess ? ToTargetStatus(read.Value.Status) : null);
                });
        }

        var menu = _menuClients.FirstOrDefault(c => c.Platform == platform);
        if (menu is null)
            return null;

        var productId = input.ProductId!;
        var saleStatus = input.TargetStatus == PlatformTargetStatus.Active ? PlatformSaleStatus.Active : PlatformSaleStatus.Passive;
        return new CommandTarget(
            platform.ToFoodPlatform(),
            PlatformTargetKind.Product,
            input.TargetStatus,
            (connection, ct) => menu.SetProductSaleStatusAsync(connection, productId, saleStatus, ct),
            async (connection, ct) =>
            {
                var read = await menu.ReadMenuAsync(connection, ct).ConfigureAwait(false);
                if (!read.IsSuccess)
                    return new TargetRead(read.Call, null);

                // A product missing from the menu is a read that does not show it: never active or passive.
                var product = read.Value.Products.FirstOrDefault(p => ProviderIdentifier.Same(p.Id, productId));
                return new TargetRead(read.Call, product is null ? null : ToTargetStatus(product.Status));
            });
    }

    private static PlatformTargetStatus ToTargetStatus(PlatformBranchStatus status) => status switch
    {
        PlatformBranchStatus.Open => PlatformTargetStatus.Open,
        PlatformBranchStatus.Closed => PlatformTargetStatus.Closed,
        _ => PlatformTargetStatus.Unrecognized
    };

    private static PlatformTargetStatus ToTargetStatus(PlatformSaleStatus status) => status switch
    {
        PlatformSaleStatus.Active => PlatformTargetStatus.Active,
        PlatformSaleStatus.Passive => PlatformTargetStatus.Passive,
        _ => PlatformTargetStatus.Unrecognized
    };

    /// <summary>
    /// The stored key of one press: the caller's key bound to the user, the connection, the target and its status, so a
    /// repeated press finds its own command and nothing else. Base64 of SHA-256, 44 characters.
    /// </summary>
    internal static string StoredIdempotencyKey(CommandInput input)
    {
        var material = string.Join(
            '\n',
            "Wasla.PlatformCommand",
            input.UserId.ToString("D"),
            input.ConnectionId.ToString("D"),
            ((int)input.Kind).ToString(System.Globalization.CultureInfo.InvariantCulture),
            input.ProductId ?? string.Empty,
            ((int)input.TargetStatus).ToString(System.Globalization.CultureInfo.InvariantCulture),
            input.IdempotencyKey);
        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    private async Task<PlatformCommandResult?> RepeatAsync(TenantDbContext db, string key, CancellationToken ct)
    {
        var command = await db.PlatformCommands.AsNoTracking().FirstOrDefaultAsync(c => c.IdempotencyKey == key, ct).ConfigureAwait(false);
        if (command is null)
            return null;

        _logger.LogInformation(
            "Platform command repeated: returning the recorded command. CommandId={CommandId} ConnectionId={ConnectionId} Status={Status}",
            command.Id,
            command.ConnectionId,
            command.Status);
        return await ResultForAsync(db, command, isRepeat: true, ct).ConfigureAwait(false);
    }

    // ---- Step 4: already there? -------------------------------------------------------------------------------------

    private async Task<CheckReadResult> CheckAlreadyInTargetAsync(
        TenantDbContext db,
        PlatformConnection connection,
        CommandTarget target,
        string targetId,
        PlatformTargetStatus desired,
        CancellationToken ct)
    {
        var state = await db.PlatformTargetStates
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.ConnectionId == connection.Id && s.TargetKind == target.Kind && s.ProviderTargetId == targetId, ct)
            .ConfigureAwait(false);

        // Only an InSync row of the current store whose observed state is the target: a row of an earlier store is never
        // the current store's state.
        if (state is null
            || state.Reconciliation != PlatformTargetReconciliation.InSync
            || state.ObservedStatus != desired
            || !ProviderIdentifier.Same(state.StoreIdSnapshot, connection.StoreId))
            return default;

        TargetRead read;
        try
        {
            read = await target.Read(connection.ToProviderContext(_secretManager), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // A failed check read does not skip the write.
            _logger.LogWarning(
                ex,
                "Platform command check read failed before sending; the write follows. ConnectionId={ConnectionId} TargetKind={TargetKind}",
                connection.Id,
                target.Kind);
            return default;
        }

        var nowUtc = Now();
        if (read.Status is not { } observed)
            return default;

        if (observed != desired)
            return new CheckReadResult(null, new Observation(observed, nowUtc));

        await db.PlatformTargetStates
            .Where(s => s.Id == state.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.ObservedStatus, observed)
                .SetProperty(x => x.ObservedAt, nowUtc)
                .SetProperty(x => x.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false);

        _logger.LogInformation(
            "Platform command not needed: the provider already shows the target. ConnectionId={ConnectionId} TargetKind={TargetKind} TargetStatus={TargetStatus}",
            connection.Id,
            target.Kind,
            desired);
        return new CheckReadResult(
            new PlatformCommandResult(PlatformCommandAnswer.AlreadyInTarget, Observed: new PlatformTargetObservation(observed, nowUtc)),
            null);
    }

    // ---- Step 5: record ---------------------------------------------------------------------------------------------

    private async Task<RecordResult> RecordAsync(
        TenantDbContext db,
        CommandInput input,
        PlatformConnection connection,
        string targetId,
        string key,
        Observation? checkRead,
        CancellationToken ct)
    {
        // Under the lock only this request records for the connection. A target row inserted meanwhile by another writer
        // (the Worker's branch observation) is a duplicate key: read the row again and record once more.
        for (var attempt = 1; ; attempt++)
        {
            db.ChangeTracker.Clear();
            var nowUtc = Now();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            var state = await db.PlatformTargetStates
                .FirstOrDefaultAsync(s => s.ConnectionId == connection.Id && s.TargetKind == input.Kind && s.ProviderTargetId == targetId, ct)
                .ConfigureAwait(false);
            if (state is null)
            {
                state = new PlatformTargetState
                {
                    ConnectionId = connection.Id,
                    TargetKind = input.Kind,
                    ProviderTargetId = targetId,
                    StoreIdSnapshot = connection.StoreId,
                    CreatedAt = nowUtc,
                    UpdatedAt = nowUtc
                };
                db.PlatformTargetStates.Add(state);
            }
            else if (!ProviderIdentifier.Same(state.StoreIdSnapshot, connection.StoreId))
            {
                // The row was written under an earlier store: its observation is not this store's.
                state.ObservedStatus = null;
                state.ObservedAt = null;
            }

            state.StoreIdSnapshot = connection.StoreId;
            state.DesiredVersion += 1;
            state.DesiredStatus = input.TargetStatus;
            state.DesiredByUserId = input.UserId;
            state.DesiredAt = nowUtc;
            if (checkRead is { } observed)
            {
                state.ObservedStatus = observed.Status;
                state.ObservedAt = observed.At;
            }

            state.Reconciliation = PlatformTargetReconciliation.Pending;

            // Older commands of the target whose work is still open stop: a Pending one never sends, an Unknown one in its
            // window is no longer read. An Unknown command whose window ended is final and keeps its status.
            await db.PlatformCommands
                .Where(c => c.ConnectionId == connection.Id
                            && c.TargetKind == input.Kind
                            && c.ProviderTargetId == targetId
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
                TargetKind = input.Kind,
                ProviderTargetId = targetId,
                TargetStatus = input.TargetStatus,
                DesiredVersion = state.DesiredVersion,
                IdempotencyKey = key,
                StoreIdSnapshot = connection.StoreId,
                SupplierIdSnapshot = connection.SupplierId,
                Status = PlatformCommandStatus.Pending,
                RequestedByUserId = input.UserId,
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
                if (await RepeatAsync(db, key, ct).ConfigureAwait(false) is { } repeat)
                    return new RecordResult(null, repeat);
                if (attempt >= 2)
                    throw;
                continue;
            }

            db.ChangeTracker.Clear();
            _logger.LogInformation(
                "Platform command recorded. CommandId={CommandId} ConnectionId={ConnectionId} TargetKind={TargetKind} TargetStatus={TargetStatus} DesiredVersion={DesiredVersion}",
                command.Id,
                command.ConnectionId,
                command.TargetKind,
                command.TargetStatus,
                command.DesiredVersion);
            return new RecordResult(command, null);
        }
    }

    // ---- Steps 6 and 7: send once, read back once, record ----------------------------------------------------------

    private async Task<PlatformCommandResult> SendAndVerifyAsync(TenantDbContext db, PlatformCommand command, CommandTarget target, CancellationToken ct)
    {
        // Is this command still the target's latest request?
        var version = await db.PlatformTargetStates
            .AsNoTracking()
            .Where(s => s.ConnectionId == command.ConnectionId && s.TargetKind == command.TargetKind && s.ProviderTargetId == command.ProviderTargetId)
            .Select(s => (int?)s.DesiredVersion)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (version != command.DesiredVersion)
        {
            await EndPendingAsync(db, command, PlatformCommandStatus.Superseded, PlatformCommandOutcomes.Superseded, ct).ConfigureAwait(false);
            return await ReloadResultAsync(db, command.Id, ct).ConfigureAwait(false);
        }

        // Does the connection still have the store of the snapshot (WAS-241)? Otherwise nothing goes to the old store.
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
                "Platform command cancelled before sending: {Outcome}. Nothing was sent. CommandId={CommandId} ConnectionId={ConnectionId}",
                notSendable,
                command.Id,
                command.ConnectionId);
            await EndPendingAsync(db, command, PlatformCommandStatus.Cancelled, notSendable, ct).ConfigureAwait(false);
            return await ReloadResultAsync(db, command.Id, ct).ConfigureAwait(false);
        }

        var sendingAt = Now();
        var marked = await db.PlatformCommands
            .Where(c => c.Id == command.Id && c.Status == PlatformCommandStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.Status, PlatformCommandStatus.Sending)
                .SetProperty(c => c.UpdatedAt, sendingAt), ct)
            .ConfigureAwait(false);
        if (marked <= 0)
            return await ReloadResultAsync(db, command.Id, ct).ConfigureAwait(false);

        // Exactly one write. The client bounds it with its own request timeout; it is never repeated.
        PlatformCallResult? write = null;
        try
        {
            write = await target.Write(connection!.ToProviderContext(_secretManager), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (OrderAutoApprovePolicy.CertainlyNotSent(ex))
        {
            _logger.LogWarning(
                ex,
                "Platform command write refused by the client before sending; nothing was sent. CommandId={CommandId} ConnectionId={ConnectionId}",
                command.Id,
                command.ConnectionId);
            return await CompleteAsync(db, command, target.Platform, Completion.NotSent(), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // It cannot be told whether the request left: read the provider back, as after a timeout.
            _logger.LogWarning(
                ex,
                "Platform command write ended with an exception; its result is read back. CommandId={CommandId} ConnectionId={ConnectionId}",
                command.Id,
                command.ConnectionId);
        }

        var writeOutcome = write?.Outcome ?? PlatformCallOutcome.Unknown;
        var writeDetail = write is null ? "PlatformCommand.Write.Exception" : DetailKey("Write", write);
        switch (writeOutcome)
        {
            case PlatformCallOutcome.Throttled:
                return await CompleteAsync(db, command, target.Platform, Completion.Failed(PlatformCommandOutcomes.Throttled, write, writeDetail), ct).ConfigureAwait(false);
            case PlatformCallOutcome.AuthFailed:
                return await CompleteAsync(db, command, target.Platform, Completion.Failed(PlatformCommandOutcomes.AuthFailed, write, writeDetail), ct).ConfigureAwait(false);
            case PlatformCallOutcome.NotSupported:
                return await CompleteAsync(db, command, target.Platform, Completion.Failed(PlatformCommandOutcomes.NotSupported, write, writeDetail), ct).ConfigureAwait(false);
            case PlatformCallOutcome.Rejected:
                return await CompleteAsync(db, command, target.Platform, Completion.Failed(PlatformCommandOutcomes.Rejected, write, writeDetail), ct).ConfigureAwait(false);
        }

        // 2xx, timeout, dropped connection, 5xx or 409: read back. Verification attempt 1 of the window, never to the old
        // store.
        var current = await LoadConnectionAsync(db, command.ConnectionId, ct).ConfigureAwait(false);
        if (current is null || !OrderStoreIdentity.SameStore(command.StoreIdSnapshot, command.SupplierIdSnapshot, current))
        {
            var outcome = current is null ? PlatformCommandOutcomes.ConnectionRemoved : PlatformCommandOutcomes.StoreChanged;
            _logger.LogWarning(
                "Platform command not read back: {Outcome}. Nothing is read from the old store. CommandId={CommandId} ConnectionId={ConnectionId}",
                outcome,
                command.Id,
                command.ConnectionId);
            return await CompleteAsync(db, command, target.Platform, Completion.Cancelled(outcome, write), ct).ConfigureAwait(false);
        }

        TargetRead? read = null;
        string readDetail;
        try
        {
            read = await target.Read(current.ToProviderContext(_secretManager), CancellationToken.None).ConfigureAwait(false);
            readDetail = read.Value.Status is null
                ? (read.Value.Call.IsSuccess ? "PlatformCommand.ReadBack.TargetMissing" : DetailKey("ReadBack", read.Value.Call))
                : "PlatformCommand.ReadBack.NotInTarget";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Platform command read-back failed. CommandId={CommandId} ConnectionId={ConnectionId}",
                command.Id,
                command.ConnectionId);
            readDetail = "PlatformCommand.ReadBack.Exception";
        }

        var readAt = Now();
        var readStatus = read?.Status;
        if (readStatus == command.TargetStatus)
            return await CompleteAsync(db, command, target.Platform, Completion.Verified(write, readStatus.Value, readAt), ct).ConfigureAwait(false);

        if (writeOutcome == PlatformCallOutcome.Conflict && readStatus is { } other && other != PlatformTargetStatus.Unrecognized)
            return await CompleteAsync(db, command, target.Platform, Completion.Conflict(write, other, readAt, writeDetail), ct).ConfigureAwait(false);

        // Unconfirmed. A read-back answered 401, 403 or plain-text 404 ends the window at once: no later read can succeed.
        var windowEnded = read?.Call.Outcome is PlatformCallOutcome.AuthFailed or PlatformCallOutcome.NotSupported;
        var detail = writeOutcome == PlatformCallOutcome.Succeeded ? readDetail : writeDetail;
        return await CompleteAsync(db, command, target.Platform, Completion.Unknown(write, readStatus, readAt, windowEnded, detail), ct).ConfigureAwait(false);
    }

    /// <summary>Ends a command that sent nothing, while it is still Pending, and marks its target if it is the latest.</summary>
    private async Task EndPendingAsync(TenantDbContext db, PlatformCommand command, PlatformCommandStatus status, string outcome, CancellationToken ct)
    {
        var nowUtc = Now();
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var rows = await db.PlatformCommands
            .Where(c => c.Id == command.Id && c.Status == PlatformCommandStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.Status, status)
                .SetProperty(c => c.Outcome, outcome)
                .SetProperty(c => c.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false);
        if (rows > 0 && status == PlatformCommandStatus.Cancelled)
            await MarkTargetAsync(db, command, PlatformTargetReconciliation.Failed, null, nowUtc, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Records the command's result, its target's reconciliation and, for a failure or an unconfirmed result, one
    /// <see cref="IntegrationError"/>, in one transaction, while the command is still Sending.
    /// </summary>
    private async Task<PlatformCommandResult> CompleteAsync(
        TenantDbContext db,
        PlatformCommand command,
        FoodPlatform platform,
        Completion completion,
        CancellationToken ct)
    {
        var nowUtc = Now();
        var unknownAt = completion.Status == PlatformCommandStatus.Unknown ? nowUtc : (DateTime?)null;
        var attempts = completion.ReadAttempted ? 1 : 0;
        var nextReadAt = completion.Status == PlatformCommandStatus.Unknown && !completion.WindowEnded
            ? PlatformCommandWindow.NextReadAt(nowUtc, attempts)
            : null;
        var readBackStatus = completion.ReadBackStatus;
        DateTime? readBackAt = readBackStatus is null ? null : completion.ReadAt;
        var statusCode = completion.Write?.StatusCode;

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var rows = await db.PlatformCommands
            .Where(c => c.Id == command.Id && c.Status == PlatformCommandStatus.Sending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.Status, completion.Status)
                .SetProperty(c => c.Outcome, completion.Outcome)
                .SetProperty(c => c.ProviderStatusCode, statusCode)
                .SetProperty(c => c.LastError, completion.Detail)
                .SetProperty(c => c.ReadBackStatus, readBackStatus)
                .SetProperty(c => c.ReadBackAt, readBackAt)
                .SetProperty(c => c.UnknownAt, unknownAt)
                .SetProperty(c => c.VerificationAttempts, attempts)
                .SetProperty(c => c.NextReadAt, nextReadAt)
                .SetProperty(c => c.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false);
        if (rows <= 0)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            _logger.LogWarning(
                "Platform command result not recorded: the command left Sending meanwhile. CommandId={CommandId} Result={Status}",
                command.Id,
                completion.Status);
            return await ReloadResultAsync(db, command.Id, ct).ConfigureAwait(false);
        }

        var reconciliation = completion.Status switch
        {
            PlatformCommandStatus.Verified => PlatformTargetReconciliation.InSync,
            PlatformCommandStatus.Unknown => PlatformTargetReconciliation.Unknown,
            _ => PlatformTargetReconciliation.Failed
        };
        var observed = readBackStatus is { } seen ? new Observation(seen, completion.ReadAt) : (Observation?)null;
        await MarkTargetAsync(db, command, reconciliation, observed, nowUtc, ct).ConfigureAwait(false);

        if (completion.Status is PlatformCommandStatus.Failed or PlatformCommandStatus.Unknown
            || completion.Outcome == PlatformCommandOutcomes.NotSent)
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

        if (completion.Status == PlatformCommandStatus.Verified)
        {
            _logger.LogInformation(
                "Platform command verified. CommandId={CommandId} ConnectionId={ConnectionId} TargetKind={TargetKind} TargetStatus={TargetStatus}",
                command.Id,
                command.ConnectionId,
                command.TargetKind,
                command.TargetStatus);
        }
        else
        {
            _logger.LogWarning(
                "Platform command ended {Status}: {Outcome} ({Detail}). CommandId={CommandId} ConnectionId={ConnectionId} TargetKind={TargetKind} TargetStatus={TargetStatus} ProviderStatusCode={ProviderStatusCode} ReadBackStatus={ReadBackStatus}",
                completion.Status,
                completion.Outcome,
                completion.Detail,
                command.Id,
                command.ConnectionId,
                command.TargetKind,
                command.TargetStatus,
                statusCode,
                readBackStatus);
        }

        return await ReloadResultAsync(db, command.Id, ct).ConfigureAwait(false);
    }

    /// <summary>The target's reconciliation (and a fresh observation), only while this command is its latest request.</summary>
    private static Task<int> MarkTargetAsync(
        TenantDbContext db,
        PlatformCommand command,
        PlatformTargetReconciliation reconciliation,
        Observation? observed,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var rows = db.PlatformTargetStates.Where(s =>
            s.ConnectionId == command.ConnectionId
            && s.TargetKind == command.TargetKind
            && s.ProviderTargetId == command.ProviderTargetId
            && s.DesiredVersion == command.DesiredVersion);

        if (observed is { } seen)
        {
            return rows.ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Reconciliation, reconciliation)
                .SetProperty(x => x.ObservedStatus, seen.Status)
                .SetProperty(x => x.ObservedAt, seen.At)
                .SetProperty(x => x.UpdatedAt, nowUtc), ct);
        }

        return rows.ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Reconciliation, reconciliation)
            .SetProperty(x => x.UpdatedAt, nowUtc), ct);
    }

    private async Task<PlatformCommandResult> ReloadResultAsync(TenantDbContext db, Guid commandId, CancellationToken ct)
    {
        var command = await db.PlatformCommands.AsNoTracking().FirstAsync(c => c.Id == commandId, ct).ConfigureAwait(false);
        return await ResultForAsync(db, command, isRepeat: false, ct).ConfigureAwait(false);
    }

    private static async Task<PlatformCommandResult> ResultForAsync(TenantDbContext db, PlatformCommand command, bool isRepeat, CancellationToken ct)
    {
        var state = await db.PlatformTargetStates
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.ConnectionId == command.ConnectionId
                                      && s.TargetKind == command.TargetKind
                                      && s.ProviderTargetId == command.ProviderTargetId, ct)
            .ConfigureAwait(false);

        // The last observed state of the command's store only, never the desired one.
        var observed = state is { ObservedStatus: { } status, ObservedAt: { } at }
                       && ProviderIdentifier.Same(state.StoreIdSnapshot, command.StoreIdSnapshot)
            ? new PlatformTargetObservation(status, at)
            : null;

        return new PlatformCommandResult(
            PlatformCommandAnswer.CommandRecorded,
            new PlatformCommandSummary(
                command.Id,
                command.ConnectionId,
                command.TargetKind,
                command.ProviderTargetId,
                command.TargetStatus,
                command.Status,
                command.Outcome,
                command.ReadBackStatus,
                command.ReadBackAt,
                command.CreatedAt),
            observed,
            isRepeat);
    }

    /// <summary>A dotted key for a call that did not succeed, from the library's classification only.</summary>
    private static string DetailKey(string stage, PlatformCallResult result) =>
        $"PlatformCommand.{stage}.{result.Outcome}.{result.Failure}";

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    // ---- Types ------------------------------------------------------------------------------------------------------

    internal sealed record CommandInput(
        Guid TenantId,
        Guid ConnectionId,
        Guid UserId,
        PlatformTargetKind Kind,
        string? ProductId,
        PlatformTargetStatus TargetStatus,
        string IdempotencyKey);

    private sealed record CommandTarget(
        FoodPlatform Platform,
        PlatformTargetKind Kind,
        PlatformTargetStatus Status,
        Func<ProviderConnectionContext, CancellationToken, Task<PlatformCallResult>> Write,
        Func<ProviderConnectionContext, CancellationToken, Task<TargetRead>> Read);

    /// <summary>One read of the target: its status, or null when the read failed or did not show the target.</summary>
    private readonly record struct TargetRead(PlatformCallResult Call, PlatformTargetStatus? Status);

    private readonly record struct Observation(PlatformTargetStatus Status, DateTime At);

    private readonly record struct CheckReadResult(PlatformCommandResult? AlreadyThere, Observation? Observed);

    private sealed record RecordResult(PlatformCommand? Command, PlatformCommandResult? Repeat);

    private sealed record Completion(
        PlatformCommandStatus Status,
        string Outcome,
        PlatformCallResult? Write,
        bool ReadAttempted,
        PlatformTargetStatus? ReadBackStatus,
        DateTime ReadAt,
        bool WindowEnded,
        string? Detail)
    {
        public static Completion NotSent() =>
            new(PlatformCommandStatus.Cancelled, PlatformCommandOutcomes.NotSent, null, false, null, default, false, "PlatformCommand.Write.NotSent");

        public static Completion Failed(string outcome, PlatformCallResult? write, string detail) =>
            new(PlatformCommandStatus.Failed, outcome, write, false, null, default, false, detail);

        public static Completion Cancelled(string outcome, PlatformCallResult? write) =>
            new(PlatformCommandStatus.Cancelled, outcome, write, false, null, default, false, null);

        public static Completion Verified(PlatformCallResult? write, PlatformTargetStatus read, DateTime readAt) =>
            new(PlatformCommandStatus.Verified, PlatformCommandOutcomes.Verified, write, true, read, readAt, false, null);

        public static Completion Conflict(PlatformCallResult? write, PlatformTargetStatus read, DateTime readAt, string detail) =>
            new(PlatformCommandStatus.Failed, PlatformCommandOutcomes.Conflict, write, true, read, readAt, false, detail);

        public static Completion Unknown(PlatformCallResult? write, PlatformTargetStatus? read, DateTime readAt, bool windowEnded, string detail) =>
            new(PlatformCommandStatus.Unknown, PlatformCommandOutcomes.Unconfirmed, write, true, read, readAt, windowEnded, detail);
    }
}
