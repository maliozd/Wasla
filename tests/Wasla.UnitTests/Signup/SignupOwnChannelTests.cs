using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.UnitTests.OwnChannel;

namespace Wasla.UnitTests.Signup;

/// <summary>
/// WAS-410: the question under the plans whether the restaurant also wants web orders. Over HTTP with an SQLite CentralDb:
/// where the answer is kept, and that there is no question and no answer while the channel is not released.
/// </summary>
public sealed class SignupOwnChannelTests : IAsyncLifetime
{
    private const string Question = "data-su-own-channel>";

    private readonly string _keyRing = Directory.CreateTempSubdirectory("wasla-signup-own-channel-").FullName;
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly OwnChannelRelease _release = new();
    private SignupWebHost _web = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _connection.Open();
        await SignupWebHost.CreateCentralDbAsync(_connection);
        _web = await SignupWebHost.StartAsync(_connection, _keyRing, configuration: SignupWebHost.FullMarketingSite,
            configureServices: services => services.AddSingleton<IOptionsMonitor<OwnChannelOptions>>(_release));
    }

    public async ValueTask DisposeAsync()
    {
        await _web.DisposeAsync();
        _connection.Dispose();
        try { Directory.Delete(_keyRing, recursive: true); } catch (IOException) { }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheAnswer_IsKeptWithTheRegistration_AndShownAgain(bool wants)
    {
        using var client = new SignupDraftClient(_web);
        await client.SaveSectionsAsync();
        var page = (await client.Browser.GetAsync("/signup")).Body;
        Assert.Contains(Question, page, StringComparison.Ordinal);
        Assert.Contains(OwnChannelTestKit.Price, page, StringComparison.Ordinal);
        Assert.Equal("signupOwnChannel-no", Checked(page));

        var saved = await SignupDraftClient.AssertOkAsync(client.SavePlanAsync(wantsOwnChannel: wants));
        Assert.Equal(wants, saved.Json.GetProperty("plan").GetProperty("wantsOwnChannel").GetBoolean());
        page = (await client.Browser.GetAsync("/signup")).Body;
        Assert.Equal(wants ? "signupOwnChannel-yes" : "signupOwnChannel-no", Checked(page));

        Assert.Equal(wants, (await SubmitAsync(client)).WantsOwnChannel);
    }

    /// <summary>A "yes" the page could not have sent is refused, and one from before the release ended is not carried on.</summary>
    [Fact]
    public async Task WithoutTheRelease_ThereIsNoQuestion_AndNoYes()
    {
        using var client = new SignupDraftClient(_web);
        await client.SaveSectionsAsync();
        await SignupDraftClient.AssertOkAsync(client.SavePlanAsync(wantsOwnChannel: true));

        _release.CurrentValue.Enabled = false;

        var page = (await client.Browser.GetAsync("/signup")).Body;
        Assert.DoesNotContain("name=\"OwnChannel\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("own-channel", page, StringComparison.Ordinal);
        using (var other = new SignupDraftClient(_web))
            Assert.Equal(HttpStatusCode.BadRequest, (await other.SavePlanAsync(wantsOwnChannel: true)).Status);
        Assert.False((await SubmitAsync(client)).WantsOwnChannel);
    }

    private async Task<Domain.Entities.Central.PendingRegistration> SubmitAsync(SignupDraftClient client)
    {
        await SignupDraftClient.AssertOkAsync(client.SendCodeAsync());
        await SignupDraftClient.AssertOkAsync(client.VerifyAsync(client.LatestCode()));
        var submitted = await SignupDraftClient.AssertOkAsync(client.SubmitAsync());
        await using var db = new CentralDbContext(new DbContextOptionsBuilder<CentralDbContext>().UseSqlite(_connection).Options);
        var id = submitted.Json.GetProperty("registrationId").GetGuid();
        return await db.PendingRegistrations.AsNoTracking().SingleAsync(r => r.Id == id, Ct);
    }

    private static string Checked(string page) =>
        System.Text.RegularExpressions.Regex.Match(page, "name=\"OwnChannel\"[^>]*id=\"([^\"]+)\"[^>]*checked=").Groups[1].Value;
}
