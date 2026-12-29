using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Wasla.Application.Demos;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;
using Wasla.Web;
using Wasla.Web.Areas.Tenant.Controllers;
using Wasla.Web.Models.Help;
using Wasla.Web.Security;
using static Wasla.UnitTests.Web.TenantWebFakes;

namespace Wasla.UnitTests.Web;

/// <summary>Help and guides: its topics, its action links and its place in the sidebar.</summary>
public sealed class HelpPageTests
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();

    [Fact]
    public async Task Help_ShowsActionLinksOnlyForPermittedPages_AndUsesTheCanonicalWindow()
    {
        var kitchen = new TenantNavigationPermissions(false, true, true, true, false, false, false, false, false, false);
        var controller = new HelpController(
            new FixedNavigation(kitchen),
            new DenyAll(),
            new FixedTenant(_tenantId),
            new Wasla.UnitTests.DevelopmentTools.TestHostEnvironment("Production"),
            Microsoft.Extensions.Options.Options.Create(new Wasla.Web.DevelopmentTools.DevelopmentToolsOptions()))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var model = Assert.IsType<HelpPageViewModel>(Assert.IsType<ViewResult>(await controller.Index()).Model);

        Assert.False(model.CanOpenPlatformConnections);
        Assert.False(model.CanOpenPrintBridgeSetup);
        Assert.False(model.CanOpenPrintBridgeDevices);
        Assert.False(model.CanOpenReceiptPrinterSettings);
        Assert.True(model.CanOpenLiveScreen);
        Assert.True(model.CanOpenOrders);
        Assert.Equal((int)LiveScreenVisibility.RecentDeliveredWindow.TotalMinutes, model.DeliveredWindowMinutes);
        Assert.False(model.ShowDevelopmentTools);
    }

    [Fact]
    public void HelpPage_CoversEveryRequiredTopic_WithoutTourControls()
    {
        var help = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Help", "Index.cshtml");
        string[] topics =
        [
            "help-trendyol", "help-yemeksepeti", "help-platform-manage", "help-print-bridge", "help-print-bridge-devices", "help-printer",
            "help-test-print", "help-live-screen", "help-approve", "help-prepare", "help-ready",
            "help-courier-pickup", "help-delivered", "help-delivered-window", "help-order-history", "help-troubleshooting"
        ];

        foreach (var topic in topics)
        {
            Assert.Contains($"<article id=\"{topic}\"", help, StringComparison.Ordinal);
            Assert.Contains($"(\"{topic}\",", help, StringComparison.Ordinal);
        }

        Assert.Contains("<h1", help, StringComparison.Ordinal);
        Assert.Contains("<nav class=\"wasla-help__contents\" aria-labelledby=", help, StringComparison.Ordinal);
        Assert.Contains("Model.DeliveredWindowMinutes", help, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"\b2 (dakika|minutes)", RegexOptions.IgnoreCase), help);
        foreach (var forbidden in new[] { "ProductTour", "data-wasla-tour", "Tour.Replay", "wasla-tour", "Demo." })
            Assert.DoesNotContain(forbidden, help, StringComparison.Ordinal);
    }

    [Fact]
    public void HelpNavigation_IsInTheSidebarFoot_ForEveryTenantRole()
    {
        var footer = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_TenantSidebarFooter.cshtml");
        var controller = typeof(HelpController).GetCustomAttribute<AuthorizeAttribute>()!;

        // Every tenant role has CanViewOrders, so every role sees Help in the sidebar's fixed foot.
        Assert.Matches(new Regex(@"@if \(Model\.CanViewOrders\)\s*\{\s*<ul class=""nav flex-column wasla-sidebar-nav-footer"">\s*<li class=""nav-item"">\s*<a class=""nav-link @\(helpActive \? ""active"" : """"\)""[^>]*asp-area=""Tenant"" asp-controller=""Help""", RegexOptions.Singleline), footer);
        Assert.Contains("@L[\"Help.Title\"]", footer, StringComparison.Ordinal);
        Assert.Equal(TenantPolicies.CanViewOrders, controller.Policy);
    }

    private sealed class DenyAll : IAuthorizationService
    {
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements) =>
            Task.FromResult(AuthorizationResult.Failed());

        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName) =>
            Task.FromResult(AuthorizationResult.Failed());
    }

    private static string Read(params string[] segments) => File.ReadAllText(Admin.TenantOperationsRulesTests.RepoFile(segments)).ReplaceLineEndings("\n");
}
