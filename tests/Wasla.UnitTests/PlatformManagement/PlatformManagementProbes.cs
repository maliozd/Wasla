using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// Test-only controllers served by <c>TenantSessionWebHost</c> next to the real Wasla.Web controllers. The branch and
/// menu screens (A2 WAS-273, B2 WAS-274) do not exist yet, so <see cref="Entry"/> stands in for one: it is declared the
/// way their entry points must be, and each action records where they would call the Application service and so the
/// provider. The other probes are deliberately wrong, so the endpoint contract test can show that it finds each mistake.
/// They are nested types, which MVC's default discovery skips; only <see cref="AddPlatformManagementProbes"/> adds them.
/// </summary>
public static class PlatformManagementProbes
{
    public const string EntryPath = "/platform-management-probe";

    /// <summary>A correct entry point: the policy, the gate, and antiforgery on its write.</summary>
    [Area(AreaNames.Tenant)]
    [Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManagePlatformStoreAndMenu)]
    [PlatformManagementRequired]
    [Route("platform-management-probe")]
    public sealed class Entry(ProviderCallRecorder calls, IAntiforgery antiforgery) : Controller
    {
        [HttpGet("")]
        public IActionResult Read()
        {
            calls.Record("read");
            var token = antiforgery.GetAndStoreTokens(HttpContext).RequestToken;
            return Content($"<form><input name=\"__RequestVerificationToken\" type=\"hidden\" value=\"{token}\" /></form>", "text/html");
        }

        [HttpPost("")]
        [ValidateAntiForgeryToken]
        public IActionResult Write()
        {
            calls.Record("write");
            return Ok();
        }
    }

    [Area(AreaNames.Tenant)]
    [Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManagePlatformStoreAndMenu)]
    [Route("platform-management-probe/no-gate")]
    public sealed class WithoutGate : Controller
    {
        [HttpGet("")]
        public IActionResult Read() => Ok();
    }

    [Area(AreaNames.Tenant)]
    [Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManagePlatformStoreAndMenu)]
    [PlatformManagementRequired]
    [Route("platform-management-probe/no-antiforgery")]
    public sealed class WriteWithoutAntiforgery : Controller
    {
        [HttpPost("")]
        public IActionResult Write() => Ok();

        [HttpPost("ignored")]
        [ValidateAntiForgeryToken]
        [IgnoreAntiforgeryToken]
        public IActionResult WriteIgnoringToken() => Ok();

        [Route("any-method")]
        public IActionResult AnyMethod() => Ok();
    }

    /// <summary>Under an Owner-only class policy the action policy cannot admit a Manager.</summary>
    [Area(AreaNames.Tenant)]
    [Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManageTenantSettings)]
    [Route("platform-management-probe/stacked")]
    public sealed class StackedOnAnotherPolicy : Controller
    {
        [HttpGet("")]
        [Authorize(Policy = TenantPolicies.CanManagePlatformStoreAndMenu)]
        [PlatformManagementRequired]
        public IActionResult Read() => Ok();
    }

    [Area(AreaNames.Tenant)]
    [Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanViewOrders)]
    [PlatformManagementRequired]
    [Route("platform-management-probe/gate-only")]
    public sealed class GateWithoutPolicy : Controller
    {
        [HttpGet("")]
        public IActionResult Read() => Ok();
    }

    [Area(AreaNames.Tenant)]
    [Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManagePlatformStoreAndMenu)]
    [PlatformManagementRequired]
    [Route("platform-management-probe/anonymous")]
    public sealed class Anonymous : Controller
    {
        [HttpGet("")]
        [AllowAnonymous]
        public IActionResult Read() => Ok();
    }

    [Area(AreaNames.Admin)]
    [Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManagePlatformStoreAndMenu)]
    [PlatformManagementRequired]
    [Route("admin/platform-management-probe")]
    public sealed class InCentralAdmin : Controller
    {
        [HttpGet("")]
        public IActionResult Read() => Ok();
    }

    public static IReadOnlyList<Type> WrongProbes { get; } =
        [typeof(WithoutGate), typeof(WriteWithoutAntiforgery), typeof(StackedOnAnotherPolicy), typeof(GateWithoutPolicy), typeof(Anonymous), typeof(InCentralAdmin)];

    /// <summary>Adds the given probes (by default only <see cref="Entry"/>) and the call recorder to a Web host.</summary>
    public static void AddPlatformManagementProbes(this IServiceCollection services, params Type[] probes)
    {
        services.AddSingleton<ProviderCallRecorder>();
        services.AddControllers().ConfigureApplicationPartManager(manager =>
            manager.FeatureProviders.Add(new ProbeControllers(probes.Length == 0 ? [typeof(Entry)] : probes)));
    }

    private sealed class ProbeControllers(IReadOnlyList<Type> probes) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var probe in probes)
                feature.Controllers.Add(probe.GetTypeInfo());
        }
    }
}

/// <summary>Counts what a probe action did: the place where an entry point would call its service and the provider.</summary>
public sealed class ProviderCallRecorder
{
    private readonly ConcurrentQueue<string> _calls = new();

    public IReadOnlyList<string> Calls => _calls.ToArray();

    public void Record(string call) => _calls.Enqueue(call);
}
