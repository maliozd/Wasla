using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Web.Security;

namespace Wasla.Web.Ui;

/// <summary>The restaurant stopped its own order page (WAS-410). The Panel and the Live Screen say it, so that it is not forgotten.</summary>
/// <param name="MayReopen">The user may open the page again; everybody else reads only that it is closed.</param>
public sealed record OwnChannelStoppedNotice(bool MayReopen);

public sealed class OwnChannelStoppedReader(
    IOwnChannelPublishingService publishing,
    IAuthorizationService authorization,
    ILogger<OwnChannelStoppedReader> logger)
{
    /// <summary>Null while the page is open, for a business without one, and when it could not be read.</summary>
    public async Task<OwnChannelStoppedNotice?> ReadAsync(ClaimsPrincipal user, Guid tenantId, CancellationToken ct)
    {
        try
        {
            if (await publishing.GetStoppedAsync(tenantId, ct) is null)
                return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("The state of the own order page could not be read: {ExceptionType}", ex.GetType().Name);
            return null;
        }

        return new OwnChannelStoppedNotice((await authorization.AuthorizeAsync(user, resource: null, TenantPolicies.TenantManagerOrOwner)).Succeeded);
    }
}
