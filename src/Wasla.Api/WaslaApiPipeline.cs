using Wasla.Api.Couriers;
using Wasla.Api.Middleware;
using Wasla.Api.Security;
using Wasla.Infrastructure.Diagnostics;

namespace Wasla.Api;

/// <summary>
/// The Api's tenant request pipeline and endpoints, used by Program.cs (and by the in-process test host, so tests run
/// the same order).
/// </summary>
public static class WaslaApiPipeline
{
    /// <summary>
    /// The provider capture's incoming half first (provider webhook requests and Wasla's answers, while
    /// <c>ProviderCapture</c> is on), so it also sees what tenant resolution or authentication answers. Then tenant
    /// resolution from the host, then the courier app's own door (its tenant comes from the phone's token, never from the
    /// host, WAS-428), then the credential-check rate limit (its partitions need the resolved tenant,
    /// and a rejected request must not reach authentication, which opens the tenant database for a session cookie),
    /// then Print Bridge device authentication, then the tenant cookie: authentication revalidates the session against
    /// the resolved tenant's database, and authorization applies the tenant role policies.
    /// </summary>
    public static WebApplication UseWaslaApiRequestPipeline(this WebApplication app)
    {
        app.UseMiddleware<ProviderWebhookCaptureMiddleware>();
        app.UseMiddleware<TenantResolutionMiddleware>();
        app.UseMiddleware<CourierAppMiddleware>();
        app.UseMiddleware<ApiCredentialAttemptLimitMiddleware>();
        app.UseMiddleware<PrintBridgeAuthMiddleware>();
        app.UseMiddleware<TenantSessionUnavailableMiddleware>();

        app.UseAuthentication();
        app.UseAuthorization();
        return app;
    }

    /// <summary>
    /// Controllers, the service banner and the health probes. Every endpoint either names a tenant policy or is
    /// anonymous on purpose; anything else falls back to the Owner-only policy.
    /// </summary>
    public static WebApplication MapWaslaApiEndpoints(this WebApplication app)
    {
        app.MapControllers();
        app.MapGet("/", () => Results.Ok("Wasla API")).AllowAnonymous();
        app.MapWaslaHealthChecks();
        return app;
    }
}
