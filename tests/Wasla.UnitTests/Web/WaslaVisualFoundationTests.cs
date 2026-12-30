using System.Xml.Linq;

namespace Wasla.UnitTests.Web;

public sealed class WaslaVisualFoundationTests
{
    private static readonly string[] LocalizedCultures = ["tr-TR", "en-US", "ar-SA", "ru-RU"];

    [Fact]
    public void TenantLayout_LoadsFoundationStylesheetOnceAfterThemeAndSite()
    {
        var layout = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_TenantLayout.cshtml");

        Assert.Equal(1, CountOccurrences(layout, "css/wasla-foundation.css"));
        Assert.True(
            layout.IndexOf("css/wasla-theme.css", StringComparison.Ordinal)
            < layout.IndexOf("css/site.css", StringComparison.Ordinal));
        Assert.True(
            layout.IndexOf("css/site.css", StringComparison.Ordinal)
            < layout.IndexOf("css/wasla-foundation.css", StringComparison.Ordinal));
        Assert.True(
            layout.IndexOf("css/wasla-foundation.css", StringComparison.Ordinal)
            < layout.IndexOf("css/wasla-toast.css", StringComparison.Ordinal));
    }

    [Fact]
    public void TenantLayout_DoesNotAddExternalFontOrDesignSystemDependencies()
    {
        var layout = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_TenantLayout.cshtml");
        var foundation = Read("src", "Wasla.Web", "wwwroot", "css", "wasla-foundation.css");

        Assert.DoesNotContain("fonts.googleapis.com", layout, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fonts.gstatic.com", layout, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fonts.googleapis.com", foundation, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tailwind", foundation, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cdn.jsdelivr.net/npm/@", foundation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TenantSidebar_KeepsAuthorizationRoutesAndLiveScreenContract()
    {
        var layout = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_TenantLayout.cshtml");
        var settings = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_TenantSettingsNav.cshtml");
        var footer = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_TenantSidebarFooter.cshtml");

        Assert.Contains("navPermissions.CanViewReports", layout, StringComparison.Ordinal);
        Assert.Contains("navPermissions.CanViewOrders", layout, StringComparison.Ordinal);
        Assert.Contains("navPermissions.CanViewLiveScreen", layout, StringComparison.Ordinal);
        Assert.Contains("asp-action=\"LiveDisplay\"", layout, StringComparison.Ordinal);
        Assert.Contains("target=\"_blank\"", layout, StringComparison.Ordinal);
        Assert.Contains("rel=\"noopener noreferrer\"", layout, StringComparison.Ordinal);
        // The layout reads the permissions once and hands them to the two sidebar partials.
        Assert.Equal(1, CountOccurrences(layout, "TenantNavigation.GetPermissionsAsync"));
        Assert.Contains("Html.PartialAsync(\"_TenantSettingsNav\", navPermissions)", layout, StringComparison.Ordinal);
        Assert.Contains("Html.PartialAsync(\"_TenantSidebarFooter\", navPermissions)", layout, StringComparison.Ordinal);
        // Users moved into "Setup and settings"; the settings dropdown is gone.
        Assert.Contains("Model.CanManageTenantUsers", settings, StringComparison.Ordinal);
        Assert.Contains("Navigation.UserSettings", settings, StringComparison.Ordinal);
        Assert.Contains("bi bi-people", settings, StringComparison.Ordinal);
        Assert.DoesNotContain("Navigation.UserSettings", layout, StringComparison.Ordinal);
        Assert.DoesNotContain("data-bs-toggle=\"dropdown\"", settings, StringComparison.Ordinal);
        Assert.Contains("asp-action=\"Logout\"", settings, StringComparison.Ordinal);
        // Without a settings link, Logout stays in the foot.
        Assert.Contains("!Model.CanViewAnySettingsLink", footer, StringComparison.Ordinal);
        Assert.Contains("asp-action=\"Logout\"", footer, StringComparison.Ordinal);
        Assert.Contains("wasla-tenant-shell", layout, StringComparison.Ordinal);
    }

    [Fact]
    public void UsersIndex_KeepsAddUserAndDetailsContracts()
    {
        var index = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "TenantUsers", "Index.cshtml");
        var controller = Read("src", "Wasla.Web", "Areas", "Tenant", "Controllers", "TenantUsersController.cs");

        Assert.Contains("[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManageTenantUsers)]", controller, StringComparison.Ordinal);
        Assert.Contains("ListUsersAsync", controller, StringComparison.Ordinal);
        Assert.Contains("TenantUserRoleOptions.All", controller, StringComparison.Ordinal);
        Assert.Contains("ActionUrl = \"/settings/users/create\"", index, StringComparison.Ordinal);
        Assert.Contains("Eyebrow = L[\"Navigation.Settings\"].Value", index, StringComparison.Ordinal);
        Assert.DoesNotContain("Eyebrow = L[\"Navigation.UserSettings\"]", index, StringComparison.Ordinal);
        Assert.Contains("TenantUsers.AddUser", index, StringComparison.Ordinal);
        Assert.Contains("asp-action=\"Details\"", index, StringComparison.Ordinal);
        Assert.Contains("value=\"@role.ToString()\"", index, StringComparison.Ordinal);
        Assert.Contains("data-role=\"@user.Role.ToString()\"", index, StringComparison.Ordinal);
        Assert.Contains("wasla-col--secondary", index, StringComparison.Ordinal);
        Assert.Contains("wasla-table__cell-label", index, StringComparison.Ordinal);
        Assert.Contains("data-label=\"@L[\"TenantUsers.Role\"]\"", index, StringComparison.Ordinal);
        Assert.Contains("TenantUsers.Role.{user.Role}", index, StringComparison.Ordinal);
        Assert.Contains("TenantUsers.Active", index, StringComparison.Ordinal);
        Assert.Contains("TenantUsers.Inactive", index, StringComparison.Ordinal);
        // The "Not recorded" empty state lives in the _LastLogin partial shared with the details page.
        Assert.Contains("<partial name=\"_LastLogin\"", index, StringComparison.Ordinal);
        Assert.Contains("data-users-filter", index, StringComparison.Ordinal);
        Assert.Contains("TenantUsers.EmptyTitle", index, StringComparison.Ordinal);
        Assert.Contains("TenantUsers.NoResultsTitle", index, StringComparison.Ordinal);
        Assert.DoesNotContain("asp-action=\"ChangeRole\"", index, StringComparison.Ordinal);
        Assert.DoesNotContain(">Add user<", index, StringComparison.Ordinal);
        Assert.DoesNotContain(">Kullanıcı ekle<", index, StringComparison.Ordinal);
    }

    [Fact]
    public void UsersFilterScript_FiltersExistingRowsWithoutDuplicatingTheList()
    {
        var js = Read("src", "Wasla.Web", "wwwroot", "js", "tenant-users-index.js");
        var index = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "TenantUsers", "Index.cshtml");

        Assert.Contains("data-user-row", js, StringComparison.Ordinal);
        Assert.Contains("row.hidden", js, StringComparison.Ordinal);
        Assert.Contains("replace(/İ/g, \"i\")", js, StringComparison.Ordinal);
        Assert.Contains("tabindex", js, StringComparison.Ordinal);
        Assert.DoesNotContain("cloneNode", js, StringComparison.Ordinal);
        Assert.DoesNotContain("innerHTML", js, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(index, "data-user-row"));
        Assert.Equal(1, CountOccurrences(index, "class=\"wasla-table\""));
        Assert.DoesNotContain("wasla-table wasla-table--mobile", index, StringComparison.Ordinal);
    }

