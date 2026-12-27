using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.GuidedSetup;
using Wasla.Application.PlatformConnections;
using Wasla.Web.PlatformManagement;
using Wasla.Web.Controllers;
using Wasla.Web.GuidedSetup;
using Wasla.Web.Models.PlatformConnections;
using Wasla.Web.Routing;
using Wasla.Web.Security;
using Wasla.Web.Ui;
using Microsoft.Extensions.Localization;
using Wasla.Domain.Enums;

namespace Wasla.Web.Areas.Tenant.Controllers;

[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManageTenantSettings)]
[Route("platform-connections")]
public sealed class PlatformConnectionsController : BaseController
{
    private readonly ICurrentTenantService _currentTenant;
    private readonly IPlatformConnectionService _connections;
    private readonly IValidator<CreatePlatformConnectionCommand> _createValidator;
    private readonly IStringLocalizer<Wasla.Web.SharedResource> _localizer;
    private readonly IGuidedSetupCoordinator _guidedSetup;
    private readonly IYemeksepetiConnectionService _yemeksepeti;
    private readonly IStoreChangeRequestService _storeChanges;

    public PlatformConnectionsController(
        ICurrentTenantService currentTenant,
        IPlatformConnectionService connections,
        IValidator<CreatePlatformConnectionCommand> createValidator,
        IStringLocalizer<Wasla.Web.SharedResource> localizer,
        IGuidedSetupCoordinator guidedSetup,
        IYemeksepetiConnectionService yemeksepeti,
        IStoreChangeRequestService storeChanges)
    {
        _currentTenant = currentTenant;
        _connections = connections;
        _createValidator = createValidator;
        _localizer = localizer;
        _guidedSetup = guidedSetup;
        _yemeksepeti = yemeksepeti;
        _storeChanges = storeChanges;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var list = await _connections.GetListAsync(tenant.Id, ct);
        // A Yemeksepeti connection's state is its setup's (WAS-328): read only when the tenant has one.
        var yemeksepeti = list.Any(c => c.Platform == FoodPlatform.Yemeksepeti) ? await _yemeksepeti.GetAsync(tenant.Id, ct) : null;
        // The state, the time under it and the platforms still to connect are derived in Application (WAS-321).
        var overview = PlatformConnectionListRules.Build(list, DateTime.UtcNow, yemeksepeti);
        var rows = overview.Connected.Select(x => new PlatformConnectionListViewModel.Row
        {
            Id = x.Connection.Id,
            Platform = x.Connection.Platform,
            // The Remote ID Wasla generated is not the restaurant's to see.
            StoreId = x.Connection.Platform == FoodPlatform.Yemeksepeti ? string.Empty : x.Connection.StoreId,
            State = x.State,
            YemeksepetiProblem = x.Connection.Platform == FoodPlatform.Yemeksepeti && x.State == PlatformConnectionListState.Error
                ? yemeksepeti?.Setup?.Problem
                : null,
            TimeKind = x.TimeKind,
            Time = x.TimeUtc is { } utc ? PlatformBranchCardPresenter.Time(utc) : null
        }).ToList();

        var guidedSetup = await _guidedSetup.GetSectionPanelAsync(
            tenant.Id, CurrentUserId, User, GuidedSetupSections.PlatformConnections, ct);

        return View("Index", new PlatformConnectionListViewModel
        {
            Connections = rows,
            Connectable = overview.Connectable.ToList(),
            GuidedSetup = guidedSetup
        });
    }

    [HttpGet("{id:guid}/edit")]
    public async Task<IActionResult> Edit(Guid id, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var c = await _connections.GetByIdAsync(tenant.Id, id, ct);
        if (c is null) return NotFound();

        // Yemeksepeti has its own page: its setup, never a store id or credential field (WAS-328).
        if (c.Platform == FoodPlatform.Yemeksepeti)
            return Redirect(PlatformConnectionListPresentation.YemeksepetiPageUrl);

        var vm = new EditPlatformConnectionViewModel
        {
            Id = c.Id,
            Platform = c.Platform,
            StoreId = c.StoreId,
            SupplierId = c.SupplierId,
            ApiKey = string.Empty,
            ApiSecret = string.Empty,
            HasStoredApiKey = c.HasApiKey,
            HasStoredApiSecret = c.HasApiSecret,
            StoredStoreId = c.StoreId,
            State = await StateAsync(tenant.Id, id, ct),
            StoreLocked = c.StoreLocked,
            StoreChange = await StoreChangeCardAsync(tenant.Id, c, ct)
        };

        return View("Edit", vm);
    }

