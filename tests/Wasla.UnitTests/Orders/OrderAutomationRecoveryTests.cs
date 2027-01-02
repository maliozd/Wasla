using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Platform;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Infrastructure.Printing;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.Integrations.Diagnostics;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.UnitTests.Platform;
using Wasla.UnitTests.Setup;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-178: the new-order automation (automatic approval, first automatic receipt) is stored with the order in the
/// insert's own transaction, so a Worker that stops after the commit loses none of it: the next pass runs it once,
/// through the same services and rules as the normal flow. The provider accept is never repeated: a call whose result
/// is unknown leaves the order Unconfirmed until a provider status settles it, and Wasla sends no accept or reject for
/// it meanwhile. SQLite runs the logic; SQL Server locking is in <see cref="OrderAutomationRecoverySqlServerTests"/>.
/// </summary>
public sealed class OrderAutomationRecoveryTests : IDisposable
{
    private readonly OperationalModeTestDatabases _tenants = new();
    private readonly SqliteConnection _centralConnection = new("Data Source=:memory:");
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _owner = Guid.NewGuid();
    private readonly FakeProvider _provider = new();
    private readonly RecordingNotifier _notifier = new();
    private readonly Plans.FixedPackageGate _packages = new();

    public OrderAutomationRecoveryTests()
    {
        _centralConnection.Open();
        using var central = Central();
        central.Database.EnsureCreated();
        central.Tenants.Add(new Tenant
        {
            Id = _tenant,
            Name = "Automation Restaurant",
            Slug = "automation",
            PrimaryDomain = "automation.app.wasla.local",
            DatabaseName = "unused",
            EncryptedConnectionString = "unused",
            EncryptionKeyVersion = 1,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        central.SaveChanges();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ANewOrder_StoresItsPendingApprovalAndReceipt_WithTheOrder()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: true, autoPrint: true);
        _provider.Orders = [ProviderOrder("stored", "Created")];

        await StoppedAfterInsertCommit().SyncTenantAsync(_tenant, Ct);

        var order = await OrderAsync("stored");
        Assert.Equal(OrderStatus.New, order.InternalStatus);
        Assert.Equal(OrderAutoApproveState.Due, order.AutoApproveState);
        Assert.True(order.FirstReceiptDue);
        Assert.Empty(_provider.Accepted);
    }

    [Fact]
    public async Task AStopAfterTheInsertCommit_IsRecovered_WithOneAcceptAndOneReceipt()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: true, autoPrint: true);
        _provider.Orders = [ProviderOrder("stopped-new", "Created")];

        await StoppedAfterInsertCommit().SyncTenantAsync(_tenant, Ct);
        await Worker().SyncTenantAsync(_tenant, Ct);
        await Worker().SyncTenantAsync(_tenant, Ct);

