using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MimeKit;
using Wasla.Application.Abstractions.Email;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Email;
using Wasla.Infrastructure.Options;

namespace Wasla.UnitTests.Email;

/// <summary>
/// Sender profiles: the code that builds each kind of email picks its sender, and <see cref="SmtpEmailSender"/> sends it
/// with that profile's From address and SMTP login. The SMTP tests talk to <see cref="LoopbackSmtpServer"/> in this
/// process: they prove what Wasla puts on the wire, not what Gmail delivers or whether it rewrites a From address.
/// </summary>
public sealed class EmailSenderProfileTests
{
    private const string SharedLogin = "destek@example.test";
    private const string SharedPassword = "shared-app-password";
    private const string InfoLogin = "info@example.test";
    private const string InfoPassword = "info-app-password";
    private const string InternationalLogin = "support@example.test";
    private const string InternationalPassword = "support-app-password";
    private const string TeamRecipient = "team@example.test";
    private static readonly DateTime Now = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

    // --- Which kind of email goes out as which profile ----------------------------------------------

    [Fact]
    public void PasswordReset_GoesOutAsSupport_SignedWithItsName()
    {
        var factory = new PasswordResetEmailFactory(new EmailTemplateRenderer(), Options.Create(SharedLoginOptions()));

        var email = factory.BuildPasswordResetEmail(
            "owner@example.test",
            "Ayşe Kaya",
            "https://lezzet.app.wasla.local/auth/reset-password?token=test-token",
            EmailLanguage.Turkish);

        Assert.Equal(EmailSenderProfile.Support, email.SenderProfile);
        Assert.EndsWith("Wasla Destek", email.TextBody.TrimEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public void PanelReadyWelcome_GoesOutAsInfo_SignedWithItsName()
    {
        var factory = new ProvisioningEmailFactory(new EmailTemplateRenderer(), Options.Create(SharedLoginOptions()));

        var email = factory.BuildPanelReadyEmail(new PendingRegistration
        {
            OwnerFullName = "Ayşe Kaya",
            OwnerEmail = "owner@example.test",
            BusinessName = "Deneme Burger",
            PrimaryDomain = "lezzet.app.wasla.local"
        });

        Assert.Equal(EmailSenderProfile.Info, email.SenderProfile);
        Assert.EndsWith("Wasla", email.TextBody.TrimEnd(), StringComparison.Ordinal);
        Assert.DoesNotContain("Wasla Destek", email.TextBody, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContactNotification_GoesOutAsSupport_ToTheConfiguredRecipient(bool senderProfiles)
    {
        var factory = ContactFactory(senderProfiles ? SharedLoginOptions() : SingleSenderOptions());

        var email = factory.BuildNotification(ContactMessageFromVisitor());

        Assert.Equal(EmailSenderProfile.Support, email.SenderProfile);
        Assert.Equal(TeamRecipient, email.ToEmail);
    }

    [Fact]
    public void PilotApplicationNotification_GoesOutAsSupport_ToThePilotRecipient()
    {
        var factory = ContactFactory(SharedLoginOptions(), pilotRecipient: "pilot@example.test");
        var application = ContactMessage.CreatePilotApplication(
            Guid.NewGuid(), "Lezzet Ocakbaşı", "Ayşe Kaya", "ayse@lezzet.test", "5324182790", "34", null, "tr-TR", Now);

        var email = factory.BuildNotification(application);

        Assert.Equal(EmailSenderProfile.Support, email.SenderProfile);
        Assert.Equal("pilot@example.test", email.ToEmail);
    }

    // --- What goes on the wire ------------------------------------------------------------------------

    [Fact]
    public async Task SharedLogin_EachProfileSendsFromItsOwnAddress()
    {
        await using var server = new LoopbackSmtpServer();
        var sender = Sender(SharedLoginOptions(server.Port));

        await sender.SendAsync(Message(EmailSenderProfile.Support), TestContext.Current.CancellationToken);
        await sender.SendAsync(Message(EmailSenderProfile.Info), TestContext.Current.CancellationToken);
        await sender.SendAsync(Message(EmailSenderProfile.International), TestContext.Current.CancellationToken);

        Assert.Collection(
            server.Received,
            support =>
            {
                AssertFrom(support, "Wasla Destek", "destek@example.test");
                AssertLogin(support, SharedLogin, SharedPassword);
            },
            info =>
            {
                AssertFrom(info, "Wasla", "info@example.test");
                AssertLogin(info, SharedLogin, SharedPassword);
            },
            international =>
            {
                AssertFrom(international, "Wasla Support", "support@example.test");
                AssertLogin(international, SharedLogin, SharedPassword);
            });
    }

    /// <summary>
    /// WAS-215: a server that takes the message and goes away may have delivered it; one that refuses it, or was never
    /// reached, has not.
    /// </summary>
    [Fact]
    public async Task AFailure_SaysWhetherTheEmailMayHaveBeenSent()
    {
        var ct = TestContext.Current.CancellationToken;
        async Task<Exception> FailAsync(int port) =>
            (await Record.ExceptionAsync(() => Sender(SharedLoginOptions(port)).SendAsync(Message(EmailSenderProfile.Info), ct)))!;

        await using var server = new LoopbackSmtpServer { MessageAnswer = null };
        Assert.True(EmailDelivery.MayHaveBeenSent(await FailAsync(server.Port)));
        server.MessageAnswer = "554 5.7.1 Refused";
        Assert.False(EmailDelivery.MayHaveBeenSent(await FailAsync(server.Port)));

        var closed = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        closed.Start();
        var port = ((System.Net.IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        Assert.False(EmailDelivery.MayHaveBeenSent(await FailAsync(port)));
    }

    [Fact]
    public async Task Attachments_ArriveWithTheirNameTypeAndContent()
    {
        await using var server = new LoopbackSmtpServer();
        var content = Enumerable.Range(0, 3000).Select(i => (byte)i).ToArray();
        var email = new EmailMessage
        {
            ToEmail = "owner@example.test", Subject = "x", HtmlBody = "<p>x</p>", TextBody = "x", SenderProfile = EmailSenderProfile.Info,
            Attachments = [new EmailAttachment("report.pdf", "application/pdf", content)]
        };

        await Sender(SharedLoginOptions(server.Port)).SendAsync(email, TestContext.Current.CancellationToken);

        var part = Assert.IsType<MimeKit.MimePart>(Assert.Single(Assert.Single(server.Received).Message.Attachments));
        using var stored = new MemoryStream();
        part.Content.DecodeTo(stored, TestContext.Current.CancellationToken);
        Assert.Equal(("report.pdf", "application/pdf"), (part.FileName, part.ContentType.MimeType));
        Assert.Equal(content, stored.ToArray());
    }

    [Fact]
    public async Task OwnLoginForInfo_InfoSignsInAsItself_SupportWithTheSharedLogin()
    {
        await using var server = new LoopbackSmtpServer();
        var options = SharedLoginOptions(server.Port);
        options.Senders.Info.SmtpUsername = InfoLogin;
        options.Senders.Info.SmtpPassword = InfoPassword;
        var sender = Sender(options);

        await sender.SendAsync(Message(EmailSenderProfile.Support), TestContext.Current.CancellationToken);
        await sender.SendAsync(Message(EmailSenderProfile.Info), TestContext.Current.CancellationToken);

        Assert.Collection(
            server.Received,
            support =>
            {
                AssertFrom(support, "Wasla Destek", "destek@example.test");
                AssertLogin(support, SharedLogin, SharedPassword);
            },
            info =>
            {
                AssertFrom(info, "Wasla", "info@example.test");
                AssertLogin(info, InfoLogin, InfoPassword);
            });
    }

    [Fact]
    public async Task OwnLoginsWithoutASharedOne_EachProfileSignsInAsItself()
    {
        await using var server = new LoopbackSmtpServer();
        var options = SharedLoginOptions(server.Port);
        options.SmtpUsername = string.Empty;
        options.SmtpPassword = string.Empty;
        options.Senders.Support.SmtpUsername = SharedLogin;
        options.Senders.Support.SmtpPassword = SharedPassword;
        options.Senders.Info.SmtpUsername = InfoLogin;
        options.Senders.Info.SmtpPassword = InfoPassword;
        options.Senders.International.SmtpUsername = InternationalLogin;
        options.Senders.International.SmtpPassword = InternationalPassword;
        Assert.Empty(EmailOptionsValidator.SmtpFailures(options));
        var sender = Sender(options);

        await sender.SendAsync(Message(EmailSenderProfile.Support), TestContext.Current.CancellationToken);
        await sender.SendAsync(Message(EmailSenderProfile.Info), TestContext.Current.CancellationToken);
        await sender.SendAsync(Message(EmailSenderProfile.International), TestContext.Current.CancellationToken);

        Assert.Collection(
            server.Received,
            support => AssertLogin(support, SharedLogin, SharedPassword),
            info => AssertLogin(info, InfoLogin, InfoPassword),
            international => AssertLogin(international, InternationalLogin, InternationalPassword));
    }

    [Fact]
    public async Task SingleSenderWithoutProfiles_EveryKindGoesOutAsBefore()
    {
        await using var server = new LoopbackSmtpServer();
        var sender = Sender(SingleSenderOptions(server.Port));

        await sender.SendAsync(Message(EmailSenderProfile.Support), TestContext.Current.CancellationToken);
        await sender.SendAsync(Message(EmailSenderProfile.Info), TestContext.Current.CancellationToken);

        Assert.Equal(2, server.Received.Count);
        Assert.All(server.Received, received =>
        {
            AssertFrom(received, "Wasla", "noreply@example.test");
            AssertLogin(received, "noreply@example.test", "single-sender-password");
        });
    }

    [Fact]
    public async Task ContactNotificationOverSmtp_KeepsItsRecipient_AndSetsNoReplyTo()
    {
        await using var server = new LoopbackSmtpServer();
        var options = SharedLoginOptions(server.Port);
        var email = ContactFactory(options).BuildNotification(ContactMessageFromVisitor());

        await Sender(options).SendAsync(email, TestContext.Current.CancellationToken);

        var received = Assert.Single(server.Received);
        AssertFrom(received, "Wasla Destek", "destek@example.test");
        Assert.Equal([TeamRecipient], received.Recipients);
        Assert.Equal(TeamRecipient, Assert.Single(received.Message.To.Mailboxes).Address);
        Assert.Empty(received.Message.ReplyTo);
        Assert.Empty(received.Message.Cc);
        Assert.Empty(received.Message.Bcc);
        Assert.DoesNotContain("ayse@lezzet.test", received.Message.Headers.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SentLog_NamesTheProfile_NeverAnAddressOrPassword()
    {
        await using var server = new LoopbackSmtpServer();
        var options = SharedLoginOptions(server.Port);
        options.Senders.Info.SmtpUsername = InfoLogin;
        options.Senders.Info.SmtpPassword = InfoPassword;
        var logger = new CapturingLogger<SmtpEmailSender>();

        await new SmtpEmailSender(Options.Create(options), logger)
            .SendAsync(Message(EmailSenderProfile.Info), TestContext.Current.CancellationToken);

        var line = Assert.Single(logger.Messages);
        Assert.Contains("SenderProfile=Info", line, StringComparison.Ordinal);
        Assert.Contains("OwnSmtpLogin=True", line, StringComparison.Ordinal);
        Assert.Contains("SenderMatchesAuthenticatedAccount=True", line, StringComparison.Ordinal);
        Assert.DoesNotContain("info@", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("destek@", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("owner@", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(InfoPassword, line, StringComparison.Ordinal);
        Assert.DoesNotContain(SharedPassword, line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IncompleteProfiles_AreRefusedBeforeConnecting_NamingTheKey()
    {
        await using var server = new LoopbackSmtpServer();
        var options = SharedLoginOptions(server.Port);
        options.Senders.Info.FromEmail = string.Empty;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Sender(options).SendAsync(Message(EmailSenderProfile.Support), TestContext.Current.CancellationToken));

        Assert.Contains("Email:Senders:Info:FromEmail", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(SharedPassword, error.Message, StringComparison.Ordinal);
        Assert.Equal(SmtpFailureCategory.ConfigurationInvalid, SmtpFailureClassifier.Classify(error));
        Assert.Empty(server.Received);
    }

    [Fact]
    public async Task AMessageWithoutAKnownProfile_IsRefused()
    {
        await using var server = new LoopbackSmtpServer();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            Sender(SharedLoginOptions(server.Port)).SendAsync(Message(default), TestContext.Current.CancellationToken));

        Assert.Empty(server.Received);
    }

    [Fact]
    public async Task LogProvider_LogsTheProfile()
    {
        var logger = new CapturingLogger<LogEmailSender>();

        await new LogEmailSender(logger).SendAsync(Message(EmailSenderProfile.Support), TestContext.Current.CancellationToken);

        Assert.Contains("SenderProfile=Support", Assert.Single(logger.Messages), StringComparison.Ordinal);
    }

    [Fact]
    public void SenderIdentity_ToString_LeavesTheAddressesAndPasswordOut()
    {
        var options = SharedLoginOptions();
        options.Senders.Info.SmtpUsername = InfoLogin;
        options.Senders.Info.SmtpPassword = InfoPassword;

        var text = EmailSenders.Resolve(options, EmailSenderProfile.Info).ToString();

        Assert.Equal("Info (own SMTP login)", text);
        Assert.DoesNotContain(InfoLogin, text, StringComparison.Ordinal);
        Assert.DoesNotContain(InfoPassword, text, StringComparison.Ordinal);
    }

    [Fact]
    public void SenderMatchDiagnostic_IsPerProfile()
    {
        var options = SharedLoginOptions();

        // With the shared Support login, Info's From is another address: Gmail sends it only if that login may send as it.
        Assert.True(EmailOptionsDiagnostics.SenderMatchesAuthenticatedAccount(options, EmailSenderProfile.Support));
        Assert.False(EmailOptionsDiagnostics.SenderMatchesAuthenticatedAccount(options, EmailSenderProfile.Info));

        options.Senders.Info.SmtpUsername = InfoLogin;
        options.Senders.Info.SmtpPassword = InfoPassword;
        Assert.True(EmailOptionsDiagnostics.SenderMatchesAuthenticatedAccount(options, EmailSenderProfile.Info));
    }

    // --- Helpers ------------------------------------------------------------------------------------

    /// <summary>All three profiles, signing in with the shared login (one Workspace account that may send as each).</summary>
    private static EmailOptions SharedLoginOptions(int port = 587) => new()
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

    /// <summary>The single sender, as configured before sender profiles existed.</summary>
    private static EmailOptions SingleSenderOptions(int port = 587) => new()
    {
        Provider = "Smtp",
        FromEmail = "noreply@example.test",
        FromName = "Wasla",
        SmtpHost = "127.0.0.1",
        SmtpPort = port,
        EnableSsl = false,
        SmtpUsername = "noreply@example.test",
        SmtpPassword = "single-sender-password"
    };

    private static SmtpEmailSender Sender(EmailOptions options) =>
        new(Options.Create(options), NullLogger<SmtpEmailSender>.Instance);

    private static ContactMessageEmailFactory ContactFactory(EmailOptions options, string? pilotRecipient = null) =>
        new(
            new EmailTemplateRenderer(),
            Options.Create(options),
            Options.Create(new ContactOptions { RecipientEmail = TeamRecipient, PilotRecipientEmail = pilotRecipient }));

    private static ContactMessage ContactMessageFromVisitor() =>
        ContactMessage.Create(
            "Ayşe Kaya",
            "Lezzet Ocakbaşı",
            "ayse@lezzet.test",
            "5446695691",
            ContactTopic.WaslaOrders,
            "Trendyol GO siparişlerimizi tek ekranda toplamak istiyoruz.",
            "tr-TR",
            privacyNoticeAcknowledged: true,
            Now);

    private static EmailMessage Message(EmailSenderProfile profile) => new()
    {
        ToEmail = "owner@example.test",
        ToName = "Ayşe Kaya",
        Subject = "Test",
        HtmlBody = "<p>Test</p>",
        TextBody = "Test",
        SenderProfile = profile
    };

    private static void AssertFrom(ReceivedEmail received, string name, string address)
    {
        var from = Assert.Single(received.Message.From.Mailboxes);
        Assert.Equal(name, from.Name);
        Assert.Equal(address, from.Address);
        Assert.Equal(address, received.MailFrom);
    }

    private static void AssertLogin(ReceivedEmail received, string login, string password)
    {
        Assert.Equal(login, received.Login);
        Assert.Equal(password, received.Password);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
