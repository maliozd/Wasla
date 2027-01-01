using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Email;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Email;
using Wasla.Infrastructure.Options;

namespace Wasla.UnitTests.Email;

/// <summary>
/// WAS-300: an email's language (the saved choice, else Turkish), the sender chosen from that language and the email's
/// purpose, and the emails themselves in each language: subject, body, button and, for Arabic, right-to-left HTML. The
/// SMTP tests send through <see cref="SmtpEmailSender"/> to <see cref="LoopbackSmtpServer"/>: they prove the From header,
/// envelope sender and login Wasla puts on the wire, not what Gmail delivers.
/// </summary>
public sealed class EmailLanguageTests
{
    private const string SharedLogin = "destek@example.test";
    private const string SharedPassword = "shared-app-password";
    private const string ResetUrl = "https://lezzet.app.wasla.local/auth/reset-password?token=test-token";

    // --- Language ---------------------------------------------------------------------------------------

    [Fact]
    public void Resolve_UsesTheSavedChoice_ElseTurkish()
    {
        Assert.Equal(EmailLanguage.Turkish, EmailLanguages.Resolve(null));
        Assert.Equal(EmailLanguage.Turkish, EmailLanguages.Resolve(EmailLanguage.Turkish));
        Assert.Equal(EmailLanguage.English, EmailLanguages.Resolve(EmailLanguage.English));
        Assert.Equal(EmailLanguage.Arabic, EmailLanguages.Resolve(EmailLanguage.Arabic));
        // A stored value this build does not know is treated as none.
        Assert.Equal(EmailLanguage.Turkish, EmailLanguages.Resolve((EmailLanguage)9));
    }

    [Theory]
    [InlineData("tr-TR", EmailLanguage.Turkish)]
    [InlineData("en-US", EmailLanguage.English)]
    [InlineData("ar-SA", EmailLanguage.Arabic)]
    [InlineData("EN", EmailLanguage.English)]
    [InlineData("ru-RU", null)]
    [InlineData("de-DE", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void FromCultureName_MapsTheUiCulturesThatHaveEmailTemplates(string? culture, EmailLanguage? expected) =>
        Assert.Equal(expected, EmailLanguages.FromCultureName(culture));

    [Theory]
    [InlineData("tr", EmailLanguage.Turkish)]
    [InlineData("en", EmailLanguage.English)]
    [InlineData("AR", EmailLanguage.Arabic)]
    public void TryParseCode_ReadsTheFormValues(string code, EmailLanguage expected)
    {
        Assert.True(EmailLanguages.TryParseCode(code, out var language));
        Assert.Equal(expected, language);
        Assert.Equal(code.ToLowerInvariant(), EmailLanguages.Code(language));
    }

    [Theory]
    [InlineData("ru")]
    [InlineData("tr-TR")]
    [InlineData("1")]
    [InlineData("Turkish")]
    [InlineData("")]
    [InlineData(null)]
    public void TryParseCode_RefusesAnythingElse(string? code) => Assert.False(EmailLanguages.TryParseCode(code, out _));

    // --- Sender selection -------------------------------------------------------------------------------

    [Theory]
    [InlineData(EmailPurpose.Support, EmailLanguage.Turkish, EmailSenderProfile.Support)]
    [InlineData(EmailPurpose.Information, EmailLanguage.Turkish, EmailSenderProfile.Info)]
    [InlineData(EmailPurpose.Support, EmailLanguage.English, EmailSenderProfile.International)]
    [InlineData(EmailPurpose.Information, EmailLanguage.English, EmailSenderProfile.International)]
    [InlineData(EmailPurpose.Support, EmailLanguage.Arabic, EmailSenderProfile.International)]
    [InlineData(EmailPurpose.Information, EmailLanguage.Arabic, EmailSenderProfile.International)]
    public void SenderSelection_FollowsLanguageAndPurpose(EmailPurpose purpose, EmailLanguage language, EmailSenderProfile expected) =>
        Assert.Equal(expected, EmailSenderSelection.ProfileFor(purpose, language));

    [Fact]
    public void SenderSelection_RefusesAnUnknownLanguageOrPurpose()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => EmailSenderSelection.ProfileFor(EmailPurpose.Support, (EmailLanguage)9));
        Assert.Throws<ArgumentOutOfRangeException>(() => EmailSenderSelection.ProfileFor((EmailPurpose)9, EmailLanguage.Turkish));
    }

    // --- The emails in each language ---------------------------------------------------------------------

