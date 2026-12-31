using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wasla.Application.Abstractions.Printing;
using Wasla.Contracts.Printing;
using Wasla.Web.PrintBridge;
using ValidationException = FluentValidation.ValidationException;

namespace Wasla.Web.Controllers;

/// <summary>
/// The content of a receipt (WAS-362) and the restaurant's receipt settings (WAS-363) for a Print Bridge device. The
/// device token authorizes them, for the device's own restaurant only. The owner asked for changing the settings from the
/// app (2026-12-26); the app has no user sign-in, so anyone at that computer can.
/// </summary>
[ApiController]
[Route("api/print-bridge")]
[AllowAnonymous]
public sealed class PrintBridgeReceiptApiController(
    IPrintBridgeReceiptService receipts,
    ILogger<PrintBridgeReceiptApiController> logger) : ControllerBase
{
    [HttpGet("jobs/{jobId:guid}/receipt")]
    public async Task<IActionResult> Receipt(Guid jobId, CancellationToken ct = default)
    {
        var auth = PrintBridgeContext.Get(HttpContext);
        if (auth is null)
            return Unauthorized();

        // Customer data: never kept by a cache on the way.
        Response.Headers.CacheControl = "no-store";
        var payload = await receipts.GetPayloadAsync(auth.TenantId, jobId, ct).ConfigureAwait(false);
        return payload is null ? NotFound() : Ok(new PrintBridgeReceiptResponse(payload));
    }

    [HttpGet("receipt-settings")]
    public async Task<IActionResult> Settings(CancellationToken ct = default)
    {
        var auth = PrintBridgeContext.Get(HttpContext);
        if (auth is null)
            return Unauthorized();

        return Ok(Map(await receipts.GetSettingsAsync(auth.TenantId, auth.TenantName, ct).ConfigureAwait(false)));
    }

    /// <summary>Not saved, with the current settings, when they are no longer the ones the change started from.</summary>
    [HttpPut("receipt-settings")]
    public async Task<IActionResult> UpdateSettings(
        [FromBody] UpdatePrintBridgeReceiptSettingsRequest body,
        CancellationToken ct = default)
    {
        var auth = PrintBridgeContext.Get(HttpContext);
        if (auth is null)
            return Unauthorized();

        try
        {
            var result = await receipts.UpdateSettingsAsync(
                auth.TenantId,
                auth.TenantName,
                new PrintBridgeReceiptSettingsChange(body.Version, body.Fields, body.Language, body.HeaderText, body.FooterText, body.TextSize, body.TextWeight),
                ct).ConfigureAwait(false);
            // No user is signed in: the device is the only trace of who changed them.
            if (result.Saved)
                logger.LogInformation("Receipt settings changed from a Print Bridge device. TenantId={TenantId}, DeviceId={DeviceId}", auth.TenantId, auth.DeviceId);
            return Ok(new UpdatePrintBridgeReceiptSettingsResponse(result.Saved, Map(result.Settings)));
        }
        catch (ValidationException)
        {
            return BadRequest();
        }
    }

    private static PrintBridgeReceiptSettingsResponse Map(PrintBridgeReceiptSettings s) =>
        new(s.Version, s.Fields, s.Language, s.HeaderText, s.FooterText, s.TextSize, s.TextWeight);
}
