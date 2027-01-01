using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Realtime;

/// <summary>
/// WAS-403: a saved switch of automatic approval or automatic receipts is announced to the open Live Screens of its restaurant
/// once it is committed, without a value. A save that failed, or that switched neither of the two, announces nothing,
/// and a failing notifier never changes the save. The real settings service over one file-backed SQLite database per
/// tenant; what a screen receives is covered by <see cref="TenantEventsHubTests"/>.
/// </summary>
public sealed class AutomationSettingsNotificationTests : IDisposable
{
    private readonly RecordingTenantDbFactory _tenants = new();
    private readonly RecordingTenantChangeNotifier _notifier = new();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _otherTenant = Guid.NewGuid();
    private readonly TenantOrderSettingsService _settings;

    public AutomationSettingsNotificationTests()
    {
        _tenants.CreateTenantDatabase(_tenant);
        _tenants.CreateTenantDatabase(_otherTenant);
        _settings = new TenantOrderSettingsService(
            _tenants, new UpdateTenantOrderSettingsCommandValidator(), _notifier, TimeProvider.System, NullLogger<TenantOrderSettingsService>.Instance);
    }

    public void Dispose() => _tenants.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EachSwitch_IsAnnouncedOnce_ToItsOwnTenant_AfterItIsCommitted()
    {
        var committed = new List<(bool, bool)>();
        _notifier.OnNotify = async (tenantId, _) =>
        {
            // A separate connection sees only committed rows.
            await using var db = await _tenants.CreateAsync(tenantId, CancellationToken.None);
            committed.Add(db.TenantOperationalSettings.AsNoTracking().Select(s => new ValueTuple<bool, bool>(s.AutoApproveNewOrders, s.AutoPrintReceiptOnAutoApprove)).Single());
        };

        // The first save of a restaurant without a settings row, then switches of the stored row.
        await _settings.UpdateAsync(_tenant, new(AutoApproveNewOrders: true), Ct);
        await _settings.UpdateAsync(_tenant, new(AutoPrintReceiptOnAutoApprove: true), Ct);
        await _settings.UpdateAsync(_tenant, new(AutoApproveNewOrders: false, AutoPrintReceiptOnAutoApprove: false), Ct);

        Assert.Equal(Enumerable.Repeat((_tenant, (TenantChange)new AutomationSettingsChanged()), 3), _notifier.Sent);
        Assert.Equal([(true, false), (true, true), (false, false)], committed);
    }

    [Fact]
    public async Task ASaveThatSwitchesNeither_AnnouncesNothing()
    {
        await _settings.UpdateAsync(_tenant, new(AutoApproveNewOrders: true), Ct);
        Assert.Single(_notifier.Sent);

        await _settings.UpdateAsync(_tenant, new(AutoApproveNewOrders: true, AutoPrintReceiptOnAutoApprove: false), Ct);
        await _settings.UpdateAsync(_tenant, new(ReceiptPrintCopyCount: 2), Ct);
        await _settings.UpdateOrderNumberingAsync(_tenant, OrderNumberingMode.KeepCounting, Ct);
        // A restaurant without a settings row has both off already.
        await _settings.UpdateAsync(_otherTenant, new(AutoApproveNewOrders: false, AutoPrintReceiptOnAutoApprove: false), Ct);

        Assert.Single(_notifier.Sent);
    }

    [Fact]
    public async Task AFailedSave_AnnouncesNothing()
    {
        await _settings.UpdateAsync(_tenant, new(ReceiptPrintCopyCount: 1), Ct);

        // Refused before the database.
        await Assert.ThrowsAsync<ValidationException>(() => _settings.UpdateAsync(_tenant, new(AutoApproveNewOrders: true, ReceiptPrintCopyCount: 0), Ct));
        // Refused by the database.
        _tenants.Execute(_tenant, "CREATE TRIGGER refuse BEFORE UPDATE ON TenantOperationalSettings BEGIN SELECT RAISE(ABORT, 'refused'); END;");
        await Assert.ThrowsAsync<DbUpdateException>(() => _settings.UpdateAsync(_tenant, new(AutoApproveNewOrders: true), Ct));

        Assert.Empty(_notifier.Sent);
        Assert.False((await _settings.GetAsync(_tenant, Ct)).AutoApproveNewOrders);
    }

    [Fact]
    public async Task AFailingNotifier_DoesNotChangeTheSave()
    {
        _notifier.Throw = new InvalidOperationException("channel down");

        var saved = await _settings.UpdateAsync(_tenant, new(AutoApproveNewOrders: true), Ct);

        Assert.True(saved.AutoApproveNewOrders);
        Assert.Single(_notifier.Sent);
        Assert.True((await _settings.GetAsync(_tenant, Ct)).AutoApproveNewOrders);
    }
}