    [ValidateAntiForgeryToken]
    [HttpPost("{id:guid}/edit")]
    public async Task<IActionResult> Edit(Guid id, EditPlatformConnectionViewModel model, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        if (!ModelState.IsValid) return await EditAgainAsync(tenant.Id, id, model, ct);

        var cmd = new UpdatePlatformConnectionCommand(
            Platform: model.Platform,
            StoreId: model.StoreId,
            SyncIntervalSeconds: null,
            SupplierId: model.SupplierId,
            ApiKey: string.IsNullOrWhiteSpace(model.ApiKey) ? null : model.ApiKey,
            ApiSecret: string.IsNullOrWhiteSpace(model.ApiSecret) ? null : model.ApiSecret);

        var result = await _connections.UpdateAsync(tenant.Id, id, cmd, ct);
        if (!result.Succeeded)
        {
            if (string.Equals(result.ErrorCode, "Duplicate", StringComparison.OrdinalIgnoreCase))
            {
                ModelState.AddModelError(nameof(EditPlatformConnectionViewModel.Platform), _localizer["PlatformConnections.DuplicateError"].Value);
            }
            else if (string.Equals(result.ErrorCode, "Validation", StringComparison.Ordinal) && result.ErrorMessage is not null)
            {
                // A resource key from the service's validation (store id, credentials); it names the problem, never the value.
                ModelState.AddModelError(string.Empty, _localizer[result.ErrorMessage].Value);
            }
            else if (string.Equals(result.ErrorCode, "StoreLocked", StringComparison.Ordinal))
            {
                // WAS-347: the store is locked after the first connection; nothing was written.
                ModelState.AddModelError(string.Empty, _localizer[PlatformStoreLockRules.StoreLockedKey].Value);
            }
            else
            {
                ModelState.AddModelError(string.Empty, _localizer["PlatformConnections.UpdateFailed"].Value);
            }
            return await EditAgainAsync(tenant.Id, id, model, ct);
        }

        TempData["Success"] = _localizer["PlatformConnections.Updated"].Value;
        return RedirectToAction("Index");
    }

    /// <summary>
    /// The create form. A list row's Connect names its platform; it only preselects that choice when the platform exists
    /// and is not connected yet, and the form and its checks are the same either way.
    /// </summary>
    [HttpGet("create")]
    public async Task<IActionResult> Create([FromQuery] FoodPlatform? platform, CancellationToken ct)
    {
        // Yemeksepeti connects by the restaurant's link or code on its own page (WAS-328).
        if (platform == FoodPlatform.Yemeksepeti)
            return Redirect(PlatformConnectionListPresentation.YemeksepetiPageUrl);

        var model = new CreatePlatformConnectionViewModel();
        await PopulateConfiguredPlatformsAsync(model, ct);
        if (platform is { } chosen && Enum.IsDefined(chosen) && !model.ConfiguredPlatforms.Contains(chosen))
            model.Platform = chosen;
        return View(model);
    }

    [ValidateAntiForgeryToken]
    [HttpPost("create")]
    public async Task<IActionResult> Create(CreatePlatformConnectionViewModel model, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        if (!ModelState.IsValid)
            return await CreateAgainAsync(model, ct);

        var cmd = new CreatePlatformConnectionCommand(
            model.Platform,
            model.StoreId,
            model.ApiKey,
            model.ApiSecret,
            model.SupplierId);

        var validation = await _createValidator.ValidateAsync(cmd, ct);
        if (!validation.IsValid)
        {
            foreach (var e in validation.Errors)
                ModelState.AddModelError(e.PropertyName, _localizer[e.ErrorMessage].Value);
            return await CreateAgainAsync(model, ct);
        }

        var result = await _connections.CreateAsync(tenant.Id, cmd, ct);
        if (!result.Succeeded)
        {
            if (string.Equals(result.ErrorCode, "Duplicate", StringComparison.OrdinalIgnoreCase))
            {
                ModelState.AddModelError(nameof(CreatePlatformConnectionViewModel.Platform), _localizer["PlatformConnections.DuplicateError"].Value);
            }
            else if (string.Equals(result.ErrorCode, "Validation", StringComparison.Ordinal) && result.ErrorMessage is not null)
            {
                // A resource key from the service (WAS-328: Yemeksepeti connects by its link or code, not by this form).
                ModelState.AddModelError(nameof(CreatePlatformConnectionViewModel.Platform), _localizer[result.ErrorMessage].Value);
            }
            else
            {
                ModelState.AddModelError(string.Empty, result.ErrorMessage ?? _localizer["PlatformConnections.CreateFailed"].Value);
            }
            return await CreateAgainAsync(model, ct);
        }

        TempData["Success"] = _localizer["Common.Saved"].Value;
        return RedirectToAction("Index");
    }

