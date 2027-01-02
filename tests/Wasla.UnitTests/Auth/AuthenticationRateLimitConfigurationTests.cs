using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Wasla.Infrastructure.Security;
using Wasla.Infrastructure.Security.RateLimiting;
using Wasla.Api.Security;
using Wasla.Infrastructure.Services;
using Wasla.Web.Controllers;
using Wasla.Web.Security;
using ApiAuthController = Wasla.Api.Controllers.AuthController;
using AdminAuthController = Wasla.Web.Areas.Admin.Controllers.AuthController;
using TenantAuthController = Wasla.Web.Areas.Tenant.Controllers.AuthController;

namespace Wasla.UnitTests.Auth;

/// <summary>
/// Credential rate-limit configuration, client normalization and trusted-proxy settings (WAS-90), and the separate
/// failure limit of the password-check policies (WAS-99). The hosts must refuse to start with a value that would disable
/// the limiter or trust every proxy.
/// </summary>
public sealed class AuthenticationRateLimitConfigurationTests
{
    // --- Client network partition -------------------------------------------------------------------

    [Theory]
    [InlineData("198.51.100.7", "198.51.100.7")]
    [InlineData("::ffff:198.51.100.7", "198.51.100.7")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::/64")]
    [InlineData("fe80::1%7", "fe80::/64")]
    [InlineData("::1", "::/64")]
    public void ClientNetworkPartition_NormalizesAddresses(string address, string expected)
    {
        Assert.Equal(expected, ClientNetworkPartition.For(IPAddress.Parse(address)));
    }

    [Fact]
    public void ClientNetworkPartition_SeparatesDifferentNetworks_AndHasOneBucketForAMissingAddress()
    {
        Assert.NotEqual(ClientNetworkPartition.For(IPAddress.Parse("2001:db8:1:2::1")), ClientNetworkPartition.For(IPAddress.Parse("2001:db8:1:3::1")));
        Assert.NotEqual(ClientNetworkPartition.For(IPAddress.Parse("198.51.100.7")), ClientNetworkPartition.For(IPAddress.Parse("198.51.100.8")));
        Assert.Equal(ClientNetworkPartition.Unknown, ClientNetworkPartition.For(null));
    }

    [Fact]
    public void ClientTag_IsStableWithinTheProcess_AndDoesNotContainTheAddress()
    {
        var tag = AuthenticationRateLimiting.ClientTag("198.51.100.7");

        Assert.Equal(tag, AuthenticationRateLimiting.ClientTag("198.51.100.7"));
        Assert.NotEqual(tag, AuthenticationRateLimiting.ClientTag("198.51.100.8"));
        Assert.Matches("^[0-9a-f]{12}$", tag);
    }

    // --- Limits -------------------------------------------------------------------------------------

    [Fact]
    public void Defaults_AreValid_AndConservative()
    {
        var options = Bind(new Dictionary<string, string?>());

        // Password checks (WAS-99): many attempts, so that successful logins behind one router do not use each other up,
        // and few failures, as many as WAS-90 allowed attempts.
        Assert.Equal((60, 10, TimeSpan.FromMinutes(5)), (options.TenantLogin.PermitLimit, options.TenantLogin.FailureLimit, options.TenantLogin.Window));
        Assert.Equal((20, 5, TimeSpan.FromMinutes(5)), (options.CentralAdminLogin.PermitLimit, options.CentralAdminLogin.FailureLimit, options.CentralAdminLogin.Window));
        Assert.Equal((60, 10, TimeSpan.FromMinutes(5)), (options.ApiCredentialValidation.PermitLimit, options.ApiCredentialValidation.FailureLimit, options.ApiCredentialValidation.Window));
        Assert.Same(options.TenantLogin, options.CredentialRule(AuthenticationRateLimitPolicies.TenantLogin));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.CredentialRule(AuthenticationRateLimitPolicies.SignupSubmission));
        // A user's own password change (WAS-301): rare, so few attempts and five mistyped current passwords per tenant and
        // network per 5 minutes; a password check like the logins.
        Assert.Equal((20, 5, TimeSpan.FromMinutes(5)), (options.TenantPasswordChange.PermitLimit, options.TenantPasswordChange.FailureLimit, options.TenantPasswordChange.Window));
        Assert.Same(options.TenantPasswordChange, options.CredentialRule(AuthenticationRateLimitPolicies.TenantPasswordChange));
        Assert.Same(options.TenantPasswordChange, options.For(AuthenticationRateLimitPolicies.TenantPasswordChange));
        // Print Bridge device tokens (WAS-299): 30 missing or wrong tokens per network per 5 minutes.
        Assert.Equal((600, 30, TimeSpan.FromMinutes(5)), (options.PrintBridgeDevice.PermitLimit, options.PrintBridgeDevice.FailureLimit, options.PrintBridgeDevice.Window));
        Assert.Same(options.PrintBridgeDevice, options.CredentialRule(AuthenticationRateLimitPolicies.PrintBridgeDevice));
        Assert.Same(options.PrintBridgeDevice, options.For(AuthenticationRateLimitPolicies.PrintBridgeDevice));
        Assert.False(AuthenticationRateLimitPolicies.IsTenantScoped(AuthenticationRateLimitPolicies.PrintBridgeDevice));
        // The couriers' phones (WAS-428): connecting, and requests whose token is not known to work.
        Assert.Equal((60, 20, TimeSpan.FromMinutes(10)), (options.CourierConnect.PermitLimit, options.CourierConnect.FailureLimit, options.CourierConnect.Window));
        Assert.Equal((600, 60, TimeSpan.FromMinutes(1)), (options.CourierPhone.PermitLimit, options.CourierPhone.FailureLimit, options.CourierPhone.Window));
        foreach (var (policy, rule) in new[] { (AuthenticationRateLimitPolicies.CourierConnect, options.CourierConnect), (AuthenticationRateLimitPolicies.CourierPhone, options.CourierPhone) })
        {
            Assert.Same(rule, options.CredentialRule(policy));
            Assert.Same(rule, options.For(policy));
            Assert.False(AuthenticationRateLimitPolicies.IsTenantScoped(policy));
        }

        // All requests of one connected phone, by its token.
        Assert.Equal((120, TimeSpan.FromMinutes(1)), (options.CourierPhoneRequests.PermitLimit, options.CourierPhoneRequests.Window));

        Assert.Equal((10, TimeSpan.FromHours(1)), (options.SignupSubmission.PermitLimit, options.SignupSubmission.Window));
        Assert.Equal((20, TimeSpan.FromMinutes(10)), (options.SignupCheckout.PermitLimit, options.SignupCheckout.Window));
        Assert.Equal((5, TimeSpan.FromHours(1)), (options.ContactSubmission.PermitLimit, options.ContactSubmission.Window));
        Assert.Same(options.ContactSubmission, options.For(AuthenticationRateLimitPolicies.ContactSubmission));
        Assert.False(AuthenticationRateLimitPolicies.IsTenantScoped(AuthenticationRateLimitPolicies.ContactSubmission));
        // Forgot password (WAS-298): five requests per tenant and network per 10 minutes, as before, and three reset
        // emails per account per hour.
        Assert.Equal((5, TimeSpan.FromMinutes(10)), (options.TenantForgotPassword.PermitLimit, options.TenantForgotPassword.Window));
        Assert.Same(options.TenantForgotPassword, options.For(AuthenticationRateLimitPolicies.TenantForgotPassword));
        Assert.False(AuthenticationRateLimitPolicies.IsCredentialCheck(AuthenticationRateLimitPolicies.TenantForgotPassword));
        Assert.Equal((3, TimeSpan.FromHours(1)), (options.TenantPasswordResetEmails.PermitLimit, options.TenantPasswordResetEmails.Window));
        // Reset password (WAS-296): ten new-password submissions per tenant and network per 10 minutes.
        Assert.Equal((10, TimeSpan.FromMinutes(10)), (options.TenantResetPassword.PermitLimit, options.TenantResetPassword.Window));
        Assert.Same(options.TenantResetPassword, options.For(AuthenticationRateLimitPolicies.TenantResetPassword));
        Assert.False(AuthenticationRateLimitPolicies.IsCredentialCheck(AuthenticationRateLimitPolicies.TenantResetPassword));
    }

