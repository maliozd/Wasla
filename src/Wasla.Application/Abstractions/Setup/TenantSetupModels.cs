using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Setup;

/// <summary>
/// Inputs already stored by Wasla. Callers must not contact providers or devices to fill this.
/// </summary>
public sealed record TenantSetupFacts(
    PlatformConnectionFacts Platforms,
    PrintingSetupFacts Printing,
    bool SetupGuidanceCompleted = false);

public sealed record PlatformConnectionFacts(
    bool Available,
    IReadOnlyList<PlatformConnectionFact> Connections);

public sealed record PlatformConnectionFact(
    FoodPlatform Platform,
    bool IsActive,
    string? StoreId,
    bool HasApiKey,
    bool HasApiSecret);

public sealed record PrintingSetupFacts(
    bool Available,
    IReadOnlyList<PrintingDeviceFact> Devices);

public sealed record PrintingDeviceFact(
    bool IsActive,
    DateTime? LastSeenAtUtc);

/// <param name="IsAvailable">False when the facts could not be read; the step is then neither done nor missing.</param>
public sealed record TenantSetupStep(bool IsComplete, bool IsAvailable)
{
    public bool IsMissing => IsAvailable && !IsComplete;
}

/// <summary>The two steps a new business has: connect an order platform, then the receipt printer.</summary>
/// <param name="Platform">Done with an active platform connection.</param>
/// <param name="Printer">Done once Print Bridge has reached Wasla. A computer that is off later does not undo it.</param>
/// <param name="PrinterConnectedNow">Print Bridge is connected at this moment; only the guided setup asks for it.</param>
/// <param name="IsFinished">The business finished or closed the start card, and it never comes back.</param>
public sealed record TenantSetupStatus(
    TenantSetupStep Platform,
    TenantSetupStep Printer,
    bool PrinterConnectedNow,
    bool IsFinished)
{
    public bool IsReady => Platform is { IsAvailable: true, IsComplete: true } && Printer is { IsAvailable: true, IsComplete: true };
}
