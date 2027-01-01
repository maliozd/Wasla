using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Wasla.Infrastructure.Diagnostics;
using Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

namespace Wasla.Api.Controllers;

/// <summary>
/// The Trendyol GO Meal webhook receiver: one POST per event type, at the integrator's <c>baseUrl + destinationUrl</c>.
/// The route is the public path on the webhook host <c>api.wasla.tr</c>, which Nginx forwards unchanged (WAS-305). Bodies
/// and headers are never logged. Answers 404 while it is off and 401 without the integrator's header secret, before the
/// body is read. Two receivers share the address and are never on together (startup refuses it):
/// <list type="bullet">
/// <item>every restaurant's (WAS-175, <see cref="TrendyolGoMealWebhookReceiver"/>);</item>
/// <item>the stage pilot's, for one configured connection (<see cref="TrendyolGoMealWebhookInbox"/>), until the first one
/// also processes what it stores.</item>
/// </list>
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("webhooks/trendyol-go/meal")]
public sealed class TrendyolGoMealWebhookController(
    TrendyolGoMealWebhookReceiver receiver,
    TrendyolGoMealWebhookInbox inbox,
    ILogger<TrendyolGoMealWebhookController> logger) : ControllerBase
{
    [HttpPost("{eventType}")]
    public Task<IActionResult> Receive([FromRoute] string eventType) =>
        receiver.IsEnabled ? ReceiveForEveryRestaurantAsync(eventType) : ReceiveForThePilotAsync(eventType);

    /// <summary>
    /// Trendyol GO takes only 200 as received and sends anything else again, up to three times. It may also switch off a
    /// registration whose receiver keeps failing, and one registration serves every restaurant. So an authenticated event
    /// is answered with 200 also when Wasla has no use for it. Only one that could not be stored gets a 500.
    /// </summary>
    private async Task<IActionResult> ReceiveForEveryRestaurantAsync(string eventType)
    {
        if (!receiver.IsAuthentic(Request.Headers[TrendyolGoMealWebhookSecret.HeaderName].FirstOrDefault()))
            return Refused();

        // The provider capture writes no body unless the event turns out to be a restaurant's on Wasla.
        ProviderWebhookCaptureMiddleware.LeaveBodyOut(HttpContext);
        if (await ReadBodyAsync(TrendyolGoMealWebhookOptions.MaxBodyBytes) is not { } body)
            return StatusCode(StatusCodes.Status413PayloadTooLarge);

        TrendyolGoMealWebhookResult result;
        try
        {
            // Stored before the answer, and not abandoned if the caller hangs up meanwhile.
            result = await receiver.ReceiveAsync(eventType, body, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Trendyol GO Meal webhook event could not be stored; Trendyol GO sends it again.");
            return StatusCode(StatusCodes.Status500InternalServerError);
        }

        if (result is TrendyolGoMealWebhookResult.Stored or TrendyolGoMealWebhookResult.Duplicate)
            ProviderWebhookCaptureMiddleware.KeepBody(HttpContext);
        return Ok();
    }

    /// <summary>
    /// 415 for anything but JSON, 413 above the size limit and 400 for a body without a package id. Otherwise the event is
    /// stored in the configured tenant's database first and only then acknowledged with 200; processing is asynchronous.
    /// </summary>
    private async Task<IActionResult> ReceiveForThePilotAsync(string eventType)
    {
        if (!inbox.IsEnabled)
            return NotFound();

        if (!inbox.IsAuthentic(Request.Headers[inbox.HeaderName].FirstOrDefault()))
            return Refused();

        if (!MediaTypeHeaderValue.TryParse(Request.ContentType, out var mediaType)
            || !string.Equals(mediaType.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            return StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        if (await ReadBodyAsync(inbox.MaxBodyBytes) is not { } body)
            return StatusCode(StatusCodes.Status413PayloadTooLarge);

        // Stored before the answer, and not abandoned if the caller hangs up meanwhile: a committed event is processed.
        var result = await inbox.AcceptAsync(eventType, body, CancellationToken.None);
        return result == TrendyolGoMealWebhookAcceptResult.Malformed ? BadRequest() : Ok();
    }

    private UnauthorizedResult Refused()
    {
        logger.LogWarning("Trendyol GO Meal webhook refused: missing or wrong integrator secret. RemoteIp={RemoteIp}", HttpContext.Connection.RemoteIpAddress);
        return Unauthorized();
    }

    /// <summary>The request body, or null when it is longer than <paramref name="limit"/> bytes.</summary>
    private async Task<byte[]?> ReadBodyAsync(int limit)
    {
        if (Request.ContentLength > limit)
            return null;
        if (HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeFeature)
            sizeFeature.MaxRequestBodySize = limit;

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        try
        {
            while ((read = await Request.Body.ReadAsync(chunk, HttpContext.RequestAborted)) > 0)
            {
                if (buffer.Length + read > limit)
                    return null;
                buffer.Write(chunk, 0, read);
            }
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return null;
        }

        return buffer.ToArray();
    }
}
