using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Security;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Refunds;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Infrastructure.Refunds;

/// <summary>The waits between an answer without a result and its next readings; a test makes them short.</summary>
public class OrderRefundAnswerPauses
{
    public virtual Task WaitAsync(TimeSpan pause) => Task.Delay(pause);
}

/// <summary>
/// Answers a refund request on its platform (WAS-379), under a claim of its own (<see cref="OrderRefundAnswerLock"/>):
/// <list type="number">
/// <item>The request is read from the platform. Nothing is sent unless exactly the products the person answered still wait,
/// for the amount they were shown, and the time is not up.</item>
/// <item>The rejections go first, one call for each reason, and the request is read again after each. The rest is accepted
/// only when all of them took effect and it still waits, so a surprise never gives money away.</item>
/// </list>
/// What is about to be sent is stored first, with who answered, so a stopped process leaves "unclear" and never a silent
/// answer. No call is repeated: only a read settles one without a result, here or in the Worker's next round.
/// </summary>
internal sealed class OrderRefundAnswerService(
    ITenantDbContextFactory tenants,
    ITenantProductReader products,
    IEnumerable<IPlatformRefundClient> clients,
    OrderRefundRecorder recorder,
    ISecretManager secretManager,
    IOptions<OrderRefundOptions> options,
    TimeProvider time,
    ILogger<OrderRefundAnswerService> logger,
    OrderRefundAnswerPauses? pauses = null) : IOrderRefundAnswerService
{
    /// <summary>The first reading follows at once; these wait for a platform that answered late.</summary>
    private static readonly TimeSpan[] ReadsAgainAfter = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];

    private readonly OrderRefundAnswerPauses _pauses = pauses ?? new OrderRefundAnswerPauses();

    public async Task<OrderRefundAnswerOutcome> AnswerAsync(Guid tenantId, OrderRefundAnswerCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!options.Value.Enabled || !await products.IsActiveOrdersTenantAsync(tenantId, ct).ConfigureAwait(false))
            return OrderRefundAnswerOutcome.NotOffered;

        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        await using var claim = await OrderRefundAnswerLock.TryAcquireAsync(db, command.RequestId, ct).ConfigureAwait(false);
        var outcome = claim is null ? OrderRefundAnswerOutcome.Busy : await AnswerClaimedAsync(db, tenantId, command, ct).ConfigureAwait(false);
        logger.LogInformation(
            "Refund request answered from Wasla. TenantId={TenantId} RequestId={RequestId} Accepted={Accepted} Rejected={Rejected} Outcome={Outcome}",
            tenantId,
            command.RequestId,
            command.Items.Count(item => item.Answer == OrderRefundAnswer.Accept),
            command.Items.Count(item => item.Answer == OrderRefundAnswer.Reject),
            outcome);
        return outcome;
    }

    private async Task<OrderRefundAnswerOutcome> AnswerClaimedAsync(TenantDbContext db, Guid tenantId, OrderRefundAnswerCommand command, CancellationToken ct)
    {
        var request = await LoadAsync(db, command.RequestId, ct).ConfigureAwait(false);
        if (request is null || request.OrderId != command.OrderId)
            return OrderRefundAnswerOutcome.NotOffered;
        if (!IsWhole(command, request.Platform))
            return OrderRefundAnswerOutcome.Invalid;

        var client = clients.FirstOrDefault(c => c.Platform == request.Platform.ToProviderPlatform());
        var connection = await db.PlatformConnections.AsNoTracking().FirstOrDefaultAsync(c => c.IsActive && c.Platform == request.Platform, ct).ConfigureAwait(false);
        if (client is null || connection is null)
            return OrderRefundAnswerOutcome.NotOffered;
        if (IsTimeUp(request))
            return OrderRefundAnswerOutcome.TimeIsUp;

        var exchange = new Exchange(db, tenantId, client, connection, connection.ToProviderContext(secretManager), request.ExternalRequestId, QueryOf(request));
        if (!await ReadAsync(exchange, ct).ConfigureAwait(false))
            return OrderRefundAnswerOutcome.NotReached;

        request = (await LoadAsync(db, command.RequestId, ct).ConfigureAwait(false))!;
        if (Refusal(request, command) is { } refusal)
            return refusal;

        // From here on nothing follows the browser's request: a closed page must not cut an answer in half.
        var calls = command.Items.Where(item => item.Answer == OrderRefundAnswer.Reject).GroupBy(item => item.ReasonCode).OrderBy(reason => reason.Key)
            .Select(reason => (Reason: reason.Key, Items: reason.Select(item => item.ItemId).ToList()))
            .ToList();
        if (command.Items.Where(item => item.Answer == OrderRefundAnswer.Accept).Select(item => item.ItemId).ToList() is { Count: > 0 } accepted)
            calls.Add((null, accepted));
        foreach (var (reason, items) in calls)
        {
            if (!await GiveAsync(exchange, command, items, reason).ConfigureAwait(false))
                break;
        }

        return OutcomeOf((await LoadAsync(db, command.RequestId, CancellationToken.None).ConfigureAwait(false))!, command);
    }

    /// <summary>A list that still has the request after it was answered.</summary>
    private static PlatformRefundQuery QueryOf(OrderRefundRequest request) => request.OrderNumber is { } number
        ? PlatformRefundQuery.OfOrder(number)
        : PlatformRefundQuery.OpenedSince(request.OpenedAt.AddMinutes(-1));

    /// <summary>Every product once, a rejection with a reason the platform offers and an acceptance without one.</summary>
    private static bool IsWhole(OrderRefundAnswerCommand command, FoodPlatform platform) =>
        command.Items.Count > 0
        && command.Items.Select(item => item.ItemId).Distinct().Count() == command.Items.Count
        && (command.Note?.Length ?? 0) <= OrderRefundRules.MaxNoteLength
        && command.Items.All(item => item.Answer switch
        {
            OrderRefundAnswer.Accept => item.ReasonCode is null,
            OrderRefundAnswer.Reject => item.ReasonCode is { } reason && OrderRefundRules.RejectReasons(platform).Contains(reason),
            _ => false
        });

    /// <summary>Why nothing may be sent after the platform was read, or null.</summary>
    private OrderRefundAnswerOutcome? Refusal(OrderRefundRequest request, OrderRefundAnswerCommand command)
    {
        var waiting = request.Items.Where(item => item.State == OrderRefundItemState.WaitingForRestaurant).ToList();
        if (waiting.Count == 0)
            return OrderRefundAnswerOutcome.AlreadyAnswered;
        if (waiting.Any(item => item.AnswerState == OrderRefundAnswerState.StoreMoved))
            return OrderRefundAnswerOutcome.StoreMoved;
        // An earlier answer may still arrive.
        if (waiting.Any(item => item.AnswerState == OrderRefundAnswerState.Unclear))
            return OrderRefundAnswerOutcome.Unclear;
        if (!waiting.Select(item => item.Id).ToHashSet().SetEquals(command.Items.Select(item => item.ItemId)))
            return OrderRefundAnswerOutcome.Changed;

        var accepted = command.Items.Where(item => item.Answer == OrderRefundAnswer.Accept).Select(item => item.ItemId).ToHashSet();
        var amount = request.Settlement == OrderRefundSettlement.ProductSentAgain
            ? null
            : OrderRefundRules.AmountOf(waiting.Where(item => accepted.Contains(item.Id)).Select(item => item.Amount));
        if (amount != command.AmountShown)
            return OrderRefundAnswerOutcome.Changed;

        return IsTimeUp(request) ? OrderRefundAnswerOutcome.TimeIsUp : null;
    }

    /// <summary>One call for these products. True when a read showed that every one of them was decided as answered.</summary>
    private async Task<bool> GiveAsync(Exchange exchange, OrderRefundAnswerCommand command, List<Guid> itemIds, int? reason)
    {
        var request = (await LoadAsync(exchange.Db, command.RequestId, CancellationToken.None).ConfigureAwait(false))!;
        var items = request.Items.Where(item => itemIds.Contains(item.Id)).ToList();
        // The answer before this one was read back: what it changed besides its own products stops the rest. So does an answer
        // that someone else has on its way, which only a lost claim allows.
        if (items.Count != itemIds.Count || items.Any(item => item.State != OrderRefundItemState.WaitingForRestaurant || item.AnswerState == OrderRefundAnswerState.Unclear))
            return false;

        foreach (var item in items)
        {
            item.Answer = reason is null ? OrderRefundAnswer.Accept : OrderRefundAnswer.Reject;
            item.AnswerReasonCode = reason;
            item.AnswerState = OrderRefundAnswerState.Unclear;
            item.AnswerSentAt = Now();
            item.AnsweredByUserId = command.AnsweredByUserId;
        }
        await exchange.Db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);

        var externalIds = items.Select(item => item.ExternalItemId).ToList();
        PlatformCallResult? call = null;
        try
        {
            call = reason is { } reasonId
                ? await exchange.Client.RejectAsync(exchange.Context, exchange.RequestId, externalIds, reasonId, command.Note, CancellationToken.None).ConfigureAwait(false)
                : await exchange.Client.AcceptAsync(exchange.Context, exchange.RequestId, externalIds, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A client throws only before anything is sent.
            logger.LogWarning("A refund answer could not be sent. TenantId={TenantId} RequestId={RequestId} ExceptionType={ExceptionType}", exchange.TenantId, command.RequestId, ex.GetType().Name);
        }

        // Only a clear refusal settles an answer without a read.
        var refused = call?.Outcome switch
        {
            null or PlatformCallOutcome.Rejected or PlatformCallOutcome.AuthFailed or PlatformCallOutcome.Throttled => OrderRefundAnswerState.NotGiven,
            PlatformCallOutcome.NotSupported => OrderRefundAnswerState.StoreMoved,
            _ => (OrderRefundAnswerState?)null
        };
        if (refused is { } state)
        {
            foreach (var item in items)
                item.AnswerState = state;
            await exchange.Db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }

        // Nothing changed at the platform, and a read would hold the claim through the whole pause of a throttled one.
        if (call is null or { Outcome: PlatformCallOutcome.Throttled })
            return false;

        for (var again = 0; ; again++)
        {
            await ReadAsync(exchange, CancellationToken.None).ConfigureAwait(false);
            request = (await LoadAsync(exchange.Db, command.RequestId, CancellationToken.None).ConfigureAwait(false))!;
            items = request.Items.Where(item => itemIds.Contains(item.Id)).ToList();
            var waits = items.Any(item => item is { AnswerState: OrderRefundAnswerState.Unclear, State: OrderRefundItemState.WaitingForRestaurant });
            if (!waits || again == ReadsAgainAfter.Length)
                return items.All(item => item.AnswerState == OrderRefundAnswerState.Given);
            await _pauses.WaitAsync(ReadsAgainAfter[again]).ConfigureAwait(false);
        }
    }

    /// <summary>Reads the request from the platform and stores what it says. False when it could not be read or is not the store's.</summary>
    private async Task<bool> ReadAsync(Exchange exchange, CancellationToken ct)
    {
        try
        {
            var readAt = Now();
            var read = await exchange.Client.ReadAsync(exchange.Context, exchange.Query, ct).ConfigureAwait(false);
            if (read.Value?.Requests.LastOrDefault(r => string.Equals(r.Id, exchange.RequestId, StringComparison.OrdinalIgnoreCase)) is not { } reported)
                return false;

            exchange.Db.ChangeTracker.Clear();
            var recorded = await recorder.RecordAsync(exchange.Db, exchange.Connection, exchange.Client, [reported], Now(), readAt, ct).ConfigureAwait(false);
            return recorded.OtherStore == 0;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("A refund request could not be read for its answer. TenantId={TenantId} ExceptionType={ExceptionType}", exchange.TenantId, ex.GetType().Name);
            return false;
        }
    }

    private static async Task<OrderRefundRequest?> LoadAsync(TenantDbContext db, Guid requestId, CancellationToken ct)
    {
        // The Worker may have written meanwhile.
        db.ChangeTracker.Clear();
        return await db.OrderRefundRequests.Include(request => request.Items).FirstOrDefaultAsync(request => request.Id == requestId, ct).ConfigureAwait(false);
    }

    private static OrderRefundAnswerOutcome OutcomeOf(OrderRefundRequest request, OrderRefundAnswerCommand command)
    {
        var ids = command.Items.Select(item => item.ItemId).ToHashSet();
        var items = request.Items.Where(item => ids.Contains(item.Id)).ToList();
        var given = items.Count(item => item.AnswerState == OrderRefundAnswerState.Given);
        if (given == items.Count)
            return OrderRefundAnswerOutcome.Done;
        if (items.Any(item => item is { AnswerState: OrderRefundAnswerState.Unclear }))
            return OrderRefundAnswerOutcome.Unclear;
        if (given > 0)
            return OrderRefundAnswerOutcome.Partly;
        if (items.Any(item => item.AnswerState == OrderRefundAnswerState.StoreMoved))
            return OrderRefundAnswerOutcome.StoreMoved;
        return items.Any(item => item.State == OrderRefundItemState.WaitingForRestaurant) ? OrderRefundAnswerOutcome.Refused : OrderRefundAnswerOutcome.AlreadyAnswered;
    }

    private bool IsTimeUp(OrderRefundRequest request) => OrderRefundRules.AnswerBy(request.Platform, request.OpenedAt, request.CreatedAt) is not { } answerBy || answerBy <= Now();

    private DateTime Now() => time.GetUtcNow().UtcDateTime;

    private sealed record Exchange(
        TenantDbContext Db,
        Guid TenantId,
        IPlatformRefundClient Client,
        PlatformConnection Connection,
        ProviderConnectionContext Context,
        string RequestId,
        PlatformRefundQuery Query);
}