        var order = await OrderAsync("stopped-new");
        Assert.Equal(["stopped-new"], _provider.Accepted);
        Assert.Equal(OrderStatus.Preparing, order.InternalStatus);
        Assert.Null(order.AutoApproveState);
        Assert.Null(order.AutoApproveCallStartedAt);
        Assert.False(order.FirstReceiptDue);
        Assert.Equal([order.Id], await ReceiptOrderIdsAsync());
    }

    [Fact]
    public async Task AStopAfterTheInsertCommit_OfAProviderAcceptedOrder_IsRecovered_WithOneReceipt()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: true, autoPrint: true);
        _provider.Orders = [ProviderOrder("stopped-accepted", "Picking")];

        await StoppedAfterInsertCommit().SyncTenantAsync(_tenant, Ct);
        Assert.True((await OrderAsync("stopped-accepted")).FirstReceiptDue);

        await Worker().SyncTenantAsync(_tenant, Ct);
        await Worker().SyncTenantAsync(_tenant, Ct);

        var order = await OrderAsync("stopped-accepted");
        Assert.Empty(_provider.Accepted);
        Assert.Equal(OrderStatus.Preparing, order.InternalStatus);
        Assert.Null(order.AutoApproveState);
        Assert.False(order.FirstReceiptDue);
        Assert.Equal([order.Id], await ReceiptOrderIdsAsync());
    }

    [Fact]
    public async Task AHostStopRightAfterTheInsertCommit_KeepsTheApprovalDue_AndTheRestartApprovesOnce()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: true, autoPrint: true);
        _provider.Orders = [ProviderOrder("shutdown", "Created")];
        using var stopping = new CancellationTokenSource();

        // The Worker is stopped (deploy, systemctl stop) right after the insert committed: the host's token is cancelled.
        var stoppedPass = Worker(new StopRequestingNotifier(stopping)).SyncTenantAsync(_tenant, stopping.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stoppedPass);

        var stored = await OrderAsync("shutdown");
        Assert.Equal(OrderStatus.New, stored.InternalStatus);
        Assert.Equal(OrderAutoApproveState.Due, stored.AutoApproveState);
        Assert.Empty(_provider.Accepted);

        await Worker().SyncTenantAsync(_tenant, Ct);

        var order = await OrderAsync("shutdown");
        Assert.Equal(["shutdown"], _provider.Accepted);
        Assert.Equal(OrderStatus.Preparing, order.InternalStatus);
        Assert.Equal([order.Id], await ReceiptOrderIdsAsync());
    }

    [Fact]
    public async Task OrdersThatArriveWithTheAutomationsOff_AreNeverApprovedOrPrinted_AfterTurningThemOn()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: false, autoPrint: false);
        _provider.Orders = [ProviderOrder("early-new", "Created"), ProviderOrder("early-accepted", "Picking")];

        await StoppedAfterInsertCommit().SyncTenantAsync(_tenant, Ct);
        await using (var db = await _tenants.CreateAsync(_tenant, Ct))
            await db.TenantOperationalSettings.ExecuteUpdateAsync(set => set
                .SetProperty(s => s.AutoApproveNewOrders, true).SetProperty(s => s.AutoPrintReceiptOnAutoApprove, true), Ct);
        await Worker().SyncTenantAsync(_tenant, Ct);
        await Worker().SyncTenantAsync(_tenant, Ct);

        Assert.Empty(_provider.Accepted);
        Assert.Empty(await ReceiptOrderIdsAsync());
        foreach (var id in new[] { "early-new", "early-accepted" })
        {
            var order = await OrderAsync(id);
            Assert.Null(order.AutoApproveState);
            Assert.False(order.FirstReceiptDue);
        }
    }

    [Fact]
    public async Task AutoApproveTurnedOffBeforeTheRecovery_EndsTheApproval_WithoutAProviderCall()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: true, autoPrint: true);
        _provider.Orders = [ProviderOrder("turned-off", "Created")];
        await StoppedAfterInsertCommit().SyncTenantAsync(_tenant, Ct);

        await using (var db = await _tenants.CreateAsync(_tenant, Ct))
            await db.TenantOperationalSettings.ExecuteUpdateAsync(s => s.SetProperty(x => x.AutoApproveNewOrders, false), Ct);
        await Worker().SyncTenantAsync(_tenant, Ct);

        var order = await OrderAsync("turned-off");
        Assert.Empty(_provider.Accepted);
        Assert.Equal(OrderStatus.New, order.InternalStatus);
        Assert.Null(order.AutoApproveState);
    }

    /// <summary>
    /// WAS-430: with a package without automatic approval the order waits for a person, although the business's saved choice
    /// is on. After the change back new orders are approved again; the one that waited is not approved behind the operator.
    /// </summary>
    [Fact]
    public async Task AutoApproveOutsideThePackage_LeavesTheOrderNew_WithoutAProviderCall_AndWorksAgainAfterTheChangeBack()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: true, autoPrint: true);
        _packages.Package = TenantPackage.Starter;
        _provider.Orders = [ProviderOrder("starter", "Created")];

        await Worker().SyncTenantAsync(_tenant, Ct);
        await Recovery().RecoverPendingAutomationAsync(_tenant, Ct);

        var waiting = await OrderAsync("starter");
        Assert.Empty(_provider.Accepted);
        Assert.Equal(OrderStatus.New, waiting.InternalStatus);
        Assert.Null(waiting.AutoApproveState);
        Assert.Empty(await ReceiptOrderIdsAsync());

        _packages.Package = TenantPackage.Pro;
        _provider.Orders = [ProviderOrder("starter", "Created"), ProviderOrder("pro", "Created")];
        await Worker().SyncTenantAsync(_tenant, Ct);

        Assert.Equal(["pro"], _provider.Accepted);
        Assert.Equal(OrderStatus.New, (await OrderAsync("starter")).InternalStatus);
        Assert.Equal(OrderStatus.Preparing, (await OrderAsync("pro")).InternalStatus);
    }

    [Fact]
    public async Task AStoreChangedBeforeTheRecovery_IsRefused_WithoutAProviderCall()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: true, autoPrint: true);
        _provider.Orders = [ProviderOrder("store-moved", "Created")];
        await StoppedAfterInsertCommit().SyncTenantAsync(_tenant, Ct);

        // WAS-241: the connection now has another store; the stored order's store can no longer be confirmed.
        await using (var db = await _tenants.CreateAsync(_tenant, Ct))
            await db.PlatformConnections.ExecuteUpdateAsync(s => s.SetProperty(c => c.StoreId, "another-store"), Ct);
        await Recovery().RecoverPendingAutomationAsync(_tenant, Ct);

        var order = await OrderAsync("store-moved");
        Assert.Empty(_provider.Accepted);
        Assert.Equal(OrderStatus.New, order.InternalStatus);
        Assert.Null(order.AutoApproveState);
        Assert.Empty(await ReceiptOrderIdsAsync());
    }

    [Fact]
    public async Task AnUnknownAcceptResult_IsNeverRetried_TheOperatorSendsNothing_AndTheProviderStatusSettlesIt()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: true, autoPrint: true);
        _provider.Orders = [ProviderOrder("timeout", "Created")];
        _provider.AcceptFailure = () => new TaskCanceledException("The request timed out.");

        await Worker().SyncTenantAsync(_tenant, Ct);

        var unconfirmed = await OrderAsync("timeout");
        Assert.Equal(OrderAutoApproveState.Unconfirmed, unconfirmed.AutoApproveState);
        Assert.NotNull(unconfirmed.AutoApproveCallStartedAt);
        Assert.Equal(OrderStatus.New, unconfirmed.InternalStatus);
        Assert.Equal(OrderChangeVersions.Initial + 1, unconfirmed.ChangeVersion);
        Assert.Contains(unconfirmed.ChangeVersion, _notifier.VersionsFor(unconfirmed.Id));

        // The provider still shows the order as new: no second accept, however many passes.
        _provider.AcceptFailure = null;
        await Worker().SyncTenantAsync(_tenant, Ct);
        await Worker().SyncTenantAsync(_tenant, Ct);
        Assert.Equal(["timeout"], _provider.Accepted);
        Assert.Equal(OrderAutoApproveState.Unconfirmed, (await OrderAsync("timeout")).AutoApproveState);

        // The operator's Approve and Reject send nothing to the provider either.
        var approve = await Actions().TryApproveAsync(_tenant, unconfirmed.Id, Ct);
        var reject = await Actions().TryRejectAsync(_tenant, unconfirmed.Id, 621, Ct);
        Assert.Equal(new OrderActionResult(false, "Orders.AutoApproveUnconfirmed"), approve);
        Assert.Equal(new OrderActionResult(false, "Orders.AutoApproveUnconfirmed"), reject);
        Assert.Equal(["timeout"], _provider.Accepted);
        Assert.Empty(_provider.Rejected);

        // The provider reports the order accepted: it moves on, with the first receipt and no further accept.
        _provider.Orders = [ProviderOrder("timeout", "Picking")];
        await Worker().SyncTenantAsync(_tenant, Ct);

        var settled = await OrderAsync("timeout");
        Assert.Equal(OrderStatus.Preparing, settled.InternalStatus);
        Assert.Null(settled.AutoApproveState);
        Assert.Null(settled.AutoApproveCallStartedAt);
        Assert.False(settled.FirstReceiptDue);
        Assert.Equal(["timeout"], _provider.Accepted);
        Assert.Equal([settled.Id], await ReceiptOrderIdsAsync());
    }

    [Fact]
    public async Task AnUnconfirmedOrderThatTheProviderCancels_EndsWithoutAReceipt()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: true, autoPrint: true);
        _provider.Orders = [ProviderOrder("timeout-cancelled", "Created")];
        _provider.AcceptFailure = () => new HttpRequestException("connection reset");
        await Worker().SyncTenantAsync(_tenant, Ct);
        Assert.Equal(OrderAutoApproveState.Unconfirmed, (await OrderAsync("timeout-cancelled")).AutoApproveState);

        _provider.Orders = [ProviderOrder("timeout-cancelled", "Cancelled")];
        await Worker().SyncTenantAsync(_tenant, Ct);

        var order = await OrderAsync("timeout-cancelled");
        Assert.Equal(OrderStatus.Cancelled, order.InternalStatus);
        Assert.Null(order.AutoApproveState);
        Assert.False(order.FirstReceiptDue);
        Assert.Empty(await ReceiptOrderIdsAsync());
        Assert.Equal(["timeout-cancelled"], _provider.Accepted);
    }

    /// <summary>No provider contract in the repository says a refused accept was not applied: an HTTP response is unknown.</summary>
    [Theory]
    [InlineData(400)]
    [InlineData(409)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task AnHttpErrorResponse_LeavesTheAcceptUnconfirmed(int statusCode)
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: true, autoPrint: true);
        _provider.Orders = [ProviderOrder("http-" + statusCode, "Created")];
        _provider.AcceptFailure = () => new ProviderRequestException("TrendyolGo", "AcceptOrder", statusCode);

        await Worker().SyncTenantAsync(_tenant, Ct);
        _provider.AcceptFailure = null;
        await Worker().SyncTenantAsync(_tenant, Ct);

        Assert.Equal(OrderAutoApproveState.Unconfirmed, (await OrderAsync("http-" + statusCode)).AutoApproveState);
        Assert.Equal(["http-" + statusCode], _provider.Accepted);
    }

    [Fact]
    public async Task AFailureBeforeAnyRequestWasSent_EndsTheApproval_AndIsNotRetried()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: true, autoPrint: true);
        _provider.Orders = [ProviderOrder("not-sent", "Created")];
        _provider.AcceptFailure = () => new NotSupportedException("AcceptOrder is not implemented for this platform.");

        await Worker().SyncTenantAsync(_tenant, Ct);
        await Worker().SyncTenantAsync(_tenant, Ct);

        var order = await OrderAsync("not-sent");
        Assert.Equal(OrderStatus.New, order.InternalStatus);
        Assert.Null(order.AutoApproveState);
        Assert.Equal(["not-sent"], _provider.Accepted);
        Assert.Empty(await ReceiptOrderIdsAsync());
    }

    [Fact]
    public async Task AProcessThatStoppedDuringTheCall_LeavesTheOrderUnconfirmed_WithoutASecondCall()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: true, autoPrint: true);
        _provider.Orders = [ProviderOrder("died-calling", "Created")];
        await StoppedAfterInsertCommit().SyncTenantAsync(_tenant, Ct);

        // What a process leaves behind when it stops after marking the call and before recording its result.
        await using (var db = await _tenants.CreateAsync(_tenant, Ct))
        {
            await db.Orders.ExecuteUpdateAsync(s => s
                .SetProperty(o => o.AutoApproveState, OrderAutoApproveState.Calling)
                .SetProperty(o => o.AutoApproveCallStartedAt, DateTime.UtcNow), Ct);
        }

        await Worker().SyncTenantAsync(_tenant, Ct);

        var order = await OrderAsync("died-calling");
        Assert.Equal(OrderAutoApproveState.Unconfirmed, order.AutoApproveState);
        Assert.Equal(OrderStatus.New, order.InternalStatus);
        Assert.Empty(_provider.Accepted);
        Assert.Empty(await ReceiptOrderIdsAsync());
    }

    [Fact]
    public async Task AnOperatorsActionOnACallingOrderWhoseProcessStopped_SendsNothing_AndShowsItUnconfirmed()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: true, autoPrint: true);
        _provider.Orders = [ProviderOrder("operator-calling", "Created")];
        await StoppedAfterInsertCommit().SyncTenantAsync(_tenant, Ct);
        await using (var db = await _tenants.CreateAsync(_tenant, Ct))
            await db.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.AutoApproveState, OrderAutoApproveState.Calling), Ct);
        var orderId = (await OrderAsync("operator-calling")).Id;

        var result = await Actions().TryApproveAsync(_tenant, orderId, Ct);

        Assert.Equal(new OrderActionResult(false, "Orders.AutoApproveUnconfirmed"), result);
        Assert.Empty(_provider.Accepted);
        Assert.Equal(OrderAutoApproveState.Unconfirmed, (await OrderAsync("operator-calling")).AutoApproveState);
    }

    [Fact]
    public async Task AnOperatorsApprovalOfADueOrder_EndsThePendingApproval()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: true, autoPrint: true);
        _provider.Orders = [ProviderOrder("operator-first", "Created")];
        await StoppedAfterInsertCommit().SyncTenantAsync(_tenant, Ct);
        var orderId = (await OrderAsync("operator-first")).Id;

        var approved = await Actions().TryApproveAsync(_tenant, orderId, Ct);
        await ReceiptCreation().TryCreateOnOrderAcceptedAsync(_tenant, orderId, Ct);
        await Worker().SyncTenantAsync(_tenant, Ct);

        Assert.True(approved.Succeeded);
        var order = await OrderAsync("operator-first");
        Assert.Equal(OrderStatus.Preparing, order.InternalStatus);
        Assert.Null(order.AutoApproveState);
        Assert.False(order.FirstReceiptDue);
        Assert.Equal(["operator-first"], _provider.Accepted);
        Assert.Equal([orderId], await ReceiptOrderIdsAsync());
    }

    /// <summary>
    /// WAS-401: the operator approves an order that arrived without a pending receipt, and the Web process stops before it
    /// creates the receipt. The approval has stored that it is owed, so the Worker's recovery creates it, once.
    /// </summary>
    [Fact]
    public async Task AStopBetweenTheOperatorsApprovalAndItsReceipt_IsRecovered_WithOneReceipt()
    {
        var orderId = await ApprovedWithoutItsReceiptAsync("operator-stopped");
        Assert.True((await OrderAsync("operator-stopped")).FirstReceiptDue);

        await Worker().SyncTenantAsync(_tenant, Ct);
        await Worker().SyncTenantAsync(_tenant, Ct);

        Assert.Equal([orderId], await ReceiptOrderIdsAsync());
        Assert.False((await OrderAsync("operator-stopped")).FirstReceiptDue);
        Assert.Equal(["operator-stopped"], _provider.Accepted);
    }

    [Fact]
    public async Task AnOperatorsApproval_WithAutomaticReceiptsOff_OwesNone_EvenWhenTheyAreTurnedOnLater()
    {
        var orderId = await ApprovedWithoutItsReceiptAsync("operator-off", autoPrint: false);
        Assert.False((await OrderAsync("operator-off")).FirstReceiptDue);

        await using (var db = await _tenants.CreateAsync(_tenant, Ct))
            await db.TenantOperationalSettings.ExecuteUpdateAsync(s => s.SetProperty(x => x.AutoPrintReceiptOnAutoApprove, true), Ct);
        await Worker().SyncTenantAsync(_tenant, Ct);

        Assert.Empty(await ReceiptStatusesAsync(orderId));
    }

    /// <summary>What happened to the approved order before the recovery ran decides whether it still gets its receipt.</summary>
    [Theory]
    [InlineData("the platform cancelled it")]
    [InlineData("the kitchen marked it ready")]
    [InlineData("automatic receipts were turned off")]
    [InlineData("an operator cancelled its receipt")]
    public async Task AnApprovedOrderThatShouldHaveNoReceipt_GetsNoneFromTheRecovery(string meanwhile)
    {
        var orderId = await ApprovedWithoutItsReceiptAsync("operator-meanwhile");
        await using (var db = await _tenants.CreateAsync(_tenant, Ct))
        {
            switch (meanwhile)
            {
                case "the platform cancelled it":
                    _provider.Orders = [ProviderOrder("operator-meanwhile", "Cancelled")];
                    break;
                case "the kitchen marked it ready":
                    Assert.True((await Actions().MarkReadyForPickupAsync(_tenant, orderId, Ct)).Succeeded);
                    break;
                case "automatic receipts were turned off":
                    await db.TenantOperationalSettings.ExecuteUpdateAsync(s => s.SetProperty(x => x.AutoPrintReceiptOnAutoApprove, false), Ct);
                    break;
                default:
                    await AddReceiptAsync(orderId, PrintJobStatus.Cancelled);
                    break;
            }
        }

        await Worker().SyncTenantAsync(_tenant, Ct);

        Assert.DoesNotContain(PrintJobStatus.Pending, await ReceiptStatusesAsync(orderId));
        Assert.False((await OrderAsync("operator-meanwhile")).FirstReceiptDue);
    }

    /// <summary>
    /// The Worker stopped before the automatic approval; the operator's Approve then times out. The operator has decided
    /// the order, so the pending approval ended before that call, and the Worker's recovery sends no second accept. A
    /// second order still pending in the same pass is approved by the recovery, so the recovery did run.
    /// </summary>
    [Fact]
    public async Task AnOperatorsApprovalThatTimesOut_EndsThePendingApproval_AndTheRecoverySendsNoSecondAccept()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: true, autoPrint: true);
        _provider.Orders = [ProviderOrder("operator-timeout", "Created"), ProviderOrder("still-pending", "Created")];
        await StoppedAfterInsertCommit().SyncTenantAsync(_tenant, Ct);
        var orderId = (await OrderAsync("operator-timeout")).Id;

        _provider.AcceptFailure = () => new TaskCanceledException("The request timed out.");
        _provider.AcceptOnly = "operator-timeout";
        var approve = await Actions().TryApproveAsync(_tenant, orderId, Ct);

        Assert.Equal(new OrderActionResult(false, "Orders.ApproveFailed"), approve);
        var afterOperator = await OrderAsync("operator-timeout");
        Assert.Null(afterOperator.AutoApproveState);
        Assert.Null(afterOperator.AutoApproveCallStartedAt);
        Assert.True(afterOperator.FirstReceiptDue);

        _provider.AcceptFailure = null;
        await Recovery().SyncTenantAsync(_tenant, Ct);
        await Recovery().SyncTenantAsync(_tenant, Ct);

        Assert.Single(_provider.Accepted, id => id == "operator-timeout");
        Assert.Single(_provider.Accepted, id => id == "still-pending");
        Assert.Empty(_provider.Rejected);
        var order = await OrderAsync("operator-timeout");
        Assert.Equal(OrderStatus.New, order.InternalStatus);
        Assert.Null(order.AutoApproveState);
        Assert.Equal(OrderStatus.Preparing, (await OrderAsync("still-pending")).InternalStatus);
        Assert.Equal([(await OrderAsync("still-pending")).Id], await ReceiptOrderIdsAsync());
    }

    /// <summary>
    /// The Worker stopped before the automatic approval; the operator's Reject then fails with HTTP 500. The pending
    /// approval ended before that call, so the Worker's recovery never accepts the order the operator chose to reject.
    /// </summary>
    [Fact]
    public async Task AnOperatorsRejectionThatFailsWithHttp500_EndsThePendingApproval_AndTheRecoverySendsNoAccept()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: true, autoPrint: true);
        _provider.Orders = [ProviderOrder("operator-reject", "Created"), ProviderOrder("still-pending", "Created")];
        await StoppedAfterInsertCommit().SyncTenantAsync(_tenant, Ct);
        var orderId = (await OrderAsync("operator-reject")).Id;

        _provider.RejectFailure = () => new ProviderRequestException("TrendyolGo", "RejectOrder", 500);
        var reject = await Actions().TryRejectAsync(_tenant, orderId, 621, Ct);

        Assert.Equal(new OrderActionResult(false, "Orders.RejectFailed"), reject);
        var afterOperator = await OrderAsync("operator-reject");
        Assert.Null(afterOperator.AutoApproveState);
        Assert.True(afterOperator.FirstReceiptDue);

        _provider.RejectFailure = null;
        await Recovery().SyncTenantAsync(_tenant, Ct);
        await Recovery().SyncTenantAsync(_tenant, Ct);

        Assert.DoesNotContain("operator-reject", _provider.Accepted);
        Assert.Equal(["operator-reject"], _provider.Rejected);
        Assert.Single(_provider.Accepted, id => id == "still-pending");
        var order = await OrderAsync("operator-reject");
        Assert.Equal(OrderStatus.New, order.InternalStatus);
        Assert.Null(order.AutoApproveState);
        Assert.DoesNotContain(orderId, await ReceiptOrderIdsAsync());
    }

    /// <summary>The first automatic receipt is created only when the order has no receipt at all, whatever its status.</summary>
    [Theory]
    [InlineData(PrintJobStatus.Pending)]
    [InlineData(PrintJobStatus.Printing)]
    [InlineData(PrintJobStatus.Printed)]
    [InlineData(PrintJobStatus.Failed)]
    [InlineData(PrintJobStatus.Cancelled)]
    public async Task TheAutomaticReceipt_IsNotCreatedAgain_WhenTheOrderHasAReceipt(PrintJobStatus existing)
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: false, autoPrint: true);
        _provider.Orders = [ProviderOrder("has-receipt", "Picking")];
        await StoppedAfterInsertCommit().SyncTenantAsync(_tenant, Ct);
        var orderId = (await OrderAsync("has-receipt")).Id;
        await AddReceiptAsync(orderId, existing);

        await Worker().SyncTenantAsync(_tenant, Ct);
        await ReceiptCreation().TryCreateOnOrderAcceptedAsync(_tenant, orderId, Ct);

        Assert.Equal([existing], await ReceiptStatusesAsync(orderId));
        Assert.False((await OrderAsync("has-receipt")).FirstReceiptDue);
    }

    [Fact]
    public async Task AutomaticReceiptsTurnedOffBeforeTheRecovery_DropThePendingReceipt()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: false, autoPrint: true);
        _provider.Orders = [ProviderOrder("receipt-off", "Picking")];
        await StoppedAfterInsertCommit().SyncTenantAsync(_tenant, Ct);

        await using (var db = await _tenants.CreateAsync(_tenant, Ct))
            await db.TenantOperationalSettings.ExecuteUpdateAsync(s => s.SetProperty(x => x.AutoPrintReceiptOnAutoApprove, false), Ct);
        await Worker().SyncTenantAsync(_tenant, Ct);

        Assert.False((await OrderAsync("receipt-off")).FirstReceiptDue);
        Assert.Empty(await ReceiptOrderIdsAsync());
    }

    [Fact]
    public async Task AnOrderThatMovedPastPreparation_GetsNoLateReceipt()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: false, autoPrint: true);
        _provider.Orders = [ProviderOrder("moved-on", "Picking")];
        await StoppedAfterInsertCommit().SyncTenantAsync(_tenant, Ct);

        _provider.Orders = [ProviderOrder("moved-on", "Delivered")];
        await StoppedAfterInsertCommit().SyncTenantAsync(_tenant, Ct);
        await Recovery().RecoverPendingAutomationAsync(_tenant, Ct);

        var order = await OrderAsync("moved-on");
        Assert.Equal(OrderStatus.Delivered, order.InternalStatus);
        Assert.False(order.FirstReceiptDue);
        Assert.Empty(await ReceiptOrderIdsAsync());
    }

    [Fact]
    public async Task TheUnconfirmedState_ReachesTheLiveScreenSnapshot_TheOrdersList_AndTheDetail()
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: true, autoPrint: false);
        _provider.Orders = [ProviderOrder("shown", "Created"), ProviderOrder("plain", "Created")];
        _provider.AcceptFailure = () => new TaskCanceledException("timeout");
        _provider.AcceptOnly = "shown";
        await Worker().SyncTenantAsync(_tenant, Ct);
        var shown = (await OrderAsync("shown")).Id;
        var plain = (await OrderAsync("plain")).Id;

        var reads = new OrderReadService(_tenants, TimeProvider.System, NullLogger<OrderReadService>.Instance);
        var snapshot = await reads.GetLiveScreenSnapshotAsync(_tenant, Ct);
        var list = await reads.GetListAsync(_tenant, null, null, null, null, "receivedAt", "desc", 1, 50, null, Ct);

        Assert.True(snapshot.Orders.Single(o => o.Id == shown).AutoApproveUnconfirmed);
        Assert.False(snapshot.Orders.Single(o => o.Id == plain).AutoApproveUnconfirmed);
        Assert.True(list.Items.Single(o => o.Id == shown).AutoApproveUnconfirmed);
        Assert.False(list.Items.Single(o => o.Id == plain).AutoApproveUnconfirmed);
        Assert.True((await reads.GetByIdAsync(_tenant, shown, Ct))!.AutoApproveUnconfirmed);
        Assert.False((await reads.GetByIdAsync(_tenant, plain, Ct))!.AutoApproveUnconfirmed);
    }

    public void Dispose()
    {
        _tenants.Dispose();
        _centralConnection.Dispose();
    }

    private OrderSyncService Worker(ITenantChangeNotifier? notifier = null) =>
        new(
            _tenants,
            new IFoodPlatformClient[] { _provider },
            new PassthroughSecrets(),
            new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            new OrderAutoApproveService(_tenants, Actions(), ReceiptCreation(), _packages, NullLogger<OrderAutoApproveService>.Instance),
            ReceiptCreation(),
            notifier ?? _notifier,
            NullLogger<OrderSyncService>.Instance);

    private OrderSyncService Recovery() => Worker();

    /// <summary>
    /// The pass of a Worker that stops right after the insert commit: ingestion up to and including the commit is the
    /// real code; the side effects after it never run, as when the process ends there.
    /// </summary>
    private OrderSyncService StoppedAfterInsertCommit() =>
        new(
            _tenants,
            new IFoodPlatformClient[] { _provider },
            new PassthroughSecrets(),
            new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            new NeverRunsAutoApprove(),
            new NeverRunsReceipts(),
            NullTenantChangeNotifier.Instance,
            NullLogger<OrderSyncService>.Instance);

    private OrderActionService Actions() =>
        new(_tenants, new IFoodPlatformClient[] { _provider }, new PassthroughSecrets(), _notifier, NullLogger<OrderActionService>.Instance);

    private OrderReceiptCreationService ReceiptCreation() =>
        new(_tenants, Central(), new ReceiptPrintJobService(_tenants, new DefaultTemplates(), NullTenantChangeNotifier.Instance, NullLogger<ReceiptPrintJobService>.Instance), NullLogger<OrderReceiptCreationService>.Instance);

    private CentralDbContext Central() =>
        new(new DbContextOptionsBuilder<CentralDbContext>().UseSqlite(_centralConnection).Options);

    private async Task SeedTenantAsync(TenantOperationalMode mode, bool autoApprove, bool autoPrint)
    {
        await _tenants.SeedSettingsAsync(_tenant, mode, autoApprove, autoPrint);
        await _tenants.SeedUserAsync(_tenant, _owner);
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        db.PlatformConnections.Add(new PlatformConnection
        {
            Id = Guid.NewGuid(),
            Platform = FoodPlatform.TrendyolYemek,
            StoreId = "store-automation",
            EncryptedApiKey = "encrypted",
            EncryptedApiSecret = "encrypted",
            IsActive = true,
            SyncIntervalSeconds = 0,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>An order that arrived with Auto Approve off and was approved by the operator, up to the receipt that never came.</summary>
    private async Task<Guid> ApprovedWithoutItsReceiptAsync(string externalOrderId, bool autoPrint = true)
    {
        await SeedTenantAsync(TenantOperationalMode.Live, autoApprove: false, autoPrint);
        _provider.Orders = [ProviderOrder(externalOrderId, "Created")];
        await Worker().SyncTenantAsync(_tenant, Ct);
        var arrived = await OrderAsync(externalOrderId);
        Assert.False(arrived.FirstReceiptDue);

        Assert.True((await Actions().TryApproveAsync(_tenant, arrived.Id, Ct)).Succeeded);
        Assert.Empty(await ReceiptOrderIdsAsync());
        return arrived.Id;
    }

    private async Task<Order> OrderAsync(string externalOrderId)
    {
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        return await db.Orders.AsNoTracking().SingleAsync(o => o.ExternalOrderId == externalOrderId, Ct);
    }

    private async Task<List<Guid>> ReceiptOrderIdsAsync()
    {
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        return await db.PrintJobs.AsNoTracking().Where(j => j.Type == PrintJobType.Receipt).Select(j => j.OrderId).ToListAsync(Ct);
    }

    private async Task<List<PrintJobStatus>> ReceiptStatusesAsync(Guid orderId)
    {
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        return await db.PrintJobs.AsNoTracking().Where(j => j.OrderId == orderId && j.Type == PrintJobType.Receipt).Select(j => j.Status).ToListAsync(Ct);
    }

    private async Task AddReceiptAsync(Guid orderId, PrintJobStatus status)
    {
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        db.PrintJobs.Add(new PrintJob
        {
            OrderId = orderId,
            Type = PrintJobType.Receipt,
            Status = status,
            CopyCount = 1,
            PayloadJson = "{}",
            AttemptCount = status == PrintJobStatus.Pending ? 0 : 1,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(Ct);
    }

    private static ExternalOrderDto ProviderOrder(string externalOrderId, string externalStatus) =>
        new(
            Platform: ProviderPlatform.TrendyolYemek,
            ExternalOrderId: externalOrderId,
            ExternalOrderCode: $"TY-{externalOrderId}",
            OrderedAtUtc: DateTime.UtcNow.AddMinutes(-2),
            CustomerName: "Test Customer",
            CustomerPhone: "+905555555555",
            CustomerAddress: "Test Address",
            Subtotal: 100m,
            DeliveryFee: 0m,
            ServiceFee: 0m,
            Total: 100m,
            PaymentMethod: ProviderPaymentMethod.CreditCard,
            PaymentStatus: ProviderPaymentStatus.Paid,
            ExternalStatus: externalStatus,
            RawPayloadJson: "{}",
            Items: new[]
            {
                new ExternalOrderItemDto($"{externalOrderId}-item", "Lahmacun", 1, 100m, 100m, null, Array.Empty<ExternalOrderItemOptionDto>())
            });

    private sealed class NeverRunsAutoApprove : IOrderAutoApproveService
    {
        public Task ProcessNewlyInsertedOrderAsync(Guid tenantId, Guid orderId, OrderStatus insertedStatus, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class NeverRunsReceipts : IOrderReceiptCreationService
    {
        public Task TryCreateOnOrderAcceptedAsync(Guid tenantId, Guid orderId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class StopRequestingNotifier(CancellationTokenSource stopping) : ITenantChangeNotifier
    {
        public Task NotifyAsync(Guid tenantId, TenantChange change, CancellationToken ct)
        {
            if (change is OrderChanged)
                stopping.Cancel();
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingNotifier : ITenantChangeNotifier
    {
        private readonly List<OrderChanged> _changes = [];

        public IReadOnlyList<long> VersionsFor(Guid orderId)
        {
            lock (_changes)
                return _changes.Where(c => c.OrderId == orderId).Select(c => c.Version).ToList();
        }

        public Task NotifyAsync(Guid tenantId, TenantChange change, CancellationToken ct)
        {
            if (change is OrderChanged changed)
            {
                lock (_changes)
                    _changes.Add(changed);
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>The provider: returns <see cref="Orders"/> and records every accept and reject call it receives.</summary>
    private sealed class FakeProvider : IFoodPlatformClient
    {
        public IReadOnlyCollection<ExternalOrderDto> Orders { get; set; } = [];

        /// <summary>When set, every accept call (or only the one for <see cref="AcceptOnly"/>) fails with this exception.</summary>
        public Func<Exception>? AcceptFailure { get; set; }

        public string? AcceptOnly { get; set; }

        /// <summary>When set, every reject call fails with this exception after it is recorded.</summary>
        public Func<Exception>? RejectFailure { get; set; }

        public List<string> Accepted { get; } = [];

        public List<string> Rejected { get; } = [];

        public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;
        public TimeSpan? MaxFetchWindow => null;

        public Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(ProviderConnectionContext connection, OrderFetchWindow window, CancellationToken ct) =>
            Task.FromResult(Orders);

        public Task AcceptOrderAsync(ProviderConnectionContext connection, string externalOrderId, int preparationMinutes, CancellationToken ct)
        {
            lock (Accepted)
                Accepted.Add(externalOrderId);
            if (AcceptFailure is { } failure && (AcceptOnly is null || AcceptOnly == externalOrderId))
                throw failure();
            return Task.CompletedTask;
        }

        public Task MarkInvoicedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;

        public Task MarkShippedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;

        public Task MarkDeliveredAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) => Task.CompletedTask;

        public Task RejectOrderAsync(ProviderConnectionContext connection, ProviderOrderReference order, int? reasonId, CancellationToken ct)
        {
            lock (Rejected)
                Rejected.Add(order.ExternalOrderId);
            if (RejectFailure is { } failure)
                throw failure();
            return Task.CompletedTask;
        }
    }

    private sealed class DefaultTemplates : IReceiptTemplateSettingsService
    {
        public Task<ReceiptTemplateSettings> GetAsync(Guid tenantId, string? tenantDisplayName, string? defaultReceiptLanguage, CancellationToken ct) =>
            Task.FromResult(ReceiptTemplateSettings.CreateDefaults(tenantDisplayName, defaultReceiptLanguage));

        public Task<ReceiptTemplateSettings> UpdateAsync(Guid tenantId, string? tenantDisplayName, UpdateReceiptTemplateSettingsCommand command, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
