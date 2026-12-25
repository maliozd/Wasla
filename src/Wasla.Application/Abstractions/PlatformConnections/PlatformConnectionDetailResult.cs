using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.PlatformConnections;

public sealed record PlatformConnectionDetailResult(
    Guid Id,
    FoodPlatform Platform,
    string StoreId,
    bool IsActive,
    int SyncIntervalSeconds,
    string? SupplierId,
    // Whether each credential is stored. The credentials themselves are never returned.
    bool HasApiKey,
    bool HasApiSecret,
    // WAS-347: after the first successful order check the restaurant can no longer change the store itself.
    bool StoreLocked = false);

