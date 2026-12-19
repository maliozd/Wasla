using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Email;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Infrastructure.Email;
using Wasla.Infrastructure.Options;

namespace Wasla.UnitTests.Configuration;

/// <summary>
/// The <c>Email:Senders</c> configuration: the keys it binds from, the shared and per-profile SMTP logins, the single
/// sender it leaves unchanged, and the startup failures of an incomplete or invalid profile. Failures name keys only.
/// </summary>
public sealed class EmailSenderConfigurationTests
{
    private const string SharedPassword = "shared-app-password-must-not-appear";
    private const string InfoPassword = "info-app-password-must-not-appear";

    [Fact]
    public void Senders_BindFromTheirConfigurationKeys()
    {
        using var provider = BuildEmailProvider(GoogleWorkspaceSharedLogin(new()
        {
            ["Email:Senders:Info:SmtpUsername"] = "info@example.test",
            ["Email:Senders:Info:SmtpPassword"] = InfoPassword
        }));

        var options = provider.GetRequiredService<IOptions<EmailOptions>>().Value;

        Assert.Equal("smtp.gmail.com", options.SmtpHost);
        Assert.Equal(587, options.SmtpPort);
        Assert.True(options.EnableSsl);
        Assert.Equal("destek@example.test", options.Senders.Support.FromEmail);
        Assert.Equal("Wasla Destek", options.Senders.Support.FromName);
        Assert.Equal("info@example.test", options.Senders.Info.FromEmail);
        Assert.Equal("Wasla", options.Senders.Info.FromName);
        Assert.Equal("info@example.test", options.Senders.Info.SmtpUsername);
        Assert.Equal(InfoPassword, options.Senders.Info.SmtpPassword);
        Assert.Equal("support@example.test", options.Senders.International.FromEmail);
        Assert.Equal("Wasla Support", options.Senders.International.FromName);
        Assert.IsType<SmtpEmailSender>(provider.GetRequiredService<IEmailSender>());
    }

    [Fact]
    public void SharedLogin_StartsAndSignsEveryProfileInWithIt()
    {
        using var provider = BuildEmailProvider(GoogleWorkspaceSharedLogin());

        var options = provider.GetRequiredService<IOptions<EmailOptions>>().Value;

        Assert.Equal(3, EmailSenders.Profiles.Count);
        foreach (var profile in EmailSenders.Profiles)
        {
            var sender = EmailSenders.Resolve(options, profile);
            Assert.Equal("destek@example.test", sender.SmtpUsername);
            Assert.Equal(SharedPassword, sender.SmtpPassword);
            Assert.False(sender.UsesOwnLogin);
        }
    }

    [Fact]
    public void OwnLoginForInfo_Starts_AndOnlyInfoUsesIt()
    {
        using var provider = BuildEmailProvider(GoogleWorkspaceSharedLogin(new()
        {
            ["Email:Senders:Info:SmtpUsername"] = "info@example.test",
            ["Email:Senders:Info:SmtpPassword"] = InfoPassword
        }));

        var options = provider.GetRequiredService<IOptions<EmailOptions>>().Value;

        Assert.Equal("destek@example.test", EmailSenders.Resolve(options, EmailSenderProfile.Support).SmtpUsername);
        Assert.Equal("destek@example.test", EmailSenders.Resolve(options, EmailSenderProfile.International).SmtpUsername);
        var info = EmailSenders.Resolve(options, EmailSenderProfile.Info);
        Assert.Equal("info@example.test", info.SmtpUsername);
        Assert.Equal(InfoPassword, info.SmtpPassword);
        Assert.True(info.UsesOwnLogin);
    }

    [Fact]
    public void SingleSender_WithoutSenders_StartsAsBefore_AndServesEveryProfile()
    {
        using var provider = BuildEmailProvider(new()
        {
            ["Email:Provider"] = "Smtp",
            ["Email:FromEmail"] = "noreply@example.test",
            ["Email:FromName"] = "Wasla",
            ["Email:SmtpHost"] = "smtp.example.test",
            ["Email:SmtpPort"] = "587",
            ["Email:SmtpUsername"] = "noreply@example.test",
            ["Email:SmtpPassword"] = SharedPassword
        });

        var options = provider.GetRequiredService<IOptions<EmailOptions>>().Value;

        Assert.False(EmailSenders.AreConfigured(options));
        foreach (var profile in EmailSenders.Profiles)
        {
            var sender = EmailSenders.Resolve(options, profile);
            Assert.Equal("noreply@example.test", sender.FromEmail);
            Assert.Equal("Wasla", sender.FromName);
            Assert.Equal("noreply@example.test", sender.SmtpUsername);
        }
    }