    [Fact]
    public void Configuration_OverridesTheForgotPasswordLimits()
    {
        var options = Bind(new Dictionary<string, string?>
        {
            ["AuthenticationRateLimiting:TenantForgotPassword:PermitLimit"] = "8",
            ["AuthenticationRateLimiting:TenantForgotPassword:Window"] = "00:30:00",
            ["AuthenticationRateLimiting:TenantPasswordResetEmails:PermitLimit"] = "5",
            ["AuthenticationRateLimiting:TenantPasswordResetEmails:Window"] = "00:45:00",
            ["AuthenticationRateLimiting:TenantResetPassword:PermitLimit"] = "4",
            ["AuthenticationRateLimiting:TenantResetPassword:Window"] = "00:20:00"
        });

        Assert.Equal((8, TimeSpan.FromMinutes(30)), (options.TenantForgotPassword.PermitLimit, options.TenantForgotPassword.Window));
        Assert.Equal((5, TimeSpan.FromMinutes(45)), (options.TenantPasswordResetEmails.PermitLimit, options.TenantPasswordResetEmails.Window));
        Assert.Equal((4, TimeSpan.FromMinutes(20)), (options.TenantResetPassword.PermitLimit, options.TenantResetPassword.Window));
    }

    [Fact]
    public void Configuration_OverridesEachPolicy()
    {
        var options = Bind(new Dictionary<string, string?>
        {
            ["AuthenticationRateLimiting:TenantLogin:PermitLimit"] = "20",
            ["AuthenticationRateLimiting:TenantLogin:Window"] = "00:15:00",
            ["AuthenticationRateLimiting:TenantLogin:FailureLimit"] = "4",
            ["AuthenticationRateLimiting:ApiCredentialValidation:PermitLimit"] = "3"
        });

        Assert.Equal((20, 4, TimeSpan.FromMinutes(15)), (options.TenantLogin.PermitLimit, options.TenantLogin.FailureLimit, options.TenantLogin.Window));
        Assert.Equal((3, 10, TimeSpan.FromMinutes(5)), (options.ApiCredentialValidation.PermitLimit, options.ApiCredentialValidation.FailureLimit, options.ApiCredentialValidation.Window));
        Assert.Equal((20, 5), (options.CentralAdminLogin.PermitLimit, options.CentralAdminLogin.FailureLimit));
    }

