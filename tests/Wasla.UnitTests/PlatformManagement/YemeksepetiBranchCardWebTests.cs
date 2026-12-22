using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Mock;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Auth;
using static Wasla.UnitTests.PlatformManagement.PlatformCommandTestKit;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-334: the Yemeksepeti branch card over HTTP, through the real tenant pipeline (<see cref="TenantSessionWebHost"/>:
/// the session, the policy, antiforgery, the gate filter, the real Application services over SQLite). The branch client
/// is the Yemeksepeti mock, or a scripted one for states the mock does not reach. Nothing reaches a provider.
/// </summary>
public sealed partial class YemeksepetiBranchCardWebTests
{
    private static readonly Guid ConnectionId = Guid.Parse("33400000-0000-4000-8000-0000000000a1");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheCard_OffersTheReadsReasonsAndDurations_AndACloseSendsTheChosenOnes()
    {
        var store = new MockYemeksepetiStoreClient();
        await using var host = await StartAsync(store);
        using var owner = await SignInAsync(host, UserRole.Owner);

        var card = await AssertOkAsync(host, await owner.GetAsync(CardPath));

        Assert.Contains("data-branch-observed=\"Open\"", card, StringComparison.Ordinal);
        Assert.Contains("data-branch-action=\"close\"", card, StringComparison.Ordinal);
        Assert.Equal(
            ["BusyKitchen", "Closed", "NoCouriers", "TechnicalProblem", "MenuUpdate", "Other"],
            Options(card, "closeReason"));
        Assert.Equal(["until-reopened", "today", "minutes-30", "minutes-60", "minutes-120"], Options(card, "closeDuration"));
        Assert.Contains("Kitchen too busy", card, StringComparison.Ordinal);
        Assert.Contains("120 minutes", card, StringComparison.Ordinal);

        var answer = await owner.PostFormAsync($"{CardPath}/status",
        [
            .. Fields(card, "Closed"),
            new("closeReason", "BusyKitchen"),
            new("closeDuration", "minutes-60")
        ]);
        await AssertOkAsync(host, answer);

        var command = Assert.Single(Commands(host));
        Assert.Equal(PlatformCommandStatus.Verified, command.Status);
        Assert.Equal(PlatformTargetStatus.Closed, command.TargetStatus);

        // The next read shows what the platform reports: the reason and when the closure ends.
        var closed = await AssertOkAsync(host, await owner.GetAsync(CardPath));
        Assert.Contains("data-branch-observed=\"Closed\"", closed, StringComparison.Ordinal);
        Assert.Contains("data-branch-closed-reason", closed, StringComparison.Ordinal);
        Assert.Contains("Reason: Kitchen too busy", WebUtility.HtmlDecode(closed), StringComparison.Ordinal);
        Assert.Contains("data-branch-closed-until", closed, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"closeReason\"", closed, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("BusyKitchen", null)]
    [InlineData("BusyKitchen", "minutes-sixty")]
    [InlineData("3", "until-reopened")]
    [InlineData("Unrecognized", "until-reopened")]
    public async Task ACloseWithoutAUsableReasonAndDuration_Is400_AndNothingIsRecordedOrSent(string? reason, string? duration)
    {
        var store = new ScriptedYemeksepetiStore();
        await using var host = await StartAsync(store);
        using var owner = await SignInAsync(host, UserRole.Owner);
        var card = await AssertOkAsync(host, await owner.GetAsync(CardPath));
        var reads = store.Reads;

        var fields = Fields(card, "Closed").ToList();
        if (reason is not null) fields.Add(new("closeReason", reason));
        if (duration is not null) fields.Add(new("closeDuration", duration));
        var answer = await owner.PostFormAsync($"{CardPath}/status", fields);

        Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        Assert.Empty(Commands(host));
        Assert.Equal(0, store.Writes);
        Assert.Equal(reads, store.Reads);
    }

    [Fact]
    public async Task AClosureThePlatformMade_IsShownWithItsReason_AndOffersNoAction()
    {
        var store = new ScriptedYemeksepetiStore
        {
            Availability = new PlatformBranchAvailability(
                Changeable: false,
                PlatformBranchCloseReason.Unreachable,
                ClosedUntil: null,
                [PlatformBranchCloseReason.Other],
                [new PlatformBranchClosing(PlatformBranchClosingKind.UntilReopened)]),
            Status = PlatformBranchStatus.Closed
        };
        await using var host = await StartAsync(store);
        using var owner = await SignInAsync(host, UserRole.Owner);

        var card = WebUtility.HtmlDecode(await AssertOkAsync(host, await owner.GetAsync(CardPath)));

        Assert.Contains("data-branch-observed=\"Closed\"", card, StringComparison.Ordinal);
        Assert.Contains("Reason: Unreachable", card, StringComparison.Ordinal);
        Assert.DoesNotContain("data-branch-action=\"open\"", card, StringComparison.Ordinal);
        Assert.DoesNotContain("data-branch-action=\"close\"", card, StringComparison.Ordinal);
        Assert.Contains("does not let you change this status from Wasla", card, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AConnectionWithoutItsChainCode_SaysTheWaslaTeamAddsIt_AndSendsNothing()
    {
        var store = new ScriptedYemeksepetiStore { RequireChainCode = true };
        await using var host = await StartAsync(store, chainCode: null);
        using var owner = await SignInAsync(host, UserRole.Owner);

        var card = WebUtility.HtmlDecode(await AssertOkAsync(host, await owner.GetAsync(CardPath)));

        Assert.Contains("data-branch-read-problem", card, StringComparison.Ordinal);
        Assert.Contains("no chain code from Yemeksepeti", card, StringComparison.Ordinal);
        Assert.Equal(0, store.Reads);
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------

    private static string CardPath => $"/platform-management/connections/{ConnectionId}/branch";

    private static KeyValuePair<string, string>[] Fields(string html, string target) =>
    [
        new("__RequestVerificationToken", WebUtility.HtmlDecode(TokenField().Match(html).Groups[1].Value)),
        new("idempotencyKey", KeyField().Match(html).Groups[1].Value),
        new("targetStatus", target)
    ];

    private static List<string> Options(string html, string name)
    {
        var select = Regex.Match(html, $"<select[^>]*name=\"{name}\"[^>]*>(.*?)</select>", RegexOptions.Singleline);
        Assert.True(select.Success, $"No {name} select.");
        return OptionValues().Matches(select.Groups[1].Value).Select(m => m.Groups[1].Value).ToList();
    }

    private static List<PlatformCommand> Commands(Host host)
    {
        using var db = new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>()
            .UseSqlite(host.Web.Tenants.ConnectionStringFor(host.Web.AlphaId)).Options);
        return db.PlatformCommands.AsNoTracking().ToList();
    }

    private static async Task<Host> StartAsync(IPlatformStoreClient store, string? chainCode = "chain-1")
    {
        var storage = new TenantSessionStorage();
        try
        {
            var web = await TenantSessionWebHost.StartAsync(
                sharedDataProtectionKeys: storage.Keys,
                configuration: new Dictionary<string, string?>
                {
                    ["Wasla:PlatformManagement:Enabled"] = "true",
                    ["Wasla:PlatformManagement:TenantIds:0"] = storage.AlphaId.ToString(),
                    ["AuthenticationRateLimiting:TenantLogin:PermitLimit"] = "10000"
                },
                configureServices: services =>
                {
                    services.RemoveAll<IPlatformStoreClient>();
                    services.AddSingleton(store);
                },
                storage: storage);

            var connection = Connection(FoodPlatform.Yemeksepeti, storeId: "remote-1", supplierId: chainCode);
            connection.Id = ConnectionId;
            web.Tenants.Seed(web.AlphaId, db => db.PlatformConnections.Add(connection));
            return new Host(web, storage);
        }
        catch
        {
            storage.Dispose();
            throw;
        }
    }

    private sealed class Host(TenantSessionWebHost web, TenantSessionStorage storage) : IAsyncDisposable
    {
        public TenantSessionWebHost Web { get; } = web;

        public async ValueTask DisposeAsync()
        {
            await Web.DisposeAsync();
            storage.Dispose();
        }
    }

    private static async Task<TenantSessionClient> SignInAsync(Host host, UserRole role)
    {
        var email = $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@example.test";
        host.Web.SeedUser(host.Web.AlphaId, email, role);
        var client = host.Web.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(email);
        return client;
    }

    private static async Task<string> AssertOkAsync(Host host, HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"{(int)response.StatusCode} for {response.RequestMessage?.RequestUri?.PathAndQuery}. Log: {string.Join(" | ", host.Web.Logs.Entries.TakeLast(8))}");
        return body;
    }

    /// <summary>A Yemeksepeti branch client that answers as a test sets it; a write applies at once.</summary>
    private sealed class ScriptedYemeksepetiStore : IPlatformStoreClient
    {
        private int _reads;
        private int _writes;

        public ProviderPlatform Platform => ProviderPlatform.Yemeksepeti;

        public bool ClosingTakesDetails => true;

        public PlatformBranchStatus Status { get; set; } = PlatformBranchStatus.Open;

        public bool RequireChainCode { get; init; }

        public PlatformBranchAvailability Availability { get; init; } = new(
            true,
            null,
            null,
            [PlatformBranchCloseReason.Other],
            [new PlatformBranchClosing(PlatformBranchClosingKind.UntilReopened)]);

        public int Reads => Volatile.Read(ref _reads);

        public int Writes => Volatile.Read(ref _writes);

        public Task<PlatformCallResult<PlatformBranch>> ReadBranchAsync(ProviderConnectionContext connection, CancellationToken ct)
        {
            if (RequireChainCode && string.IsNullOrWhiteSpace(connection.SupplierId))
                throw new InvalidOperationException("SupplierId (the chain code) is not set.");
            Interlocked.Increment(ref _reads);
            return Task.FromResult(PlatformCallResult<PlatformBranch>.Success(
                new PlatformBranch(connection.StoreId, null, Status, null, Availability)));
        }

        public Task<PlatformCallResult> SetBranchStatusAsync(ProviderConnectionContext connection, PlatformBranchStatus status, CancellationToken ct)
        {
            Interlocked.Increment(ref _writes);
            Status = status;
            return Task.FromResult(Ok);
        }

        public Task<PlatformCallResult> CloseBranchAsync(ProviderConnectionContext connection, PlatformBranchClose close, CancellationToken ct)
        {
            Interlocked.Increment(ref _writes);
            Status = PlatformBranchStatus.Closed;
            return Task.FromResult(Ok);
        }
    }

    [GeneratedRegex("name=\"idempotencyKey\" value=\"([0-9a-f]{32})\"")]
    private static partial Regex KeyField();

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex TokenField();

    [GeneratedRegex("<option value=\"([^\"]*)\"")]
    private static partial Regex OptionValues();
}
