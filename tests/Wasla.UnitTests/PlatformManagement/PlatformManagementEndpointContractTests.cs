using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Wasla.UnitTests.Auth;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-268: every Wasla.Web endpoint of platform branch and menu management is declared the same way, read from the
/// endpoints the running Web host actually maps:
/// <list type="bullet">
/// <item>it is in the tenant area and admits exactly <c>CanManagePlatformStoreAndMenu</c> (Owner and Manager), with no other
/// policy, role list or anonymous access;</item>
/// <item>it carries the server-side rollout gate (<see cref="PlatformManagementRequiredAttribute"/>), and the gate is
/// never used without that policy;</item>
/// <item>a write (any method other than GET or HEAD) validates the antiforgery token and never ignores it.</item>
/// </list>
/// The branch and menu screens (A2 WAS-273, B2 WAS-274) do not exist yet, so no real endpoint carries the policy today.
/// The probes show that the check finds each mistake; when those screens are added, their endpoints fall under it, and
/// <see cref="EveryRealEntryPoint_IsInTheHttpMatrix"/> makes them join the HTTP role and gate matrix.
/// </summary>
public sealed class PlatformManagementEndpointContractTests : IAsyncLifetime
{
    private TenantSessionWebHost _web = null!;

    public async ValueTask InitializeAsync() =>
        _web = await TenantSessionWebHost.StartAsync(configureServices: services =>
            services.AddPlatformManagementProbes([typeof(PlatformManagementProbes.Entry), .. PlatformManagementProbes.WrongProbes]));

    public async ValueTask DisposeAsync() => await _web.DisposeAsync();

    [Fact]
    public void TheContract_FindsEachMistake_AndAcceptsTheEntryProbe()
    {
        var violations = Violations(Endpoints().Where(e => IsProbe(e.Controller)));

        Assert.Equal(
            new[]
            {
                "Anonymous.Read: admits anonymous requests",
                "GateWithoutPolicy.Read: carries the gate without the CanManagePlatformStoreAndMenu policy",
                "InCentralAdmin.Read: is outside the tenant area",
                "StackedOnAnotherPolicy.Read: requires another policy or role as well (CanManageTenantSettings)",
                "WithoutGate.Read: lacks the rollout gate (PlatformManagementRequired)",
                "WriteWithoutAntiforgery.AnyMethod: accepts a write without validating the antiforgery token",
                "WriteWithoutAntiforgery.Write: accepts a write without validating the antiforgery token",
                "WriteWithoutAntiforgery.WriteIgnoringToken: ignores the antiforgery token"
            },
            violations.Order(StringComparer.Ordinal));
        Assert.Contains(Endpoints(), e => e.Controller == typeof(PlatformManagementProbes.Entry) && e.Methods.Contains(HttpMethods.Post));
    }

    [Fact]
    public void EveryRealWebEndpoint_KeepsTheContract()
    {
        var real = Endpoints().Where(e => !IsProbe(e.Controller)).ToList();

        Assert.NotEmpty(real);
        Assert.Empty(Violations(real));
    }

    /// <summary>
    /// The HTTP matrix (<see cref="PlatformManagementWebAccessTests"/>) runs every case on the entry probe and on each
    /// entry point listed in <see cref="PlatformManagementWebAccessTests.RealEntries"/>: every role, antiforgery, the gate
    /// off, the gate on for another tenant, and a tenant that has left Orders or has been deactivated. Each real endpoint
    /// that A2 and B2 add must be listed there, and listing it is what runs it.
    /// </summary>
    [Fact]
    public void EveryRealEntryPoint_IsInTheHttpMatrix()
    {
        var real = Endpoints()
            .Where(e => !IsProbe(e.Controller) && (e.Policies.Contains(TenantPolicies.CanManagePlatformStoreAndMenu) || e.HasGate))
            .Select(e => e.Route)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Empty(real.Except(PlatformManagementWebAccessTests.RealEntryPoints).Order(StringComparer.Ordinal));
        // A listed route that the host does not map would run nothing real.
        Assert.Empty(PlatformManagementWebAccessTests.RealEntryPoints.Except(real).Order(StringComparer.Ordinal));
    }

