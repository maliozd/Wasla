namespace Wasla.Infrastructure.Options;

/// <summary>
/// The release switch of the own order channel (WAS-410), for the whole installation. Until both values are set, no
/// restaurant can publish its page and no order is taken, whatever its right says.
/// </summary>
public sealed class OwnChannelOptions
{
    public const string SectionName = "Wasla:OwnChannel";

    public bool Enabled { get; set; }

    /// <summary>The approved privacy notice shown to customers before they order; an absolute http or https address.</summary>
    public string? CustomerPrivacyNoticeUrl { get; set; }

    public bool IsReleased =>
        Enabled
        && Uri.TryCreate(CustomerPrivacyNoticeUrl, UriKind.Absolute, out var notice)
        && (notice.Scheme == Uri.UriSchemeHttps || notice.Scheme == Uri.UriSchemeHttp);
}
