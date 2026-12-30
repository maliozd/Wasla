using Wasla.Application.Abstractions.Setup;
using Wasla.Domain.Enums;

namespace Wasla.Application.Setup;

/// <summary>What a new business still has to do, from stored facts only.</summary>
public static class TenantSetupReadiness
{
    public static TenantSetupStatus Evaluate(TenantSetupFacts facts) =>
        new(
            new TenantSetupStep(facts.Platforms.Available && facts.Platforms.Connections.Any(IsUsablePlatform), facts.Platforms.Available),
            new TenantSetupStep(facts.Printing.Available && facts.Printing.Devices.Any(HasEverConnected), facts.Printing.Available),
            facts.SetupGuidanceCompleted);

    /// <summary>
    /// An active connection with what its platform needs. Yemeksepeti holds no credentials: the restaurant gives its link
    /// or code, and Wasla's own plugin credentials are server secrets (WAS-328).
    /// </summary>
    public static bool IsUsablePlatform(PlatformConnectionFact connection) =>
        connection.IsActive
        && !string.IsNullOrWhiteSpace(connection.StoreId)
        && (connection.Platform == FoodPlatform.Yemeksepeti || (connection.HasApiKey && connection.HasApiSecret));

    /// <summary>Print Bridge reached Wasla with this device's token at least once.</summary>
    public static bool HasEverConnected(PrintingDeviceFact device) => device.LastSeenAtUtc is not null;
}
