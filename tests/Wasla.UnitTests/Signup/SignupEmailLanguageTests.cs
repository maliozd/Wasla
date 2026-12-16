using Microsoft.AspNetCore.Localization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.UnitTests.Signup;

/// <summary>
/// WAS-300 through the real signup draft API (<see cref="SignupWebHost"/>, Production environment, in-memory SQLite
/// CentralDb, fake SMS): the UI language of the page that submits the registration becomes the registration's email
/// language, the owner account's starting choice. Russian has no email templates and stores none. All data is fake.
/// </summary>
public sealed class SignupEmailLanguageTests : IClassFixture<SignupEmailLanguageTests.Host>
{
    private readonly Host _host;

    public SignupEmailLanguageTests(Host host) => _host = host;

    public sealed class Host : IAsyncLifetime
    {
        private readonly string _keyRing = Directory.CreateTempSubdirectory("wasla-signup-email-language-keys-").FullName;

        public SqliteConnection Connection { get; } = new("Data Source=:memory:");

        internal SignupWebHost Web { get; private set; } = null!;

        public async ValueTask InitializeAsync()
        {
            Connection.Open();
            await SignupWebHost.CreateCentralDbAsync(Connection);
            Web = await SignupWebHost.StartAsync(Connection, _keyRing);
        }

        public async ValueTask DisposeAsync()
        {
            await Web.DisposeAsync();
            Connection.Dispose();
            try { Directory.Delete(_keyRing, recursive: true); } catch (IOException) { }
        }

        internal CentralDbContext Db() => new(new DbContextOptionsBuilder<CentralDbContext>().UseSqlite(Connection).Options);
    }

    [Theory]
    [InlineData("tr-TR", EmailLanguage.Turkish)]
    [InlineData("en-US", EmailLanguage.English)]
    [InlineData("ar-SA", EmailLanguage.Arabic)]
    [InlineData("ru-RU", null)]
    public async Task TheSubmittingPagesLanguage_IsStoredAsTheEmailLanguage(string culture, EmailLanguage? expected)
    {
        using var client = new SignupDraftClient(_host.Web);
        client.Browser.SetCookie(
            SignupWebHost.CentralHost,
            CookieRequestCultureProvider.DefaultCookieName,
            Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture))));

        var registrationId = await client.RegisterAsync();

        await using var db = _host.Db();
        var registration = await db.PendingRegistrations.AsNoTracking()
            .SingleAsync(r => r.Id == registrationId, TestContext.Current.CancellationToken);
        Assert.Equal(expected, registration.EmailLanguage);
    }

    [Fact]
    public async Task WithoutALanguageCookie_TheDefaultUiLanguageIsStored()
    {
        using var client = new SignupDraftClient(_host.Web);

        var registrationId = await client.RegisterAsync();

        await using var db = _host.Db();
        var registration = await db.PendingRegistrations.AsNoTracking()
            .SingleAsync(r => r.Id == registrationId, TestContext.Current.CancellationToken);
        Assert.Equal(EmailLanguage.Turkish, registration.EmailLanguage);
    }
}
