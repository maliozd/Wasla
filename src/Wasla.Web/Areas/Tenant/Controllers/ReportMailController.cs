using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.Time;
using Wasla.Domain.Enums;
using Wasla.Web.Controllers;
using Wasla.Web.Models.Reports;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// A user's own report emails (WAS-215): switch on or off, how often, which file. The user and the address come from the
/// session's account; the form can name neither.
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanViewReports)]
[ReportsPackageRequired]
[Route("reports/schedule")]
public sealed class ReportMailController(
    ICurrentTenantService currentTenant,
    IReportMailSettingsService settings,
    IStringLocalizer<SharedResource> localizer) : BaseController
{
    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        if (currentTenant.CurrentTenant is not { } tenant)
            return NotFound();
        return await settings.GetAsync(tenant.Id, CurrentUserId, ct) is { } own
            ? View("Index", new ReportMailPageViewModel(own, Local(own.NextDueAtUtc), Local(own.Last?.SentAtUtc)))
            : NotFound();
    }

    [ValidateAntiForgeryToken]
    [HttpPost("")]
    public async Task<IActionResult> Save(bool enabled, ReportMailFrequency frequency, ReportMailFormat format, CancellationToken ct)
    {
        if (currentTenant.CurrentTenant is not { } tenant)
            return NotFound();
        if (!ModelState.IsValid || !Enum.IsDefined(frequency) || !Enum.IsDefined(format))
            return BadRequest();
        if (!await settings.SaveAsync(tenant.Id, CurrentUserId, enabled, frequency, format, ct))
            return NotFound();

        var next = Local((await settings.GetAsync(tenant.Id, CurrentUserId, ct))?.NextDueAtUtc);
        TempData["Success"] = next is { } at
            ? string.Format(CultureInfo.CurrentCulture, localizer["Reports.Mail.SavedOn"].Value, ReportFormat.DayWithWeekday(DateOnly.FromDateTime(at)))
            : localizer["Reports.Mail.SavedOff"].Value;
        return RedirectToAction(nameof(Index));
    }

    private static DateTime? Local(DateTime? utc) =>
        utc is { } at ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(at, DateTimeKind.Utc), TimeZoneHelper.ResolveTurkeyTimeZone()) : null;
}
