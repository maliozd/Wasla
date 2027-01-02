using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Setup;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Setup;
using Wasla.Web.Areas.Tenant.Controllers;
using Wasla.Web.Security;
using static Wasla.UnitTests.Web.TenantWebFakes;

namespace Wasla.UnitTests.Orders;

/// <summary>Automatic approval and automatic receipts as the Live Screen shows them: on or off, for every Live Screen role, read only.</summary>
public sealed class LiveScreenAutomationStatusTests : IDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly OperationalModeTestDatabases _tenants = new();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _otherTenant = Guid.NewGuid();
    private readonly Guid _owner = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The rule -----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false, AutomationState.Off)]
    [InlineData(true, AutomationState.Active)]
    public void AnAutomationRunsWhenItIsOn(bool on, AutomationState expected)
    {
        Assert.Equal(expected, new TenantAutomationStatus(on, false).AutoApprove);
        Assert.Equal(expected, new TenantAutomationStatus(false, on).AutoReceipt);
    }

    // The read ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ATenantWithoutASettingsRow_HasBothOff_AndNothingIsWritten()
    {
        var status = await new TenantOperationalModeService(_tenants, new Plans.FixedPackageGate()).GetAutomationStatusAsync(_tenant, Ct);

        Assert.Equal(TenantAutomationStatus.WithoutSettings, status);
        Assert.Equal(AutomationState.Off, status.AutoApprove);
        Assert.Equal(AutomationState.Off, status.AutoReceipt);

        var snapshot = await LiveDataAsync(UserRole.Manager);
        Assert.Equal(new LiveScreenAutomationStatus(AutomationState.Off, AutomationState.Off), snapshot.Automation);

        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        Assert.Equal(0, await db.TenantOperationalSettings.CountAsync(Ct));
    }

    /// <summary>Nothing holds an automation back any more, also not for a tenant an earlier release stored in Setup (WAS-47).</summary>
    [Fact]
    public async Task ATenantStoredInSetup_IsNotHeldBack_AndAnotherTenantsSwitchesDoNotCount()
    {
        await _tenants.SeedSettingsAsync(_tenant, TenantOperationalMode.Setup, autoApprove: true, autoPrint: true);
        await _tenants.SeedSettingsAsync(_otherTenant, TenantOperationalMode.Live);

        Assert.Equal(new LiveScreenAutomationStatus(AutomationState.Active, AutomationState.Active), (await LiveDataAsync(UserRole.Manager, _tenant)).Automation);
        Assert.Equal(new LiveScreenAutomationStatus(AutomationState.Off, AutomationState.Off), (await LiveDataAsync(UserRole.Manager, _otherTenant)).Automation);
    }

    // The Live Screen ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task RenderingAndPolling_NeverChangeTheSavedSettings()
    {
        await NewTenantAsync(autoApprove: true, autoPrint: true);
        var before = await SettingsRowAsync();

        for (var i = 0; i < 3; i++)
            await LiveDataAsync(UserRole.Owner);
        var settings = await OrderSettingsJsonAsync();

        Assert.Equal(before, await SettingsRowAsync());
        Assert.True(settings.GetProperty("autoApproveNewOrders").GetBoolean(), "the saved setting is shown as configured");
        Assert.True(settings.GetProperty("autoPrintReceiptOnAutoApprove").GetBoolean());
    }

    // Roles ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Every Live Screen role (the endpoint stays under <c>CanViewLiveScreen</c>) receives the orders and the same
    /// read-only effective automation states on every poll, and nothing else about the settings.
    /// </summary>
    [Theory]
    [InlineData(UserRole.Owner)]
    [InlineData(UserRole.Manager)]
    [InlineData(UserRole.Kitchen)]
    [InlineData(UserRole.Cashier)]
    [InlineData(UserRole.Viewer)]
    public async Task EveryLiveScreenRole_GetsTheOrders_AndTheReadOnlyAutomationStatus(UserRole role)
    {
        await NewTenantAsync(autoApprove: true, autoPrint: false);
        var order = await SeedOrderAsync();
        var modes = new FakeTenantModes();

        Assert.True(await AllowedAsync(role, typeof(OrdersController), nameof(OrdersController.LiveData)));

        var first = await LiveDataAsync(role);
        var second = await LiveDataAsync(role, modes: modes);

        Assert.Contains(first.Orders, o => o.Id == order);
        Assert.Contains(second.Orders, o => o.Id == order);
        Assert.Equal(new LiveScreenAutomationStatus(AutomationState.Active, AutomationState.Off), first.Automation);
        Assert.NotNull(second.Automation);
        Assert.Equal([_tenant], modes.ReadTenants);

        // Only the two effective states travel: no saved flag, mode, copy count or any other configuration value.
        var json = JsonSerializer.Serialize(first, Web);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(["autoApprove", "autoReceipt"],
            document.RootElement.GetProperty("automation").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        foreach (var forbidden in new[]
                 {
                     "autoApproveNewOrders", "autoPrintReceiptOnAutoApprove", "receiptPrintCopyCount",
                     "operationalMode", "Configured", "token", "secret", "password", "connection"
                 })
            Assert.DoesNotContain(forbidden, json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AllFiveRoles_SeeTheSameStatus_ForTheSameTenantState()
    {
        await NewTenantAsync(autoApprove: false, autoPrint: true);
        var roles = new[] { UserRole.Owner, UserRole.Manager, UserRole.Kitchen, UserRole.Cashier, UserRole.Viewer };

        var statuses = new List<LiveScreenAutomationStatus?>();
        foreach (var role in roles)
            statuses.Add((await LiveDataAsync(role)).Automation);

        Assert.All(statuses, status =>
            Assert.Equal(new LiveScreenAutomationStatus(AutomationState.Off, AutomationState.Active), status));
    }

    /// <summary>
    /// The settings stay protected: reading or changing order automation or the receipt printer
    /// settings needs Manager/Owner (receipt printer: Owner), exactly as before. Evaluated with the policies Program.cs
    /// registers, combining the controller's and the action's [Authorize] like MVC does.
    /// </summary>
    [Theory]
    [InlineData(UserRole.Owner, true, true)]
    [InlineData(UserRole.Manager, true, false)]
    [InlineData(UserRole.Kitchen, false, false)]
    [InlineData(UserRole.Cashier, false, false)]
    [InlineData(UserRole.Viewer, false, false)]
    public async Task OnlyManagersAndOwners_MayOpenOrChangeTheSettings(UserRole role, bool orderSettings, bool receiptPrinterSettings)
    {
        foreach (var action in new[] { nameof(OrdersController.GetOrderSettings), nameof(OrdersController.UpdateOrderSettings), nameof(OrdersController.UpdateOrderNumbering) })
            Assert.Equal(orderSettings, await AllowedAsync(role, typeof(OrdersController), action));
        Assert.Equal(orderSettings, await AllowedAsync(role, typeof(OrderSettingsController), nameof(OrderSettingsController.Index)));
        foreach (var action in new[]
                 {
                     nameof(ReceiptPrinterSettingsController.Index), nameof(ReceiptPrinterSettingsController.GetTemplateSettings),
                     nameof(ReceiptPrinterSettingsController.UpdateTemplateSettings)
                 })
            Assert.Equal(receiptPrinterSettings, await AllowedAsync(role, typeof(ReceiptPrinterSettingsController), action));

        // The Live Screen itself, with its read-only status, stays open to every Live Screen role.
        Assert.True(await AllowedAsync(role, typeof(OrdersController), nameof(OrdersController.LiveData)));
        Assert.True(await AllowedAsync(role, typeof(OrdersController), nameof(OrdersController.LiveDisplay)));
    }

    [Fact]
    public void TheLiveScreenKeepsItsPolicy_AndTheSettingsKeepTheirs()
    {
        Assert.Equal([TenantPolicies.CanViewOrders, TenantPolicies.CanViewLiveScreen], PoliciesOf(typeof(OrdersController), nameof(OrdersController.LiveData)));
        foreach (var action in new[] { nameof(OrdersController.GetOrderSettings), nameof(OrdersController.UpdateOrderSettings), nameof(OrdersController.UpdateOrderNumbering) })
            Assert.Equal([TenantPolicies.CanViewOrders, TenantPolicies.TenantManagerOrOwner], PoliciesOf(typeof(OrdersController), action));
    }

    /// <summary>The controller in these tests uses the shared policy mirror; it must agree with Program.cs.</summary>
    [Fact]
    public async Task TheSharedTestPolicies_MatchProgramCs()
    {
        foreach (var policy in new[]
                 {
                     TenantPolicies.TenantOwner, TenantPolicies.TenantManagerOrOwner, TenantPolicies.CanViewOrders,
                     TenantPolicies.CanViewLiveScreen, TenantPolicies.CanManageTenantSettings
                 })
            foreach (var role in Enum.GetValues<UserRole>())
                Assert.True(
                    (await Authorization(_tenant).AuthorizeAsync(Principal(role, _tenant), policy)).Succeeded
                        == (await RealPolicies(_tenant).AuthorizeAsync(Principal(role, _tenant), policy)).Succeeded,
                    $"{policy} / {role}");
    }

    // Failures and isolation ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData(UserRole.Manager)]
    [InlineData(UserRole.Kitchen)]
    public async Task AFailedStatusRead_KeepsTheOrders_AndLeavesTheIndicatorsAsTheyAre(UserRole role)
    {
        await NewTenantAsync(autoApprove: true, autoPrint: true);
        var order = await SeedOrderAsync();

        var snapshot = await LiveDataAsync(role, modes: new FakeTenantModes { FailReads = true });

        Assert.Null(snapshot.Automation);
        Assert.Contains(snapshot.Orders, o => o.Id == order);
    }

    [Fact]
    public async Task TheStatusIsReadForTheResolvedTenant_NeverFromTheRequest()
    {
        await NewTenantAsync(autoApprove: true, autoPrint: true);
        var modes = new FakeTenantModes();

        await LiveDataAsync(UserRole.Kitchen, modes: modes);

        Assert.Equal([_tenant], modes.ReadTenants);
        Assert.DoesNotContain(typeof(OrdersController).GetMethod(nameof(OrdersController.LiveData))!.GetParameters(),
            parameter => parameter.ParameterType == typeof(Guid) || parameter.ParameterType == typeof(Guid?) || parameter.ParameterType == typeof(string));
    }

    public void Dispose() => _tenants.Dispose();

    private async Task NewTenantAsync(bool autoApprove, bool autoPrint)
    {
        await _tenants.SeedSettingsAsync(_tenant, TenantOperationalMode.Live, autoApprove, autoPrint);
        await _tenants.SeedUserAsync(_tenant, _owner);
    }

    private async Task<(TenantOperationalMode, bool, bool, int, DateTime)> SettingsRowAsync()
    {
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        var row = await db.TenantOperationalSettings.AsNoTracking().SingleAsync(Ct);
        return (row.OperationalMode, row.AutoApproveNewOrders, row.AutoPrintReceiptOnAutoApprove, row.ReceiptPrintCopyCount, row.UpdatedAt);
    }

    private async Task<LiveScreenSnapshotResult> LiveDataAsync(UserRole role, Guid? tenantId = null, ITenantOperationalModeService? modes = null)
    {
        var tenant = tenantId ?? _tenant;
        var ok = Assert.IsType<OkObjectResult>(
            await Controller(role, tenant).LiveData(modes ?? new TenantOperationalModeService(_tenants, new Plans.FixedPackageGate()), new PlatformConnectionService(_tenants, null!, null!), new FakeYemeksepetiOrderIntake(), new FakeLiveScreenPrintStatus(), new FakeOrderRefunds(), new OwnChannel.NoOwnChannel(), new OwnChannel.NoOwnChannelPublishing(), Ct));
        return Assert.IsType<LiveScreenSnapshotResult>(ok.Value);
    }

    private async Task<JsonElement> OrderSettingsJsonAsync()
    {
        var ok = Assert.IsType<OkObjectResult>(await Controller(UserRole.Owner, _tenant).GetOrderSettings(Ct));
        return JsonDocument.Parse(JsonSerializer.Serialize(ok.Value, Web)).RootElement.Clone();
    }

    private OrdersController Controller(UserRole role, Guid tenantId) =>
        new(
            new FixedTenant(tenantId),
            new OrderReadService(_tenants, TimeProvider.System, NullLogger<OrderReadService>.Instance),
            actions: null!,
            orderSettings: new TenantOrderSettingsService(_tenants, null!, NullTenantChangeNotifier.Instance, TimeProvider.System, NullLogger<TenantOrderSettingsService>.Instance),
            receiptCreation: null!,
            manualPrint: null!,
            receiptTemplateSettings: null!,
            authorization: RealPolicies(tenantId),
            orderSettingsValidator: null!,
            logger: NullLogger<OrdersController>.Instance,
            localizer: null!)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = Principal(role, tenantId) }
            }
        };

    /// <summary>
    /// Whether the role may call the action: the controller's and the action's [Authorize] combined as the middleware
    /// does, evaluated with the policies exactly as Program.cs registers them.
    /// </summary>
    private async Task<bool> AllowedAsync(UserRole role, Type controller, string action)
    {
        var policy = await EndpointPolicyAsync(controller, action);
        return (await Authorization(_tenant).AuthorizeAsync(Principal(role, _tenant), null, policy)).Succeeded;
    }

    /// <summary>The policy names MVC combines for an action: the controller's [Authorize] and the action's.</summary>
    private static string[] PoliciesOf(Type controller, string action) =>
        controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
            .Concat(controller.GetMethod(action)!.GetCustomAttributes<AuthorizeAttribute>(inherit: true))
            .Select(attribute => attribute.Policy)
            .OfType<string>()
            .ToArray();

    private ClaimsPrincipal Principal(UserRole role, Guid tenantId) =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, _owner.ToString()),
                new Claim("TenantId", tenantId.ToString()),
                new Claim(ClaimTypes.Role, role.ToString())
            ],
            authenticationType: "Tenant"));

    private async Task<Guid> SeedOrderAsync()
    {
        var id = Guid.NewGuid();
        var receivedAt = DateTime.UtcNow.AddMinutes(-5);
        await using var db = await _tenants.CreateAsync(_tenant, Ct);
        db.Orders.Add(new Order
        {
            Id = id,
            Platform = FoodPlatform.TrendyolYemek,
            ExternalOrderId = "automation-roles",
            ExternalOrderCode = "automation-roles",
            IdempotencyKey = "automation-roles",
            InternalStatus = OrderStatus.New,
            PlatformStatus = "Created",
            CustomerName = "Test Customer",
            CustomerPhone = "+905550000000",
            CustomerAddress = "Test Address",
            TotalAmount = 100m,
            PaymentMethod = PaymentMethod.CreditCard,
            PaymentStatus = PaymentStatus.Paid,
            CreatedAtPlatform = receivedAt,
            ReceivedAt = receivedAt,
            RawPayloadJson = "{}",
            CreatedAt = receivedAt,
            UpdatedAt = receivedAt,
            Items =
            [
                new OrderItem { ProductName = "Lahmacun", Quantity = 1, UnitPrice = 100m, TotalPrice = 100m, CreatedAt = receivedAt, UpdatedAt = receivedAt }
            ]
        });
        await db.SaveChangesAsync(Ct);
        return id;
    }
}
