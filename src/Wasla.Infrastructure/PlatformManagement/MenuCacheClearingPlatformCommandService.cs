using Wasla.Application.Abstractions.PlatformManagement;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// The registered <see cref="IPlatformCommandService"/>: <see cref="PlatformCommandService"/>, followed on every path by
/// clearing the connection's cached menu read (WAS-274). A branch command clears it too, as every command on the
/// connection does, so the next menu read after any command asks the provider. It also clears after a refusal or a
/// failure: a command that ended without an answer may still have changed the provider.
/// </summary>
public sealed class MenuCacheClearingPlatformCommandService : IPlatformCommandService, IPlatformProductPriceCommandService
{
    private readonly PlatformCommandService _inner;
    private readonly PlatformMenuReadCache _cache;

    public MenuCacheClearingPlatformCommandService(PlatformCommandService inner, PlatformMenuReadCache cache)
    {
        _inner = inner;
        _cache = cache;
    }

    public async Task<PlatformCommandResult> SetBranchStatusAsync(PlatformBranchCommandRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            return await _inner.SetBranchStatusAsync(request, ct).ConfigureAwait(false);
        }
        finally
        {
            _cache.Invalidate(request.TenantId, request.ConnectionId);
        }
    }

    /// <summary>A price command (WAS-295) clears the entry too: the next menu read asks the provider for the price.</summary>
    public async Task<PlatformPriceCommandResult> SetProductPriceAsync(PlatformProductPriceCommandRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            return await _inner.SetProductPriceAsync(request, ct).ConfigureAwait(false);
        }
        finally
        {
            _cache.Invalidate(request.TenantId, request.ConnectionId);
        }
    }

    public async Task<PlatformCommandResult> SetProductSaleStatusAsync(PlatformProductCommandRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            return await _inner.SetProductSaleStatusAsync(request, ct).ConfigureAwait(false);
        }
        finally
        {
            _cache.Invalidate(request.TenantId, request.ConnectionId);
        }
    }
}