    [Fact]
    public void Phase2C_DoesNotModifyOrdersOrLiveScreenFeatureFiles()
    {
        var liveScreen = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Orders", "_LiveScreenOrders.cshtml");
        var table = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Orders", "_OrdersTable.cshtml");
        var detail = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Orders", "_OrderFocusPanel.cshtml");

        Assert.Contains("wasla-live-screen-card", liveScreen, StringComparison.Ordinal);
        Assert.DoesNotContain("oh-live-screen-card", liveScreen, StringComparison.Ordinal);
        Assert.Contains("wasla-orders-table", table, StringComparison.Ordinal);
        Assert.DoesNotContain("oh-orders-table", table, StringComparison.Ordinal);
        Assert.Contains("wasla-live-detail", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("oh-live-detail", detail, StringComparison.Ordinal);
        Assert.False(IsDirty("docs/orders-printjob-status-signalr.md"));
        Assert.False(IsDirty("docs/temporary-receipt-test-output.md"));
    }

    [Fact]
    public void LiveScreenLayout_DoesNotLoadTenantFoundationStylesheet()
    {
        var liveLayout = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_OrdersDisplayLayout.cshtml");
        var tenantLayout = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_TenantLayout.cshtml");
        var foundation = Read("src", "Wasla.Web", "wwwroot", "css", "wasla-foundation.css");
        var theme = Read("src", "Wasla.Web", "wwwroot", "css", "wasla-theme.css");

        Assert.DoesNotContain("css/wasla-foundation.css", liveLayout, StringComparison.Ordinal);
        Assert.DoesNotContain("wasla-tenant-shell", liveLayout, StringComparison.Ordinal);
        Assert.Contains("wasla-tenant-shell", tenantLayout, StringComparison.Ordinal);
        Assert.Contains("body.wasla-tenant-shell", foundation, StringComparison.Ordinal);
        Assert.Contains("--wasla-content-wide: 84rem", foundation, StringComparison.Ordinal);
        Assert.Contains(".wasla-col--secondary", foundation, StringComparison.Ordinal);
        Assert.DoesNotContain(":root {", foundation, StringComparison.Ordinal);
        Assert.Contains("--color-bg: #fafafa;", theme, StringComparison.Ordinal);
        Assert.DoesNotContain("--color-bg: #f6f1ea;", theme, StringComparison.Ordinal);
    }

    [Fact]
    public void RoleLabels_AreLocalizedWhileMachineValuesStayStable()
    {
        var expected = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
        {
            ["en-US"] = new()
            {
                ["TenantUsers.Role.Owner"] = "Owner",
                ["TenantUsers.Role.Manager"] = "Manager",
                ["TenantUsers.Role.Kitchen"] = "Kitchen",
                ["TenantUsers.Role.Cashier"] = "Cashier",
                ["TenantUsers.Role.Viewer"] = "Viewer"
            },
            ["tr-TR"] = new()
            {
                ["TenantUsers.Role.Owner"] = "Sahip",
                ["TenantUsers.Role.Manager"] = "Yönetici",
                ["TenantUsers.Role.Kitchen"] = "Mutfak",
                ["TenantUsers.Role.Cashier"] = "Kasiyer",
                ["TenantUsers.Role.Viewer"] = "Görüntüleyici"
            },
            ["ar-SA"] = new()
            {
                ["TenantUsers.Role.Owner"] = "المالك",
                ["TenantUsers.Role.Manager"] = "المدير",
                ["TenantUsers.Role.Kitchen"] = "المطبخ",
                ["TenantUsers.Role.Cashier"] = "الكاشير",
                ["TenantUsers.Role.Viewer"] = "العارض"
            },
            ["ru-RU"] = new()
            {
                ["TenantUsers.Role.Owner"] = "Владелец",
                ["TenantUsers.Role.Manager"] = "Менеджер",
                ["TenantUsers.Role.Kitchen"] = "Кухня",
                ["TenantUsers.Role.Cashier"] = "Кассир",
                ["TenantUsers.Role.Viewer"] = "Наблюдатель"
            }
        };

        foreach (var culture in LocalizedCultures)
        {
            var resources = ReadResourceValues(culture);
            foreach (var (key, value) in expected[culture])
            {
                Assert.True(resources.TryGetValue(key, out var actual), $"{key} missing for {culture}.");
                Assert.Equal(value, actual);
            }
        }

        var index = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "TenantUsers", "Index.cshtml");
        Assert.DoesNotContain("value=\"@L[$\"TenantUsers.Role.{role}\"]\"", index, StringComparison.Ordinal);
        Assert.Contains("value=\"@role.ToString()\"", index, StringComparison.Ordinal);
    }

