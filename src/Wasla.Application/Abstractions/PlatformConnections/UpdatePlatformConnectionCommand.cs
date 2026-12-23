using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.PlatformConnections;

/// <summary>An edit never changes whether the connection is active (WAS-343).</summary>
public sealed record UpdatePlatformConnectionCommand(
    FoodPlatform Platform,
    string StoreId,
    int? SyncIntervalSeconds,
    string? SupplierId,
    string? ApiKey,
    string? ApiSecret);

