using Microsoft.EntityFrameworkCore;
using Wasla.Application.PlatformConnections.Yemeksepeti;
using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// Picks a Remote ID for a new Yemeksepeti setup (WAS-328): a new connection, or a store change the Wasla team applies
/// (WAS-347). A Remote ID is never given twice, retired setups included.
/// </summary>
internal static class YemeksepetiRemoteIdAllocator
{
    /// <summary>The first Remote ID candidate for the slug that no setup, retired ones included, holds.</summary>
    internal static async Task<string> FreeAsync(CentralDbContext central, string slug, CancellationToken ct)
    {
        for (var attempt = 0; attempt < YemeksepetiRemoteIds.MaxCandidates; attempt++)
        {
            var candidate = YemeksepetiRemoteIds.Candidate(slug, attempt);
            if (!await central.YemeksepetiRestaurantLinks.AnyAsync(l => l.RemoteId == candidate, ct))
                return candidate;
        }

        throw new InvalidOperationException($"No free Yemeksepeti Remote ID after {YemeksepetiRemoteIds.MaxCandidates} candidates.");
    }
}
