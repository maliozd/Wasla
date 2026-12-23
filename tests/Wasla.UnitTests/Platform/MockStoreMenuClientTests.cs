using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Mock;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The Trendyol GO mock branch and menu clients (WAS-266) and the Yemeksepeti mock branch client (WAS-334): state per
/// connection and store, so a read after a write returns the written value, without any provider call or credential read. Mock behaviour only; it proves nothing about
/// the provider contract.
/// </summary>
public sealed class MockStoreMenuClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Branch_StartsOpen_AndAReadAfterAWriteReturnsTheWrittenStatus()
    {
        var client = new MockTrendyolYemekStoreClient();
        var credentials = new CountingCredentials();
        var connection = Connection(credentials);

        var first = await client.ReadBranchAsync(connection, Ct);
        Assert.True(first.IsSuccess);
        Assert.Equal(PlatformBranchStatus.Open, first.Value.Status);
        Assert.Equal("store-1", first.Value.StoreId);
        Assert.NotNull(first.Value.WorkingHours);
        Assert.Equal(7, first.Value.WorkingHours.Periods.Select(p => p.Day).Distinct().Count());

        Assert.True((await client.SetBranchStatusAsync(connection, PlatformBranchStatus.Closed, Ct)).IsSuccess);
        Assert.Equal(PlatformBranchStatus.Closed, (await client.ReadBranchAsync(connection, Ct)).Value!.Status);

        Assert.True((await client.SetBranchStatusAsync(connection, PlatformBranchStatus.Open, Ct)).IsSuccess);
        Assert.Equal(PlatformBranchStatus.Open, (await client.ReadBranchAsync(connection, Ct)).Value!.Status);
        Assert.Equal(0, credentials.Calls);
    }

    [Fact]
    public async Task Branch_StateIsKeptPerConnectionAndStore()
    {
        var client = new MockTrendyolYemekStoreClient();
        var connectionId = Guid.NewGuid();
        var connection = Connection(connectionId: connectionId);
        var other = Connection();

        await client.SetBranchStatusAsync(connection, PlatformBranchStatus.Closed, Ct);

        Assert.Equal(PlatformBranchStatus.Open, (await client.ReadBranchAsync(other, Ct)).Value!.Status);
        // The same connection after a store change sees the new store's state, never the old one's.
        var movedStore = Connection(connectionId: connectionId, storeId: "store-2");
        Assert.Equal(PlatformBranchStatus.Open, (await client.ReadBranchAsync(movedStore, Ct)).Value!.Status);
        Assert.Equal(PlatformBranchStatus.Closed, (await client.ReadBranchAsync(connection, Ct)).Value!.Status);
    }

    [Fact]
    public async Task Branch_RefusesAnUnknownTargetAndAnotherPlatformsConnection()
    {
        var client = new MockTrendyolYemekStoreClient();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.SetBranchStatusAsync(Connection(), PlatformBranchStatus.Unknown, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.ReadBranchAsync(Connection(platform: ProviderPlatform.Yemeksepeti), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.SetBranchStatusAsync(Connection(platform: ProviderPlatform.Yemeksepeti), PlatformBranchStatus.Closed, Ct));
    }

    [Fact]
    public async Task Menu_IsConsistent_AndEveryReferenceResolves()
    {
        var menu = (await new MockTrendyolYemekMenuClient().ReadMenuAsync(Connection(), Ct)).Value!;

        Assert.NotEmpty(menu.Sections);
        Assert.NotEmpty(menu.Products);
        Assert.NotEmpty(menu.Ingredients);
        Assert.NotEmpty(menu.ModifierGroups);
        Assert.Equal(menu.Products.Count, menu.Products.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count());

        var productIds = menu.Products.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var ingredientIds = menu.Ingredients.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var groupIds = menu.ModifierGroups.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        Assert.All(menu.Sections, s => Assert.All(s.ProductIds, id => Assert.Contains(id, productIds)));
        Assert.Equal(productIds.Order(), menu.Sections.SelectMany(s => s.ProductIds).Order());
        Assert.All(menu.Products, p => Assert.All(p.IngredientIds, id => Assert.Contains(id, ingredientIds)));
        Assert.All(menu.Products, p => Assert.All(p.ModifierGroupIds, id => Assert.Contains(id, groupIds)));
        Assert.Contains(menu.Products, p => p.Status == PlatformSaleStatus.Active);
        Assert.Contains(menu.Products, p => p.Status == PlatformSaleStatus.Passive);
        Assert.DoesNotContain(menu.Products, p => p.Status == PlatformSaleStatus.Unknown);
    }

    [Fact]
    public async Task Menu_AReadAfterAWriteReturnsTheWrittenStatus_PerConnectionAndStore()
    {
        var client = new MockTrendyolYemekMenuClient();
        var credentials = new CountingCredentials();
        var connectionId = Guid.NewGuid();
        var connection = Connection(credentials, connectionId: connectionId);
        var other = Connection();
        var product = (await client.ReadMenuAsync(connection, Ct)).Value!.Products.First(p => p.Status == PlatformSaleStatus.Active);

        Assert.True((await client.SetProductSaleStatusAsync(connection, product.Id, PlatformSaleStatus.Passive, Ct)).IsSuccess);

        Assert.Equal(PlatformSaleStatus.Passive, StatusOf(await client.ReadMenuAsync(connection, Ct), product.Id));
        Assert.Equal(PlatformSaleStatus.Active, StatusOf(await client.ReadMenuAsync(other, Ct), product.Id));
        Assert.Equal(PlatformSaleStatus.Active, StatusOf(await client.ReadMenuAsync(Connection(connectionId: connectionId, storeId: "store-2"), Ct), product.Id));

        Assert.True((await client.SetProductSaleStatusAsync(connection, product.Id, PlatformSaleStatus.Active, Ct)).IsSuccess);
        Assert.Equal(PlatformSaleStatus.Active, StatusOf(await client.ReadMenuAsync(connection, Ct), product.Id));
        Assert.Equal(0, credentials.Calls);
    }

    [Fact]
    public async Task Menu_AnUnknownProductIsRejected_AndChangesNothing()
    {
        var client = new MockTrendyolYemekMenuClient();
        var connection = Connection();
        var before = (await client.ReadMenuAsync(connection, Ct)).Value!.Products.Select(p => (p.Id, p.Status)).ToList();

        var result = await client.SetProductSaleStatusAsync(connection, "not-on-the-menu", PlatformSaleStatus.Passive, Ct);

        Assert.Equal(PlatformCallOutcome.Rejected, result.Outcome);
        Assert.Equal(before, (await client.ReadMenuAsync(connection, Ct)).Value!.Products.Select(p => (p.Id, p.Status)).ToList());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.SetProductSaleStatusAsync(connection, before[0].Id, PlatformSaleStatus.Unknown, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.ReadMenuAsync(Connection(platform: ProviderPlatform.Yemeksepeti), Ct));
    }

    // ---- Yemeksepeti (WAS-334) ------------------------------------------------------------------------------------------

    [Fact]
    public async Task YemeksepetiBranch_StartsOpen_OffersReasonsAndDurations_AndATimedCloseEndsByItself()
    {
        var clock = new LimiterClock();
        var client = new MockYemeksepetiStoreClient(clock);
        var credentials = new CountingCredentials();
        var connection = Connection(credentials, platform: ProviderPlatform.Yemeksepeti);

        var first = await client.ReadBranchAsync(connection, Ct);
        Assert.Equal(PlatformBranchStatus.Open, first.Value!.Status);
        Assert.True(first.Value.Availability!.Changeable);
        Assert.Null(first.Value.Availability.ClosedReason);
        Assert.Equal(MockYemeksepetiStoreClient.OfferedReasons, first.Value.Availability.CloseReasons);
        Assert.Equal(MockYemeksepetiStoreClient.OfferedClosings, first.Value.Availability.Closings);

        var close = new PlatformBranchClose(PlatformBranchCloseReason.BusyKitchen, new PlatformBranchClosing(PlatformBranchClosingKind.ForMinutes, 30));
        Assert.True((await client.CloseBranchAsync(connection, close, Ct)).IsSuccess);
        var closed = (await client.ReadBranchAsync(connection, Ct)).Value!;
        Assert.Equal(PlatformBranchStatus.Closed, closed.Status);
        Assert.Equal(PlatformBranchCloseReason.BusyKitchen, closed.Availability!.ClosedReason);
        Assert.Equal(clock.Now.AddMinutes(30), closed.Availability.ClosedUntil);

        clock.Now = clock.Now.AddMinutes(30);
        Assert.Equal(PlatformBranchStatus.Open, (await client.ReadBranchAsync(connection, Ct)).Value!.Status);
        Assert.Equal(0, credentials.Calls);
    }

    [Fact]
    public async Task YemeksepetiBranch_APlainCloseOrACloseNotOffered_IsRefused_AndOpenWorks()
    {
        var client = new MockYemeksepetiStoreClient();
        var connection = Connection(platform: ProviderPlatform.Yemeksepeti);

        await Assert.ThrowsAsync<ArgumentException>(() => client.SetBranchStatusAsync(connection, PlatformBranchStatus.Closed, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CloseBranchAsync(
            connection,
            new PlatformBranchClose(PlatformBranchCloseReason.Unreachable, new PlatformBranchClosing(PlatformBranchClosingKind.UntilReopened)),
            Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => client.ReadBranchAsync(Connection(), Ct));

        Assert.True((await client.CloseBranchAsync(
            connection,
            new PlatformBranchClose(PlatformBranchCloseReason.Other, new PlatformBranchClosing(PlatformBranchClosingKind.UntilReopened)),
            Ct)).IsSuccess);
        Assert.True((await client.SetBranchStatusAsync(connection, PlatformBranchStatus.Open, Ct)).IsSuccess);
        Assert.Equal(PlatformBranchStatus.Open, (await client.ReadBranchAsync(connection, Ct)).Value!.Status);
    }

    private static PlatformSaleStatus StatusOf(PlatformCallResult<PlatformMenu> menu, string productId) =>
        menu.Value!.Products.Single(p => p.Id == productId).Status;

    private static ProviderConnectionContext Connection(
        IProviderCredentialSource? credentials = null,
        Guid? connectionId = null,
        string storeId = "store-1",
        ProviderPlatform platform = ProviderPlatform.TrendyolYemek) =>
        new(
            connectionId ?? Guid.NewGuid(),
            platform,
            storeId,
            "supplier-1",
            "executor@example.invalid",
            isActive: true,
            credentials ?? new CountingCredentials());

    private sealed class CountingCredentials : IProviderCredentialSource
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<ProviderCredentials> GetCredentialsAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new ProviderCredentials("key", "secret"));
        }
    }
}