    [Theory]
    [InlineData(EmailLanguage.Turkish, "Wasla şifre sıfırlama bağlantınız", "<html lang=\"tr\">", "Wasla Destek", EmailSenderProfile.Support)]
    [InlineData(EmailLanguage.English, "Your Wasla password reset link", "<html lang=\"en\">", "Wasla Support", EmailSenderProfile.International)]
    [InlineData(EmailLanguage.Arabic, "رابط إعادة تعيين كلمة المرور في Wasla", "<html lang=\"ar\" dir=\"rtl\">", "Wasla Support", EmailSenderProfile.International)]
    public void PasswordReset_IsWrittenInTheGivenLanguage_AndSignedByItsSender(
        EmailLanguage language, string subject, string htmlTag, string signature, EmailSenderProfile profile)
    {
        var email = ResetFactory(ProfileOptions()).BuildPasswordResetEmail("owner@example.test", "Ayşe Kaya", ResetUrl, language);

        Assert.Equal(subject, email.Subject);
        Assert.Contains(htmlTag, email.HtmlBody, StringComparison.Ordinal);
        Assert.Contains(ResetUrl, email.TextBody, StringComparison.Ordinal);
        Assert.Equal(profile, email.SenderProfile);
        Assert.True(email.IsSensitive);
        Assert.EndsWith(signature, email.TextBody.TrimEnd(), StringComparison.Ordinal);
        AssertWrittenIn(language, email);
    }

