using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.OwnChannel;
using Wasla.Web.Models.OwnChannel;
using Wasla.Web.OwnChannel;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// The row of the setup page for a domain of the restaurant's own (WAS-424): whether a name looks free, and the request to the
/// Wasla team. Only the Owner, because the domain costs more every month, and only while the business has the right.
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManageTenantSettings)]
[OwnChannelRequired]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("own-channel/domain")]
public sealed class OwnChannelDomainController(
    OwnChannelSetupPage page,
    ICurrentTenantService currentTenant,
    IDomainNameLookup lookup,
    IOwnChannelDomainService domains,
    IStringLocalizer<SharedResource> localizer) : OwnChannelSetupController(page)
{
    [ValidateAntiForgeryToken]
    [HttpPost("look")]
    public async Task<IActionResult> Look([FromForm] string? name, CancellationToken ct) =>
        OwnDomainName.Read(name) is { } domain
            ? await RowAsync(new OwnChannelDomainForm(false, name) { Asked = domain, Answer = await lookup.LookUpAsync(TenantId, domain, ct) }, ct)
            : await RefusedAsync(false, name, ct);

    /// <param name="owns">The restaurant says the domain is its own already.</param>
    [ValidateAntiForgeryToken]
    [HttpPost("request")]
    public async Task<IActionResult> Ask([FromForm] string? name, [FromForm] bool owns, CancellationToken ct)
    {
        if (OwnDomainName.Read(name) is not { } domain)
            return await RefusedAsync(owns, name, ct);

        await domains.RequestAsync(TenantId, CurrentUserId, domain, owns, ct);
        return ToStep(null);
    }

    private Task<IActionResult> RefusedAsync(bool owns, string? name, CancellationToken ct) =>
        RowAsync(new OwnChannelDomainForm(owns, name) { Error = localizer["OwnChannel.Domain.Invalid"].Value }, ct);

    private Task<IActionResult> RowAsync(OwnChannelDomainForm form, CancellationToken ct) => SetupAsync(new OwnChannelSetupRequest { Domain = form }, ct);

    private Guid TenantId => currentTenant.CurrentTenant!.Id;
}
