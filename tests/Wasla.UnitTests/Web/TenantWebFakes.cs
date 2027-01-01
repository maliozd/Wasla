using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Wasla.Infrastructure.Security;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Setup;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.Printing;
using Wasla.Domain.Enums;
using Wasla.Web.Security;

namespace Wasla.UnitTests.Web;

/// <summary>Stand-ins several tenant page tests share.</summary>
internal static class TenantWebFakes
{
    internal sealed class FixedTenant(Guid tenantId) : ICurrentTenantService
    {
        public ResolvedTenantDto? CurrentTenant { get; } = new(tenantId, "Tenant", "tenant", "tenant.app.wasla.local");
    }

    internal sealed class FixedNavigation(TenantNavigationPermissions permissions) : ITenantNavigationAuthorizationService
    {
        public Task<TenantNavigationPermissions> GetPermissionsAsync(ClaimsPrincipal user) => Task.FromResult(permissions);
    }

    /// <summary>The tenant's automation settings: both off.</summary>
    internal sealed class FakeTenantModes : ITenantOperationalModeService
    {
        public bool FailReads { get; set; }
        public List<Guid> ReadTenants { get; } = new();

        public Task<TenantAutomationStatus> GetAutomationStatusAsync(Guid tenantId, CancellationToken ct)
        {
            ReadTenants.Add(tenantId);
            if (FailReads)
                throw new InvalidOperationException("database unavailable");
            return Task.FromResult(TenantAutomationStatus.WithoutSettings);
        }
    }

    internal sealed class FakeSetupStatus : ITenantSetupStatusService
    {
        public bool PlatformReady { get; set; }
        public bool PrintingReady { get; set; }
        public int Writes { get; private set; }

        public Task<TenantSetupStatus> GetAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantSetupStatus(
                Platform: new TenantSetupStep(PlatformReady, IsAvailable: true),
                Printer: new TenantSetupStep(PrintingReady, IsAvailable: true),
                IsFinished: Writes > 0));

        public Task<bool> CompleteGuidanceAsync(Guid tenantId, CancellationToken ct)
        {
            Writes++;
            return Task.FromResult(true);
        }
    }

    /// <summary>
    /// Print Bridge devices per tenant, for the device guide's page selection. Only the tenant-scoped list is
    /// readable; every action that changes a device or issues a token fails the test.
    /// </summary>
    internal sealed class FakePrintBridgeDevices : IPrintBridgeDeviceManagementService
    {
        private readonly Dictionary<Guid, List<PrintBridgeDeviceSummaryDto>> _byTenant = new();

        public List<Guid> ListedTenants { get; } = new();
        public bool FailReads { get; set; }

        public PrintBridgeDeviceSummaryDto Add(Guid tenantId, string name, bool isActive = true, DateTime? lastSeenAtUtc = null)
        {
            var device = new PrintBridgeDeviceSummaryDto(
                Guid.NewGuid(), name, isActive, lastSeenAtUtc, "PC", null, null, null,
                PrintBridgeConnectionStatusCalculator.Calculate(isActive, lastSeenAtUtc));
            if (!_byTenant.TryGetValue(tenantId, out var devices))
                _byTenant[tenantId] = devices = new List<PrintBridgeDeviceSummaryDto>();
            devices.Add(device);
            return device;
        }

        public Task<IReadOnlyList<PrintBridgeDeviceSummaryDto>> ListDevicesAsync(Guid tenantId, CancellationToken ct)
        {
            ListedTenants.Add(tenantId);
            if (FailReads)
                throw new InvalidOperationException("database unavailable");
            return Task.FromResult<IReadOnlyList<PrintBridgeDeviceSummaryDto>>(
                _byTenant.TryGetValue(tenantId, out var devices) ? devices.ToArray() : []);
        }

        /// <summary>Tenant-scoped like the real query: another tenant's device id finds nothing.</summary>
        public Task<PrintBridgeDeviceDetailsDto?> GetDeviceDetailsAsync(Guid tenantId, Guid deviceId, CancellationToken ct)
        {
            var device = _byTenant.TryGetValue(tenantId, out var devices) ? devices.FirstOrDefault(d => d.Id == deviceId) : null;
            return Task.FromResult(device is null
                ? null
                : new PrintBridgeDeviceDetailsDto(device.Id, device.Name, device.IsActive, DateTime.UtcNow, device.LastSeenAtUtc,
                    device.MachineName, null, null, null, device.ConnectionStatus, HasToken: true));
        }

        public Task<GeneratePrintBridgeTokenResult> CreateDeviceAsync(Guid tenantId, string deviceName, Guid setupAttemptId, CancellationToken ct) => throw Forbidden();
        public Task<GeneratePrintBridgeTokenResult?> RenewUnusedDeviceAsync(Guid tenantId, CancellationToken ct) => throw Forbidden();
        public Task<GeneratePrintBridgeTokenResult> RegenerateTokenAsync(Guid tenantId, Guid deviceId, CancellationToken ct) => throw Forbidden();
        public Task<bool> SetDeviceActiveAsync(Guid tenantId, Guid deviceId, bool isActive, CancellationToken ct) => throw Forbidden();
        public Task<RemovePrintBridgeDeviceResult> RemoveDeviceAsync(Guid tenantId, Guid deviceId, CancellationToken ct) => throw Forbidden();
        public Task<RenamePrintBridgeDeviceResult> UpdateDeviceNameAsync(Guid tenantId, Guid deviceId, string deviceName, CancellationToken ct) => throw Forbidden();

        private static Exception Forbidden([System.Runtime.CompilerServices.CallerMemberName] string? action = null) =>
            new InvalidOperationException($"Guided setup must not call {action}.");
    }

    internal sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    /// <summary>As the authorization middleware does: the controller's and the action's [Authorize] data, combined.</summary>
    internal static async Task<AuthorizationPolicy> EndpointPolicyAsync(Type controller, string action)
    {
        var method = Actions(controller).Single(m => m.Name == action);
        Assert.Empty(method.GetCustomAttributes<AllowAnonymousAttribute>());
        var data = controller.GetCustomAttributes<AuthorizeAttribute>().Concat(method.GetCustomAttributes<AuthorizeAttribute>()).ToArray();
        var provider = new DefaultAuthorizationPolicyProvider(Options.Create(ProgramPolicyOptions()));
        return (await AuthorizationPolicy.CombineAsync(provider, data))!;
    }

    internal static IAuthorizationService Authorization(Guid currentTenant)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(options => Register(options));
        services.AddSingleton<ICurrentTenantService>(new FixedTenant(currentTenant));
        services.AddScoped<IAuthorizationHandler, TenantRoleAuthorizationHandler>();
        return services.BuildServiceProvider().GetRequiredService<IAuthorizationService>();
    }

    private static IEnumerable<MethodInfo> Actions(Type controller) =>
        controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(method => !method.IsSpecialName && method.GetCustomAttributes<NonActionAttribute>().Count() == 0);

    /// <summary>The role policies exactly as Web Program.cs registers them (the shared tenant policy table).</summary>
    private static void Register(AuthorizationOptions options)
    {
        var program = File.ReadAllText(Admin.TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Program.cs"));
        Assert.Contains("options.AddWaslaTenantRolePolicies()", program, StringComparison.Ordinal);
        options.AddWaslaTenantRolePolicies();
    }

    private static AuthorizationOptions ProgramPolicyOptions()
    {
        var options = new AuthorizationOptions();
        Register(options);
        return options;
    }

    internal static IAuthorizationService RealPolicies(Guid tenantId) => Authorization(tenantId);
}
