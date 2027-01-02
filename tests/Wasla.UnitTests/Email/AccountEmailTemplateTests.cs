using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Email;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.ReportMail;
using Wasla.Web;
using Wasla.Web.Reports.Mail;
using static Wasla.UnitTests.ReportMail.ReportMailTestKit;

namespace Wasla.UnitTests.Email;

/// <summary>
/// The panel ready, web orders, password reset and report emails from their real templates, in each language: both bodies carry the
/// same facts, no token is left, values are encoded in the HTML, and the pictures come only from the application host. How
/// they look in a mail program is not tested here.
/// </summary>
public sealed partial class AccountEmailTemplateTests
{
    private const string LoginUrl = "https://deneme.app.wasla.test/auth/login";
    private const string ResetUrl = "https://deneme.app.wasla.test/auth/reset-password?token=fake-token";

    public static TheoryData<EmailLanguage> Languages => new(EmailLanguages.All);

    [Theory]
    [MemberData(nameof(Languages))]
    public void PanelReady_SaysWhoWhereAndHow_InBothBodies(EmailLanguage language)
    {
        var email = PanelReady(language);

        foreach (var body in Bodies(email))
        {
            Assert.Contains("Deneme Burger", body, StringComparison.Ordinal);
            Assert.Contains("owner@example.test", body, StringComparison.Ordinal);
            Assert.Contains(LoginUrl, body, StringComparison.Ordinal);
            // The steps have the names the Panel shows a new restaurant.
            Assert.Contains(PanelText(language, "Dashboard.Start.PlatformTitle"), body, StringComparison.Ordinal);
            Assert.Contains(PanelText(language, "Dashboard.Start.PrinterTitle"), body, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void PasswordReset_SaysHowLongTheLinkLives_InBothBodies(EmailLanguage language)
    {
        foreach (var body in Bodies(PasswordReset(language)))
        {
            Assert.Contains(ResetUrl, body, StringComparison.Ordinal);
            Assert.Contains($" {TenantPasswordResetService.TokenExpiryMinutes} ", body, StringComparison.Ordinal);
        }
    }

    /// <summary>WAS-410: the customers' address, where the restaurant goes on, and from when it is charged.</summary>
    [Theory]
    [MemberData(nameof(Languages))]
    public void OwnChannelPublished_SaysWhereAndWhatItCosts_InBothBodies(EmailLanguage language)
    {
        var email = OwnChannelPublished(language);
        Assert.NotEqual(OwnChannelPublished(language == EmailLanguage.Turkish ? EmailLanguage.English : EmailLanguage.Turkish).Subject, email.Subject);
        Assert.NotEqual(OwnChannelPublished(language, paysYearly: true).TextBody, email.TextBody);
        foreach (var body in Bodies(email))
        {
            Assert.Contains("Deneme Burger", body, StringComparison.Ordinal);
            Assert.Contains("https://deneme.app.wasla.test/order", body, StringComparison.Ordinal);
            Assert.Contains("https://deneme.app.wasla.test/own-channel", body, StringComparison.Ordinal);
            Assert.Contains($"{OwnChannelPrice.Monthly.Amount:0} ", body, StringComparison.Ordinal);
        }

        // With a short address the customers' link is that one; the panel stays where it is.
        foreach (var body in Bodies(OwnChannelPublished(language, orderPages: "wasla.test")))
        {
            Assert.Contains("https://deneme.wasla.test", body, StringComparison.Ordinal);
            Assert.Contains("https://deneme.app.wasla.test/own-channel", body, StringComparison.Ordinal);
            Assert.DoesNotContain("/order", body, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public async Task EveryEmail_IsFilled_Signed_AndAsksNoOtherHostForAPicture(EmailLanguage language)
    {
        foreach (var email in new[] { PanelReady(language), OwnChannelPublished(language), PasswordReset(language), await ReportAsync(language, orders: true), await ReportAsync(language, orders: false) })
        {
            Assert.DoesNotContain("{{", email.HtmlBody + email.TextBody, StringComparison.Ordinal);
            Assert.EndsWith(email.SenderProfile == EmailSenderProfile.Support ? "Wasla Destek" : language == EmailLanguage.Turkish ? "Wasla" : "Wasla Support",
                email.TextBody.TrimEnd(), StringComparison.Ordinal);
            Assert.Equal(language == EmailLanguage.Arabic, email.HtmlBody.Contains("<body dir=\"rtl\"", StringComparison.Ordinal));

            // Nothing about the reader is in a picture's address, and no address leaves the application host.
            var loaded = Loaded().Matches(email.HtmlBody).Select(m => m.Groups[1].Value).ToList();
            Assert.NotEmpty(loaded);
            Assert.All(loaded, url => Assert.Matches(@"^https://app\.wasla\.test/images/email/[a-z0-9-]+\.png$", url));
        }
    }

    [Fact]
    public void ValuesAreEncoded_InTheHtmlOnly()
    {
        var registration = Registration(EmailLanguage.Turkish);
        registration.BusinessName = "Deneme <b>Burger</b> & Izgara";

        var email = new ProvisioningEmailFactory(Renderer(), Senders()).BuildPanelReadyEmail(registration, LoginUrl);

        Assert.Contains("Deneme <b>Burger</b> & Izgara", email.TextBody, StringComparison.Ordinal);
        Assert.Contains("Deneme &lt;b&gt;Burger&lt;/b&gt; &amp; Izgara", email.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>Burger</b>", email.HtmlBody, StringComparison.Ordinal);
    }

    private static EmailMessage PanelReady(EmailLanguage language) =>
        new ProvisioningEmailFactory(Renderer(), Senders()).BuildPanelReadyEmail(Registration(language), LoginUrl);

    private static EmailMessage OwnChannelPublished(EmailLanguage language, bool paysYearly = false, string? orderPages = null) =>
        new OwnChannelEmailFactory(
                Renderer(), new StoreChangeRequestEmailFactory(Renderer(), Senders()), Senders(),
                Options.Create(new TenantOnboardingOptions { MarketingBaseDomain = "wasla.test", ApplicationBaseDomain = "app.wasla.test", OrderPageBaseDomain = orderPages }))
            .BuildPublished("owner@example.test", "Ayşe Yılmaz", language, "Deneme Burger", "deneme.app.wasla.test", paysYearly);

    private static EmailMessage PasswordReset(EmailLanguage language) =>
        new PasswordResetEmailFactory(Renderer(), Senders()).BuildPasswordResetEmail("owner@example.test", "Ayşe Yılmaz", ResetUrl, language);

    private static async Task<EmailMessage> ReportAsync(EmailLanguage language, bool orders)
    {
        var report = await new FixedReport { HasOrders = orders }.GetAsync(Guid.NewGuid(), WeekFilter(), TestContext.Current.CancellationToken);
        return new Wasla.Infrastructure.ReportMail.ReportMailEmailFactory(Renderer(), Senders()).Build(
            "owner@example.test", "Ayşe Yılmaz", Composer().Compose(report, "Deneme Burger", "deneme.app.wasla.test", language, ReportMailFormat.Xlsx), language);
    }

    private static PendingRegistration Registration(EmailLanguage language) => new()
    {
        OwnerFullName = "Ayşe Yılmaz",
        OwnerEmail = "owner@example.test",
        BusinessName = "Deneme Burger",
        PrimaryDomain = "deneme.app.wasla.test",
        EmailLanguage = language
    };

    private static EmailTemplateRenderer Renderer() =>
        new(Options.Create(new TenantOnboardingOptions { ApplicationBaseDomain = "app.wasla.test" }));

    /// <summary>The text body, and the HTML body as it reads, without its entities.</summary>
    private static string[] Bodies(EmailMessage email) => [email.TextBody, WebUtility.HtmlDecode(email.HtmlBody)];

    private static string PanelText(EmailLanguage language, string key)
    {
        var before = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language switch
        {
            EmailLanguage.English => "en-US",
            EmailLanguage.Arabic => "ar-SA",
            _ => "tr-TR"
        });
        try
        {
            var text = Localizer()[key];
            Assert.False(text.ResourceNotFound, key);
            return text.Value;
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    [GeneratedRegex(@"(?:src=""|background=""|url\(')([^""']+)")]
    private static partial Regex Loaded();
}
