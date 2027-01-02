using System.Globalization;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.Abstractions.Plans;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Setup;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.Demos;
using Wasla.Application.Orders;
using Wasla.Application.Time;
using Wasla.Domain.Enums;
using Wasla.Web.Controllers;
using Wasla.Web.Models.Deliveries;
using Wasla.Web.Models.Orders;
using Wasla.Web.Routing;
using Wasla.Web.Security;
using Wasla.Web.Ui;
using Microsoft.Extensions.Localization;

namespace Wasla.Web.Areas.Tenant.Controllers;

[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanViewOrders)]
[Route("orders")]
public sealed class OrdersController : BaseController
{
    private readonly ICurrentTenantService _currentTenant;
    private readonly IOrderReadService _orders;
    private readonly IOrderActionService _actions;
    private readonly ITenantOrderSettingsService _orderSettings;
    private readonly IOrderReceiptCreationService _receiptCreation;
    private readonly IManualOrderPrintService _manualPrint;
    private readonly IReceiptTemplateSettingsService _receiptTemplateSettings;
    private readonly IAuthorizationService _authorization;
    private readonly IValidator<UpdateTenantOrderSettingsCommand> _orderSettingsValidator;
    private readonly ILogger<OrdersController> _logger;
    private readonly IStringLocalizer<Wasla.Web.SharedResource> _localizer;

    public OrdersController(
        ICurrentTenantService currentTenant,
        IOrderReadService orders,
        IOrderActionService actions,
        ITenantOrderSettingsService orderSettings,
        IOrderReceiptCreationService receiptCreation,
        IManualOrderPrintService manualPrint,
        IReceiptTemplateSettingsService receiptTemplateSettings,
        IAuthorizationService authorization,
        IValidator<UpdateTenantOrderSettingsCommand> orderSettingsValidator,
        ILogger<OrdersController> logger,
        IStringLocalizer<Wasla.Web.SharedResource> localizer)
    {
        _currentTenant = currentTenant;
        _orders = orders;
        _actions = actions;
        _orderSettings = orderSettings;
        _receiptCreation = receiptCreation;
        _manualPrint = manualPrint;
        _receiptTemplateSettings = receiptTemplateSettings;
        _authorization = authorization;
        _orderSettingsValidator = orderSettingsValidator;
        _logger = logger;
        _localizer = localizer;
    }

    /// <summary>
    /// Orders is the management search page: current and historical lookup over the same
    /// server-side filtered/paged query. Live operational display lives on <see cref="LiveDisplay" />.
    /// </summary>
    [HttpGet("")]
    public async Task<IActionResult> Index(
        [FromServices] IOrderRefundReader refunds,
        [FromServices] NoPlatformReader noPlatform,
        [FromServices] IDeliveryReader deliveries,
        [FromQuery] FoodPlatform? platform,
        [FromQuery] OrderStatus? status,
        [FromQuery] string? startDate,
        [FromQuery] string? endDate,
        [FromQuery] string? search,
        [FromQuery] string? sortBy = OrderListSort.OrderedAt,
        [FromQuery] string? sortDirection = "desc",
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        CancellationToken ct = default)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        if (IsLegacyFullscreenRequest())
            return RedirectToAction(nameof(LiveDisplay));

        var vm = await BuildOrderListViewModelAsync(
            tenant.Id, platform, status, startDate, endDate, search,
            sortBy, sortDirection, page, pageSize,
            useHistoryDefaults: false,
            addDateValidationErrors: true, logDateFilterAs: "Index", ct,
            includeLineItems: false, forOrdersList: true);
        await LoadRefundStatesAsync(vm, refunds, tenant.Id, ct);
        if (vm.Orders.Count == 0 && vm.UseSimpleNoOrdersMessage)
            vm.NoPlatform = await noPlatform.ReadAsync(User, tenant.Id, ct);
        vm.WaitingRefunds = await refunds.GetWaitingAsync(tenant.Id, ct) ?? [];
        vm.UndeliveredOrders = await deliveries.GetUndeliveredAsync(tenant.Id, ct);

