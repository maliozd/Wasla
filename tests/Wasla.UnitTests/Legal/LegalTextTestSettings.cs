namespace Wasla.UnitTests.Legal;

/// <summary>Made-up facts for the legal texts (WAS-314). The real ones come from a deployment's configuration only.</summary>
internal static class LegalTextTestSettings
{
    public const string Section = "Wasla:LegalTexts:";
    public const string ControllerName = "Deniz Örnek <Deneme İşletmesi>";
    public const string Address = "Deneme Mah. Örnek Sok. No: 1, Ankara";
    public const string Phone = "+90 500 000 00 00";
    public const string Email = "basvuru@wasla.test";
    public const string HostingProvider = "Deneme Hosting";
    public const string CancellationEmail = "iptal@wasla.test";

    /// <summary>What every published text needs.</summary>
    private static readonly Dictionary<string, string?> Facts = new()
    {
        [Section + "ControllerName"] = ControllerName,
        [Section + "ControllerAddress"] = Address,
        [Section + "ContactEmail"] = Email,
        [Section + "ContactPhone"] = Phone,
        [Section + "HostingProvider"] = HostingProvider,
        [Section + "PublishedOn"] = "2027-02-01",
        [Section + "Confirmed:ServerInTurkey"] = "true",
        [Section + "Confirmed:GoogleTransferContract"] = "true"
    };

    /// <summary>The terms, the users' notice and the cookie policy are published; the contact form's notice is not.</summary>
    public static readonly IReadOnlyDictionary<string, string?> UserTexts = new Dictionary<string, string?>(Facts)
    {
        [Section + "Confirmed:ServerLogs90Days"] = "true",
        [Section + "Confirmed:OrderCustomerData30Days"] = "true",
        [Section + "Confirmed:PageFilesFromOwnServer"] = "true"
    };

    /// <summary>The about page is published as well, where the full site is.</summary>
    public static readonly IReadOnlyDictionary<string, string?> About = new Dictionary<string, string?>(UserTexts)
    {
        [Section + "Confirmed:RealPlatformOrders"] = "true"
    };

    /// <summary>The delivery and refund terms and the distance sales contract are published as well, where the full site is.</summary>
    public static readonly IReadOnlyDictionary<string, string?> SalesTexts = new Dictionary<string, string?>(UserTexts)
    {
        [Section + "CancellationEmail"] = CancellationEmail,
        [Section + "Confirmed:PaymentFlow"] = "true"
    };

    /// <summary>The contact form's notice is published; the other texts are not.</summary>
    public static readonly IReadOnlyDictionary<string, string?> ContactNotice = new Dictionary<string, string?>(Facts)
    {
        [Section + "Confirmed:ContactMessages90Days"] = "true"
    };
}
