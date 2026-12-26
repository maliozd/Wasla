using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

namespace Wasla.Api.Controllers;

/// <summary>
/// The Yemeksepeti Direct-flow plugin endpoints (WAS-306), called by the Delivery Hero POS middleware: Dispatch Order and
/// Update Order Status of the POS Plugin API. The public address is <c>https://api.wasla.tr/webhooks/yemeksepeti</c>;
/// this route is the same path inside Wasla.Api. Answers 404 while the receiver is off and 401 without a valid
/// middleware JWT. The middleware accepts only 200, 201, 202, 400, 401, 429, 450, 500 and 502 from Dispatch Order, so a
/// refused order is a 400 with a documented reason, and a failure to store it is a 500, which the middleware retries.
/// A stored order's automatic approval runs only after the answer has been sent (WAS-339). Bodies and headers are never
/// logged.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("webhooks/yemeksepeti")]
public sealed class YemeksepetiWebhookController(
    YemeksepetiDirectReceiver receiver,
    YemeksepetiDispatchAutomation automation,
    IHostApplicationLifetime lifetime,
    ILogger<YemeksepetiWebhookController> logger) : ControllerBase
{
    [HttpPost("order/{remoteId}")]
    public async Task<IActionResult> DispatchOrder([FromRoute] string remoteId)
    {
        if (!receiver.IsEnabled)
            return NotFound();
        if (!Authentic())
            return Unauthorized();

        var body = await ReadJsonBodyAsync();
        if (body.Problem is { } problem)
            return BadRequest(new { reason = "TECHNICAL_PROBLEM", message = problem });

        YemeksepetiDispatchResult result;
        try
        {
            // Stored before the answer, and not abandoned if the caller hangs up meanwhile.
            result = await receiver.DispatchAsync(remoteId, body.Bytes!, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Yemeksepeti order could not be stored; the middleware will retry.");
            return StatusCode(StatusCodes.Status500InternalServerError);
        }

        if (!result.IsAcknowledged)
            return BadRequest(new { reason = result.Reason, message = result.Message });

        // The middleware gets its answer first; accepting before it has one can fail (WAS-339).
        var stopping = lifetime.ApplicationStopping;
        Response.OnCompleted(() => automation.RunAsync(result, stopping));
        return Ok(new { remoteResponse = new { remoteOrderId = result.RemoteOrderId } });
    }

    [HttpPut("remoteId/{remoteId}/remoteOrder/{remoteOrderId}/posOrderStatus")]
    public async Task<IActionResult> UpdateOrderStatus([FromRoute] string remoteId, [FromRoute] string remoteOrderId)
    {
        if (!receiver.IsEnabled)
            return NotFound();
        if (!Authentic())
            return Unauthorized();

        var body = await ReadJsonBodyAsync();
        if (body.Problem is not null)
            return BadRequest();

        YemeksepetiStatusResult result;
        try
        {
            result = await receiver.UpdateStatusAsync(remoteId, remoteOrderId, body.Bytes!, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Yemeksepeti order status could not be applied; the middleware will retry.");
            return StatusCode(StatusCodes.Status500InternalServerError);
        }

        return result switch
        {
            YemeksepetiStatusResult.Ok => Ok(),
            YemeksepetiStatusResult.NotFound => NotFound(),
            _ => BadRequest()
        };
    }

    private bool Authentic()
    {
        if (receiver.IsAuthentic(Request.Headers.Authorization.FirstOrDefault()))
            return true;

        logger.LogWarning("Yemeksepeti request refused: missing or invalid middleware token. RemoteIp={RemoteIp}", HttpContext.Connection.RemoteIpAddress);
        return false;
    }

    private async Task<(byte[]? Bytes, string? Problem)> ReadJsonBodyAsync()
    {
        if (!MediaTypeHeaderValue.TryParse(Request.ContentType, out var mediaType)
            || !string.Equals(mediaType.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            return (null, "json-not-readable");
        }

        var limit = receiver.MaxBodyBytes;
        if (Request.ContentLength > limit)
            return (null, "payload-limit-exceeded");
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
                    return (null, "payload-limit-exceeded");
                buffer.Write(chunk, 0, read);
            }
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, "payload-limit-exceeded");
        }

        return (buffer.ToArray(), null);
    }
}
