using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Realtime;

namespace Wasla.Infrastructure.Services;

public sealed class TenantOrderSettingsService : ITenantOrderSettingsService
{
    private static readonly Guid SingletonId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly ITenantDbContextFactory _dbFactory;
    private readonly IValidator<UpdateTenantOrderSettingsCommand> _validator;
    private readonly ITenantChangeNotifier _notifier;
    private readonly TimeProvider _time;
    private readonly ILogger<TenantOrderSettingsService> _logger;

    public TenantOrderSettingsService(
        ITenantDbContextFactory dbFactory,
        IValidator<UpdateTenantOrderSettingsCommand> validator,
        ITenantChangeNotifier notifier,
        TimeProvider time,
        ILogger<TenantOrderSettingsService> logger)
    {
        _dbFactory = dbFactory;
        _validator = validator;
        _notifier = notifier;
        _time = time;
        _logger = logger;
    }

    public async Task<TenantOrderSettingsResult> GetAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        var row = await db.TenantOperationalSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == SingletonId, ct)
            .ConfigureAwait(false);

        if (row is null)
        {
            _logger.LogDebug(
                "Order settings row missing; returning defaults. TenantId={TenantId}",
                tenantId);
            return DefaultResult();
        }

        _logger.LogDebug(
            "Order settings loaded. TenantId={TenantId}, AutoApproveNewOrders={AutoApproveNewOrders}, AutoPrintReceiptOnAutoApprove={AutoPrintReceiptOnAutoApprove}, ReceiptPrintCopyCount={ReceiptPrintCopyCount}",
            tenantId,
            row.AutoApproveNewOrders,
            row.AutoPrintReceiptOnAutoApprove,
            row.ReceiptPrintCopyCount);

        return Map(row);
    }

    public async Task<TenantOrderSettingsResult> UpdateAsync(
        Guid tenantId,
        UpdateTenantOrderSettingsCommand command,
        CancellationToken ct)
    {
        await _validator.ValidateAndThrowAsync(command, ct).ConfigureAwait(false);

        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        var row = await db.TenantOperationalSettings
            .FirstOrDefaultAsync(x => x.Id == SingletonId, ct)
            .ConfigureAwait(false);

        if (row is null)
        {
            row = new TenantOperationalSettings
            {
                Id = SingletonId,
                CreatedAt = DateTime.UtcNow
            };
            db.TenantOperationalSettings.Add(row);
        }

        // What open Live Screens show now; a tenant without a row has both off, as a new row does.
        var automationBefore = (row.AutoApproveNewOrders, row.AutoPrintReceiptOnAutoApprove);

        // Only what was sent. For a stored row, EF writes the changed columns only, as for the numbering below.
        row.AutoApproveNewOrders = command.AutoApproveNewOrders ?? row.AutoApproveNewOrders;
        row.AutoPrintReceiptOnAutoApprove = command.AutoPrintReceiptOnAutoApprove ?? row.AutoPrintReceiptOnAutoApprove;
        row.ReceiptPrintCopyCount = command.ReceiptPrintCopyCount ?? row.ReceiptPrintCopyCount;
        row.TrendyolGoPreparationMinutes = command.TrendyolGoPreparationMinutes ?? row.TrendyolGoPreparationMinutes;
        row.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        _logger.LogInformation(
            "Order settings updated. TenantId={TenantId}, AutoApproveNewOrders={AutoApproveNewOrders}, AutoPrintReceiptOnAutoApprove={AutoPrintReceiptOnAutoApprove}, ReceiptPrintCopyCount={ReceiptPrintCopyCount}, TrendyolGoPreparationMinutes={TrendyolGoPreparationMinutes}",
            tenantId,
            row.AutoApproveNewOrders,
            row.AutoPrintReceiptOnAutoApprove,
            row.ReceiptPrintCopyCount,
            row.TrendyolGoPreparationMinutes);

        // Saved: open Live Screens read their snapshot again now. The copy count and the preparation time are not on that
        // screen, and a save that switched neither setting changed nothing there.
        if (automationBefore != (row.AutoApproveNewOrders, row.AutoPrintReceiptOnAutoApprove))
            await TenantChangePublisher.PublishAsync(_notifier, tenantId, new AutomationSettingsChanged(), _logger).ConfigureAwait(false);

        return Map(row);
    }

    public async Task<TenantOrderSettingsResult> UpdateOrderNumberingAsync(
        Guid tenantId,
        OrderNumberingMode numbering,
        CancellationToken ct)
    {
        if (!Enum.IsDefined(numbering))
            throw new ArgumentOutOfRangeException(nameof(numbering), numbering, "Unknown order numbering.");

        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        var row = await db.TenantOperationalSettings
            .FirstOrDefaultAsync(x => x.Id == SingletonId, ct)
            .ConfigureAwait(false);

        if (row is null)
        {
            // Every other setting starts with its default, which is what GetAsync reports for a missing row.
            row = new TenantOperationalSettings { Id = SingletonId, CreatedAt = DateTime.UtcNow };
            db.TenantOperationalSettings.Add(row);
        }

        // For a stored row, EF writes the changed columns only: a setting saved elsewhere after this read stays as saved.
        var choice = Numbering(row).Choose(numbering, _time.GetUtcNow().UtcDateTime);
        row.OrderNumbering = choice.Mode;
        row.OrderNumberingUntilChange = choice.UntilChange;
        row.OrderNumberingChangesAtUtc = choice.ChangesAtUtc;
        row.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        _logger.LogInformation(
            "Order numbering updated. TenantId={TenantId}, OrderNumbering={OrderNumbering}, OrderNumberingChangesAtUtc={OrderNumberingChangesAtUtc:O}",
            tenantId,
            row.OrderNumbering,
            row.OrderNumberingChangesAtUtc);

        return Map(row);
    }

    private static TenantOrderSettingsResult DefaultResult() =>
        new(AutoApproveNewOrders: false, AutoPrintReceiptOnAutoApprove: false, ReceiptPrintCopyCount: 1);

    private TenantOrderSettingsResult Map(TenantOperationalSettings row) =>
        new(row.AutoApproveNewOrders, row.AutoPrintReceiptOnAutoApprove, row.ReceiptPrintCopyCount)
        {
            OrderNumbering = row.OrderNumbering,
            OrderNumberingChangesAtUtc = Numbering(row).PendingChangeAt(_time.GetUtcNow().UtcDateTime),
            TrendyolGoPreparationMinutes = row.TrendyolGoPreparationMinutes ?? TrendyolGoPreparationTime.DefaultMinutes
        };

    private static OrderNumberingChoice Numbering(TenantOperationalSettings row) =>
        new(row.OrderNumbering, row.OrderNumberingUntilChange, row.OrderNumberingChangesAtUtc);
}
