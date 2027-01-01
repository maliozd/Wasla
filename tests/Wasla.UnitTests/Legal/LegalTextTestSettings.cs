namespace Wasla.UnitTests.Legal;

/// <summary>Made-up facts for the legal texts (WAS-314). The real ones come from a deployment's configuration only.</summary>
internal static class LegalTextTestSettings
{
    public const string Section = "Wasla:LegalTexts:";
    public const string ControllerName = "Deniz Örnek <Deneme İşletmesi>";
    public const string HostingProvider = "Örnek Sunucu Firması";

    /// <summary>What every published text needs.</summary>
    private static readonly Dictionary<string, string?> Facts = new()
    {
        [Section + "ControllerName"] = ControllerName,
        [Section + "ControllerAddress"] = "Deneme Mah. Örnek Sok. No: 1, Ankara",
        [Section + "ContactEmail"] = "basvuru@wasla.test",
        [Section + "ContactPhone"] = "+90 500 000 00 00",
        [Section + "HostingProvider"] = HostingProvider,
        [Section + "PublishedOn"] = "2027-02-01",
        [Section + "Confirmed:ServerInTurkey"] = "true",
        [Section + "Confirmed:GoogleTransferContract"] = "true"
    };

    /// <summary>The terms and the users' notice are published; the contact form's notice is not.</summary>
    public static readonly IReadOnlyDictionary<string, string?> UserTexts = new Dictionary<string, string?>(Facts)
    {
        [Section + "Confirmed:ServerLogs90Days"] = "true",
        [Section + "Confirmed:OrderCustomerData30Days"] = "true",
        [Section + "Confirmed:PageFilesFromOwnServer"] = "true"
    };

    /// <summary>The contact form's notice is published; the terms and the users' notice are not.</summary>
    public static readonly IReadOnlyDictionary<string, string?> ContactNotice = new Dictionary<string, string?>(Facts)
    {
        [Section + "Confirmed:ContactMessages90Days"] = "true"
    };
}
