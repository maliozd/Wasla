using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.PlatformConnections;

public sealed record UpdatePlatformConnectionCommand(
    FoodPlatform Platform,
    string StoreId,
    bool IsActive,
    int? SyncIntervalSeconds,
    string? SupplierId,
    string? ApiKey,
    string? ApiSecret);

