using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.PlatformConnections;

/// <summary>A new connection is always active: no restaurant switch stops order intake (WAS-343).</summary>
public sealed record CreatePlatformConnectionCommand(
    FoodPlatform Platform,
    string StoreId,
    string ApiKey,
    string ApiSecret,
    string? SupplierId = null);

