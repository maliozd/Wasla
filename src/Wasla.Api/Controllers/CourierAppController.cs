using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wasla.Api.Couriers;
using Wasla.Api.Security;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Contracts.Couriers;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Security.RateLimiting;

namespace Wasla.Api.Controllers;

/// <summary>
/// What the couriers' phone app calls (WAS-428); the contract is docs/orders/courier-app-api.md. Anonymous for the
/// restaurant's own sign-in: <see cref="CourierAppMiddleware"/> checks the host, the app's version and the phone's token
/// before an action runs. Not an <c>[ApiController]</c>, whose own answer to an unreadable body has no code.
/// </summary>
[AllowAnonymous]
[CourierAppEndpoint]
[Route(CourierAppMiddleware.Prefix + "/v1")]
[RequestSizeLimit(CourierAppMiddleware.MaxBodyBytes)]
public sealed class CourierAppController(
    ICourierPhoneAccess access,
    ICourierPhoneReader reader,
    ICourierStepService steps,
    TimeProvider time) : ControllerBase
{
    private ConnectedCourier Courier => CourierAppMiddleware.Courier(HttpContext);

    /// <summary>Whose the code is. It is not used, and the limit is the one of connecting, in one count with it.</summary>
    [HttpPost("connection/preview")]
    [CourierAppEndpoint(WithoutPhone = true)]
    [ApiCredentialAttemptLimit(AuthenticationRateLimitPolicies.CourierConnect)]
    public async Task<IActionResult> Preview([FromBody] CourierConnectRequest? request, CancellationToken ct)
    {
        if (!ModelState.IsValid || string.IsNullOrWhiteSpace(request?.Code))
            return Invalid();

        var look = await access.LookAsync(request.Code, AuthenticationRateLimiting.ClientNetwork(HttpContext), ct);
        if (look.Outcome != CourierConnectOutcome.Connected)
            return NoSuchCode(look.Outcome, look.RetryAfter);

        CredentialAttempts.Complete(HttpContext, CredentialAttemptResult.Succeeded);
        return Ok(new CourierConnectPreviewResponse(new CourierDto(look.CourierName!), new CourierPreviewRestaurantDto(look.RestaurantName!)));
    }

    [HttpPost("connection")]
    [CourierAppEndpoint(WithoutPhone = true)]
    [ApiCredentialAttemptLimit(AuthenticationRateLimitPolicies.CourierConnect)]
    public async Task<IActionResult> Connect([FromBody] CourierConnectRequest? request, CancellationToken ct)
    {
        if (!ModelState.IsValid || string.IsNullOrWhiteSpace(request?.Code))
            return Invalid();

        var connection = await access.ConnectAsync(request.Code, AuthenticationRateLimiting.ClientNetwork(HttpContext), ct);
        if (connection.Outcome != CourierConnectOutcome.Connected)
            return NoSuchCode(connection.Outcome, connection.RetryAfter);

        CredentialAttempts.Complete(HttpContext, CredentialAttemptResult.Succeeded);
        var courier = connection.Courier!;
        // The code is used up: whatever happens to the request now, the phone should get its token.
        return Ok(new CourierConnectResponse(
            connection.Token!, new CourierDto(courier.Name), ToDto(await reader.GetRestaurantAsync(courier, CancellationToken.None))));
    }

    /// <summary>The answer to a code that does not work, the same for looking and for connecting.</summary>
    private ObjectResult NoSuchCode(CourierConnectOutcome outcome, TimeSpan? retryAfter)
    {
        if (outcome != CourierConnectOutcome.TooManyTries)
            return Error(StatusCodes.Status409Conflict, CourierAppCodes.InvalidCode);

        CredentialAttempts.Complete(HttpContext, CredentialAttemptResult.NotChecked);
        AuthenticationRateLimiting.ApplyRejection(Response, retryAfter ?? CourierLimits.TriesWindow);
        return Error(StatusCodes.Status429TooManyRequests, CourierAppCodes.TooManyTypedCodes);
    }

    [HttpGet("connection")]
    public async Task<IActionResult> Connection(CancellationToken ct) =>
        Ok(new CourierConnectionResponse(new CourierDto(Courier.Name), ToDto(await reader.GetRestaurantAsync(Courier, ct))));

    /// <summary>"Sign out". The courier stays, and so does a code that waits for their next phone.</summary>
    [HttpDelete("connection")]
    public async Task<IActionResult> Disconnect()
    {
        await access.SignOutAsync(CourierAppMiddleware.Token(HttpContext), CancellationToken.None);
        return NoContent();
    }

    [HttpGet("packages")]
    public async Task<IActionResult> Packages(CancellationToken ct)
    {
        var round = await reader.GetRoundAsync(Courier, ct);
        return Ok(new CourierPackagesResponse(
            Now(),
            round.Trip is { } trip ? new CourierTripDto(trip.Id, CourierAppCodes.Utc(trip.StartedAtUtc), CourierAppCodes.Utc(trip.EndedAtUtc)) : null,
            round.Packages.Select(CourierAppCodes.ToDto).ToList()));
    }

    [HttpGet("packages/{id:guid}")]
    public async Task<IActionResult> Package(Guid id, CancellationToken ct) =>
        await reader.FindPackageAsync(Courier, id, ct) is { } package
            ? Ok(CourierAppCodes.ToDto(package))
            : Error(StatusCodes.Status404NotFound, CourierAppCodes.NotFound);

    [HttpPost("packages/{id:guid}/refuse")]
    public async Task<IActionResult> Refuse(Guid id, [FromBody] CourierRefuseRequest? request, CancellationToken ct) =>
        ModelState.IsValid && Step(request?.OperationId) is { } step && CourierAppCodes.TryRead(request!.Reason, out DeliveryRefusalReason reason)
            ? Answer(await steps.RefuseAsync(step, id, reason, ct))
            : Invalid();

    [HttpPost("trips")]
    public async Task<IActionResult> StartTrip([FromBody] CourierStartTripRequest? request, CancellationToken ct)
    {
        if (!ModelState.IsValid || Step(request?.OperationId) is not { } step || request!.PackageIds is not { Count: > 0 and <= CourierLimits.PackagesPerTrip } packages)
            return Invalid();

        var result = await steps.StartTripAsync(step, packages, ct);
        return result.Packages is { } departures
            ? Ok(new CourierTripResponse(Now(), departures.Select(d => new CourierDepartureDto(d.DeliveryId, CourierAppCodes.Of(d.Outcome))).ToList()))
            : Answer(result);
    }

    [HttpPost("packages/{id:guid}/delivered")]
    public async Task<IActionResult> Delivered(Guid id, [FromBody] CourierDeliveredRequest? request, CancellationToken ct)
    {
        if (!ModelState.IsValid || Step(request?.OperationId, request?.PressedSecondsAgo) is not { } step)
            return Invalid();

        DeliveryRecipient? recipient = null;
        if (request!.Recipient is not null)
        {
            if (!CourierAppCodes.TryRead(request.Recipient, out DeliveryRecipient given))
                return Invalid();
            recipient = given;
        }

        return Answer(await steps.DeliverAsync(step, id, recipient, ct));
    }

    [HttpPost("packages/{id:guid}/undelivered")]
    public async Task<IActionResult> Undelivered(Guid id, [FromBody] CourierUndeliveredRequest? request, CancellationToken ct) =>
        ModelState.IsValid && Step(request?.OperationId, request?.PressedSecondsAgo) is { } step && CourierAppCodes.TryRead(request!.Reason, out UndeliveredReason reason)
            ? Answer(await steps.ReportUndeliveredAsync(step, id, reason, ct))
            : Invalid();

    [HttpPost("packages/{id:guid}/undo")]
    public async Task<IActionResult> Undo(Guid id, [FromBody] CourierUndoRequest? request, CancellationToken ct) =>
        ModelState.IsValid && Step(request?.OperationId) is { } step && request!.UndoOperationId is { } undone && undone != Guid.Empty && undone != step.OperationId
            ? Answer(await steps.UndoAsync(step, id, undone, ct))
            : Invalid();

    private CourierStep? Step(Guid? operationId, JsonElement? pressedSecondsAgo = null) =>
        operationId is { } id && id != Guid.Empty ? new CourierStep(Courier.TenantId, Courier.CourierId, id, CourierAppCodes.ReadAgo(pressedSecondsAgo)) : null;

    private IActionResult Answer(CourierStepResult result)
    {
        if (result.Outcome == CourierStepOutcome.Accepted)
            return Ok(new CourierStepResponse(Now(), CourierAppCodes.Utc(result.UndoUntilUtc)));

        var (status, code) = CourierAppCodes.Of(result.Outcome);
        if (status == StatusCodes.Status503ServiceUnavailable)
            Response.Headers.RetryAfter = "2";
        return Error(status, code);
    }

    private ObjectResult Invalid() => Error(StatusCodes.Status400BadRequest, CourierAppCodes.InvalidRequest);

    private ObjectResult Error(int status, string code) => StatusCode(status, new { error = code });

    private static CourierRestaurantDto ToDto(CourierRestaurant restaurant) => new(restaurant.Name, restaurant.Phone, restaurant.Address);

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}