    [Fact]
    public void Phase2C_DoesNotIntroduceSignalROrMigrations()
    {
        var foundation = Read("src", "Wasla.Web", "wwwroot", "css", "wasla-foundation.css");
        var index = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "TenantUsers", "Index.cshtml");
        var js = Read("src", "Wasla.Web", "wwwroot", "js", "tenant-users-index.js");

        Assert.DoesNotContain("SignalR", foundation, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SignalR", index, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SignalR", js, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HubConnection", js, StringComparison.OrdinalIgnoreCase);

        var migrationsRoot = Path.Combine(GetRepositoryRoot(), "src", "Wasla.Infrastructure", "Persistence");
        var recent = Directory
            .EnumerateFiles(migrationsRoot, "*.cs", SearchOption.AllDirectories)
            .Select(Path.GetFileName)
            .Where(name => name is not null && name.Contains("VisualFoundation", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Empty(recent);
    }

    [Fact]
    public void TenantShell_HasSingleOffCanvasSidebarAndAccessibleTrigger()
    {
        var layout = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_TenantLayout.cshtml");
        var js = Read("src", "Wasla.Web", "wwwroot", "js", "sidebar-toggle.js");
        var foundation = Read("src", "Wasla.Web", "wwwroot", "css", "wasla-foundation.css");

        Assert.Equal(1, CountOccurrences(layout, "id=\"app-sidebar-tenant\""));
        Assert.Equal(1, CountOccurrences(layout, "class=\"app-sidebar\""));
        Assert.DoesNotContain("app-sidebar-mobile", layout, StringComparison.Ordinal);
        Assert.Contains("data-wasla-nav=\"trigger\"", layout, StringComparison.Ordinal);
        Assert.Contains("data-wasla-nav=\"backdrop\"", layout, StringComparison.Ordinal);
        Assert.Contains("data-wasla-nav=\"close\"", layout, StringComparison.Ordinal);
        Assert.Contains("aria-controls=\"app-sidebar-tenant\"", layout, StringComparison.Ordinal);
        Assert.Contains("Layout.OpenNavigation", layout, StringComparison.Ordinal);
        Assert.Contains("Layout.CloseNavigation", layout, StringComparison.Ordinal);
        Assert.Contains("Layout.TenantNavigation", layout, StringComparison.Ordinal);
        Assert.Contains("max-width: 991.98px", js, StringComparison.Ordinal);
        Assert.Contains("wasla-nav-open", js, StringComparison.Ordinal);
        Assert.Contains("wasla-nav-lock", js, StringComparison.Ordinal);
        Assert.Contains("e.key === \"Escape\"", js, StringComparison.Ordinal);
        Assert.Contains("openBtn.focus()", js, StringComparison.Ordinal);
        Assert.Contains("moveFocusToTrigger", js, StringComparison.Ordinal);
        Assert.Contains("hideSidebarAfterFocusMoved", js, StringComparison.Ordinal);
        Assert.Contains("isFocusInside(sidebar)", js, StringComparison.Ordinal);
        Assert.DoesNotContain("syncChrome(false)", js, StringComparison.Ordinal);
        Assert.Contains("inset-inline-end: 12px", foundation, StringComparison.Ordinal);
        Assert.Contains("min-width: 44px", foundation, StringComparison.Ordinal);
        Assert.Contains("min-height: 44px", foundation, StringComparison.Ordinal);
        Assert.Contains("margin-inline-start: 0 !important", foundation, StringComparison.Ordinal);
        Assert.Contains("translateX(-100%)", foundation, StringComparison.Ordinal);
        Assert.Contains("translateX(100%)", foundation, StringComparison.Ordinal);
        Assert.Contains("translateX(0)", foundation, StringComparison.Ordinal);
        Assert.Contains("prefers-reduced-motion: reduce", foundation, StringComparison.Ordinal);
        Assert.Contains("restoreDesktopShell", js, StringComparison.Ordinal);
        Assert.Contains("clearInlineLayout", js, StringComparison.Ordinal);
        Assert.Contains("resetViewportScroll", js, StringComparison.Ordinal);
        Assert.Contains("margin-left", js, StringComparison.Ordinal);
        Assert.Contains("data-wasla-nav-owner", js, StringComparison.Ordinal);
        Assert.Contains("html[dir=\"rtl\"] body.wasla-tenant.wasla-app.wasla-tenant-shell .app-sidebar", foundation, StringComparison.Ordinal);
        Assert.Contains("right: 0 !important", foundation, StringComparison.Ordinal);
        Assert.Contains("margin-right: var(--wasla-sidebar-width) !important", foundation, StringComparison.Ordinal);
        Assert.Contains("margin-left: var(--wasla-sidebar-width) !important", foundation, StringComparison.Ordinal);
        Assert.Contains("@media (min-width: 992px)", foundation, StringComparison.Ordinal);
        Assert.Contains("direction: ltr", foundation, StringComparison.Ordinal);
        Assert.Contains("z-index: 1060 !important", foundation, StringComparison.Ordinal);
        Assert.Contains("z-index: 1050", foundation, StringComparison.Ordinal);
    }

    [Fact]
    public void TenantShell_RtlOffCanvasPinsToInlineStartAndRestoresDesktop()
    {
        var foundation = Read("src", "Wasla.Web", "wwwroot", "css", "wasla-foundation.css");
        var js = Read("src", "Wasla.Web", "wwwroot", "js", "sidebar-toggle.js");
        var liveLayout = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_OrdersDisplayLayout.cshtml");

        Assert.Contains("html[dir=\"rtl\"] body.wasla-tenant.wasla-app.wasla-tenant-shell .app-sidebar", foundation, StringComparison.Ordinal);
        Assert.Contains("translateX(100%)", foundation, StringComparison.Ordinal);
        Assert.Contains("right: 0 !important", foundation, StringComparison.Ordinal);
        Assert.Contains("left: 0 !important", foundation, StringComparison.Ordinal);
        Assert.Contains("@media (max-width: 991.98px)", foundation, StringComparison.Ordinal);
        Assert.Contains("@media (min-width: 992px)", foundation, StringComparison.Ordinal);
        Assert.Contains("position: fixed", foundation, StringComparison.Ordinal);
        Assert.Contains("margin-right: var(--wasla-sidebar-collapsed-width) !important", foundation, StringComparison.Ordinal);
        Assert.Contains("margin-left: var(--wasla-sidebar-collapsed-width) !important", foundation, StringComparison.Ordinal);
        Assert.Contains("restoreDesktopShell", js, StringComparison.Ordinal);
        Assert.Contains("clearInlineLayout", js, StringComparison.Ordinal);
        Assert.Contains("resetViewportScroll", js, StringComparison.Ordinal);
        Assert.DoesNotContain("wasla-foundation.css", liveLayout, StringComparison.Ordinal);
        Assert.DoesNotContain("wasla-tenant-shell", liveLayout, StringComparison.Ordinal);
        Assert.DoesNotContain("wasla-nav-open", liveLayout, StringComparison.Ordinal);
        Assert.DoesNotContain("app-sidebar-tenant", liveLayout, StringComparison.Ordinal);
    }

    [Fact]
    public void TenantShell_SingleLayoutAuthorityAndPointerContract()
    {
        var foundation = Read("src", "Wasla.Web", "wwwroot", "css", "wasla-foundation.css");
        var js = Read("src", "Wasla.Web", "wwwroot", "js", "sidebar-toggle.js");
        var layout = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_TenantLayout.cshtml");

        Assert.Contains("translateX(100%)", foundation, StringComparison.Ordinal);
        Assert.Contains("translateX(-100%)", foundation, StringComparison.Ordinal);
        Assert.Contains("transition: transform 0.2s ease, box-shadow 0.2s ease !important", foundation, StringComparison.Ordinal);
        Assert.DoesNotContain("sidebar-expand-lg", layout, StringComparison.Ordinal);
        Assert.DoesNotContain("layout-fixed", layout, StringComparison.Ordinal);
        Assert.DoesNotContain("data-lte-toggle", layout, StringComparison.Ordinal);
        Assert.DoesNotContain("adminlte.min.js", layout, StringComparison.Ordinal);
        Assert.Contains("adminlte.min.css", layout, StringComparison.Ordinal);
        var admin = Read("src", "Wasla.Web", "Areas", "Admin", "Views", "Shared", "_AdminLayout.cshtml");
        // Central Admin is on the same shell and the same script, not on AdminLTE's.
        Assert.Contains("<body class=\"wasla-app wasla-tenant wasla-tenant-shell wasla-admin\">", admin, StringComparison.Ordinal);
        Assert.Contains("~/js/sidebar-toggle.js", admin, StringComparison.Ordinal);
        Assert.DoesNotContain("data-lte-toggle", admin, StringComparison.Ordinal);
        Assert.DoesNotContain("adminlte.min.js", admin, StringComparison.Ordinal);
        Assert.Contains("grid-template-columns: none !important", foundation, StringComparison.Ordinal);
        Assert.Contains("grid-area: auto !important", foundation, StringComparison.Ordinal);
        Assert.Contains("z-index: 1060 !important", foundation, StringComparison.Ordinal);
        Assert.Contains("z-index: 1050", foundation, StringComparison.Ordinal);
        Assert.Contains("pointer-events: auto !important", foundation, StringComparison.Ordinal);
        Assert.Contains("pointer-events: none", foundation, StringComparison.Ordinal);
        Assert.Contains("wasla-shell-desktop", js, StringComparison.Ordinal);
        Assert.Contains("wasla-shell-mobile", js, StringComparison.Ordinal);
        Assert.Contains("applyShellBreakpoint", js, StringComparison.Ordinal);
        Assert.Contains("wrapper.inert = false", js, StringComparison.Ordinal);
        Assert.Contains("document.body.inert = false", js, StringComparison.Ordinal);
        Assert.DoesNotContain("wrapper.inert = true", js, StringComparison.Ordinal);
        Assert.DoesNotContain("document.body.inert = true", js, StringComparison.Ordinal);
        Assert.DoesNotContain("app-wrapper\").inert = true", js, StringComparison.Ordinal);
        Assert.DoesNotContain("new Event(\"resize\")", js, StringComparison.Ordinal);

        var revealStart = js.IndexOf("function revealSidebar()", StringComparison.Ordinal);
        var revealInert = js.IndexOf("sidebar.inert = false", revealStart, StringComparison.Ordinal);
        var revealAria = js.IndexOf("sidebar.removeAttribute(\"aria-hidden\")", revealStart, StringComparison.Ordinal);
        Assert.True(revealStart >= 0 && revealInert > revealStart && revealAria > revealInert);

        var openStart = js.IndexOf("function openNav()", StringComparison.Ordinal);
        var openReveal = js.IndexOf("revealSidebar()", openStart, StringComparison.Ordinal);
        var openChrome = js.IndexOf("setOpenChrome(true)", openStart, StringComparison.Ordinal);
        var openMain = js.IndexOf("setMainInert(true)", openStart, StringComparison.Ordinal);
        Assert.True(openStart >= 0 && openReveal > openStart && openChrome > openReveal && openMain > openChrome);

        // The trigger is inside main, so main stops being inert before focus moves to the trigger (WAS-84), and focus
        // leaves the drawer before the drawer becomes inert.
        var closeStart = js.IndexOf("function closeNav(restoreFocus)", StringComparison.Ordinal);
        var closeMain = js.IndexOf("setMainInert(false)", closeStart, StringComparison.Ordinal);
        var closeFocus = js.IndexOf("moveFocusToTrigger()", closeStart, StringComparison.Ordinal);
        var closeHide = js.IndexOf("hideSidebarAfterFocusMoved()", closeStart, StringComparison.Ordinal);
        var closeChrome = js.IndexOf("setOpenChrome(false)", closeStart, StringComparison.Ordinal);
        Assert.True(closeStart >= 0 && closeMain > closeStart && closeFocus > closeMain && closeHide > closeFocus && closeChrome > closeHide);

        Assert.Contains("id=\"tenantNavBackdrop\"", layout, StringComparison.Ordinal);
        Assert.Contains("id=\"app-sidebar-tenant\"", layout, StringComparison.Ordinal);
        Assert.True(
            layout.IndexOf("id=\"app-sidebar-tenant\"", StringComparison.Ordinal)
            < layout.IndexOf("id=\"tenant-main\"", StringComparison.Ordinal));
        Assert.DoesNotContain("inert", layout, StringComparison.Ordinal);
    }

    [Fact]
    public void TenantSidebar_GroupsHaveHeadings_AndTheSetupGroupIsADisclosure()
    {
        var layout = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_TenantLayout.cshtml");
        var settings = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_TenantSettingsNav.cshtml");
        var foundation = Read("src", "Wasla.Web", "wwwroot", "css", "wasla-foundation.css");
        var theme = Read("src", "Wasla.Web", "wwwroot", "css", "wasla-theme.css");
        var js = Read("src", "Wasla.Web", "wwwroot", "js", "sidebar-toggle.js");

        // Operations and Receipt printing: a heading that names its list.
        foreach (var (group, id) in new[] { ("Operations", "tenantNavGroupOperations"), ("ReceiptPrinting", "tenantNavGroupReceiptPrinting") })
        {
            Assert.Contains($"id=\"{id}\">@L[\"Navigation.Group.{group}\"]</span>", layout, StringComparison.Ordinal);
            Assert.Contains($"aria-labelledby=\"{id}\"", layout, StringComparison.Ordinal);
        }

        // Store status and Menu and products: two links without a heading, with a rule below them that the rail leaves out.
        Assert.Contains("<li class=\"wasla-sidebar-group wasla-sidebar-group--plain\" data-wasla-nav-group=\"platforms\">", layout, StringComparison.Ordinal);
        Assert.Contains(".wasla-sidebar-group--plain {", foundation, StringComparison.Ordinal);
        Assert.Contains(".sidebar-collapsed .wasla-sidebar-group--plain {", foundation, StringComparison.Ordinal);

        // Setup and settings: a button with aria-expanded and aria-controls, closed unless one of its pages is open.
        Assert.Contains("aria-expanded=\"@(open ? \"true\" : \"false\")\"", settings, StringComparison.Ordinal);
        Assert.Contains("aria-controls=\"tenantSetupNav\"", settings, StringComparison.Ordinal);
        Assert.Contains("hidden=\"@(open ? null : \"hidden\")\"", settings, StringComparison.Ordinal);
        Assert.Contains("Navigation.Group.SetupAndSettings", settings, StringComparison.Ordinal);
        Assert.Contains("data-wasla-nav-group-toggle", js, StringComparison.Ordinal);
        Assert.Contains("list.hidden = !open", js, StringComparison.Ordinal);

        // The current link carries aria-current="page" next to the selected look.
        Assert.Contains("string? Current(bool current) => current ? \"page\" : null;", layout, StringComparison.Ordinal);
        Assert.Contains("string? Current(bool current) => current ? \"page\" : null;", settings, StringComparison.Ordinal);

        // No nested Print Bridge links or settings dropdown remain, in the markup or the styles.
        foreach (var gone in new[] { "wasla-sidebar-nav-sub", "wasla-sidebar-nav-parent--current", "wasla-sidebar-nav-group", "wasla-sidebar-settings-menu", "wasla-sidebar-settings-toggle", "printBridgeSection" })
        {
            Assert.DoesNotContain(gone, layout, StringComparison.Ordinal);
            Assert.DoesNotContain(gone, settings, StringComparison.Ordinal);
            Assert.DoesNotContain(gone, foundation, StringComparison.Ordinal);
            Assert.DoesNotContain(gone, theme, StringComparison.Ordinal);
        }

        Assert.Contains(".wasla-sidebar-group__label", foundation, StringComparison.Ordinal);
        Assert.Contains("border-inline-start: 3px solid var(--wasla-accent)", foundation, StringComparison.Ordinal);
        Assert.Contains("--wasla-accent-soft: #FBE9DF", foundation, StringComparison.Ordinal);
        Assert.Contains("target=\"_blank\"", layout, StringComparison.Ordinal);
        Assert.Contains("rel=\"noopener noreferrer\"", layout, StringComparison.Ordinal);
    }

    [Fact]
    public void TenantSidebar_HoverAndTheSelectedLinkAreWarmStone_OnEveryScreen_AndTheChosenLanguageKeepsTheSelectionColour()
    {
        var foundation = Read("src", "Wasla.Web", "wwwroot", "css", "wasla-foundation.css");
        var theme = Read("src", "Wasla.Web", "wwwroot", "css", "wasla-theme.css");
        var signup = Read("src", "Wasla.Web", "wwwroot", "css", "wasla-signup.css");
        var marketing = Read("src", "Wasla.Web", "wwwroot", "css", "wasla-marketing.css");

        // Hover is the signup secondary-action hover: --su-secondary-hover is --wm-surface-muted, the same #F4F0E9 as the
        // tenant --wasla-surface-muted. The sidebar's own ground stays.
        Assert.Contains("--su-secondary-hover: var(--wm-surface-muted, #f4f0e9)", signup, StringComparison.Ordinal);
        Assert.Contains("--wm-surface-muted: #f4f0e9", marketing, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--wasla-surface-muted: #F4F0E9", foundation, StringComparison.Ordinal);
        Assert.Contains("--wasla-sidebar-hover-bg: var(--wasla-surface-muted)", foundation, StringComparison.Ordinal);
        Assert.Contains("--color-sidebar-bg: #F1EDE6", foundation, StringComparison.Ordinal);

        // The selected page link is the sidebar's own stone (owner's choice of 2026-12-14, the Figma sidebar reference): a
        // step darker than hover. The shared selection colour stays #FFF4E8 for the selected product, platform and today
        // rows and the language menu's chosen language; dark uses the night palette's stone for both (owner's choice of
        // 2026-12-15, warm graphite).
        Assert.Contains("--wasla-sidebar-selected-bg: #EAE5DE", foundation, StringComparison.Ordinal);
        Assert.Contains("--wasla-selected-bg: #FFF4E8", foundation, StringComparison.Ordinal);
        Assert.Contains("--wasla-accent-soft: #FBE9DF", foundation, StringComparison.Ordinal);
        Assert.Contains("--wasla-sidebar-selected-bg: var(--wasla-selected-bg)", foundation, StringComparison.Ordinal);
        Assert.Contains("--wasla-selected-bg: var(--color-selected-bg)", foundation, StringComparison.Ordinal);

        // The selected link's icon fills its inner parts with the Wasla orange (#E87342, owner's choice of 2026-12-14),
        // the theme's accent in each token block.
        Assert.Contains("--wasla-accent: #E87342", foundation, StringComparison.Ordinal);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(foundation, @"--wasla-sidebar-icon-fill:\s*var\(--wasla-accent\)").Count);

        // One value on every screen: the token is set only in the shell's light and dark token blocks, never per screen.
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(foundation, @"--wasla-sidebar-selected-bg\s*:").Count);
        Assert.DoesNotMatch(@"--wasla-sidebar-selected-bg\s*:", theme);

        // Every sidebar selected and hover background uses the two tokens, never a tint of its own.
        var sidebarRules = System.Text.RegularExpressions.Regex.Matches(
                foundation, @"(?<sel>[^{}]*(?:sidebar-menu|wasla-sidebar-group__toggle|wasla-sidebar-lang-menu|wasla-sidebar-action-btn)[^{}]*)\{(?<body>[^{}]*)\}")
            .Where(m => m.Groups["body"].Value.Contains("background", StringComparison.Ordinal)
                        && (m.Groups["sel"].Value.Contains(".active", StringComparison.Ordinal) || m.Groups["sel"].Value.Contains(":hover", StringComparison.Ordinal)))
            .ToList();
        Assert.NotEmpty(sidebarRules);
        Assert.All(sidebarRules, m => Assert.DoesNotContain("accent-soft", m.Groups["body"].Value, StringComparison.Ordinal));
        Assert.All(sidebarRules, m => Assert.DoesNotContain("selected-bg:", m.Groups["body"].Value, StringComparison.Ordinal));
        Assert.All(sidebarRules, m => Assert.DoesNotContain("var(--wasla-accent) 10%", m.Groups["body"].Value, StringComparison.Ordinal));
        Assert.Contains(sidebarRules, m => m.Groups["body"].Value.Contains("var(--wasla-sidebar-selected-bg)", StringComparison.Ordinal)
                                          && m.Groups["sel"].Value.Contains(".sidebar-menu .nav-link.active,", StringComparison.Ordinal));
        Assert.Contains(sidebarRules, m => m.Groups["body"].Value.Contains("var(--wasla-selected-bg)", StringComparison.Ordinal)
                                          && m.Groups["sel"].Value.Contains(".wasla-sidebar-lang-menu .dropdown-item.active,", StringComparison.Ordinal)
                                          && !m.Groups["sel"].Value.Contains(".sidebar-menu .nav-link.active", StringComparison.Ordinal));
        Assert.Contains(sidebarRules, m => m.Groups["body"].Value.Contains("var(--wasla-sidebar-hover-bg)", StringComparison.Ordinal)
                                          && m.Groups["sel"].Value.Contains("wasla-sidebar-group__toggle:hover", StringComparison.Ordinal));
        Assert.Contains(sidebarRules, m => m.Groups["body"].Value.Contains("var(--wasla-sidebar-hover-bg)", StringComparison.Ordinal)
                                          && m.Groups["sel"].Value.Contains(":hover:not(.active)", StringComparison.Ordinal));
    }

    [Fact]
    public void UsersPage_KeepsSidebarLabelAndLocalizesTeamTitle()
    {
        var layout = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_TenantLayout.cshtml");
        var settings = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_TenantSettingsNav.cshtml");
        var index = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_WaslaPageHeader.cshtml");
        var users = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "TenantUsers", "Index.cshtml");
        var foundation = Read("src", "Wasla.Web", "wwwroot", "css", "wasla-foundation.css");

        Assert.Equal(1, CountOccurrences(settings, "Navigation.UserSettings"));
        Assert.DoesNotContain("Navigation.UserSettings", layout, StringComparison.Ordinal);
        Assert.True(
            settings.IndexOf("Layout.Branches", StringComparison.Ordinal)
            < settings.IndexOf("Navigation.UserSettings", StringComparison.Ordinal));
        Assert.Contains("Title = L[\"TenantUsers.Title\"].Value", users, StringComparison.Ordinal);
        Assert.Contains("Description = L[\"TenantUsers.Subtitle\"].Value", users, StringComparison.Ordinal);
        Assert.Contains("<h1 class=\"wasla-page-header__title\">", index, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(index, "<h1 "));
        Assert.Contains(".wasla-col--secondary", foundation, StringComparison.Ordinal);
        Assert.Contains("overflow-wrap: break-word", foundation, StringComparison.Ordinal);
        Assert.DoesNotContain("overflow-wrap: anywhere", foundation, StringComparison.Ordinal);
        Assert.Contains("@media (max-width: 1199.98px)", foundation, StringComparison.Ordinal);
        Assert.Contains("@media (max-width: 767.98px)", foundation, StringComparison.Ordinal);
        Assert.Contains(".wasla-users .wasla-page-header", foundation, StringComparison.Ordinal);
        Assert.Contains("justify-content: flex-start", foundation, StringComparison.Ordinal);
        Assert.Contains("flex: 0 0 auto", foundation, StringComparison.Ordinal);
        Assert.DoesNotContain("height: 16rem", foundation, StringComparison.Ordinal);

        var expectedTitles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["tr-TR"] = "Ekip ve Yetkiler",
            ["en-US"] = "Team & Permissions",
            ["ar-SA"] = "الفريق والصلاحيات",
            ["ru-RU"] = "Команда и права доступа"
        };
        var expectedDescriptions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["tr-TR"] = "İşletme ekibinin rollerini ve erişim durumunu yönetin.",
            ["en-US"] = "Manage business team roles and access status.",
            ["ar-SA"] = "أدر أدوار فريق النشاط التجاري وحالة الوصول.",
            ["ru-RU"] = "Управляйте ролями команды заведения и статусом доступа."
        };
        var expectedNav = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["tr-TR"] = "Kullanıcılar",
            ["en-US"] = "Users",
            ["ar-SA"] = "المستخدمون",
            ["ru-RU"] = "Пользователи"
        };

        foreach (var culture in LocalizedCultures)
        {
            var resources = ReadResourceValues(culture);
            Assert.Equal(expectedTitles[culture], resources["TenantUsers.Title"]);
            Assert.Equal(expectedDescriptions[culture], resources["TenantUsers.Subtitle"]);
            Assert.Equal(expectedNav[culture], resources["Navigation.UserSettings"]);
            Assert.False(string.IsNullOrWhiteSpace(resources["Layout.OpenNavigation"]));
            Assert.False(string.IsNullOrWhiteSpace(resources["Layout.CloseNavigation"]));
            Assert.False(string.IsNullOrWhiteSpace(resources["Layout.TenantNavigation"]));
        }
    }

    [Fact]
    public void ManagementScreens_ConstrainFormWidthAndKeepExistingContracts()
    {
        var createUser = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "TenantUsers", "Create.cshtml");
        var connections = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "PlatformConnections", "Index.cshtml");
        var createConnection = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "PlatformConnections", "Create.cshtml");
        var foundation = Read("src", "Wasla.Web", "wwwroot", "css", "wasla-foundation.css");
        var controller = Read("src", "Wasla.Web", "Areas", "Tenant", "Controllers", "TenantUsersController.cs");

        Assert.Contains("class=\"wasla-user-create\"", createUser, StringComparison.Ordinal);
        Assert.Contains("max-width: 49rem", foundation, StringComparison.Ordinal);
        Assert.Contains("TenantUsers.CreateTitle", createUser, StringComparison.Ordinal);
        Assert.Contains("TenantUsers.CreateSubtitle", createUser, StringComparison.Ordinal);
        Assert.Contains("asp-validation-summary=\"ModelOnly\"", createUser, StringComparison.Ordinal);
        Assert.Contains("href=\"/settings/users\"", createUser, StringComparison.Ordinal);
        Assert.Contains("type=\"submit\"", createUser, StringComparison.Ordinal);
        Assert.Contains("asp-for=\"FullName\"", createUser, StringComparison.Ordinal);
        Assert.Contains("asp-for=\"Email\"", createUser, StringComparison.Ordinal);
        Assert.Contains("asp-for=\"Password\"", createUser, StringComparison.Ordinal);
        Assert.Contains("[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManageTenantUsers)]", controller, StringComparison.Ordinal);

        // Platform connections (WAS-321): the settings pages' one column, groups and cards; each row's state comes from
        // the server, and turning a connection on or off and removing it live on its edit page.
        Assert.Contains("class=\"wasla-connections wasla-settings-page\"", connections, StringComparison.Ordinal);
        Assert.Contains("max-width: 57.5rem", foundation, StringComparison.Ordinal);
        Assert.Contains("_TenantPageHeader", connections, StringComparison.Ordinal);
        Assert.Contains("PlatformConnections.ListIntro", connections, StringComparison.Ordinal);
        // Yemeksepeti's row words its link-or-code setup and leads to its own page (WAS-328); the presentation decides.
        Assert.Contains("PlatformConnectionListPresentation.Look(c.State, c.Platform, c.YemeksepetiProblem)", connections, StringComparison.Ordinal);
        Assert.Contains("href=\"@PlatformConnectionListPresentation.PageUrl(c.Platform, c.Id)\"", connections, StringComparison.Ordinal);
        Assert.Contains("href=\"@PlatformConnectionListPresentation.ConnectUrl(platform)\"", connections, StringComparison.Ordinal);
        Assert.Contains("_ReceivedAtTime", connections, StringComparison.Ordinal);
        Assert.DoesNotContain("pc-active-toggle", connections, StringComparison.Ordinal);
        Assert.DoesNotContain("ToString(\"u\")", connections, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"badge", connections, StringComparison.Ordinal);

        var editConnection = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "PlatformConnections", "Edit.cshtml");
        // Order intake has no switch (WAS-343): the shared row says how to stop orders.
        Assert.Contains("_OrderIntakeRow", editConnection, StringComparison.Ordinal);
        // Removal and its confirmation are one shared partial, for the edit page and the Yemeksepeti page alike.
        Assert.Contains("_PlatformConnectionRemove", editConnection, StringComparison.Ordinal);
        Assert.Contains("data-connection-remove-form", Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_PlatformConnectionRemove.cshtml"), StringComparison.Ordinal);

        // The page script only guards the removal dialog; it sends no request of its own.
        var connectionJs = Read("src", "Wasla.Web", "wwwroot", "js", "platform-connections", "platform-connections.js");
        Assert.Contains("data-connection-remove-form", connectionJs, StringComparison.Ordinal);
        Assert.DoesNotContain("fetch(", connectionJs, StringComparison.Ordinal);

        foreach (var culture in LocalizedCultures)
        {
            var resources = ReadResourceValues(culture);
            Assert.False(string.IsNullOrWhiteSpace(resources["PlatformConnections.ListIntro"]));
            Assert.False(string.IsNullOrWhiteSpace(resources["PlatformConnections.ConnectedGroup"]));
            Assert.False(string.IsNullOrWhiteSpace(resources["PlatformConnections.ConnectableGroup"]));
            Assert.False(string.IsNullOrWhiteSpace(resources["PlatformConnections.SecurityNote"]));
        }

        Assert.Contains("class=\"wasla-connection-create wasla-settings-page\"", createConnection, StringComparison.Ordinal);
        Assert.Contains("id=\"platformSelect\"", createConnection, StringComparison.Ordinal);
        Assert.Contains("trendyol-only", createConnection, StringComparison.Ordinal);
        Assert.Contains("id=\"trendyolStoreIdHelp\"", createConnection, StringComparison.Ordinal);
        Assert.Contains("action=\"/platform-connections/create\"", createConnection, StringComparison.Ordinal);
        Assert.Contains("href=\"/platform-connections\"", createConnection, StringComparison.Ordinal);
        Assert.Contains("asp-for=\"StoreId\"", createConnection, StringComparison.Ordinal);
        Assert.Contains("asp-for=\"ApiKey\"", createConnection, StringComparison.Ordinal);
        Assert.Contains("asp-for=\"ApiSecret\"", createConnection, StringComparison.Ordinal);

        Assert.Contains("grid-template-columns: repeat(2, minmax(0, 1fr))", foundation, StringComparison.Ordinal);
        Assert.Contains("grid-template-columns: minmax(0, 1fr)", foundation, StringComparison.Ordinal);
        Assert.Contains("margin-inline: 0", foundation, StringComparison.Ordinal);
        Assert.Contains("min-height: var(--wasla-control-h)", foundation, StringComparison.Ordinal);
        Assert.DoesNotContain("sidebar-toggle.js", createUser, StringComparison.Ordinal);
        Assert.DoesNotContain("sidebar-toggle.js", connections, StringComparison.Ordinal);
        Assert.DoesNotContain("sidebar-toggle.js", createConnection, StringComparison.Ordinal);
    }

    [Fact]
    public void Closeout_PreservesOrdersLiveScreenReprintAndSoundContracts()
    {
        var orders = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Orders", "Index.cshtml");
        var live = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Orders", "LiveDisplay.cshtml");
        var liveLayout = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_OrdersDisplayLayout.cshtml");
        var printJs = Read("src", "Wasla.Web", "wwwroot", "js", "print-bridge", "print-bridge-page.js");
        var audioJs = Read("src", "Wasla.Web", "wwwroot", "js", "orders", "orders-audio.js");
        var foundation = Read("src", "Wasla.Web", "wwwroot", "css", "wasla-foundation.css");

        Assert.DoesNotContain("css/wasla-foundation.css", liveLayout, StringComparison.Ordinal);
        Assert.DoesNotContain("wasla-tenant-shell", liveLayout, StringComparison.Ordinal);
        Assert.DoesNotContain("wasla-live-screen-card", foundation, StringComparison.Ordinal);
        Assert.DoesNotContain("wasla-orders-table", foundation, StringComparison.Ordinal);
        Assert.Contains("wasla-orders-page", orders, StringComparison.Ordinal);
        Assert.Contains("orders-page-header", orders, StringComparison.Ordinal);
        Assert.Contains("ordersLiveDisplayEnableNotificationSound", live, StringComparison.Ordinal);
        Assert.Contains("window.WaslaConfirm.ask", printJs, StringComparison.Ordinal);
        Assert.Contains("messages.confirmReprintMessage", printJs, StringComparison.Ordinal);
        Assert.Contains("enableNotificationSoundFromControl", audioJs, StringComparison.Ordinal);
        Assert.DoesNotContain("SignalR", foundation, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HubConnection", printJs, StringComparison.Ordinal);
        Assert.False(IsDirty("docs/orders-printjob-status-signalr.md"));
        Assert.False(IsDirty("docs/temporary-receipt-test-output.md"));
    }

    [Fact]
    public void NewUsersResourceKeys_ExistInEveryCulture()
    {
        string[] keys =
        [
            "TenantUsers.SummaryRegion",
            "TenantUsers.SummaryTotal",
            "TenantUsers.SummaryActive",
            "TenantUsers.ListHeading",
            "TenantUsers.FilterPlaceholder",
            "TenantUsers.AllRoles",
            "TenantUsers.EmptyTitle",
            "TenantUsers.EmptyDescription",
            "TenantUsers.NoResultsTitle",
            "TenantUsers.NoResultsDescription",
            "TenantUsers.LastLoginNotRecorded"
        ];

        foreach (var culture in LocalizedCultures)
        {
            var resources = ReadResourceValues(culture);
            foreach (var key in keys)
            {
                Assert.True(resources.TryGetValue(key, out var value), $"{key} missing for {culture}.");
                Assert.False(string.IsNullOrWhiteSpace(value), $"{key} empty for {culture}.");
            }
        }
    }

    private static bool IsDirty(string relativePath) =>
        GitWorkingTree.IsDirty(GetRepositoryRoot(), relativePath);

    private static int CountOccurrences(string source, string value)
    {
        var count = 0;
        var index = source.IndexOf(value, StringComparison.Ordinal);
        while (index >= 0)
        {
            count++;
            index = source.IndexOf(value, index + value.Length, StringComparison.Ordinal);
        }

        return count;
    }

    private static Dictionary<string, string> ReadResourceValues(string culture)
    {
        var path = Path.Combine(
            GetRepositoryRoot(), "src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx");

        return XDocument.Load(path)
            .Root!
            .Elements("data")
            .Where(d => d.Attribute("name") is not null)
            .ToDictionary(
                d => d.Attribute("name")!.Value,
                d => d.Element("value")?.Value ?? string.Empty,
                StringComparer.Ordinal);
    }

    private static string Read(params string[] segments) =>
        File.ReadAllText(Path.Combine(new[] { GetRepositoryRoot() }.Concat(segments).ToArray()));

    private static string GetRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Wasla.sln")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Repository root was not found.");
    }
}