    [Theory]
    [InlineData("TenantLogin", "PermitLimit", "0")]
    [InlineData("CentralAdminLogin", "PermitLimit", "-1")]
    [InlineData("ApiCredentialValidation", "PermitLimit", "10001")]
    [InlineData("TenantLogin", "Window", "00:00:00")]
    [InlineData("CentralAdminLogin", "Window", "-00:01:00")]
    [InlineData("ApiCredentialValidation", "Window", "00:00:00.5")]
    [InlineData("TenantLogin", "Window", "1.00:00:01")]
    [InlineData("TenantLogin", "FailureLimit", "0")]
    [InlineData("CentralAdminLogin", "FailureLimit", "-1")]
    [InlineData("ApiCredentialValidation", "FailureLimit", "10001")]
    [InlineData("TenantPasswordChange", "PermitLimit", "0")]
    [InlineData("TenantPasswordChange", "FailureLimit", "0")]
    [InlineData("TenantPasswordChange", "Window", "00:00:00")]
    [InlineData("PrintBridgeDevice", "PermitLimit", "0")]
    [InlineData("PrintBridgeDevice", "FailureLimit", "0")]
    [InlineData("PrintBridgeDevice", "Window", "00:00:00")]
    [InlineData("CourierConnect", "FailureLimit", "0")]
    [InlineData("CourierPhone", "Window", "00:00:00")]
    [InlineData("SignupSubmission", "PermitLimit", "0")]
    [InlineData("SignupCheckout", "Window", "00:00:00")]
    [InlineData("ContactSubmission", "PermitLimit", "0")]
    [InlineData("ContactSubmission", "Window", "2.00:00:00")]
    [InlineData("TenantForgotPassword", "PermitLimit", "0")]
    [InlineData("TenantForgotPassword", "Window", "00:00:00")]
    [InlineData("TenantPasswordResetEmails", "PermitLimit", "0")]
    [InlineData("CourierPhoneRequests", "PermitLimit", "0")]
    [InlineData("TenantPasswordResetEmails", "Window", "1.00:00:01")]
    // No longer than a reset link lives, so the latest link always works (WAS-298).
    [InlineData("TenantPasswordResetEmails", "Window", "01:00:01")]
    [InlineData("TenantResetPassword", "PermitLimit", "0")]
    [InlineData("TenantResetPassword", "Window", "1.00:00:01")]
    public void InvalidLimits_FailValidation(string policy, string setting, string value)
    {
        var exception = Assert.Throws<OptionsValidationException>(() => Bind(new Dictionary<string, string?>
        {
            [$"AuthenticationRateLimiting:{policy}:{setting}"] = value
        }));

        Assert.Contains($"AuthenticationRateLimiting:{policy}:{setting}", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0.2, "1")]
    [InlineData(1, "1")]
    [InlineData(1.01, "2")]
    [InlineData(300, "300")]
    public void RetryAfter_IsWholeSecondsRoundedUp(double seconds, string expected)
    {
        Assert.Equal(expected, AuthenticationRateLimiting.RetryAfterHeaderValue(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public async Task WebHost_DoesNotStart_WithAnInvalidLimit()
    {
        await Assert.ThrowsAsync<OptionsValidationException>(() => TenantSessionWebHost.StartAsync(
            configuration: new Dictionary<string, string?> { ["AuthenticationRateLimiting:TenantLogin:PermitLimit"] = "0" }));
    }

    [Fact]
    public async Task ApiHost_DoesNotStart_WithAnInvalidLimit()
    {
        var keys = Directory.CreateTempSubdirectory("wasla-rate-limit-keys-");
        await using var web = await TenantSessionWebHost.StartAsync(keys);
        try
        {
            await Assert.ThrowsAsync<OptionsValidationException>(() => TenantSessionApiHost.StartAsync(web, keys,
                new Dictionary<string, string?> { ["AuthenticationRateLimiting:ApiCredentialValidation:Window"] = "00:00:00" }));
        }
        finally
        {
            try { keys.Delete(recursive: true); } catch (IOException) { }
        }
    }

    // --- Trusted proxies ----------------------------------------------------------------------------

    [Fact]
    public void TrustedProxies_ValidEntries_ReplaceTheLoopbackDefaults()
    {
        var forwarded = ForwardedHeaders(new Dictionary<string, string?>
        {
            ["TrustedProxies:KnownProxies:0"] = "10.0.0.5",
            ["TrustedProxies:KnownProxies:1"] = "2001:db8::5",
            ["TrustedProxies:KnownNetworks:0"] = "10.1.0.0/24",
            ["TrustedProxies:KnownNetworks:1"] = "2001:db8:5::/48"
        });

        Assert.Equal(new[] { IPAddress.Parse("10.0.0.5"), IPAddress.Parse("2001:db8::5") }, forwarded.KnownProxies);
        Assert.Equal(new[] { "10.1.0.0/24", "2001:db8:5::/48" }, forwarded.KnownNetworks.Select(n => $"{n.Prefix}/{n.PrefixLength}"));
        Assert.Equal(1, forwarded.ForwardLimit);
        Assert.Equal(
            Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto,
            forwarded.ForwardedHeaders);
    }

    [Fact]
    public void TrustedProxies_NotConfigured_LeavesForwardedHeadersOff()
    {
        var forwarded = ForwardedHeaders(new Dictionary<string, string?>());

        Assert.Equal(Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.None, forwarded.ForwardedHeaders);
    }

    [Theory]
    [InlineData("TrustedProxies:KnownProxies:0", "0.0.0.0")]
    [InlineData("TrustedProxies:KnownProxies:0", "::")]
    [InlineData("TrustedProxies:KnownProxies:0", "proxy.internal")]
    [InlineData("TrustedProxies:KnownNetworks:0", "0.0.0.0/0")]
    [InlineData("TrustedProxies:KnownNetworks:0", "::/0")]
    [InlineData("TrustedProxies:KnownNetworks:0", "10.0.0.0/33")]
    [InlineData("TrustedProxies:KnownNetworks:0", "10.0.0.0")]
    [InlineData("TrustedProxies:KnownNetworks:0", "10.0.0.0/-8")]
    [InlineData("TrustedProxies:ForwardLimit", "0")]
    public void TrustedProxies_InvalidOrTrustEverything_FailValidation(string key, string value)
    {
        Assert.Throws<OptionsValidationException>(() => ForwardedHeaders(new Dictionary<string, string?> { [key] = value }));
    }

    [Fact]
    public void AspNetCoreForwardedHeadersEnabled_IsRefused()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [TrustedProxies.AspNetCoreForwardedHeadersEnabledKey] = "true" })
            .Build();

        var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddWaslaTrustedProxies(configuration));
        Assert.Contains("ASPNETCORE_FORWARDEDHEADERS_ENABLED", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WebHost_DoesNotStart_WithATrustEverythingProxyNetwork()
    {
        await Assert.ThrowsAsync<OptionsValidationException>(() => TenantSessionWebHost.StartAsync(
            configuration: new Dictionary<string, string?> { ["TrustedProxies:KnownNetworks:0"] = "0.0.0.0/0" }));
    }

    // --- Where the limits apply ---------------------------------------------------------------------

    [Fact]
    public void LimitsApply_ToTheCredentialEntryActionsOnly()
    {
        Assert.Equal(AuthenticationRateLimitPolicies.ApiCredentialValidation,
            ActionMethod<ApiAuthController>(nameof(ApiAuthController.Validate)).GetCustomAttribute<ApiCredentialAttemptLimitAttribute>()?.Policy);
        Assert.Null(ActionMethod<ApiAuthController>(nameof(ApiAuthController.Me)).GetCustomAttribute<ApiCredentialAttemptLimitAttribute>());

        Assert.Equal(AuthenticationRateLimitPolicies.TenantLogin, LoginPolicy<TenantAuthController>(post: true));
        Assert.Null(LoginPolicy<TenantAuthController>(post: false));
        Assert.Equal(AuthenticationRateLimitPolicies.CentralAdminLogin, LoginPolicy<AdminAuthController>(post: true));
        Assert.Null(LoginPolicy<AdminAuthController>(post: false));

        // Every anonymous action that creates or changes a registration draft or a pending registration, and the phone
        // verification and address check (WAS-192); nothing that only reads the browser's own draft or the signup page.
        foreach (var action in typeof(SignupController).GetMethods().Where(m => m.DeclaringType == typeof(SignupController)))
            Assert.Null(action.GetCustomAttribute<AuthenticationRateLimitAttribute>());
        var draftPolicies = typeof(SignupDraftController).GetMethods()
            .Where(m => m.DeclaringType == typeof(SignupDraftController)
                        && m.GetCustomAttribute<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>() is not null)
            .ToDictionary(m => m.Name, m => m.GetCustomAttribute<AuthenticationRateLimitAttribute>()?.Policy);
        Assert.Equal(new Dictionary<string, string?>
        {
            [nameof(SignupDraftController.GetDraft)] = null,
            [nameof(SignupDraftController.SavePlan)] = AuthenticationRateLimitPolicies.SignupDraftSave,
            [nameof(SignupDraftController.SaveRestaurant)] = AuthenticationRateLimitPolicies.SignupDraftSave,
            [nameof(SignupDraftController.SaveOwner)] = AuthenticationRateLimitPolicies.SignupDraftSave,
            [nameof(SignupDraftController.Submit)] = AuthenticationRateLimitPolicies.SignupSubmission,
            [nameof(SignupDraftController.PhoneStatus)] = null,
            [nameof(SignupDraftController.SendPhoneCode)] = AuthenticationRateLimitPolicies.SignupPhoneSend,
            [nameof(SignupDraftController.VerifyPhoneCode)] = AuthenticationRateLimitPolicies.SignupPhoneVerify,
            [nameof(SignupDraftController.ChangePhone)] = AuthenticationRateLimitPolicies.SignupDraftSave,
            [nameof(SignupDraftController.FakeSmsOutbox)] = null,
            [nameof(SignupDraftController.AddressAvailability)] = AuthenticationRateLimitPolicies.SignupAddressAvailability
        }, draftPolicies);
        foreach (var action in typeof(CheckoutController).GetMethods().Where(m => m.DeclaringType == typeof(CheckoutController)))
        {
            var expected = action.GetCustomAttribute<HttpPostAttribute>() is not null ? AuthenticationRateLimitPolicies.SignupCheckout : null;
            Assert.Equal(expected, action.GetCustomAttribute<AuthenticationRateLimitAttribute>()?.Policy);
        }

        Assert.False(AuthenticationRateLimitPolicies.IsTenantScoped(AuthenticationRateLimitPolicies.SignupSubmission));
        Assert.False(AuthenticationRateLimitPolicies.IsTenantScoped(AuthenticationRateLimitPolicies.SignupCheckout));
        Assert.True(AuthenticationRateLimitPolicies.IsTenantScoped(AuthenticationRateLimitPolicies.TenantLogin));
        Assert.True(AuthenticationRateLimitPolicies.IsTenantScoped(AuthenticationRateLimitPolicies.ApiCredentialValidation));
        Assert.True(AuthenticationRateLimitPolicies.IsTenantScoped(AuthenticationRateLimitPolicies.TenantForgotPassword));
        Assert.True(AuthenticationRateLimitPolicies.IsTenantScoped(AuthenticationRateLimitPolicies.TenantPasswordChange));
        Assert.True(AuthenticationRateLimitPolicies.IsTenantScoped(AuthenticationRateLimitPolicies.TenantResetPassword));
        Assert.False(AuthenticationRateLimitPolicies.IsTenantScoped(AuthenticationRateLimitPolicies.CentralAdminLogin));

        // The password checks use the failure-aware limiter only, never the attempt-only one (WAS-99).
        Assert.Null(LoginAttribute<TenantAuthController, AuthenticationRateLimitAttribute>());
        Assert.Null(LoginAttribute<AdminAuthController, AuthenticationRateLimitAttribute>());
        Assert.True(AuthenticationRateLimitPolicies.IsCredentialCheck(AuthenticationRateLimitPolicies.TenantLogin));
        Assert.True(AuthenticationRateLimitPolicies.IsCredentialCheck(AuthenticationRateLimitPolicies.CentralAdminLogin));
        Assert.True(AuthenticationRateLimitPolicies.IsCredentialCheck(AuthenticationRateLimitPolicies.ApiCredentialValidation));
        Assert.True(AuthenticationRateLimitPolicies.IsCredentialCheck(AuthenticationRateLimitPolicies.TenantPasswordChange));
        Assert.False(AuthenticationRateLimitPolicies.IsCredentialCheck(AuthenticationRateLimitPolicies.SignupSubmission));
        // The own password change of Account settings checks the current password under its own network limit (WAS-301).
        var passwordChange = typeof(Wasla.Web.Areas.Tenant.Controllers.AccountSettingsController)
            .GetMethod(nameof(Wasla.Web.Areas.Tenant.Controllers.AccountSettingsController.ChangePassword))!;
        Assert.Equal(AuthenticationRateLimitPolicies.TenantPasswordChange, passwordChange.GetCustomAttribute<CredentialAttemptLimitAttribute>()?.Policy);
        Assert.Null(passwordChange.GetCustomAttribute<AuthenticationRateLimitAttribute>());
        Assert.Throws<ArgumentOutOfRangeException>(() => new CredentialAttemptLimitAttribute(AuthenticationRateLimitPolicies.SignupSubmission));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ApiCredentialAttemptLimitAttribute(AuthenticationRateLimitPolicies.ContactSubmission));
    }

