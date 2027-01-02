namespace Wasla.Application.Abstractions.OwnChannel;

/// <summary>
/// The products shown in the preview of the restaurant's order page before it has one (WAS-410): its Trendyol Go menu, else
/// what it sold most, else nothing of its own, and the page shows examples. Read only, for the restaurant itself: nothing is
/// stored and no photo of a platform is used. It never throws for a source that fails or is slow; the next one answers.
/// </summary>
public interface IOwnChannelPreviewReader
{
    Task<OwnChannelPreview> ReadAsync(Guid tenantId, CancellationToken ct);
}

public enum OwnChannelPreviewSource
{
    Example = 0,
    Menu = 1,
    Orders = 2
}

/// <param name="Sections">Empty for <see cref="OwnChannelPreviewSource.Example"/>.</param>
public sealed record OwnChannelPreview(OwnChannelPreviewSource Source, IReadOnlyList<OwnChannelPreviewSection> Sections);

/// <param name="Name">Null for the best sellers, which the page names itself.</param>
public sealed record OwnChannelPreviewSection(string? Name, IReadOnlyList<OwnChannelPreviewProduct> Products);

public sealed record OwnChannelPreviewProduct(string Name, string? Description, decimal Price);