        return View("Index", vm);
    }

    /// <summary>Legacy Order History route: Orders now owns historical lookup, so keep old links working.</summary>
    [HttpGet("history")]
    public IActionResult History(
        [FromQuery] FoodPlatform? platform,
        [FromQuery] OrderStatus? status,
        [FromQuery] string? startDate,
        [FromQuery] string? endDate,
        [FromQuery] string? search,
        [FromQuery] string? sortBy,
        [FromQuery] string? sortDirection,
        [FromQuery] int? page,
        [FromQuery] int? pageSize)
    {
        var preserved = new List<KeyValuePair<string, string?>>
        {
            new("platform", platform?.ToString()),
            new("status", status?.ToString()),
            new("startDate", startDate),
            new("endDate", endDate),
            new("search", search),
            new("sortBy", sortBy),
            new("sortDirection", sortDirection),
            new("page", page?.ToString()),
            new("pageSize", pageSize?.ToString())
        };

        var query = preserved
            .Where(p => !string.IsNullOrWhiteSpace(p.Value))
            .Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value!.Trim())}")
            .ToList();

        return Redirect(query.Count == 0 ? "/orders" : "/orders?" + string.Join("&", query));
    }

    /// <summary>The saved order settings.</summary>
    [HttpGet("order-settings")]
    [Authorize(Policy = TenantPolicies.TenantManagerOrOwner)]
    public async Task<IActionResult> GetOrderSettings(CancellationToken ct = default)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        return Ok(OrderSettingsAnswer(await _orderSettings.GetAsync(tenant.Id, ct)));
    }

    /// <summary>Every order setting as saved: the answer of the read and of each save.</summary>
    private object OrderSettingsAnswer(TenantOrderSettingsResult r) =>
        new
        {
            autoApproveNewOrders = r.AutoApproveNewOrders,
            autoPrintReceiptOnAutoApprove = r.AutoPrintReceiptOnAutoApprove,
            receiptCreationTiming = ReceiptCreationTimingCodes.FromAutoPrintReceiptSetting(r.AutoPrintReceiptOnAutoApprove),
            receiptPrintCopyCount = r.ReceiptPrintCopyCount,
            orderNumbering = r.OrderNumbering.ToString(),
            orderNumberingPending = OrderNumberingText.Pending(r, _localizer),
            trendyolGoPreparationMinutes = r.TrendyolGoPreparationMinutes
        };

    /// <summary>
    /// Saves the settings the form carries and leaves the others as they are, so a page that shows older values cannot
    /// write them back. The answer has every setting as it is saved now. Automatic approval is refused (403) for a business
    /// whose package does not include it; what it had saved stays saved and has no effect.
    /// </summary>
    [ValidateAntiForgeryToken]
    [HttpPost("order-settings")]
    [Authorize(Policy = TenantPolicies.TenantManagerOrOwner)]
    public async Task<IActionResult> UpdateOrderSettings(
        [FromServices] IPackageGate packages,
        [FromForm] bool? autoApproveNewOrders,
        [FromForm] bool? autoPrintReceiptOnAutoApprove,
        [FromForm] int? receiptPrintCopyCount,
        [FromForm] int? trendyolGoPreparationMinutes,
        CancellationToken ct = default)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        // A value that could not be read, or a form that names no setting, would otherwise be answered as saved.
        if (!ModelState.IsValid
            || (autoApproveNewOrders is null && autoPrintReceiptOnAutoApprove is null && receiptPrintCopyCount is null
                && trendyolGoPreparationMinutes is null))
        {
            return BadRequest(new { message = _localizer["Orders.OrderSettingsUpdateFailed"].Value });
        }

        if (autoApproveNewOrders is not null && !await packages.IncludesAsync(tenant.Id, PackageFeature.AutomaticApproval, ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = _localizer["Package.AutoApproval.Refused"].Value });

        var command = new UpdateTenantOrderSettingsCommand(
            autoApproveNewOrders,
            autoPrintReceiptOnAutoApprove,
            receiptPrintCopyCount,
            trendyolGoPreparationMinutes);

        var validation = await _orderSettingsValidator.ValidateAsync(command, ct);
        if (!validation.IsValid)
        {
            var firstError = validation.Errors.FirstOrDefault();
            var messageKey = firstError?.ErrorMessage ?? "Orders.OrderSettingsUpdateFailed";
            var message = _localizer[messageKey].Value;
            return BadRequest(new { message });
        }

        try
        {
            return Ok(OrderSettingsAnswer(await _orderSettings.UpdateAsync(tenant.Id, command, ct)));
        }
        catch (ValidationException)
        {
            return BadRequest(new { message = _localizer["Orders.OrderSettingsUpdateFailed"].Value });
        }
    }

    /// <summary>
    /// Saves how the order numbers run and nothing else (WAS-358), so a page that shows older values of the other
    /// settings cannot write them back.
    /// </summary>
    [ValidateAntiForgeryToken]
    [HttpPost("order-settings/numbering")]
    [Authorize(Policy = TenantPolicies.TenantManagerOrOwner)]
    public async Task<IActionResult> UpdateOrderNumbering(
        [FromForm] OrderNumberingMode? orderNumbering,
        CancellationToken ct = default)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        // Missing, empty and unknown values are all refused: none of them names a choice.
        if (orderNumbering is not { } numbering || !Enum.IsDefined(numbering))
            return BadRequest(new { message = _localizer["Orders.OrderNumberingInvalid"].Value });

        return Ok(OrderSettingsAnswer(await _orderSettings.UpdateOrderNumberingAsync(tenant.Id, numbering, ct)));
    }

    /// <summary>
    /// Table fragment used to re-render Orders after a lifecycle action. It must accept the same
    /// filter set as <see cref="Index" /> so the refreshed page matches what the user is looking at.
    /// </summary>
    [HttpGet("table")]
    public async Task<IActionResult> Table(
        [FromServices] IOrderRefundReader refunds,
        [FromServices] NoPlatformReader noPlatform,
        [FromQuery] FoodPlatform? platform,
        [FromQuery] OrderStatus? status,
        [FromQuery] string? startDate,
        [FromQuery] string? endDate,
        [FromQuery] string? search,
        [FromQuery] string? sortBy = OrderListSort.OrderedAt,
        [FromQuery] string? sortDirection = "desc",
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        CancellationToken ct = default)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var vm = await BuildOrderListViewModelAsync(
            tenant.Id, platform, status, startDate, endDate, search,
            sortBy, sortDirection, page, pageSize,
            useHistoryDefaults: false,
            addDateValidationErrors: false, logDateFilterAs: null, ct,
            includeLineItems: false, forOrdersList: true);
        await LoadRefundStatesAsync(vm, refunds, tenant.Id, ct);
        if (vm.Orders.Count == 0 && vm.UseSimpleNoOrdersMessage)
            vm.NoPlatform = await noPlatform.ReadAsync(User, tenant.Id, ct);

        return PartialView("_OrdersTable", vm);
    }

    /// <summary>The line about undelivered orders above the list (WAS-384), read again after a step that may have ended one.</summary>
    [HttpGet("undelivered")]
    public async Task<IActionResult> Undelivered([FromServices] IDeliveryReader deliveries, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        return PartialView("_UndeliveredStrip", new UndeliveredStripModel(await deliveries.GetUndeliveredAsync(tenant.Id, ct)));
    }

    /// <summary>Marks the listed orders that have a refund request (WAS-379); a failed read leaves them unmarked.</summary>
    private static async Task LoadRefundStatesAsync(OrderListViewModel vm, IOrderRefundReader refunds, Guid tenantId, CancellationToken ct)
    {
        if (await refunds.GetStatesAsync(tenantId, vm.Orders.Select(o => o.Id).ToList(), ct) is not { } states) return;
        foreach (var order in vm.Orders)
            order.RefundState = states.TryGetValue(order.Id, out var state) ? state : null;
    }

    /// <summary>
    /// Polling partial for Live Screen operational cards. Same query shape as LiveDisplay; dedicated markup.
    /// </summary>
    [HttpGet("live-screen")]
    [Authorize(Policy = TenantPolicies.CanViewLiveScreen)]
    public async Task<IActionResult> LiveScreenPartial(CancellationToken ct = default)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var today = OrdersReceivedAtQueryRange.FormatWebDate(OrdersReceivedAtQueryRange.GetTurkeyLocalToday());
        var vm = await BuildOrderListViewModelAsync(
            tenant.Id, null, null, today, today, search: null,
            sortBy: OrderListSort.OrderedAt, sortDirection: "desc", page: 1, pageSize: 100,
            useHistoryDefaults: false,
            addDateValidationErrors: false, logDateFilterAs: null, ct,
            includeLineItems: true);

        return PartialView("_LiveScreenOrders", vm);
    }

    [HttpGet("live-display")]
    [Authorize(Policy = TenantPolicies.CanViewLiveScreen)]
    public async Task<IActionResult> LiveDisplay(
        [FromServices] IRestaurantLogoService restaurantLogos,
        CancellationToken ct = default)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var today = OrdersReceivedAtQueryRange.FormatWebDate(OrdersReceivedAtQueryRange.GetTurkeyLocalToday());
        var vm = await BuildOrderListViewModelAsync(
            tenant.Id, null, null, today, today, search: null,
            sortBy: OrderListSort.OrderedAt,
            sortDirection: "desc",
            page: 1, pageSize: 100,
            useHistoryDefaults: false,
            addDateValidationErrors: false,
            logDateFilterAs: null, ct,
            includeLineItems: true);

        ViewData["TenantName"] = tenant.Name;
        var logo = await ReadRestaurantLogoAsync(restaurantLogos, tenant.Id, ct);
        ViewData["RestaurantLogoUrl"] = Url.RestaurantLogo(logo?.Version);
        if (logo is not null)
            ViewData["RestaurantLogoBackgroundClass"] = RestaurantLogoBackgrounds.CssClass(logo.Background);
        return View("LiveDisplay", vm);
    }

    /// <summary>
    /// The receipt printing warning of the Live Screen snapshot (WAS-340), for every Live Screen user: the tenant's receipt
    /// problems and Print Bridge presence on every poll, and a marker on each order on the screen whose receipt has a
    /// problem. A failed read leaves it null and the page
    /// keeps what it showed; the orders are unaffected.
    /// </summary>
    private async Task<LiveScreenSnapshotResult> WithPrintingStatusAsync(
        ILiveScreenPrintStatusReader printStatus, Guid tenantId, LiveScreenSnapshotResult snapshot, CancellationToken ct)
    {
        try
        {
            var reading = await printStatus.ReadAsync(
                tenantId, snapshot.Orders.Select(order => order.Id).ToList(), snapshot.ServerTimeUtc, ct);
            return LiveScreenPrintRules.Apply(snapshot, reading);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Receipt printing status could not be read: {ExceptionType}", ex.GetType().Name);
            return snapshot;
        }
    }

    // The logo is decoration: a failed read shows the storefront icon and never breaks the Live Screen.
    private async Task<RestaurantLogoSummary?> ReadRestaurantLogoAsync(IRestaurantLogoService logos, Guid tenantId, CancellationToken ct)
    {
        try
        {
            return await logos.GetCurrentAsync(tenantId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the restaurant logo for tenant {TenantId}; the Live Screen shows the default icon", tenantId);
            return null;
        }
    }

    /// <summary>
    /// Read-only Live Screen snapshot. The UI still polls the HTML partial.
    /// </summary>
    [HttpGet("live-data")]
    [Authorize(Policy = TenantPolicies.CanViewLiveScreen)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None, Duration = 0)]
    public async Task<IActionResult> LiveData(
        [FromServices] ITenantOperationalModeService operationalModes,
        [FromServices] IPlatformConnectionService platformConnections,
        [FromServices] IYemeksepetiOrderIntakeReader yemeksepetiIntake,
        [FromServices] ILiveScreenPrintStatusReader printStatus,
        [FromServices] IOrderRefundReader refunds,
        [FromServices] IOwnChannelStorefront ownChannel,
        [FromServices] IOwnChannelPublishingService ownPublishing,
        CancellationToken ct = default)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var snapshot = await _orders.GetLiveScreenSnapshotAsync(tenant.Id, ct);
        snapshot = await WithPrintingStatusAsync(printStatus, tenant.Id, snapshot, ct);
        snapshot = snapshot with { Refunds = await refunds.GetWaitingAsync(tenant.Id, ct) };

        // The settings menu's automation indicators, for everyone who may view the Live Screen: read-only effective
        // states (Active, Off), never the settings themselves. From the server on every poll, so
        // a change shows up without a reload. The settings endpoints keep their own Manager/Owner policy.
        try
        {
            var automation = await operationalModes.GetAutomationStatusAsync(tenant.Id, ct);
            snapshot = snapshot with { Automation = LiveScreenAutomationStatus.From(automation) };
            snapshot = snapshot with { OwnPageStopped = automation.OwnPageIsOff && await ownPublishing.GetStoppedAsync(tenant.Id, ct) is not null };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The indicators keep their last state; the orders are unaffected.
            _logger.LogWarning("Automation status could not be read: {ExceptionType}", ex.GetType().Name);
        }

        // The header's connection indicator, for the same users: from this tenant's platform connection records on
        // every poll, never from the page or this request succeeding. Yemeksepeti pushes its orders, so its state comes
        // from the evidence that they arrive (WAS-344). When a record cannot be read it stays null and the page shows a
        // connection issue; the orders are unaffected.
        try
        {
            var connections = await platformConnections.GetListAsync(tenant.Id, ct);
            var intake = connections.Any(connection => connection.Platform == FoodPlatform.Yemeksepeti)
                ? await yemeksepetiIntake.GetAsync(tenant.Id, ct)
                : null;
            // The restaurant's own orders are stored in Wasla at once, so without a platform its published page is enough.
            snapshot = snapshot with
            {
                Sync = connections.Count == 0 && await ownChannel.TakesOrdersAsync(tenant.Id, ct)
                    ? new LiveScreenSyncStatus(LiveScreenSyncState.Live, LastSuccessfulSyncUtc: null, Platforms: [])
                    : LiveScreenSyncRules.Evaluate(connections, intake, snapshot.ServerTimeUtc)
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Platform sync status could not be read: {ExceptionType}", ex.GetType().Name);
        }

        return Ok(snapshot);
    }

    /// <summary>
    /// Shared list query/projection for Orders management, Live Screen, and polling partials.
    /// Live Screen opts into line-item projection; management list/history keep the lighter shape.
    /// </summary>
    private async Task<OrderListViewModel> BuildOrderListViewModelAsync(
        Guid tenantId,
        FoodPlatform? platform,
        OrderStatus? status,
        string? startDate,
        string? endDate,
        string? search,
        string? sortBy,
        string? sortDirection,
        int page,
        int pageSize,
        bool useHistoryDefaults,
        bool addDateValidationErrors,
        string? logDateFilterAs,
        CancellationToken ct,
        bool includeLineItems = false,
        bool forOrdersList = false)
    {
        var (safePage, safePageSize) = NormalizePaging(page, pageSize);
        DefaultDateRangeIfNoDates(ref startDate, ref endDate, useHistoryDefaults);

        var dates = OrdersReceivedAtQueryRange.ParseWebQueryStrings(startDate, endDate);
        var (startUtc, endUtc, startDateParsed, endDateParsed) = (dates.UtcStartInclusive, dates.UtcEndExclusive, dates.StartDate, dates.EndDate);
        var trimmedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();

        if (addDateValidationErrors)
        {
            if (dates.StartInvalid)
                ModelState.AddModelError("startDate", _localizer["Orders.InvalidStartDate"].Value);
            if (dates.EndInvalid)
                ModelState.AddModelError("endDate", _localizer["Orders.InvalidEndDate"].Value);
            if (dates.Inverted)
                ModelState.AddModelError("endDate", _localizer["Orders.InvalidDateRange"].Value);
        }

        // WAS-322, the Orders list only. It shows the order's contents, never the customer's name, so it sends no name
        // and has no customer sort: a requested one falls back to the order time, newest first. The search follows the
        // receipt template: while it hides the customer's name the search matches the order code only (never the name
        // or phone), so a search cannot reveal the hidden name.
        var showCustomerName = true;
        if (forOrdersList)
        {
            var template = await _receiptTemplateSettings.GetAsync(tenantId, _currentTenant.CurrentTenant?.Name, null, ct);
            showCustomerName = template.ShowCustomerName;
            if (string.Equals(sortBy?.Trim(), "customerName", StringComparison.OrdinalIgnoreCase))
            {
                sortBy = OrderListSort.OrderedAt;
                sortDirection = "desc";
            }
        }

        // A supplied date that cannot be used never widens the query: nothing is listed until the filter is corrected.
        var result = dates.IsValid
            ? await _orders.GetListAsync(
                tenantId,
                platform,
                status,
                startUtc,
                endUtc,
                sortBy,
                sortDirection,
                safePage,
                safePageSize,
                trimmedSearch,
                ct,
                includeLineItems,
                searchCustomerFields: showCustomerName)
            : new OrderListResult { Items = [], TotalCount = 0, Page = safePage, PageSize = safePageSize };

        // WAS-322, the Orders list only: the status chips' counts, one grouped count under the list's own filters (the
        // hidden-name search rule included) without the status. Nothing is counted while the date filter is unusable.
        IReadOnlyDictionary<OrderStatus, int>? statusCounts = forOrdersList && dates.IsValid
            ? await _orders.GetStatusCountsAsync(tenantId, platform, startUtc, endUtc, trimmedSearch, ct, searchCustomerFields: showCustomerName)
            : null;

        if (logDateFilterAs is not null)
        {
            LogDateFilter(logDateFilterAs, startDate, endDate, startDateParsed, endDateParsed, startUtc, endUtc, result.TotalCount);
        }

        var turkeyToday = OrdersReceivedAtQueryRange.GetTurkeyLocalToday();
        var tz = TimeZoneHelper.ResolveTurkeyTimeZone();
        var defaultHistory = OrdersReceivedAtQueryRange.GetDefaultHistoryRange();

        return new OrderListViewModel
        {
            TotalCount = result.TotalCount,
            TurkeyLocalToday = turkeyToday,
            DateFilterUnusable = !dates.IsValid,
            UseSimpleNoOrdersMessage = useHistoryDefaults
                ? !platform.HasValue && !status.HasValue && string.IsNullOrWhiteSpace(trimmedSearch)
                    && startDateParsed == defaultHistory.Start
                    && endDateParsed == defaultHistory.End
                : !platform.HasValue && !status.HasValue
                    && startDateParsed == turkeyToday
                    && endDateParsed == turkeyToday
                    && startDateParsed == endDateParsed,
            Orders = MapOrderRows(result.Items, tz, includeCustomerName: !forOrdersList),
            CustomerNameHidden = !showCustomerName,
            StatusCounts = statusCounts,
            Filters = new OrderFilterViewModel
            {
                Platform = platform,
                Status = status,
                StartDate = startDateParsed,
                EndDate = endDateParsed,
                Search = trimmedSearch,
                SortBy = NormalizeSortBy(sortBy),
                SortDirection = NormalizeSortDirection(sortDirection),
                Page = safePage,
                PageSize = safePageSize
            }
        };
    }

    /// <param name="returnUrl">
    /// The list the order was opened from (its filters, page and row). Only the local Orders list is accepted; anything
    /// else leads back to <c>/orders</c> (<see cref="OrderListUrlHelper.ResolveReturnUrl"/>).
    /// </param>
    [HttpGet("details/{id:guid}")]
    public async Task<IActionResult> Details(
        Guid id,
        [FromQuery] string? returnUrl,
        [FromServices] IPrintJobHistoryService printJobHistory,
        [FromServices] IOrderRefundReader refunds,
        [FromServices] IDeliveryReader deliveries,
        CancellationToken ct)
    {
        var vm = await BuildOrderDetailViewModelAsync(id, ct);
        if (vm is null) return NotFound();
        await LoadRefundsAsync(vm, refunds, ct);
        vm.Deliveries = await deliveries.GetForOrderAsync(_currentTenant.CurrentTenant!.Id, id, ct);

        vm.BackUrl = OrderListUrlHelper.ResolveReturnUrl(returnUrl);

        // WAS-348: the history panel lists the order's receipts beside its steps.
        await LoadReceiptJobsAsync(vm, printJobHistory, PrintJobHistoryLimits.PerOrder, ct);

        return View("Details", vm);
    }

    /// <summary>
    /// Lazy detail markup: the sheet of the Live Screen's dialog, the same sheet for the side window of the Orders list with
    /// <c>view=window</c>, or the Focus view's panel with <c>view=focus</c>. Same tenant-scoped read and authorization as <see cref="Details" />; only
    /// the shell differs, so lifecycle rules are not duplicated.
    /// </summary>
    [HttpGet("{id:guid}/detail-panel")]
    public async Task<IActionResult> DetailPanel(
        Guid id,
        [FromQuery] string? view,
        [FromServices] IPrintJobHistoryService printJobHistory,
        [FromServices] IOrderRefundReader refunds,
        [FromServices] IDeliveryReader deliveries,
        CancellationToken ct)
    {
        var vm = await BuildOrderDetailViewModelAsync(id, ct);
        if (vm is null) return NotFound();
        await LoadRefundsAsync(vm, refunds, ct);

        if (string.Equals(view, "focus", StringComparison.OrdinalIgnoreCase))
        {
            // The Focus panel names the newest receipt and its time.
            await LoadReceiptJobsAsync(vm, printJobHistory, 1, ct);
            return PartialView("_OrderFocusPanel", vm);
        }

        // The sheet holds the order's history, as the order page does.
        await LoadReceiptJobsAsync(vm, printJobHistory, PrintJobHistoryLimits.PerOrder, ct);
        var screen = new OrderDetailScreenModel(
            vm,
            canManageOrders: (await _authorization.AuthorizeAsync(User, TenantPolicies.CanManageOrders)).Succeeded,
            canManualPrint: (await _authorization.AuthorizeAsync(User, TenantPolicies.CanManualPrint)).Succeeded);
        var place = string.Equals(view, "window", StringComparison.OrdinalIgnoreCase) ? OrderDetailSheetPlace.Window : OrderDetailSheetPlace.Dialog;
        // The Live Screen's dialog gets its delivery part with giving orders from the Live Screen (part 7 of Wasla Kurye).
        if (place == OrderDetailSheetPlace.Window)
            vm.Deliveries = await deliveries.GetForOrderAsync(_currentTenant.CurrentTenant!.Id, id, ct);
        return PartialView("_OrderDetailSheet", new OrderDetailSheetModel(screen, place));
    }

    /// <summary>The order's refund requests (WAS-379), and whether this user may answer one of them.</summary>
    private async Task LoadRefundsAsync(OrderDetailViewModel vm, IOrderRefundReader refunds, CancellationToken ct)
    {
        vm.Refunds = await refunds.GetForOrderAsync(_currentTenant.CurrentTenant!.Id, vm.Id, ct) ?? [];
        vm.CanAnswerRefunds = vm.Refunds.Any(refund => refund.CanBeAnswered)
            && (await _authorization.AuthorizeAsync(User, TenantPolicies.CanAnswerRefundRequests)).Succeeded;
    }

    /// <summary>The line about waiting refund requests above the list (WAS-379), read again after one was answered.</summary>
    [HttpGet("refunds")]
    public async Task<IActionResult> Refunds([FromServices] IOrderRefundReader refunds, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        return PartialView("_OrderRefundStrip", new OrderRefundStripModel(await refunds.GetWaitingAsync(tenant.Id, ct) ?? []));
    }

    /// <summary>
    /// Answers a refund request on its platform (WAS-379): <paramref name="accept"/> and <paramref name="reject"/> name every
    /// product that waits, <paramref name="reasons"/>[i] is why <paramref name="reject"/>[i] is turned down, and
    /// <paramref name="amount"/> is what the person was told goes back to the customer. The service decides on all of it again.
    /// </summary>
    [HttpPost("{id:guid}/refunds/{requestId:guid}/answer")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = TenantPolicies.CanAnswerRefundRequests)]
    public async Task<IActionResult> AnswerRefund(
        Guid id,
        Guid requestId,
        [FromForm] Guid[]? accept,
        [FromForm] Guid[]? reject,
        [FromForm] int[]? reasons,
        [FromForm] string? note,
        [FromForm] string? amount,
        [FromServices] IOrderRefundAnswerService answers,
        CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        var order = tenant is null ? null : await _orders.GetByIdAsync(tenant.Id, id, ct);
        if (order is null) return NotFound();

        // Not read with the page's culture: "120.00" would be another amount in Turkish.
        decimal? shown = null;
        if (!string.IsNullOrEmpty(amount))
        {
            if (!decimal.TryParse(amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed))
                return RefundAnswer(OrderRefundAnswerOutcome.Invalid, order.Platform);
            shown = parsed;
        }
        if (!ModelState.IsValid || (reject?.Length ?? 0) != (reasons?.Length ?? 0))
            return RefundAnswer(OrderRefundAnswerOutcome.Invalid, order.Platform);

        var items = (accept ?? []).Select(item => new OrderRefundItemAnswer(item, OrderRefundAnswer.Accept))
            .Concat((reject ?? []).Zip(reasons ?? [], (item, reason) => new OrderRefundItemAnswer(item, OrderRefundAnswer.Reject, reason)))
            .ToList();
        var outcome = await answers.AnswerAsync(tenant!.Id, new OrderRefundAnswerCommand(id, requestId, items, note?.Trim(), shown, CurrentUserId), ct);
        return RefundAnswer(outcome, order.Platform);
    }

    private IActionResult RefundAnswer(OrderRefundAnswerOutcome outcome, FoodPlatform platform)
    {
        var message = OrderRefundAnswerMessage.For(outcome, platform, _localizer);
        return outcome switch
        {
            OrderRefundAnswerOutcome.Done or OrderRefundAnswerOutcome.Partly or OrderRefundAnswerOutcome.Unclear => Ok(message),
            OrderRefundAnswerOutcome.Invalid => BadRequest(message),
            _ => Conflict(message)
        };
    }

    /// <summary>
    /// Fills the order's newest receipts. Receipt history is the print permission's (as on the Print Bridge page), so for a
    /// user who may not print it stays empty.
    /// </summary>
    private async Task LoadReceiptJobsAsync(OrderDetailViewModel vm, IPrintJobHistoryService printJobHistory, int limit, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null || !(await _authorization.AuthorizeAsync(User, TenantPolicies.CanManualPrint)).Succeeded) return;

        vm.ReceiptJobs = await printJobHistory.GetOrderReceiptJobsAsync(tenant.Id, vm.Id, limit, ct);
    }

    private async Task<OrderDetailViewModel?> BuildOrderDetailViewModelAsync(Guid id, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return null;

        var order = await _orders.GetByIdAsync(tenant.Id, id, ct);
        if (order is null) return null;

        var printState = await _manualPrint.GetReceiptPrintStateAsync(tenant.Id, id, ct);

        var tz = TimeZoneHelper.ResolveTurkeyTimeZone();
        var receivedLocal = TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(order.ReceivedAtUtc, DateTimeKind.Utc),
            tz);
        DateTime? acceptedLocal = order.AcceptedAtUtc.HasValue
            ? TimeZoneInfo.ConvertTimeFromUtc(
                DateTime.SpecifyKind(order.AcceptedAtUtc.Value, DateTimeKind.Utc),
                tz)
            : null;

        return new OrderDetailViewModel
        {
            Id = order.Id,
            Platform = order.Platform,
            ExternalOrderId = order.ExternalOrderId,
            ExternalOrderCode = order.ExternalOrderCode,
            WaslaOrderNumber = order.WaslaOrderNumber,
            ShortOrderCode = order.ShortOrderCode,
            Status = order.Status,
            AutoApproveUnconfirmed = order.AutoApproveUnconfirmed,
            FulfillmentMode = order.FulfillmentMode,
            PickupCode = order.PickupCode,
            PickupAtUtc = order.PickupAtUtc,
            IsPreOrder = order.IsPreOrder,
            RequestedTime = order.RequestedTime,
            CourierArrival = order.CourierArrival,
            CustomerName = order.CustomerName,
            CustomerPhone = order.CustomerPhone,
            CustomerAddress = order.CustomerAddress,
            CustomerAddressDirections = order.CustomerAddressDirections,
            CustomerCallCode = order.CustomerCallCode,
            CustomerDoorCode = order.CustomerDoorCode,
            CustomerNote = order.CustomerNote,
            CustomerDataRemoved = order.CustomerDataRemoved,
            TotalAmount = order.TotalAmount,
            TotalIsUnknown = order.TotalIsUnknown,
            DeliveryFee = order.DeliveryFee,
            ServiceFee = order.ServiceFee,
            DiscountRowAmount = order.DiscountRowAmount,
            VatRowAmount = order.VatRowAmount,
            DeliveryFeeOutsideTotal = order.DeliveryFeeOutsideTotal,
            PaymentMethod = order.PaymentMethod,
            PaymentStatus = order.PaymentStatus,
            MealCardBrand = order.MealCardBrand,
            MealCardForm = order.MealCardForm,
            Cash = order.Cash,
            CreatedAtPlatformUtc = order.CreatedAtPlatformUtc,
            PlatformModifiedAtUtc = order.PlatformModifiedAtUtc,
            OrderedAtUtc = order.OrderedAtUtc,
            ReceivedAtUtc = order.ReceivedAtUtc,
            ReceivedAtLocal = receivedLocal,
            LastChangedAtUtc = order.LastChangedAtUtc,
            AcceptedAtUtc = order.AcceptedAtUtc,
            AcceptedAtLocal = acceptedLocal,
            DeliveredAtUtc = order.DeliveredAtUtc,
            CancelledAtUtc = order.CancelledAtUtc,
            CancellationOrigin = order.CancellationOrigin,
            BackUrl = OrderListUrlHelper.ListPath,
            ReceiptPrintInProgress = printState.HasActiveJob,
            ReceiptCanReprint = printState.CanReprint,
            ReceiptLatestStatus = printState.LatestStatus,
            ReceiptOrderEndedAs = printState.OrderEndedAs,
            ReceiptPrintVersion = printState.Version,
            ReceiptOutdated = printState.Outdated,
            RemovedItems = order.RemovedItems,
            ItemChange = order.ItemChange,
            PreviousTotalAmount = order.PreviousTotalAmount,
            CanRemoveItems = order.OffersItemRemoval,
            CanSendRemovalAgain = order.CanSendRemovalAgain,
            CanCancel = order.CanCancel,
            Items = order.Items.Select(i => new OrderDetailViewModel.ItemRow
            {
                ProductName = i.ProductName,
                Quantity = i.Quantity,
                UnitPrice = i.Amount.Unit,
                TotalPrice = i.Amount.Line,
                Notes = i.Notes,
                UnavailabilityHandling = i.UnavailabilityHandling,
                Options = i.Options.Select(o => new OrderDetailViewModel.OptionRow
                {
                    Name = o.Name,
                    Price = o.Price
                }).ToList()
            }).ToList()
        };
    }

    /// <summary>
    /// The order's current receipt print state, as the shared print action shows it. Read-only. Open detail panels and
    /// the full details page read it again when a live print notification arrives, after a reconnect, and every few
    /// seconds while the live connection is down; the notification itself is never trusted as the state.
    /// </summary>
    [HttpGet("{id:guid}/print-state")]
    [Authorize(Policy = TenantPolicies.CanManualPrint)]
    public async Task<IActionResult> PrintState(Guid id, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var state = await _manualPrint.FindReceiptPrintStateAsync(tenant.Id, id, ct);
        if (state is null) return NotFound();

        Response.Headers.CacheControl = "no-store";
        var model = OrderPrintActionModel.From(id, state);
        return Ok(new { orderId = id, version = model.Version, mode = model.Mode, outcome = model.Outcome, outdated = model.Outdated });
    }

    /// <summary>
    /// Queues a receipt for the order through the existing Print Bridge job pipeline. Physical printing
    /// is done by the desktop Print Bridge after it claims the job, so a success here means "queued".
    /// </summary>
    [HttpPost("{id:guid}/print")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = TenantPolicies.CanManualPrint)]
    public async Task<IActionResult> Print(Guid id, [FromForm] bool reprintConfirmed, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        // Only a reprint the operator confirmed in the dialog may create another copy.
        var result = reprintConfirmed
            ? await _manualPrint.QueueConfirmedReprintAsync(tenant.Id, id, tenant.Name, ct)
            : await _manualPrint.QueueReceiptPrintAsync(tenant.Id, id, tenant.Name, ct);

        var body = new
        {
            success = result.Success,
            message = _localizer[result.MessageKey].Value
        };

        return result.Outcome switch
        {
            ManualOrderPrintOutcome.OrderNotFound => NotFound(body),
            ManualOrderPrintOutcome.AlreadyQueued => Conflict(body),
            ManualOrderPrintOutcome.ReprintConfirmationRequired => StatusCode(StatusCodes.Status412PreconditionFailed, body),
            _ when !result.Success => BadRequest(body),
            _ => Ok(body)
        };
    }

    [HttpPost("{id:guid}/approve")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = TenantPolicies.CanManageOrders)]
    public async Task<IActionResult> Approve(Guid id, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var result = await _actions.TryApproveAsync(tenant.Id, id, ct);
        if (!result.Succeeded) return BadRequest(new { message = MapOrderActionClientMessageKey(result.MessageKey, isApprove: true) });

        // The order is already accepted here, so its receipt no longer follows the request: a page closed or reloaded
        // during the approval must not lose it.
        await _receiptCreation.TryCreateOnOrderAcceptedAsync(tenant.Id, id, CancellationToken.None).ConfigureAwait(false);

        return Ok(new { message = MapOrderActionClientMessageKey(result.MessageKey, isApprove: true) });
    }

    [HttpPost("{id:guid}/reject")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = TenantPolicies.CanManageOrders)]
    public async Task<IActionResult> Reject(Guid id, [FromForm] int? reasonId, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        // A reason that is not a number is not one the platform offers; the service checks the rest against the stored
        // order's platform.
        if (!ModelState.IsValid)
            return BadRequest(new { message = MapOrderActionClientMessageKey(OrderRejectReasons.ReasonNotSupportedKey, isApprove: false) });

        var result = await _actions.TryRejectAsync(tenant.Id, id, reasonId, ct);
        if (!result.Succeeded) return BadRequest(new { message = MapOrderActionClientMessageKey(result.MessageKey, isApprove: false) });
        return Ok(new { message = MapOrderActionClientMessageKey(result.MessageKey, isApprove: false) });
    }

    /// <summary>
    /// Cancels an order the restaurant has already accepted (WAS-302), on the platform and in Wasla. The service checks the
    /// platform, the status and the reason against the stored order.
    /// </summary>
    [HttpPost("{id:guid}/cancel")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = TenantPolicies.CanManageOrders)]
    public async Task<IActionResult> Cancel(Guid id, [FromForm] int? reasonId, [FromServices] IOrderItemRemovalService removals, CancellationToken ct)
    {
        if (_currentTenant.CurrentTenant is not { } tenant) return NotFound();

        return OrderActionAnswer(ModelState.IsValid
            ? await removals.TryCancelAcceptedAsync(tenant.Id, id, reasonId, ct)
            : new OrderActionResult(false, OrderRejectReasons.ReasonNotSupportedKey));
    }

    /// <summary>
    /// The dialog that takes a sold-out product out of the order (WAS-375), with the order's lines as they are now. 409 when
    /// the order no longer lets it.
    /// </summary>
    [HttpGet("{id:guid}/remove-items")]
    [Authorize(Policy = TenantPolicies.CanManageOrders)]
    public async Task<IActionResult> RemoveItemsDialog(Guid id, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        var order = tenant is null ? null : await _orders.GetByIdAsync(tenant.Id, id, ct);
        if (order is null) return NotFound();
        if (!order.CanRemoveItems)
            return Conflict(new { message = MapOrderActionClientMessageKey("Orders.InvalidStatusForAction", isApprove: null) });

        Response.Headers.CacheControl = "no-store";
        return PartialView("_OrderItemRemovalDialog", new OrderItemRemovalDialogModel(order));
    }

    /// <summary>
    /// Asks the platform to take <paramref name="quantities"/>[i] units of line <paramref name="lines"/>[i] out of the order.
    /// The service checks the rest against the stored order.
    /// </summary>
    [HttpPost("{id:guid}/remove-items")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = TenantPolicies.CanManageOrders)]
    public async Task<IActionResult> RemoveItems(
        Guid id,
        [FromForm] int[]? lines,
        [FromForm] int[]? quantities,
        [FromForm] string? itemsToken,
        [FromForm] bool customerAgreed,
        [FromServices] IOrderItemRemovalService removals,
        CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        if (!ModelState.IsValid || (lines?.Length ?? 0) != (quantities?.Length ?? 0))
            return BadRequest(new { message = MapOrderActionClientMessageKey(OrderItemRemovals.NothingChosenKey, isApprove: null) });

        var choices = (lines ?? []).Zip(quantities ?? [], (line, quantity) => new OrderItemRemovalChoice(line, quantity)).ToList();
        return OrderActionAnswer(await removals.TryRemoveItemsAsync(tenant.Id, id, choices, itemsToken, ct, customerAgreed));
    }

    /// <summary>"Yeniden dene" on the order: asks once more for the products of the last request, which did not work or got no answer.</summary>
    [HttpPost("{id:guid}/remove-items/retry")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = TenantPolicies.CanManageOrders)]
    public async Task<IActionResult> RetryRemoveItems(Guid id, [FromServices] IOrderItemRemovalService removals, CancellationToken ct) =>
        _currentTenant.CurrentTenant is { } tenant ? OrderActionAnswer(await removals.TryRemoveItemsAgainAsync(tenant.Id, id, ct)) : NotFound();

    /// <summary>"Şimdi bildir" on the order: tells the platform again that the restaurant makes the order's new package.</summary>
    [HttpPost("{id:guid}/tell-platform")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = TenantPolicies.CanManageOrders)]
    public async Task<IActionResult> TellPlatform(Guid id, [FromServices] IOrderItemRemovalService removals, CancellationToken ct) =>
        _currentTenant.CurrentTenant is { } tenant ? OrderActionAnswer(await removals.TellPlatformAgainAsync(tenant.Id, id, ct)) : NotFound();

    private IActionResult OrderActionAnswer(OrderActionResult result)
    {
        var body = new { message = MapOrderActionClientMessageKey(result.MessageKey, isApprove: null) };
        return result.Succeeded ? Ok(body) : BadRequest(body);
    }

    [HttpPost("{id:guid}/mark-ready")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = TenantPolicies.CanManageOrders)]
    public async Task<IActionResult> MarkReady(Guid id, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var result = await _actions.MarkReadyForPickupAsync(tenant.Id, id, ct);
        if (!result.Succeeded) return BadRequest(new { message = MapOrderActionClientMessageKey(result.MessageKey, isApprove: null) });
        return Ok(new { message = MapOrderActionClientMessageKey(result.MessageKey, isApprove: null) });
    }

    [HttpPost("{id:guid}/hand-to-courier")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = TenantPolicies.CanManageOrders)]
    public async Task<IActionResult> HandToCourier(Guid id, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var result = await _actions.MarkOnTheWayAsync(tenant.Id, id, ct);
        if (!result.Succeeded) return BadRequest(new { message = MapOrderActionClientMessageKey(result.MessageKey, isApprove: null) });
        return Ok(new { message = MapOrderActionClientMessageKey(result.MessageKey, isApprove: null) });
    }

    [HttpPost("{id:guid}/mark-delivered")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = TenantPolicies.CanManageOrders)]
    public async Task<IActionResult> MarkDelivered(Guid id, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var result = await _actions.MarkDeliveredAsync(tenant.Id, id, ct);
        if (!result.Succeeded) return BadRequest(new { message = MapOrderActionClientMessageKey(result.MessageKey, isApprove: null) });
        return Ok(new { message = MapOrderActionClientMessageKey(result.MessageKey, isApprove: null) });
    }

    /// <summary>
    /// Ends an order whose package came back undelivered (WAS-373, WAS-384): failed in Wasla, nothing is sent to the platform. It is
    /// here and not under Deliveries, because it also works while the business has no courier package (owner, 2026-12-28).
    /// </summary>
    [HttpPost("{id:guid}/close-undelivered")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = TenantPolicies.CanManageOrders)]
    public async Task<IActionResult> CloseUndelivered(Guid id, [FromServices] IDeliveryService deliveries, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        return await deliveries.CloseUndeliveredAsync(tenant.Id, id, CurrentUserId, ct) switch
        {
            DeliveryOutcome.Done => Json(new DeliveryAnswer(_localizer["Deliveries.Order.Close.Done"].Value, "success")),
            DeliveryOutcome.NotFound or DeliveryOutcome.ModuleClosed => NotFound(),
            DeliveryOutcome.Busy => Conflict(new DeliveryAnswer(_localizer["Deliveries.Fail.OrderBusy"].Value, "error")),
            _ => Conflict(new DeliveryAnswer(_localizer["Deliveries.Fail.OrderChanged"].Value, "error"))
        };
    }

    /// <summary>Maps backend <c>Orders.*</c> message keys to client dictionary keys used by <c>orders-actions.js</c>.</summary>
    private static string MapOrderActionClientMessageKey(string messageKey, bool? isApprove)
    {
        return messageKey switch
        {
            "Orders.InvalidStatusForAction" => "ordersInvalidStatusForAction",
            OrderActionResult.AnotherStepRunningKey => "ordersAnotherStepRunning",
            // The UI never offers a step the platform reports; a direct request gets the normal invalid-action response.
            OrderDeliveryPolicy.UserPickupNotAllowedKey => "ordersInvalidStatusForAction",
            OrderDeliveryPolicy.UserDeliveryNotAllowedKey => "ordersInvalidStatusForAction",
            "Orders.ActionFailed" => "ordersActionFailed",
            "Orders.OrderActionFailed" => "ordersOrderActionFailed",
            "Orders.ApproveFailed" => "ordersApproveFailed",
            "Orders.RejectFailed" => "ordersRejectFailed",
            "Orders.StoreNotConfirmed" => "ordersStoreNotConfirmed",
            "Orders.AutoApproveUnconfirmed" => "ordersAutoApproveUnconfirmed",
            "Orders.ProviderStepUnconfirmed" => "ordersProviderStepUnconfirmed",
            OrderCancellations.SuccessKey => "ordersCancelSuccess",
            OrderCancellations.FailedKey => "ordersCancelFailed",
            OrderCancellations.UnconfirmedKey => "ordersCancelUnconfirmed",
            OrderCancellations.ReasonRequiredKey => "ordersCancelReasonRequired",
            OrderItemRemovals.AcceptedKey => "ordersItemsRemoved",
            OrderItemRemovals.RefusedKey => "ordersItemsRefused",
            OrderItemRemovals.UnconfirmedKey => "ordersItemsUnconfirmed",
            OrderItemRemovals.NotSentKey => "ordersItemsNotSent",
            OrderItemRemovals.NotDoneKey => "ordersItemsNotDone",
            OrderItemRemovals.WaitingKey => "ordersItemsWaiting",
            OrderItemRemovals.AcceptFirstKey => "ordersItemsAcceptFirst",
            OrderItemRemovals.NotAllowedKey => "ordersItemsNotAllowed",
            OrderItemRemovals.CallFirstKey => "ordersItemsCallFirst",
            OrderItemRemovals.ToldKey => "ordersPlatformTold",
            OrderItemRemovals.NotToldKey => "ordersPlatformNotTold",
            OrderItemRemovals.NothingChosenKey => "ordersItemsNothingChosen",
            OrderItemRemovals.LastProductKey => "ordersItemsLastProduct",
            OrderItemRemovals.ItemsChangedKey => "ordersItemsChanged",
            OrderRejectReasons.ReasonRequiredKey => "ordersRejectReasonRequired",
            OrderRejectReasons.ReasonNotSupportedKey => "ordersRejectReasonNotSupported",
            "Orders.ApproveSuccess" => "ordersApproveSuccess",
            "Orders.RejectSuccess" => "ordersRejectSuccess",
            "Orders.MarkReadySuccess" => "ordersMarkReadySuccess",
            "Orders.HandToCourierSuccess" => "ordersHandToCourierSuccess",
            "Orders.MarkDeliveredSuccess" => "ordersMarkDeliveredSuccess",
            _ => isApprove == true ? "ordersApproveFailed"
                : isApprove == false ? "ordersRejectFailed"
                : "ordersOrderActionFailed"
        };
    }

    private static List<OrderListViewModel.Row> MapOrderRows(
        IReadOnlyList<OrderListResult.Row> items,
        TimeZoneInfo timeZone,
        bool includeCustomerName = true) =>
        items.Select(o =>
        {
            var imageSeed = OrderProductImageHelper.BuildImageSeed(o.Id, o.ExternalOrderCode, o.FirstProductName);
            return new OrderListViewModel.Row
            {
                Id = o.Id,
                Platform = o.Platform,
                ExternalOrderCode = o.ExternalOrderCode,
                WaslaOrderNumber = o.WaslaOrderNumber,
                ShortOrderCode = o.ShortOrderCode,
                CustomerName = includeCustomerName ? o.CustomerName : string.Empty,
                TotalAmount = o.TotalAmount,
                TotalIsUnknown = o.TotalIsUnknown,
                Status = o.Status,
                ReceivedAtUtc = o.ReceivedAtUtc,
                ReceivedAtLocal = TimeZoneInfo.ConvertTimeFromUtc(
                    DateTime.SpecifyKind(o.ReceivedAtUtc, DateTimeKind.Utc),
                    timeZone),
                OrderedAtUtc = o.OrderedAtUtc,
                OrderedAtLocal = TimeZoneInfo.ConvertTimeFromUtc(
                    DateTime.SpecifyKind(o.OrderedAtUtc, DateTimeKind.Utc),
                    timeZone),
                OrderedAtIsFromPlatform = o.CreatedAtPlatformUtc.HasValue,
                ShowReceivedSeparately = OrderUiHelper.ShowReceivedSeparately(o.CreatedAtPlatformUtc, o.ReceivedAtUtc),
                ItemCount = o.ItemCount,
                FirstProductName = o.FirstProductName,
                DisplayImageUrl = OrderProductImageHelper.ResolveDisplayImageUrl(null, imageSeed),
                LineItems = o.LineItems
                    .Select(i => new OrderListViewModel.LineItem
                    {
                        ProductName = i.ProductName,
                        Quantity = i.Quantity,
                        Notes = i.Notes
                    })
                    .ToList(),
                AutoApproveUnconfirmed = o.AutoApproveUnconfirmed,
                FulfillmentMode = o.FulfillmentMode,
                IsPreOrder = o.IsPreOrder,
                RequestedTime = o.RequestedTime
            };
        }).ToList();

    private bool IsLegacyFullscreenRequest()
    {
        if (!Request.Query.TryGetValue("fullscreen", out var value))
            return false;

        var v = value.ToString().Trim();
        return v.Equals("1", StringComparison.OrdinalIgnoreCase)
            || v.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    private void LogDateFilter(
        string action,
        string? rawStart,
        string? rawEnd,
        DateOnly? startDateParsed,
        DateOnly? endDateParsed,
        DateTime? utcStart,
        DateTime? utcEndExclusive,
        int? resultCount = null)
    {
        if (!_logger.IsEnabled(LogLevel.Information)) return;

        var tz = TimeZoneHelper.ResolveTurkeyTimeZone();
        var localStart = startDateParsed?.ToDateTime(TimeOnly.MinValue);
        var localEndExclusive = endDateParsed?.AddDays(1).ToDateTime(TimeOnly.MinValue);

        _logger.LogInformation(
            "Orders {Action} date filter: rawStart={RawStart} rawEnd={RawEnd} timeZoneId={TimeZone} localStartDate={StartDate} localEndDate={EndDate} localStart={LocalStart} localEndExclusive={LocalEndEx} utcStartInclusive={UtcStart} utcEndExclusive={UtcEnd} resultCount={ResultCount}",
            action,
            rawStart,
            rawEnd,
            tz.Id,
            startDateParsed,
            endDateParsed,
            localStart,
            localEndExclusive,
            utcStart,
            utcEndExclusive,
            resultCount);
    }

    private static (int Page, int PageSize) NormalizePaging(int page, int pageSize)
    {
        var p = page < 1 ? 1 : page;
        var ps = pageSize is < 5 or > 100 ? 25 : pageSize;
        return (p, ps);
    }

    /// <summary>When both query params are missing, use today's Turkey local calendar date for start and end.</summary>
    private static void DefaultTodayIfNoDates(ref string? startDate, ref string? endDate)
    {
        if (string.IsNullOrWhiteSpace(startDate) && string.IsNullOrWhiteSpace(endDate))
        {
            var y = OrdersReceivedAtQueryRange.GetTurkeyLocalToday();
            var s = OrdersReceivedAtQueryRange.FormatWebDate(y);
            startDate = s;
            endDate = s;
        }
    }

    private static void DefaultDateRangeIfNoDates(ref string? startDate, ref string? endDate, bool useHistoryDefaults)
    {
        if (!string.IsNullOrWhiteSpace(startDate) || !string.IsNullOrWhiteSpace(endDate))
            return;

        if (useHistoryDefaults)
        {
            var (historyStart, historyEnd) = OrdersReceivedAtQueryRange.GetDefaultHistoryRange();
            startDate = OrdersReceivedAtQueryRange.FormatWebDate(historyStart);
            endDate = OrdersReceivedAtQueryRange.FormatWebDate(historyEnd);
        }
        else
        {
            DefaultTodayIfNoDates(ref startDate, ref endDate);
        }
    }

    private static string NormalizeSortDirection(string? sortDirection) =>
        string.Equals(sortDirection, "asc", StringComparison.OrdinalIgnoreCase) ? "asc" : "desc";

    private static string NormalizeSortBy(string? sortBy)
    {
        var s = string.IsNullOrWhiteSpace(sortBy) ? OrderListSort.OrderedAt : sortBy.Trim();
        return s switch
        {
            OrderListSort.OrderedAt or OrderListSort.ReceivedAt or "platform" or "status" or "customerName" or "totalAmount" => s,
            _ => OrderListSort.OrderedAt
        };
    }
}
