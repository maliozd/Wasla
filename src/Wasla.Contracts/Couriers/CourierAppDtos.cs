using System.Text.Json;

namespace Wasla.Contracts.Couriers;

// The courier app's API (WAS-428), docs/orders/courier-app-api.md. Every state, reason and result is a code: the app holds
// its own texts. Every time is UTC.

public sealed record CourierConnectRequest(string? Code);

/// <summary>All a code shows before the phone is connected.</summary>
public sealed record CourierConnectPreviewResponse(CourierDto Courier, CourierPreviewRestaurantDto Restaurant);

public sealed record CourierPreviewRestaurantDto(string Name);

/// <param name="Token">The phone's secret, sent once.</param>
public sealed record CourierConnectResponse(string Token, CourierDto Courier, CourierRestaurantDto Restaurant)
{
    /// <summary>Without the token, so that it cannot reach a log through a formatted value.</summary>
    public override string ToString() => nameof(CourierConnectResponse);
}

public sealed record CourierConnectionResponse(CourierDto Courier, CourierRestaurantDto Restaurant);

public sealed record CourierDto(string Name);

public sealed record CourierRestaurantDto(string Name, string? Phone, string? Address);

/// <param name="ServerTime">So the app can count down to an <c>undoUntil</c> although its own clock is wrong.</param>
public sealed record CourierPackagesResponse(DateTime ServerTime, CourierTripDto? Trip, IReadOnlyList<CourierPackageDto> Packages);

public sealed record CourierTripDto(Guid Id, DateTime StartedAt, DateTime? EndedAt);

public sealed record CourierPackageDto(
    Guid Id,
    string State,
    string Number,
    IReadOnlyList<string> PlatformCodes,
    string Platform,
    int ItemCount,
    DateTime OrderedAt,
    DateTime? ExpectedAt,
    DateTime AssignedAt,
    DateTime? LeftAt,
    bool DepartureRefused,
    CourierPaymentDto Payment,
    CourierReportDto? Report,
    CourierPackageEndDto? End,
    CourierCustomerDto? Customer);

public sealed record CourierPaymentDto(bool ToCollect, string Method, decimal? Amount, string? MealCard, string? MealCardForm, CourierCashDto? Cash);

public sealed record CourierCashDto(decimal Given, decimal Change);

public sealed record CourierReportDto(Guid OperationId, string Kind, string? Recipient, string? Reason, DateTime ReportedAt, DateTime UndoUntil);

public sealed record CourierPackageEndDto(DateTime At, string By, string? Recipient, string? Reason);

public sealed record CourierCustomerDto(string Name, string? Phone, string? CallCode, string? Note, CourierAddressDto Address);

public sealed record CourierAddressDto(
    string Text,
    string? Street,
    string? HouseNumber,
    string? Building,
    string? Entrance,
    string? Floor,
    string? Flat,
    string? Area,
    string? MainArea,
    string? City,
    string? Postcode,
    string? Directions,
    string? DoorCode,
    CourierLocationDto? Location);

public sealed record CourierLocationDto(decimal Latitude, decimal Longitude);

public sealed record CourierRefuseRequest(Guid? OperationId, string? Reason);

public sealed record CourierStartTripRequest(Guid? OperationId, IReadOnlyList<Guid>? PackageIds);

/// <param name="Recipient">May be missing: the courier did not say who took the package.</param>
/// <param name="PressedSecondsAgo">
/// How many seconds ago the courier pressed, by the phone's running counter. Any JSON value is read: one that is no such
/// number counts as missing, because the report itself must not fail for it.
/// </param>
public sealed record CourierDeliveredRequest(Guid? OperationId, string? Recipient, JsonElement? PressedSecondsAgo);

/// <inheritdoc cref="CourierDeliveredRequest"/>
public sealed record CourierUndeliveredRequest(Guid? OperationId, string? Reason, JsonElement? PressedSecondsAgo);

public sealed record CourierUndoRequest(Guid? OperationId, Guid? UndoOperationId);

/// <param name="UndoUntil">Set for a report at the door.</param>
public sealed record CourierStepResponse(DateTime ServerTime, DateTime? UndoUntil);

public sealed record CourierTripResponse(DateTime ServerTime, IReadOnlyList<CourierDepartureDto> Packages);

public sealed record CourierDepartureDto(Guid Id, string Result);
