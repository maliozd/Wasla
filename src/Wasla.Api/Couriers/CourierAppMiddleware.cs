using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Infrastructure.Diagnostics;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Security.RateLimiting;

namespace Wasla.Api.Couriers;

/// <summary>Marks an endpoint of the courier app's API. Without a phone: only looking at a code and connecting with it, which is how a phone gets its token.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class CourierAppEndpointAttribute : Attribute
{
    public bool WithoutPhone { get; init; }
}

/// <summary>
/// The door of the courier app's API (WAS-428), for every path under <see cref="Prefix"/>: the configured host, then the
/// app's version, then the phone's token. The token alone says which courier and which tenant a request is for; nothing in
/// the host, the path or the body does. It is read again on every request, so a removed courier, a cut phone, a closed
/// package and a tenant that is not active or not on Orders are refused on their next one, all with one answer.
/// </summary>
/// <remarks>
/// It stands before every address of Wasla.Api, printing and incoming platform orders included, so it asks for the courier
/// services only once the path is known to be the couriers': one of them that cannot be made, for example because the
/// master key is missing, fails nobody else's request.
/// </remarks>
public sealed class CourierAppMiddleware(RequestDelegate next)
{
    public const string Prefix = "/courier";
    public const string VersionHeader = "X-Courier-App-Version";

    /// <summary>The largest body of a request. The largest real one, a trip with 50 packages, is about 2 KB.</summary>
    public const int MaxBodyBytes = 16 * 1024;

    private const string Bearer = "Bearer ";
    private const string CourierItemKey = "CourierApp.Courier";

    /// <summary>The courier whose phone sent the request. Every endpoint that needs a phone has one.</summary>
    public static ConnectedCourier Courier(HttpContext context) =>
        context.Items[CourierItemKey] as ConnectedCourier ?? throw new InvalidOperationException("The endpoint did not require a courier's phone.");

    /// <summary>The token the request carries, if it has one. Never log it.</summary>
    public static string? Token(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        return header.StartsWith(Bearer, StringComparison.OrdinalIgnoreCase) ? header[Bearer.Length..].Trim() : null;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        context.Response.Headers.CacheControl = "no-store";
        var app = context.RequestServices.GetRequiredService<IOptionsMonitor<CourierAppOptions>>().CurrentValue;
        if (!app.Serves(context.Request.Host.Host) || context.GetEndpoint()?.Metadata.GetMetadata<CourierAppEndpointAttribute>() is not { } endpoint)
        {
            await AnswerAsync(context, StatusCodes.Status404NotFound, new { error = CourierAppCodes.NotFound });
            return;
        }

        if (!app.Accepts(context.Request.Headers[VersionHeader].ToString()))
        {
            await AnswerAsync(context, StatusCodes.Status403Forbidden, new { error = CourierAppCodes.AppTooOld, minimumVersion = app.MinimumVersion });
            return;
        }

        // A body without a declared length is stopped by the controller's own limit, with the server's bare 413.
        if (context.Request.ContentLength > MaxBodyBytes)
        {
            await AnswerAsync(context, StatusCodes.Status413PayloadTooLarge, new { error = CourierAppCodes.InvalidRequest });
            return;
        }

        if (!endpoint.WithoutPhone)
        {
            var attempts = context.RequestServices.GetRequiredService<CourierPhoneAttempts>();
            var found = await attempts.FindAsync(context, Token(context), context.RequestServices.GetRequiredService<ICourierPhoneAccess>());
            if (found.Answered)
                return;
            if (found.Courier is not { } courier)
            {
                await AnswerAsync(context, StatusCodes.Status401Unauthorized, new { error = CourierAppCodes.NotConnected });
                return;
            }

            context.Items[CourierItemKey] = courier;
            TenantDiagnosticContext.Apply(context, courier.TenantId);
        }

        await next(context);
    }

    private static Task AnswerAsync(HttpContext context, int status, object body)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(body, context.RequestAborted);
    }
}