    [Theory]
    [InlineData(null, "Wasla işletme paneliniz hazır", "<html lang=\"tr\">", EmailSenderProfile.Info)]
    [InlineData(EmailLanguage.Turkish, "Wasla işletme paneliniz hazır", "<html lang=\"tr\">", EmailSenderProfile.Info)]
    [InlineData(EmailLanguage.English, "Your Wasla business panel is ready", "<html lang=\"en\">", EmailSenderProfile.International)]
    [InlineData(EmailLanguage.Arabic, "لوحة نشاطك التجاري في Wasla جاهزة", "<html lang=\"ar\" dir=\"rtl\">", EmailSenderProfile.International)]
    public void PanelReady_IsWrittenInTheRegistrationsLanguage_ElseTurkish(
        EmailLanguage? registrationLanguage, string subject, string htmlTag, EmailSenderProfile profile)
    {
        var email = PanelReadyFactory(ProfileOptions()).BuildPanelReadyEmail(Registration(registrationLanguage), "https://lezzet.app.wasla.local/auth/login");

        Assert.Equal(subject, email.Subject);
        Assert.Contains(htmlTag, email.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("https://lezzet.app.wasla.local/auth/login", email.TextBody, StringComparison.Ordinal);
        Assert.Equal(profile, email.SenderProfile);
        AssertWrittenIn(EmailLanguages.Resolve(registrationLanguage), email);
    }

    [Fact]
    public void ArabicHtml_IsRightToLeft_WithTheLinkLeftToRight()
    {
        var reset = ResetFactory(ProfileOptions()).BuildPasswordResetEmail("owner@example.test", "Ayşe Kaya", ResetUrl, EmailLanguage.Arabic);
        var panel = PanelReadyFactory(ProfileOptions()).BuildPanelReadyEmail(Registration(EmailLanguage.Arabic), "https://lezzet.app.wasla.local/auth/login");

        foreach (var html in new[] { reset.HtmlBody, panel.HtmlBody })
        {
            Assert.Contains("<html lang=\"ar\" dir=\"rtl\">", html, StringComparison.Ordinal);
            Assert.Contains("<body dir=\"rtl\"", html, StringComparison.Ordinal);
            Assert.Contains("direction:rtl", html, StringComparison.Ordinal);
            Assert.Contains("text-align:right", html, StringComparison.Ordinal);
            // The raw link is a URL: it stays left to right inside the right-to-left email.
            Assert.Contains("<p dir=\"ltr\"", html, StringComparison.Ordinal);
        }

        foreach (var language in new[] { EmailLanguage.Turkish, EmailLanguage.English })
        {
            var html = ResetFactory(ProfileOptions()).BuildPasswordResetEmail("owner@example.test", "Ayşe Kaya", ResetUrl, language).HtmlBody;
            Assert.DoesNotContain("dir=\"rtl\"", html, StringComparison.Ordinal);
        }
    }

    // --- What goes on the wire ------------------------------------------------------------------------

    [Fact]
    public async Task EachLanguage_GoesOutFromItsMappedAddress_WithTheSharedLogin()
    {
        await using var server = new LoopbackSmtpServer();
        var options = ProfileOptions(server.Port);
        var sender = new SmtpEmailSender(Options.Create(options), NullLogger<SmtpEmailSender>.Instance);
        var resets = ResetFactory(options);
        var panels = PanelReadyFactory(options);
        var ct = TestContext.Current.CancellationToken;

        await sender.SendAsync(resets.BuildPasswordResetEmail("owner@example.test", "Ayşe Kaya", ResetUrl, EmailLanguage.Turkish), ct);
        await sender.SendAsync(panels.BuildPanelReadyEmail(Registration(EmailLanguage.Turkish)), ct);
        await sender.SendAsync(resets.BuildPasswordResetEmail("owner@example.test", "Ayşe Kaya", ResetUrl, EmailLanguage.English), ct);
        await sender.SendAsync(panels.BuildPanelReadyEmail(Registration(EmailLanguage.English)), ct);
        await sender.SendAsync(resets.BuildPasswordResetEmail("owner@example.test", "Ayşe Kaya", ResetUrl, EmailLanguage.Arabic), ct);
        await sender.SendAsync(panels.BuildPanelReadyEmail(Registration(EmailLanguage.Arabic)), ct);

        Assert.Equal(
            [
                "Wasla Destek <destek@example.test>",
                "Wasla <info@example.test>",
                "Wasla Support <support@example.test>",
                "Wasla Support <support@example.test>",
                "Wasla Support <support@example.test>",
                "Wasla Support <support@example.test>"
            ],
            server.Received.Select(FromOf));
        Assert.All(server.Received, received =>
        {
            Assert.Equal(Assert.Single(received.Message.From.Mailboxes).Address, received.MailFrom);
            Assert.Equal(SharedLogin, received.Login);
            Assert.Equal(SharedPassword, received.Password);
            Assert.Equal(["owner@example.test"], received.Recipients);
            Assert.Empty(received.Message.ReplyTo);
        });

        // The Arabic HTML part arrives right to left.
        Assert.Contains("dir=\"rtl\"", server.Received[4].Message.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("dir=\"rtl\"", server.Received[5].Message.HtmlBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SingleSender_StillSendsEveryLanguage_AsItsOneAddress()
    {
        await using var server = new LoopbackSmtpServer();
        var options = new EmailOptions
        {
            Provider = "Smtp",
            FromEmail = "noreply@example.test",
            FromName = "Wasla",
            SmtpHost = "127.0.0.1",
            SmtpPort = server.Port,
            EnableSsl = false,
            SmtpUsername = "noreply@example.test",
            SmtpPassword = "single-sender-password"
        };
        var sender = new SmtpEmailSender(Options.Create(options), NullLogger<SmtpEmailSender>.Instance);
        var ct = TestContext.Current.CancellationToken;

        foreach (var language in EmailLanguages.All)
            await sender.SendAsync(ResetFactory(options).BuildPasswordResetEmail("owner@example.test", "Ayşe Kaya", ResetUrl, language), ct);

        Assert.Equal(3, server.Received.Count);
        Assert.All(server.Received, received => Assert.Equal("Wasla <noreply@example.test>", FromOf(received)));
        Assert.Equal(
            ["Wasla şifre sıfırlama bağlantınız", "Your Wasla password reset link", "رابط إعادة تعيين كلمة المرور في Wasla"],
            server.Received.Select(r => r.Message.Subject));
    }

    // --- Helpers ------------------------------------------------------------------------------------

    /// <summary>The three profiles of the owner's decision on one shared login (WAS-300).</summary>
    private static EmailOptions ProfileOptions(int port = 587) => new()
    {
        Provider = "Smtp",
        SmtpHost = "127.0.0.1",
        SmtpPort = port,
        EnableSsl = false,
        SmtpUsername = SharedLogin,
        SmtpPassword = SharedPassword,
        Senders = new EmailSendersOptions
        {
            Support = new EmailSenderOptions { FromEmail = "destek@example.test", FromName = "Wasla Destek" },
            Info = new EmailSenderOptions { FromEmail = "info@example.test", FromName = "Wasla" },
            International = new EmailSenderOptions { FromEmail = "support@example.test", FromName = "Wasla Support" }
        }
    };

    private static PasswordResetEmailFactory ResetFactory(EmailOptions options) => new(new EmailTemplateRenderer(), Options.Create(options));

    private static ProvisioningEmailFactory PanelReadyFactory(EmailOptions options) => new(new EmailTemplateRenderer(), Options.Create(options));

    private static PendingRegistration Registration(EmailLanguage? language) => new()
    {
        OwnerFullName = "Ayşe Kaya",
        OwnerEmail = "owner@example.test",
        BusinessName = "Deneme Burger",
        PrimaryDomain = "lezzet.app.wasla.local",
        EmailLanguage = language
    };

    private static string FromOf(ReceivedEmail received)
    {
        var from = Assert.Single(received.Message.From.Mailboxes);
        return $"{from.Name} <{from.Address}>";
    }

    /// <summary>The text and HTML bodies use the language's own words, and no other language's.</summary>
    private static void AssertWrittenIn(EmailLanguage language, EmailMessage email)
    {
        var markers = new Dictionary<EmailLanguage, string>
        {
            [EmailLanguage.Turkish] = "Merhaba",
            [EmailLanguage.English] = "Hello",
            [EmailLanguage.Arabic] = "مرحب"
        };

        foreach (var (candidate, word) in markers)
        {
            if (candidate == language)
            {
                Assert.Contains(word, email.TextBody, StringComparison.Ordinal);
                Assert.Contains(word, email.HtmlBody, StringComparison.Ordinal);
            }
            else
            {
                Assert.DoesNotContain(word, email.TextBody, StringComparison.Ordinal);
                Assert.DoesNotContain(word, email.HtmlBody, StringComparison.Ordinal);
            }
        }
    }
}
