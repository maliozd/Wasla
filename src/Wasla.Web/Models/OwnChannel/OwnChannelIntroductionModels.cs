using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.OwnChannel;

namespace Wasla.Web.Models.OwnChannel;

/// <param name="PageAddress">The order page's address as a customer would read it, without the scheme.</param>
/// <param name="RequestedAtUtc">When the open request was sent; null while there is none.</param>
public sealed record OwnChannelIntroductionViewModel(string PageAddress, DateTime? RequestedAtUtc, bool HasLogo);

public sealed record OwnChannelPreviewPageModel(StorefrontHeaderModel Header, OwnChannelPreview Preview)
{
    /// <summary>What the frames show: the restaurant's own sections, or the examples while it has none.</summary>
    public IReadOnlyList<OwnChannelPreviewSection> Sections(IStringLocalizer localizer)
    {
        string Text(string key) => localizer["OwnChannel.Intro." + key].Value;
        if (Preview.Source != OwnChannelPreviewSource.Example)
            return Preview.Sections.Select(s => s with { Name = s.Name ?? Text("BestSellers") }).ToList();

        OwnChannelPreviewProduct Product(string key, decimal price, bool described = true) =>
            new(Text($"Example.{key}"), described ? Text($"Example.{key}.Text") : null, price);
        return
        [
            new(Text("Example.Wraps"), [Product("AdanaWrap", 290m), Product("UrfaWrap", 290m), Product("ChickenWrap", 250m)]),
            new(Text("Example.Grill"), [Product("AdanaPlate", 420m), Product("MixedGrill", 620m)]),
            new(Text("Example.Sweets"), [Product("Kunefe", 240m), Product("Ayran", 45m, described: false)])
        ];
    }
}