    /// <summary>
    /// The confirmation dialog's Remove. A connection this tenant no longer has (removed in another tab, a repeated
    /// submission, or an id that was never its own) changes nothing and says so, without telling the cases apart.
    /// </summary>
    [ValidateAntiForgeryToken]
    [HttpPost("{id:guid}/remove")]
    public async Task<IActionResult> Remove(Guid id, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        if (await _connections.RemoveAsync(tenant.Id, id, ct))
            TempData["Success"] = _localizer["PlatformConnections.Removed"].Value;
        else
            TempData["Error"] = _localizer["PlatformConnections.AlreadyRemoved"].Value;

        return RedirectToAction("Index");
    }

    /// <summary>
    /// Shows the create form again after a failed submission: the typed credentials are dropped from the model and from
    /// ModelState (whose attempted values the input helpers would otherwise prefer), and the form asks for them again.
    /// The other fields and every validation error are kept.
    /// </summary>
    private async Task<IActionResult> CreateAgainAsync(CreatePlatformConnectionViewModel model, CancellationToken ct)
    {
        model.CredentialsNeedReentry = !string.IsNullOrEmpty(model.ApiKey) || !string.IsNullOrEmpty(model.ApiSecret);
        model.ApiKey = string.Empty;
        model.ApiSecret = string.Empty;
        ForgetSubmittedCredentials();
        await PopulateConfiguredPlatformsAsync(model, ct);
        return View("Create", model);
    }

    /// <summary>
    /// Shows the edit form again after a failed submission, as <see cref="CreateAgainAsync"/> does. Which credentials are
    /// stored is read again from the tenant's own connection; a connection this tenant does not have is not found.
    /// </summary>
    private async Task<IActionResult> EditAgainAsync(Guid tenantId, Guid id, EditPlatformConnectionViewModel model, CancellationToken ct)
    {
        model.CredentialsNeedReentry = !string.IsNullOrEmpty(model.ApiKey) || !string.IsNullOrEmpty(model.ApiSecret);
        model.ApiKey = null;
        model.ApiSecret = null;
        ForgetSubmittedCredentials();

        var stored = await _connections.GetByIdAsync(tenantId, id, ct);
        if (stored is null) return NotFound();

        model.Id = stored.Id;
        model.HasStoredApiKey = stored.HasApiKey;
        model.HasStoredApiSecret = stored.HasApiSecret;
        model.StoredStoreId = stored.StoreId;
        model.State = await StateAsync(tenantId, id, ct);
        model.StoreLocked = stored.StoreLocked;
        model.StoreChange = await StoreChangeCardAsync(tenantId, stored, ct);
        if (stored.StoreLocked)
        {
            // A locked store is shown as stored, never as a refused value that was posted.
            model.StoreId = stored.StoreId;
            model.SupplierId = stored.SupplierId;
            ModelState.Remove(nameof(EditPlatformConnectionViewModel.StoreId));
            ModelState.Remove(nameof(EditPlatformConnectionViewModel.SupplierId));
        }
        return View("Edit", model);
    }

    /// <summary>The store change card (WAS-347): only while the connection's store is locked.</summary>
    private async Task<StoreChangeCardModel?> StoreChangeCardAsync(Guid tenantId, PlatformConnectionDetailResult connection, CancellationToken ct)
    {
        if (!connection.StoreLocked)
            return null;

        var latest = await _storeChanges.GetLatestAsync(tenantId, connection.Id, ct);
        return new StoreChangeCardModel(
            connection.Id,
            latest,
            latest is null ? null : PlatformBranchCardPresenter.Time(latest.RequestedAtUtc));
    }

    private void ForgetSubmittedCredentials()
    {
        foreach (var key in CredentialFields)
        {
            if (ModelState.TryGetValue(key, out var entry))
            {
                entry.RawValue = null;
                entry.AttemptedValue = null;
            }
        }
    }

    private static readonly string[] CredentialFields =
    [
        nameof(CreatePlatformConnectionViewModel.ApiKey),
        nameof(CreatePlatformConnectionViewModel.ApiSecret)
    ];

    private async Task PopulateConfiguredPlatformsAsync(CreatePlatformConnectionViewModel model, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null)
        {
            model.ConfiguredPlatforms = [];
            return;
        }

        var list = await _connections.GetListAsync(tenant.Id, ct);
        model.ConfiguredPlatforms = list.Select(x => x.Platform).Distinct().ToArray();
    }

    /// <summary>The connection's state as the list derives it, for the edit page's badge (a tenant has at most one per platform).</summary>
    private async Task<PlatformConnectionListState?> StateAsync(Guid tenantId, Guid id, CancellationToken ct)
    {
        var connection = (await _connections.GetListAsync(tenantId, ct)).FirstOrDefault(x => x.Id == id);
        return connection is null ? null : PlatformConnectionListRules.Describe(connection, DateTime.UtcNow).State;
    }
}

