using System.Net;
using Microsoft.AspNetCore.Localization;
using Wasla.Application.Abstractions.Auth;
using Wasla.Application.Abstractions.Email;
using Wasla.Domain.Enums;

namespace Wasla.UnitTests.Auth;

/// <summary>
/// WAS-300 through the real tenant application (<see cref="TenantSessionWebHost"/>): a visitor who is not signed in asks
/// for a reset on the forgot-password page, and the background sender writes the email in the language saved on the
/// account it goes to, in the tenant of the host that was asked, whatever the page's own language. The page's answer
/// stays the same for every email. The email sender is replaced by a recorder; accounts and addresses are fake.
/// </summary>
public sealed class PasswordResetEmailLanguageTests : IAsyncLifetime
{
    private readonly HoldableEmailSender _email = new();
    private readonly PasswordResetRequestObserver _handled = new();
    private TenantSessionWebHost _web = null!;

    public async ValueTask InitializeAsync() =>
        _web = await TenantSessionWebHost.StartAsync(configureServices: services =>
            PasswordResetQueueTestKit.Use(services, _email, _handled));

    public async ValueTask DisposeAsync() => await _web.DisposeAsync();

    [Theory]
    [InlineData(EmailLanguage.Arabic, "tr-TR", "رابط إعادة تعيين كلمة المرور في Wasla", EmailSenderProfile.International)]
    [InlineData(EmailLanguage.English, "ar-SA", "Your Wasla password reset link", EmailSenderProfile.International)]
    [InlineData(EmailLanguage.Turkish, "en-US", "Wasla şifre sıfırlama bağlantınız", EmailSenderProfile.Support)]
    public async Task ASignedOutRequest_UsesTheRecipientsSavedLanguage_NotThePages(
        EmailLanguage saved, string pageCulture, string subject, EmailSenderProfile profile)
    {
        var user = _web.SeedUser(_web.AlphaId, "owner@alpha.test", UserRole.Owner);
        _web.UpdateUser(_web.AlphaId, user.Id, u => u.EmailLanguage = saved);

        var response = await RequestResetAsync(pageCulture, user.Email);

        Assert.Equal(HttpStatusCode.OK, response);
        Assert.Equal([TenantPasswordResetRequestStatus.EmailSent], await _handled.NextAsync(1));
        var message = Assert.Single(_email.Sent);
        Assert.Equal(user.Email, message.ToEmail);
        Assert.Equal(subject, message.Subject);
        Assert.Equal(profile, message.SenderProfile);
        Assert.Equal(saved == EmailLanguage.Arabic, message.HtmlBody.Contains("<html lang=\"ar\" dir=\"rtl\">", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public async Task AnAccountWithNoSavedLanguage_GetsTurkish_WhateverThePageLanguage(string pageCulture)
    {
        var user = _web.SeedUser(_web.AlphaId, "manager@alpha.test", UserRole.Manager);
        Assert.Null(_web.ReadUser(_web.AlphaId, user.Id)!.EmailLanguage);

        Assert.Equal(HttpStatusCode.OK, await RequestResetAsync(pageCulture, user.Email));

        Assert.Equal([TenantPasswordResetRequestStatus.EmailSent], await _handled.NextAsync(1));
        var message = Assert.Single(_email.Sent);
        Assert.Equal("Wasla şifre sıfırlama bağlantınız", message.Subject);
        Assert.Contains("<html lang=\"tr\">", message.HtmlBody, StringComparison.Ordinal);
        Assert.Equal(EmailSenderProfile.Support, message.SenderProfile);
    }

    [Fact]
    public async Task TheSameEmailInAnotherTenant_DoesNotDecideTheLanguage()
    {
        var alpha = _web.SeedUser(_web.AlphaId, "shared@example.test", UserRole.Owner);
        var beta = _web.SeedUser(_web.BetaId, "shared@example.test", UserRole.Owner);
        _web.UpdateUser(_web.AlphaId, alpha.Id, u => u.EmailLanguage = EmailLanguage.English);
        _web.UpdateUser(_web.BetaId, beta.Id, u => u.EmailLanguage = EmailLanguage.Arabic);

        Assert.Equal(HttpStatusCode.OK, await RequestResetAsync("tr-TR", "shared@example.test"));

        Assert.Equal([TenantPasswordResetRequestStatus.EmailSent], await _handled.NextAsync(1));
        var message = Assert.Single(_email.Sent);
        Assert.Equal("Your Wasla password reset link", message.Subject);
        Assert.Contains("alpha.app.wasla.local", message.TextBody, StringComparison.Ordinal);
        Assert.DoesNotContain("beta.app.wasla.local", message.TextBody, StringComparison.Ordinal);
    }

    /// <summary>Posts the forgot-password form on the Alpha host without a session, in <paramref name="culture"/>.</summary>
    private async Task<HttpStatusCode> RequestResetAsync(string culture, string email)
    {
        using var client = _web.Client(TenantSessionWebHost.AlphaHost);
        client.Cookies[CookieRequestCultureProvider.DefaultCookieName] =
            Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)));
        Assert.Null(client.AuthCookie);
        var token = await client.AntiforgeryTokenAsync("/auth/forgot-password");
        var response = await client.PostFormAsync("/auth/forgot-password",
            [new("Email", email), new("__RequestVerificationToken", token)]);
        return response.StatusCode;
    }
}
