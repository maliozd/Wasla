using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Web.Security;

namespace Wasla.Web.Ui;

/// <summary>
/// The business has no platform connection and no published order page of its own, so no order can arrive (WAS-291). Every empty page says it with the same words
/// (<c>_NoPlatform</c>) and gives the next step of the signed-in role: whoever may open Platform connections gets the
/// link, everybody else learns that the owner connects a platform.
/// </summary>
/// <param name="MayConnect">The user may open Platform connections (<c>CanManageTenantSettings</c>).</param>
/// <param name="ShowAction">False where the page already offers the same step, as the Panel's start steps do.</param>
public sealed record NoPlatformNotice(bool MayConnect, bool ShowAction = true)
{
    public const string TitleKey = "NoPlatform.Title";
    public const string ActionKey = "Setup.Platform.Action";
    public const string ConnectPath = "/platform-connections";

    public string TextKey => TextKeyFor(MayConnect);

    public static string TextKeyFor(bool mayConnect) => mayConnect ? "NoPlatform.Owner" : "NoPlatform.Other";
}

/// <summary>Asked only when a page has nothing to show, so a page with content reads nothing more.</summary>
public sealed class NoPlatformReader(
    IPlatformConnectionService connections,
    IOwnChannelStorefront ownChannel,
    IAuthorizationService authorization,
    ILogger<NoPlatformReader> logger)
{
    /// <summary>
    /// The notice when the tenant's connections were read, there is none and the own channel takes no orders; otherwise null. A failed read is null too: the
    /// page then says only that it has nothing to show, never that no platform is connected.
    /// </summary>
    public async Task<NoPlatformNotice?> ReadAsync(ClaimsPrincipal user, Guid tenantId, CancellationToken ct)
    {
        try
        {
            if ((await connections.GetListAsync(tenantId, ct)).Count > 0 || await ownChannel.TakesOrdersAsync(tenantId, ct))
                return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("The platform connections of an empty page could not be read: {ExceptionType}", ex.GetType().Name);
            return null;
        }

        return new NoPlatformNotice((await authorization.AuthorizeAsync(user, resource: null, TenantPolicies.CanManageTenantSettings)).Succeeded);
    }
}