    [Fact]
    public void DummyHash_IsComputedOnce_WithTheDefaultWorkFactor()
    {
        var field = typeof(AuthValidationService).GetField("DummyHash", BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(field);
        Assert.True(field.IsInitOnly);
        var hash = Assert.IsType<string>(field.GetValue(null));
        Assert.False(BCrypt.Net.BCrypt.PasswordNeedsRehash(hash, 11));
        Assert.False(BCrypt.Net.BCrypt.Verify("Correct-Horse-9", hash));
    }

    // --- Helpers ------------------------------------------------------------------------------------

    private static AuthenticationRateLimitOptions Bind(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        using var provider = new ServiceCollection().AddWaslaAuthenticationRateLimitOptions(configuration).BuildServiceProvider();
        return provider.GetRequiredService<IOptions<AuthenticationRateLimitOptions>>().Value;
    }

    private static Microsoft.AspNetCore.Builder.ForwardedHeadersOptions ForwardedHeaders(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        using var provider = new ServiceCollection().AddWaslaTrustedProxies(configuration).BuildServiceProvider();
        _ = provider.GetRequiredService<IOptions<TrustedProxyOptions>>().Value;
        return provider.GetRequiredService<IOptions<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>>().Value;
    }

    private static MethodInfo ActionMethod<TController>(string name) =>
        Assert.Single(typeof(TController).GetMethods(), method => method.Name == name);

    private static string? LoginPolicy<TController>(bool post) =>
        LoginAction<TController>(post).GetCustomAttribute<CredentialAttemptLimitAttribute>()?.Policy;

    private static TAttribute? LoginAttribute<TController, TAttribute>() where TAttribute : Attribute =>
        LoginAction<TController>(post: true).GetCustomAttribute<TAttribute>();

    private static MethodInfo LoginAction<TController>(bool post) =>
        Assert.Single(typeof(TController).GetMethods(), method =>
            method.Name == "Login"
            && (post ? (object?)method.GetCustomAttribute<HttpPostAttribute>() : method.GetCustomAttribute<HttpGetAttribute>()) is not null);
}
