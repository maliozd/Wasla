using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Branches;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Web.Controllers;
using Wasla.Web.Models.Branches;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManageTenantSettings)]
[Route("branches")]
public sealed class BranchesController : BaseController
{
    private readonly ICurrentTenantService _currentTenant;
    private readonly IBranchService _branches;
    private readonly IValidator<CreateBranchCommand> _createValidator;
    private readonly IStringLocalizer<Wasla.Web.SharedResource> _localizer;

    public BranchesController(
        ICurrentTenantService currentTenant,
        IBranchService branches,
        IValidator<CreateBranchCommand> createValidator,
        IStringLocalizer<Wasla.Web.SharedResource> localizer)
    {
        _currentTenant = currentTenant;
        _branches = branches;
        _createValidator = createValidator;
        _localizer = localizer;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var list = await _branches.GetListAsync(tenant.Id, ct);
        var rows = list.Select(b => new BranchListViewModel.Row
        {
            Id = b.Id,
            Name = b.Name,
            Address = b.Address,
            IsActive = b.IsActive
        }).ToList();

        return View("Index", new BranchListViewModel { Branches = rows });
    }

    [HttpGet("create")]
    public IActionResult Create()
    {
        return View(new CreateBranchViewModel());
    }

    [ValidateAntiForgeryToken]
    [HttpPost("create")]
    public async Task<IActionResult> Create(CreateBranchViewModel model, CancellationToken ct)
    {
        if (!ModelState.IsValid) return View(model);

        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var cmd = new CreateBranchCommand(model.Name, model.Address, model.IsActive);
        var validation = await _createValidator.ValidateAsync(cmd, ct);
        if (!validation.IsValid)
        {
            foreach (var e in validation.Errors)
                ModelState.AddModelError(string.Empty, e.ErrorMessage);
            return View(model);
        }

        await _branches.CreateAsync(tenant.Id, cmd, ct);

        TempData["Success"] = _localizer["Branches.Created"].Value;
        return RedirectToAction("Index");
    }
}