    /// <summary>The matrix names its probe endpoints exactly as this test reads them from the host, so a listed route is the mapped one.</summary>
    [Fact]
    public void TheMatrix_NamesTheProbeEndpoints_AsTheHostMapsThem()
    {
        Assert.Equal(
            Endpoints().Where(e => e.Controller == typeof(PlatformManagementProbes.Entry)).Select(e => e.Route).Order(StringComparer.Ordinal),
            PlatformManagementWebAccessTests.ProbeEntries.Select(e => e.Route).Order(StringComparer.Ordinal));
    }

    /// <summary>Central Admin keeps its own scheme and never uses the tenant policy or the gate.</summary>
    [Fact]
    public void CentralAdmin_HasNoPlatformManagementEndpoint()
    {
        Assert.DoesNotContain(Endpoints(), e => !IsProbe(e.Controller) && e.Area == AreaNames.Admin
            && (e.HasGate || e.Policies.Contains(TenantPolicies.CanManagePlatformStoreAndMenu)));
    }

    private static bool IsProbe(Type controller) => controller.DeclaringType == typeof(PlatformManagementProbes);

    private static IEnumerable<string> Violations(IEnumerable<EndpointFacts> endpoints)
    {
        foreach (var e in endpoints)
        {
            var hasPolicy = e.Policies.Contains(TenantPolicies.CanManagePlatformStoreAndMenu);
            if (!hasPolicy)
            {
                if (e.HasGate)
                    yield return $"{e.Name}: carries the gate without the {TenantPolicies.CanManagePlatformStoreAndMenu} policy";
                continue;
            }

            if (e.Area != AreaNames.Tenant)
                yield return $"{e.Name}: is outside the tenant area";
            if (e.AllowsAnonymous)
                yield return $"{e.Name}: admits anonymous requests";
            var others = e.Policies.Where(p => p is not null && p != TenantPolicies.CanManagePlatformStoreAndMenu).ToList();
            if (others.Count > 0 || e.HasRoleList)
                yield return $"{e.Name}: requires another policy or role as well ({string.Join(", ", others)})";
            if (!e.HasGate)
                yield return $"{e.Name}: lacks the rollout gate (PlatformManagementRequired)";
            if (e.IgnoresAntiforgery)
                yield return $"{e.Name}: ignores the antiforgery token";
            else if (e.IsWrite && !e.ValidatesAntiforgery)
                yield return $"{e.Name}: accepts a write without validating the antiforgery token";
        }
    }

    /// <summary>One controller action as the host maps it, with the metadata and filters MVC applies to it.</summary>
    private sealed record EndpointFacts(
        Type Controller,
        string Name,
        string Route,
        string? Area,
        IReadOnlyList<string?> Policies,
        bool HasRoleList,
        bool AllowsAnonymous,
        bool HasGate,
        IReadOnlyCollection<string> Methods,
        bool ValidatesAntiforgery,
        bool IgnoresAntiforgery)
    {
        /// <summary>Any method other than GET or HEAD; an action without a method constraint accepts every method.</summary>
        public bool IsWrite => Methods.Count == 0 || Methods.Any(m => !HttpMethods.IsGet(m) && !HttpMethods.IsHead(m));
    }

    private IReadOnlyList<EndpointFacts> Endpoints()
    {
        var endpoints = _web.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Select(e => (Endpoint: e, Action: e.Metadata.GetMetadata<ControllerActionDescriptor>()))
            .Where(e => e.Action is not null)
            .ToList();
        Assert.NotEmpty(endpoints);

        return endpoints.Select(e =>
        {
            var action = e.Action!;
            var authorize = e.Endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
            var filters = action.FilterDescriptors.Select(f => f.Filter).ToList();
            return new EndpointFacts(
                action.ControllerTypeInfo.AsType(),
                $"{action.ControllerTypeInfo.Name}.{action.ActionName}",
                $"{string.Join(",", e.Endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["*"])} {e.Endpoint.RoutePattern.RawText}",
                action.RouteValues.TryGetValue("area", out var area) ? area : null,
                authorize.Select(a => a.Policy).ToList(),
                authorize.Any(a => !string.IsNullOrEmpty(a.Roles)),
                e.Endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null,
                filters.OfType<PlatformManagementRequiredAttribute>().Any(),
                e.Endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [],
                filters.Any(f => f is ValidateAntiForgeryTokenAttribute or AutoValidateAntiforgeryTokenAttribute),
                filters.OfType<IgnoreAntiforgeryTokenAttribute>().Any());
        }).ToList();
    }
}
