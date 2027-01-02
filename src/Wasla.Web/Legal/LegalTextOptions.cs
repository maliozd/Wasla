namespace Wasla.Web.Legal;

/// <summary>
/// The facts the published legal texts need (WAS-314), bound from <c>Wasla:LegalTexts</c>. They come from configuration
/// only: the repository is public, so no name, address or phone number of the business is written in code, tests or
/// documents. What happens while one is missing is decided by <see cref="LegalTexts"/>.
/// </summary>
public sealed class LegalTextOptions
{
    public const string SectionName = "Wasla:LegalTexts";

    /// <summary>
    /// The full name or trade name of the service provider and data controller. The Turkish texts join the ending
    /// <c>’dir</c> to it; a name that takes another ending needs its sentences changed.
    /// </summary>
    public string? ControllerName { get; set; }

    /// <summary>The address, shown on the contact page only. Everybody can read it once it is published.</summary>
    public string? ControllerAddress { get; set; }

    /// <summary>The address for requests and notices.</summary>
    public string? ContactEmail { get; set; }

    /// <summary>The phone number, shown on the contact page only.</summary>
    public string? ContactPhone { get; set; }

    /// <summary>The company whose server holds the data. The Turkish texts join the endings <c>’in</c> and <c>’dir</c> to it.</summary>
    public string? HostingProvider { get; set; }

    /// <summary>
    /// Where a business cancels the renewal of a paid service: an e-mail address. A page in the panel, once there is one,
    /// needs its sentence in the delivery and refund terms changed.
    /// </summary>
    public string? CancellationEmail { get; set; }

    /// <summary>The day the texts are published, <c>yyyy-MM-dd</c>.</summary>
    public string? PublishedOn { get; set; }

    public LegalTextConfirmations Confirmed { get; set; } = new();
}

/// <summary>
/// What the texts promise and the code cannot see. Each value is set to <c>true</c> once it is done; until then a text
/// that says it is not published. Strings, so that a mistyped value counts as not confirmed and never stops the start.
/// </summary>
public sealed class LegalTextConfirmations
{
    /// <summary>The server stands in Türkiye. The annex promises that order data is not sent abroad.</summary>
    public string? ServerInTurkey { get; set; }

    /// <summary>Google's Turkish standard contract is accepted and the data protection authority was told.</summary>
    public string? GoogleTransferContract { get; set; }

    /// <summary>The journal and the Nginx logs of the server are kept for at most 90 days.</summary>
    public string? ServerLogs90Days { get; set; }

    /// <summary><c>OrderCustomerDataRemoval:Enabled</c> is on in Wasla.Worker and its first run is checked (WAS-369).</summary>
    public string? OrderCustomerData30Days { get; set; }

    /// <summary>No page loads a file from another company's server, which would see the visitor's IP address.</summary>
    public string? PageFilesFromOwnServer { get; set; }

    /// <summary>Contact form messages are deleted 90 days after the last message.</summary>
    public string? ContactMessages90Days { get; set; }

    /// <summary>A real order of every platform the about page names was seen in the panel.</summary>
    public string? RealPlatformOrders { get; set; }

    /// <summary>The payment works as the distance sales contract says (docs/operations/legal-texts.md lists its sentences).</summary>
    public string? PaymentFlow { get; set; }
}
