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
/// body is read.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("webhooks/trendyol-go/meal")]
public sealed class TrendyolGoMealWebhookController(
    TrendyolGoMealWebhookReceiver receiver,
    ILogger<TrendyolGoMealWebhookController> logger) : ControllerBase
{
    /// <summary>
    /// Trendyol GO takes only 200 as received and sends anything else again, up to three times. It may also switch off a
    /// registration whose receiver keeps failing, and one registration serves every restaurant. So an authenticated event
    /// is answered with 200 also when Wasla has no use for it. Only one that could not be stored gets a 500.
    /// </summary>
    [HttpPost("{eventType}")]
    public async Task<IActionResult> Receive([FromRoute] string eventType)
    {
        if (!receiver.IsEnabled)
            return NotFound();

        if (!receiver.IsAuthentic(Request.Headers[TrendyolGoMealWebhookSecret.HeaderName].FirstOrDefault()))
        {
            logger.LogWarning("Trendyol GO Meal webhook refused: missing or wrong integrator secret. RemoteIp={RemoteIp}", HttpContext.Connection.RemoteIpAddress);
            return Unauthorized();
        }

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
