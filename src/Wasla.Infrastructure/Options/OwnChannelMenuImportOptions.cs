namespace Wasla.Infrastructure.Options;

/// <summary>How restaurants may fill the menu of their own order page, for the whole installation (WAS-425).</summary>
public sealed class OwnChannelMenuImportOptions
{
    public const string SectionName = "Wasla:OwnChannel:MenuImport";

    /// <summary>
    /// Whether a restaurant may copy its Trendyol Go menu. Off by default: whether Trendyol Go allows its menu data on another
    /// sales page is not answered yet, and only the product owner turns it on.
    /// </summary>
    public bool TrendyolGoCopyEnabled { get; set; }
}