    [Fact]
    public void OneProfileOnly_IsRefused_NamingTheOthersKeys()
    {
        var failure = StartupFailure(new()
        {
            ["Email:Provider"] = "Smtp",
            ["Email:SmtpHost"] = "smtp.gmail.com",
            ["Email:SmtpUsername"] = "destek@example.test",
            ["Email:SmtpPassword"] = SharedPassword,
            ["Email:Senders:Support:FromEmail"] = "destek@example.test",
            ["Email:Senders:Support:FromName"] = "Wasla Destek"
        });

        Assert.Contains("Email:Senders:Info:FromEmail is required", failure, StringComparison.Ordinal);
        Assert.Contains("Email:Senders:Info:FromName is required", failure, StringComparison.Ordinal);
        Assert.Contains("Email:Senders:International:FromEmail is required", failure, StringComparison.Ordinal);
        Assert.DoesNotContain("Email:Senders:Support", failure, StringComparison.Ordinal);
    }

    [Fact]
    public void SupportAndInfoWithoutInternational_IsRefused_NamingItsKeys()
    {
        // The two-profile configuration of PR #218: English and Arabic emails would have no sender (WAS-300).
        var failure = StartupFailure(GoogleWorkspaceSharedLogin(new()
        {
            ["Email:Senders:International:FromEmail"] = null,
            ["Email:Senders:International:FromName"] = null
        }));

        Assert.Contains("Email:Senders:International:FromEmail is required once any Email:Senders value is set.", failure, StringComparison.Ordinal);
        Assert.Contains("Email:Senders:International:FromName is required once any Email:Senders value is set.", failure, StringComparison.Ordinal);
        Assert.DoesNotContain("Email:Senders:Support:", failure, StringComparison.Ordinal);
        Assert.DoesNotContain("Email:Senders:Info:", failure, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("Wasla Support <support@example.test>")]
    public void InternationalFromEmail_MustBeOneAddress(string value)
    {
        var failure = StartupFailure(GoogleWorkspaceSharedLogin(new() { ["Email:Senders:International:FromEmail"] = value }));

        Assert.Contains("Email:Senders:International:FromEmail must be one email address", failure, StringComparison.Ordinal);
        Assert.DoesNotContain(value, failure, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("Wasla <info@example.test>")]
    [InlineData("info@example.test, destek@example.test")]
    public void FromEmail_MustBeOneAddress(string value)
    {
        var failure = StartupFailure(GoogleWorkspaceSharedLogin(new() { ["Email:Senders:Info:FromEmail"] = value }));

        Assert.Contains("Email:Senders:Info:FromEmail must be one email address", failure, StringComparison.Ordinal);
        Assert.DoesNotContain(value, failure, StringComparison.Ordinal);
    }

    [Fact]
    public void FromName_WithALineBreak_IsRefused()
    {
        var failure = StartupFailure(GoogleWorkspaceSharedLogin(new() { ["Email:Senders:Support:FromName"] = "Wasla\r\nBcc: x@example.test" }));

        Assert.Contains("Email:Senders:Support:FromName must not contain line breaks", failure, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Email:Senders:Info:SmtpUsername", "info@example.test", "Email:Senders:Info:SmtpPassword is required")]
    [InlineData("Email:Senders:Info:SmtpPassword", InfoPassword, "Email:Senders:Info:SmtpUsername is required")]
    public void HalfAnOwnLogin_IsRefused(string key, string value, string expected)
    {
        var failure = StartupFailure(GoogleWorkspaceSharedLogin(new() { [key] = value }));

        Assert.Contains(expected, failure, StringComparison.Ordinal);
        Assert.DoesNotContain(InfoPassword, failure, StringComparison.Ordinal);
    }

    [Fact]
    public void AProfileWithoutItsOwnLogin_NeedsTheSharedOne()
    {
        var values = GoogleWorkspaceSharedLogin(new()
        {
            ["Email:SmtpUsername"] = "",
            ["Email:SmtpPassword"] = "",
            ["Email:Senders:Info:SmtpUsername"] = "info@example.test",
            ["Email:Senders:Info:SmtpPassword"] = InfoPassword
        });

        var failure = StartupFailure(values);

        Assert.Contains("Email:SmtpUsername is required: Email:Senders:Support and Email:Senders:International set no SMTP login", failure, StringComparison.Ordinal);
        Assert.Contains("Email:SmtpPassword is required: Email:Senders:Support and Email:Senders:International set no SMTP login", failure, StringComparison.Ordinal);
        Assert.DoesNotContain("Email:Senders:Info sets no", failure, StringComparison.Ordinal);
        Assert.DoesNotContain(InfoPassword, failure, StringComparison.Ordinal);
    }

    [Fact]
    public void ProfilesReplaceTheSingleSender_SoItsFromValuesAreNotRequired()
    {
        using var provider = BuildEmailProvider(GoogleWorkspaceSharedLogin(new()
        {
            ["Email:FromEmail"] = "",
            ["Email:FromName"] = ""
        }));

        Assert.Empty(EmailOptionsValidator.SmtpFailures(provider.GetRequiredService<IOptions<EmailOptions>>().Value));
    }

    [Fact]
    public void LogProvider_WithProfiles_NeedsNoSmtpLogin()
    {
        using var provider = BuildEmailProvider(new()
        {
            ["Email:Provider"] = "Log",
            ["Email:Senders:Support:FromEmail"] = "destek@example.test",
            ["Email:Senders:Support:FromName"] = "Wasla Destek",
            ["Email:Senders:Info:FromEmail"] = "info@example.test",
            ["Email:Senders:Info:FromName"] = "Wasla",
            ["Email:Senders:International:FromEmail"] = "support@example.test",
            ["Email:Senders:International:FromName"] = "Wasla Support"
        });

        Assert.IsType<LogEmailSender>(provider.GetRequiredService<IEmailSender>());
        _ = provider.GetRequiredService<IOptions<EmailOptions>>().Value;
    }

    [Fact]
    public void LogProvider_WithAnIncompleteProfile_IsRefused()
    {
        var failure = StartupFailure(new()
        {
            ["Email:Provider"] = "Log",
            ["Email:Senders:Support:FromEmail"] = "destek@example.test"
        });

        Assert.Contains("Email:Senders:Support:FromName is required", failure, StringComparison.Ordinal);
        Assert.Contains("Email:Senders:Info:FromEmail is required", failure, StringComparison.Ordinal);
        Assert.Contains("Email:Senders:International:FromEmail is required", failure, StringComparison.Ordinal);
        Assert.DoesNotContain("SmtpUsername", failure, StringComparison.Ordinal);
    }

    /// <summary>Google Workspace through smtp.gmail.com, port 587 and STARTTLS, all three profiles on the shared login.</summary>
    private static Dictionary<string, string?> GoogleWorkspaceSharedLogin(Dictionary<string, string?>? overrides = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Email:Provider"] = "Smtp",
            ["Email:SmtpHost"] = "smtp.gmail.com",
            ["Email:SmtpPort"] = "587",
            ["Email:EnableSsl"] = "true",
            ["Email:SmtpUsername"] = "destek@example.test",
            ["Email:SmtpPassword"] = SharedPassword,
            ["Email:Senders:Support:FromEmail"] = "destek@example.test",
            ["Email:Senders:Support:FromName"] = "Wasla Destek",
            ["Email:Senders:Info:FromEmail"] = "info@example.test",
            ["Email:Senders:Info:FromName"] = "Wasla",
            ["Email:Senders:International:FromEmail"] = "support@example.test",
            ["Email:Senders:International:FromName"] = "Wasla Support"
        };

        foreach (var (key, value) in overrides ?? [])
            values[key] = value;

        return values;
    }

    private static string StartupFailure(Dictionary<string, string?> values)
    {
        using var provider = BuildEmailProvider(values);
        var error = Assert.Throws<OptionsValidationException>(() =>
            _ = provider.GetRequiredService<IOptions<EmailOptions>>().Value);

        Assert.DoesNotContain(SharedPassword, error.ToString(), StringComparison.Ordinal);
        return error.Message;
    }

    private static ServiceProvider BuildEmailProvider(Dictionary<string, string?> values)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWaslaEmail(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        return services.BuildServiceProvider();
    }
}
