using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.PlatformConnections;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Email;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Tenant;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The store lock and store change requests of WAS-347 over a SQLite CentralDb and SQLite tenant databases: after a
/// connection's first connection the restaurant cannot change its store, a store change is a request the Wasla team
/// applies or turns down, each tenant sees and changes only its own, and applying keeps the store rules of WAS-241.
/// Synthetic values only; SQLite does not prove SQL Server locking.
/// </summary>
public sealed class StoreChangeRequestServiceTests : IDisposable
{
    private const string Link = "https://www.yemeksepeti.com/restaurant/ab12/ornek-lokanta";
    private const string NewLink = "https://www.yemeksepeti.com/restaurant/cd34/ornek-lokanta-kadikoy";
    private const string SupportAddress = "destek@wasla.test";
    private static readonly DateTime Synced = new(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);

    private readonly TenantSessionStorage _storage = new();
    private readonly RecordingTenantDbFactory _tenants;
    private readonly RecordingEmailSender _emails = new();

    public StoreChangeRequestServiceTests() => _tenants = _storage.OpenTenants();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _tenants.Dispose();
        _storage.Dispose();
    }

    [Fact]
    public async Task BeforeItsFirstSuccessfulCheck_TheRestaurantChangesTheStoreItself_AndNoRequestIsNeeded()
    {
        var id = SeedTrendyol(_storage.AlphaId, synced: false);

        var request = await Requests().RequestAsync(_storage.AlphaId, id, null, Ask("TY-STORE-2"), Ct);
        var edit = await Connections().UpdateAsync(_storage.AlphaId, id, Edit("TY-STORE-2", "SUP-2"), Ct);

        Assert.Equal(StoreChangeRequestError.NotLocked, request.Error);
        Assert.True(edit.Succeeded);
        Assert.Equal(("TY-STORE-2", "SUP-2"), Store(_storage.AlphaId, id));
        Assert.False((await Connections().GetByIdAsync(_storage.AlphaId, id, Ct))!.StoreLocked);
        Assert.Empty(StoredRequests());
    }

    [Theory]
    [InlineData("TY-STORE-2", null)]
    [InlineData("TY-STORE-1", "SUP-2")]
    [InlineData("TY-STORE-1", "")]
    public async Task AfterItsFirstSuccessfulCheck_AnEditThatChangesTheStore_IsRefused_AndNothingIsWritten(string storeId, string? supplierId)
    {
        var id = SeedTrendyol(_storage.AlphaId, synced: true);

        var result = await Connections().UpdateAsync(_storage.AlphaId, id, Edit(storeId, supplierId, apiKey: "new-key"), Ct);

        Assert.False(result.Succeeded);
        Assert.Equal("StoreLocked", result.ErrorCode);
        Assert.Equal(PlatformStoreLockRules.StoreLockedKey, result.ErrorMessage);
        var stored = Connection(_storage.AlphaId, id);
        Assert.Equal(("TY-STORE-1", "SUP-1"), (stored.StoreId, stored.SupplierId));
        // Nothing of the refused edit was written, the credential it carried included.
        Assert.Equal("old-key", stored.EncryptedApiKey);
        Assert.True((await Connections().GetByIdAsync(_storage.AlphaId, id, Ct))!.StoreLocked);
    }

    [Fact]
    public async Task ALockedConnection_KeepsItsCredentialsEditable_AndTheSameStoreSentBackIsNoChange()
    {
        var id = SeedTrendyol(_storage.AlphaId, synced: true, storeId: "00123");

        // The read-only fields post the store back; "123" names the same store as "00123" (WAS-241's comparison).
        var result = await Connections().UpdateAsync(_storage.AlphaId, id, Edit("123", "SUP-1", apiKey: "new-key", apiSecret: "new-secret"), Ct);

        Assert.True(result.Succeeded);
        var stored = Connection(_storage.AlphaId, id);
        Assert.Equal(("00123", "SUP-1"), (stored.StoreId, stored.SupplierId));
        Assert.Equal(("new-key", "new-secret"), (stored.EncryptedApiKey, stored.EncryptedApiSecret));
    }

    [Fact]
    public async Task ALockedConnection_SendsARequest_AndTheWaslaTeamIsEmailedAtBothAddresses()
    {
        var id = SeedTrendyol(_storage.AlphaId, synced: true);
        var userId = Guid.NewGuid();

        var result = await Requests().RequestAsync(_storage.AlphaId, id, userId, Ask("TY-STORE-2", "SUP-2", "Şubemiz taşındı"), Ct);

        Assert.True(result.Succeeded);
        var stored = Assert.Single(StoredRequests());
        Assert.Equal((_storage.AlphaId, id, FoodPlatform.TrendyolYemek, StoreChangeRequestStatus.Open), (stored.TenantId, stored.ConnectionId, stored.Platform, stored.Status));
        Assert.Equal(("TY-STORE-1", "SUP-1"), (stored.CurrentStoreId, stored.CurrentSupplierId));
        Assert.Equal(("TY-STORE-2", "SUP-2"), (stored.RequestedStoreId, stored.RequestedSupplierId));
        Assert.Equal(("Şubemiz taşındı", userId), (stored.Reason, stored.RequestedByUserId!.Value));
        // The connection itself is untouched until the team applies the request.
        Assert.Equal(("TY-STORE-1", "SUP-1"), Store(_storage.AlphaId, id));

        Assert.Equal(new[] { SupportAddress, StoreChangeRequestEmailFactory.OwnerRecipient }, _emails.Sent.Select(m => m.ToEmail).ToArray());
        Assert.All(_emails.Sent, message =>
        {
            Assert.Equal(EmailSenderProfile.Support, message.SenderProfile);
            Assert.True(message.IsSensitive);
            Assert.Contains("Restaurant alpha", message.Subject);
            Assert.Contains("TY-STORE-2", message.TextBody);
            Assert.Contains("TY-STORE-1", message.TextBody);
            Assert.Contains("Şubemiz taşındı", message.TextBody);
            Assert.Contains($"/admin/store-change-requests/{stored.Id}", message.TextBody);
            Assert.DoesNotContain("old-key", message.TextBody);
            Assert.DoesNotContain("old-key", message.HtmlBody);
        });

        var latest = await Requests().GetLatestAsync(_storage.AlphaId, id, Ct);
        Assert.NotNull(latest);
        Assert.True(latest.IsOpen);
        Assert.Equal("TY-STORE-2", latest.RequestedStore);
    }

    [Fact]
    public async Task ASecondRequest_WhileOneIsOpen_IsRefused_AndTheSameStoreIsNotARequest()
    {
        var id = SeedTrendyol(_storage.AlphaId, synced: true);
        await Requests().RequestAsync(_storage.AlphaId, id, null, Ask("TY-STORE-2"), Ct);

        var second = await Requests().RequestAsync(_storage.AlphaId, id, null, Ask("TY-STORE-3"), Ct);
        Assert.Equal(StoreChangeRequestError.AlreadyOpen, second.Error);
        Assert.Single(StoredRequests());

        // The database refuses a second open request of the tenant and platform, whatever writes it.
        await using (var central = _storage.Central.CreateContext())
        {
            central.StoreChangeRequests.Add(NewRequest(_storage.AlphaId, id));
            await Assert.ThrowsAsync<DbUpdateException>(() => central.SaveChangesAsync(Ct));
        }

        await Requests().WithdrawAsync(_storage.AlphaId, id, Ct);
        var same = await Requests().RequestAsync(_storage.AlphaId, id, null, Ask(" TY-STORE-1 "), Ct);
        Assert.Equal(StoreChangeRequestError.SameStore, same.Error);
    }

    [Theory]
    [InlineData("", "a reason", "Validation.StoreIdRequired")]
    [InlineData("TY-STORE-2", "", StoreChangeRequestService.ReasonRequiredKey)]
    [InlineData("TY-STORE-2", "LONG", StoreChangeRequestService.ReasonTooLongKey)]
    public async Task AMissingOrTooLongField_IsRefusedWithItsMessage_AndNothingIsStored(string storeId, string reason, string key)
    {
        var id = SeedTrendyol(_storage.AlphaId, synced: true);

        var result = await Requests().RequestAsync(
            _storage.AlphaId, id, null, new StoreChangeRequestInput(storeId, null, null, reason == "LONG" ? new string('x', 501) : reason), Ct);

        Assert.Equal((StoreChangeRequestError.Invalid, key), (result.Error, result.MessageKey));
        Assert.Empty(StoredRequests());
        Assert.Empty(_emails.Sent);
    }

    [Fact]
    public async Task AFailedEmail_DoesNotFailTheRequest()
    {
        var id = SeedTrendyol(_storage.AlphaId, synced: true);
        _emails.Fail = true;

        var result = await Requests().RequestAsync(_storage.AlphaId, id, null, Ask("TY-STORE-2"), Ct);

        Assert.True(result.Succeeded);
        Assert.Equal(StoreChangeRequestStatus.Open, Assert.Single(StoredRequests()).Status);
    }

    [Fact]
    public async Task TheRestaurant_WithdrawsItsOpenRequest_AndThenHasNoneToWithdraw()
    {
        var id = SeedTrendyol(_storage.AlphaId, synced: true);
        await Requests().RequestAsync(_storage.AlphaId, id, null, Ask("TY-STORE-2"), Ct);

        var first = await Requests().WithdrawAsync(_storage.AlphaId, id, Ct);
        var again = await Requests().WithdrawAsync(_storage.AlphaId, id, Ct);

        Assert.True(first.Succeeded);
        Assert.Equal(StoreChangeRequestError.NoOpenRequest, again.Error);
        var stored = Assert.Single(StoredRequests());
        Assert.Equal(StoreChangeRequestStatus.Withdrawn, stored.Status);
        Assert.NotNull(stored.WithdrawnAtUtc);
        // A withdrawn request is no longer the team's to decide.
        Assert.Equal(AdminStoreChangeResult.NotOpen, await Admin().ApplyAsync(stored.Id, Guid.NewGuid(), Ct));
        Assert.Equal(("TY-STORE-1", "SUP-1"), Store(_storage.AlphaId, id));
    }

    [Fact]
    public async Task AnotherTenant_CannotSeeSendOrWithdrawForAConnectionThatIsNotItsOwn()
    {
        var alphaConnection = SeedTrendyol(_storage.AlphaId, synced: true);
        await Requests().RequestAsync(_storage.AlphaId, alphaConnection, null, Ask("TY-STORE-2"), Ct);

        // Beta knows Alpha's connection id; it is not Beta's.
        Assert.Null(await Requests().GetContextAsync(_storage.BetaId, alphaConnection, Ct));
        Assert.Null(await Requests().GetLatestAsync(_storage.BetaId, alphaConnection, Ct));
        Assert.Equal(StoreChangeRequestError.NotFound, (await Requests().RequestAsync(_storage.BetaId, alphaConnection, null, Ask("TY-STORE-9"), Ct)).Error);
        Assert.Equal(StoreChangeRequestError.NoOpenRequest, (await Requests().WithdrawAsync(_storage.BetaId, alphaConnection, Ct)).Error);

        var stored = Assert.Single(StoredRequests());
        Assert.Equal((_storage.AlphaId, StoreChangeRequestStatus.Open), (stored.TenantId, stored.Status));
    }

    [Fact]
    public async Task ATenantNotAssignedToOrders_IsAnsweredAsNotFound()
    {
        var id = SeedTrendyol(_storage.AlphaId, synced: true);
        await using (var central = _storage.Central.CreateContext())
            await central.Tenants.Where(t => t.Id == _storage.AlphaId).ExecuteUpdateAsync(s => s.SetProperty(t => t.Product, TenantProduct.MovingToPos), Ct);

        Assert.Null(await Requests().GetContextAsync(_storage.AlphaId, id, Ct));
        Assert.Equal(StoreChangeRequestError.NotFound, (await Requests().RequestAsync(_storage.AlphaId, id, null, Ask("TY-STORE-2"), Ct)).Error);
        Assert.Empty(StoredRequests());
    }

    [Fact]
    public async Task RemovingTheConnection_WithdrawsItsOpenRequest_AndTheRestaurantMayConnectAnyStoreAgain()
    {
        var id = SeedTrendyol(_storage.AlphaId, synced: true);
        await Requests().RequestAsync(_storage.AlphaId, id, null, Ask("TY-STORE-2"), Ct);

        Assert.True(await Connections().RemoveAsync(_storage.AlphaId, id, Ct));
        var created = await Connections().CreateAsync(
            _storage.AlphaId, new CreatePlatformConnectionCommand(FoodPlatform.TrendyolYemek, "TY-STORE-7", "key", "secret", "SUP-7"), Ct);

        Assert.Equal(StoreChangeRequestStatus.Withdrawn, Assert.Single(StoredRequests()).Status);
        // Removing and connecting again stays the restaurant's own step, with any store (owner decision, 2026-12-24).
        Assert.True(created.Succeeded);
        Assert.Equal(("TY-STORE-7", "SUP-7"), Store(_storage.AlphaId, created.Id!.Value));
    }

    [Fact]
    public async Task AnOpenRequestOfARemovedConnection_NeverBlocksTheNewConnectionsRequest()
    {
        var old = SeedTrendyol(_storage.AlphaId, synced: true);
        await Requests().RequestAsync(_storage.AlphaId, old, null, Ask("TY-STORE-2"), Ct);
        // The removal's withdrawal failed: the connection is gone, its request still open.
        _tenants.Execute(_storage.AlphaId, "DELETE FROM \"PlatformConnections\"");
        var current = SeedTrendyol(_storage.AlphaId, synced: true, storeId: "TY-STORE-5");

        var result = await Requests().RequestAsync(_storage.AlphaId, current, null, Ask("TY-STORE-6"), Ct);

        Assert.True(result.Succeeded);
        var requests = StoredRequests().ToDictionary(r => r.ConnectionId);
        Assert.Equal(StoreChangeRequestStatus.Withdrawn, requests[old].Status);
        Assert.Equal(StoreChangeRequestStatus.Open, requests[current].Status);
    }

    [Fact]
    public async Task ApplyingATrendyolRequest_ChangesTheStore_KeepsTheConnection_AndEarlierOrdersAndCommandsKeepTheirStore()
    {
        var id = SeedTrendyol(_storage.AlphaId, synced: true);
        var earlier = SeedOrder(_storage.AlphaId, "pkg-1", "TY-STORE-1", "SUP-1");
        await Requests().RequestAsync(_storage.AlphaId, id, null, Ask("TY-STORE-2", "SUP-2"), Ct);
        var request = Assert.Single(StoredRequests());
        var admin = Guid.NewGuid();

        var result = await Admin().ApplyAsync(request.Id, admin, Ct);

        Assert.Equal(AdminStoreChangeResult.Done, result);
        var connection = Connection(_storage.AlphaId, id);
        Assert.Equal((id, "TY-STORE-2", "SUP-2"), (connection.Id, connection.StoreId, connection.SupplierId));
        Assert.Equal(("old-key", "old-secret", Synced), (connection.EncryptedApiKey, connection.EncryptedApiSecret, DateTime.SpecifyKind(connection.LastSuccessfulSync!.Value, DateTimeKind.Utc)));
        var applied = Assert.Single(StoredRequests());
        Assert.Equal((StoreChangeRequestStatus.Applied, admin), (applied.Status, applied.DecidedByAdminUserId!.Value));
        Assert.NotNull(applied.DecidedAtUtc);

        // WAS-241: the earlier order keeps its store, so no action is sent for it with the new store's identity, and a
        // branch or menu command recorded under the earlier store no longer matches (PlatformCommand.StoreChanged).
        var order = ReadOrder(_storage.AlphaId, earlier);
        Assert.Equal(("TY-STORE-1", "SUP-1"), (order.StoreId, order.SupplierId));
        Assert.Equal(OrderStoreMatch.Different, OrderStoreIdentity.Compare(order, connection));
        Assert.False(OrderStoreIdentity.SameStore(request.CurrentStoreId, request.CurrentSupplierId, connection));

        // The restaurant sees it applied; the connection stays locked.
        var latest = await Requests().GetLatestAsync(_storage.AlphaId, id, Ct);
        Assert.Equal(StoreChangeRequestStatus.Applied, latest!.Status);
        Assert.True((await Connections().GetByIdAsync(_storage.AlphaId, id, Ct))!.StoreLocked);
    }

    [Fact]
    public async Task ApplyingWithoutANewSupplier_KeepsTheCurrentOne()
    {
        var id = SeedTrendyol(_storage.AlphaId, synced: true);
        await Requests().RequestAsync(_storage.AlphaId, id, null, Ask("TY-STORE-2"), Ct);

        Assert.Equal(AdminStoreChangeResult.Done, await Admin().ApplyAsync(Assert.Single(StoredRequests()).Id, Guid.NewGuid(), Ct));

        Assert.Equal(("TY-STORE-2", "SUP-1"), Store(_storage.AlphaId, id));
    }

    [Fact]
    public async Task TurningARequestDown_NeedsANote_TheRestaurantSeesIt_AndADecidedRequestIsNotDecidedAgain()
    {
        var id = SeedTrendyol(_storage.AlphaId, synced: true);
        await Requests().RequestAsync(_storage.AlphaId, id, null, Ask("TY-STORE-2"), Ct);
        var requestId = Assert.Single(StoredRequests()).Id;

        Assert.Equal(AdminStoreChangeResult.NoteRequired, await Admin().DeclineAsync(requestId, Guid.NewGuid(), "  ", Ct));
        Assert.Equal(AdminStoreChangeResult.NoteTooLong, await Admin().DeclineAsync(requestId, Guid.NewGuid(), new string('n', 501), Ct));
        Assert.Equal(StoreChangeRequestStatus.Open, Assert.Single(StoredRequests()).Status);

        Assert.Equal(AdminStoreChangeResult.Done, await Admin().DeclineAsync(requestId, Guid.NewGuid(), "Bu mağaza size ait görünmüyor.", Ct));
        Assert.Equal(AdminStoreChangeResult.NotOpen, await Admin().ApplyAsync(requestId, Guid.NewGuid(), Ct));
        Assert.Equal(AdminStoreChangeResult.NotOpen, await Admin().DeclineAsync(requestId, Guid.NewGuid(), "again", Ct));
        Assert.Equal(AdminStoreChangeResult.NotFound, await Admin().ApplyAsync(Guid.NewGuid(), Guid.NewGuid(), Ct));

        var latest = await Requests().GetLatestAsync(_storage.AlphaId, id, Ct);
        Assert.Equal((StoreChangeRequestStatus.Declined, "Bu mağaza size ait görünmüyor."), (latest!.Status, latest.DecisionNote));
        Assert.Equal(("TY-STORE-1", "SUP-1"), Store(_storage.AlphaId, id));
    }

    [Fact]
    public async Task ApplyingAfterTheConnectionWasRemovedOrItsStoreMoved_ChangesNothing_AndTheRequestStaysOpen()
    {
        var id = SeedTrendyol(_storage.AlphaId, synced: true);
        await Requests().RequestAsync(_storage.AlphaId, id, null, Ask("TY-STORE-2"), Ct);
        var requestId = Assert.Single(StoredRequests()).Id;

        _tenants.Seed(_storage.AlphaId, db => db.PlatformConnections.Single(c => c.Id == id).StoreId = "TY-STORE-9");
        Assert.Equal(AdminStoreChangeResult.StoreMoved, await Admin().ApplyAsync(requestId, Guid.NewGuid(), Ct));
        Assert.Equal("TY-STORE-9", Store(_storage.AlphaId, id).StoreId);

        _tenants.Execute(_storage.AlphaId, "DELETE FROM \"PlatformConnections\"");
        Assert.Equal(AdminStoreChangeResult.ConnectionGone, await Admin().ApplyAsync(requestId, Guid.NewGuid(), Ct));
        Assert.Equal(StoreChangeRequestStatus.Open, Assert.Single(StoredRequests()).Status);
    }

    [Fact]
    public async Task AnAttemptThatChangedTheStoreButNotTheRequest_IsFinishedByApplyingAgain()
    {
        var id = SeedTrendyol(_storage.AlphaId, synced: true);
        await Requests().RequestAsync(_storage.AlphaId, id, null, Ask("TY-STORE-2", "SUP-2"), Ct);
        _tenants.Seed(_storage.AlphaId, db =>
        {
            var connection = db.PlatformConnections.Single(c => c.Id == id);
            connection.StoreId = "TY-STORE-2";
            connection.SupplierId = "SUP-2";
        });

        Assert.Equal(AdminStoreChangeResult.Done, await Admin().ApplyAsync(Assert.Single(StoredRequests()).Id, Guid.NewGuid(), Ct));

        Assert.Equal(StoreChangeRequestStatus.Applied, Assert.Single(StoredRequests()).Status);
        Assert.Equal(("TY-STORE-2", "SUP-2"), Store(_storage.AlphaId, id));
    }

    [Fact]
    public async Task AStoreWriteThatFails_OpensTheRequestAgain()
    {
        var id = SeedTrendyol(_storage.AlphaId, synced: true);
        await Requests().RequestAsync(_storage.AlphaId, id, null, Ask("TY-STORE-2"), Ct);
        var requestId = Assert.Single(StoredRequests()).Id;
        var opened = 0;
        _tenants.Override(_storage.AlphaId, _ => ++opened == 1
            ? Task.FromResult(new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(_tenants.ConnectionStringFor(_storage.AlphaId)).Options))
            : throw new InvalidOperationException("Synthetic tenant database failure."));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Admin().ApplyAsync(requestId, Guid.NewGuid(), Ct));

        var stored = Assert.Single(StoredRequests());
        Assert.Equal(StoreChangeRequestStatus.Open, stored.Status);
        Assert.Null(stored.DecidedAtUtc);
        Assert.Null(stored.DecidedByAdminUserId);
    }

    [Fact]
    public async Task AYemeksepetiConnection_IsLockedOnceMapped_AndItsRequestCarriesTheNewLink_NeverTheRemoteId()
    {
        Assert.True((await Yemeksepeti().RequestAsync(_storage.AlphaId, Link, Ct)).Succeeded);
        var connectionId = Connection(_storage.AlphaId, FoodPlatform.Yemeksepeti).Id;

        // Before mapping the restaurant corrects its link itself.
        Assert.Equal(StoreChangeRequestError.NotLocked, (await Requests().RequestAsync(_storage.AlphaId, connectionId, null, AskYemeksepeti(NewLink), Ct)).Error);

        await SetSetupStatusAsync(YemeksepetiLinkStatus.AwaitingFirstOrder);
        var context = await Requests().GetContextAsync(_storage.AlphaId, connectionId, Ct);
        Assert.True(context!.StoreLocked);
        Assert.Equal((string.Empty, Link), (context.CurrentStoreId, context.CurrentReference));
        Assert.Equal(StoreChangeRequestError.SameStore, (await Requests().RequestAsync(_storage.AlphaId, connectionId, null, AskYemeksepeti("AB12"), Ct)).Error);
        Assert.Equal(
            (StoreChangeRequestError.Invalid, "PlatformConnections.Yemeksepeti.Error.NotRecognised"),
            ((await Requests().RequestAsync(_storage.AlphaId, connectionId, null, AskYemeksepeti("https://example.test/x"), Ct)).Error,
             (await Requests().RequestAsync(_storage.AlphaId, connectionId, null, AskYemeksepeti("https://example.test/x"), Ct)).MessageKey));

        var result = await Requests().RequestAsync(_storage.AlphaId, connectionId, null, AskYemeksepeti(NewLink), Ct);

        Assert.True(result.Succeeded);
        var stored = Assert.Single(StoredRequests());
        Assert.Equal(("wasla-alpha", Link), (stored.CurrentStoreId, stored.CurrentReference));
        Assert.Equal(("cd34", NewLink, (string?)null), (stored.RequestedStoreId, stored.RequestedReference, stored.RequestedSupplierId));
        var latest = await Requests().GetLatestAsync(_storage.AlphaId, connectionId, Ct);
        Assert.Equal(NewLink, latest!.RequestedStore);
        Assert.All(_emails.Sent, m => Assert.Contains(NewLink, m.TextBody));
    }

    [Fact]
    public async Task ApplyingAYemeksepetiRequest_StartsANewSetupWithANewRemoteId_AndRetiresTheOldOne()
    {
        Assert.True((await Yemeksepeti().RequestAsync(_storage.AlphaId, Link, Ct)).Succeeded);
        var connectionId = Connection(_storage.AlphaId, FoodPlatform.Yemeksepeti).Id;
        await SetSetupStatusAsync(YemeksepetiLinkStatus.Connected);
        var earlier = SeedOrder(_storage.AlphaId, "ys-1", "wasla-alpha", null, FoodPlatform.Yemeksepeti);
        await Requests().RequestAsync(_storage.AlphaId, connectionId, null, AskYemeksepeti(NewLink), Ct);

        var result = await Admin().ApplyAsync(Assert.Single(StoredRequests()).Id, Guid.NewGuid(), Ct);

        Assert.Equal(AdminStoreChangeResult.Done, result);
        var setups = Setups();
        var old = Assert.Single(setups, s => s.RemoteId == "wasla-alpha");
        Assert.NotNull(old.RetiredAtUtc);
        var fresh = Assert.Single(setups, s => s.RetiredAtUtc == null);
        Assert.Equal(("wasla-alpha-2", NewLink, "cd34", YemeksepetiLinkStatus.Requested), (fresh.RemoteId, fresh.RestaurantReference, fresh.VendorCode, fresh.Status));
        var connection = Connection(_storage.AlphaId, FoodPlatform.Yemeksepeti);
        Assert.Equal((connectionId, "wasla-alpha-2"), (connection.Id, connection.StoreId));
        Assert.Equal(OrderStoreMatch.Different, OrderStoreIdentity.Compare(ReadOrder(_storage.AlphaId, earlier), connection));

        // The restaurant's page follows the new setup; the restaurant may correct the new link until it is mapped.
        var view = await Yemeksepeti().GetAsync(_storage.AlphaId, Ct);
        Assert.Equal((NewLink, YemeksepetiLinkStatus.Requested), (view!.Setup!.RestaurantReference, view.Setup.Status));
        Assert.False((await Requests().GetContextAsync(_storage.AlphaId, connectionId, Ct))!.StoreLocked);
    }

    [Fact]
    public async Task ApplyingAYemeksepetiRequestAfterTheConnectionWasRemoved_LeavesNoNewSetup()
    {
        Assert.True((await Yemeksepeti().RequestAsync(_storage.AlphaId, Link, Ct)).Succeeded);
        var connectionId = Connection(_storage.AlphaId, FoodPlatform.Yemeksepeti).Id;
        await SetSetupStatusAsync(YemeksepetiLinkStatus.AwaitingFirstOrder);
        await Requests().RequestAsync(_storage.AlphaId, connectionId, null, AskYemeksepeti(NewLink), Ct);
        _tenants.Execute(_storage.AlphaId, "DELETE FROM \"PlatformConnections\"");

        Assert.Equal(AdminStoreChangeResult.ConnectionGone, await Admin().ApplyAsync(Assert.Single(StoredRequests()).Id, Guid.NewGuid(), Ct));

        var setup = Assert.Single(Setups());
        Assert.Equal("wasla-alpha", setup.RemoteId);
        Assert.Equal(StoreChangeRequestStatus.Open, Assert.Single(StoredRequests()).Status);
    }

    [Fact]
    public async Task TheTeamList_ShowsOpenRequestsFirst_WithTheRestaurant()
    {
        var alpha = SeedTrendyol(_storage.AlphaId, synced: true);
        var beta = SeedTrendyol(_storage.BetaId, synced: true);
        await Requests().RequestAsync(_storage.AlphaId, alpha, null, Ask("TY-STORE-2"), Ct);
        await Admin().DeclineAsync(Assert.Single(StoredRequests()).Id, Guid.NewGuid(), "no", Ct);
        await Requests().RequestAsync(_storage.BetaId, beta, null, Ask("TY-STORE-3"), Ct);

        var list = await Admin().ListAsync(50, Ct);

        Assert.Equal(new[] { StoreChangeRequestStatus.Open, StoreChangeRequestStatus.Declined }, list.Select(r => r.Status).ToArray());
        Assert.Equal(("Restaurant beta", "beta"), (list[0].TenantName, list[0].TenantSlug));
        Assert.All(list, r => Assert.Equal(DateTimeKind.Utc, r.RequestedAtUtc.Kind));
    }

    private StoreChangeRequestService Requests()
    {
        var central = _storage.Central.CreateContext();
        var options = Options.Create(new EmailOptions
        {
            Senders = new EmailSendersOptions
            {
                Support = new EmailSenderOptions { FromEmail = SupportAddress, FromName = "Wasla Destek" },
                Info = new EmailSenderOptions { FromEmail = "info@wasla.test", FromName = "Wasla" }
            }
        });
        return new StoreChangeRequestService(
            central,
            _tenants,
            new TenantProductReader(central),
            new StoreChangeRequestEmailFactory(new EmailTemplateRenderer(), options),
            _emails,
            TimeProvider.System,
            NullLogger<StoreChangeRequestService>.Instance);
    }

    private CentralAdminStoreChangeRequestService Admin() =>
        new(_storage.Central.CreateContext(), _tenants, TimeProvider.System, NullLogger<CentralAdminStoreChangeRequestService>.Instance);

    private PlatformConnectionService Connections()
    {
        var central = _storage.Central.CreateContext();
        return new PlatformConnectionService(
            _tenants,
            new PassthroughSecrets(),
            new CreatePlatformConnectionCommandValidator(),
            new TenantProductReader(central),
            new YemeksepetiSetupRetirement(central, TimeProvider.System, NullLogger<YemeksepetiSetupRetirement>.Instance),
            new StoreChangeRequestClosure(central, TimeProvider.System, NullLogger<StoreChangeRequestClosure>.Instance));
    }

    private YemeksepetiConnectionService Yemeksepeti()
    {
        var central = _storage.Central.CreateContext();
        return new YemeksepetiConnectionService(
            central, _tenants, new TenantProductReader(central), TimeProvider.System, NullLogger<YemeksepetiConnectionService>.Instance);
    }

    private static StoreChangeRequestInput Ask(string storeId, string? supplierId = null, string reason = "Şube değişti") =>
        new(storeId, supplierId, null, reason);

    private static StoreChangeRequestInput AskYemeksepeti(string reference) => new(null, null, reference, "Şube değişti");

    private static UpdatePlatformConnectionCommand Edit(string storeId, string? supplierId, string? apiKey = null, string? apiSecret = null) =>
        new(FoodPlatform.TrendyolYemek, storeId, null, supplierId, apiKey, apiSecret);

    private Guid SeedTrendyol(Guid tenantId, bool synced, string storeId = "TY-STORE-1")
    {
        var connection = new PlatformConnection
        {
            Platform = FoodPlatform.TrendyolYemek,
            StoreId = storeId,
            SupplierId = "SUP-1",
            EncryptedApiKey = "old-key",
            EncryptedApiSecret = "old-secret",
            IsActive = true,
            LastSyncAttempt = synced ? Synced : null,
            LastSuccessfulSync = synced ? Synced : null,
            CreatedAt = Synced.AddDays(-1),
            UpdatedAt = Synced.AddDays(-1)
        };
        _tenants.Seed(tenantId, db => db.PlatformConnections.Add(connection));
        return connection.Id;
    }

    private Guid SeedOrder(Guid tenantId, string externalOrderId, string storeId, string? supplierId, FoodPlatform platform = FoodPlatform.TrendyolYemek)
    {
        var order = new Order
        {
            Platform = platform,
            ExternalOrderId = externalOrderId,
            ExternalOrderCode = externalOrderId,
            IdempotencyKey = $"{platform}:{externalOrderId}",
            StoreId = storeId,
            SupplierId = supplierId,
            CustomerName = "Synthetic",
            InternalStatus = OrderStatus.New,
            RawPayloadJson = "{}",
            ReceivedAt = Synced
        };
        _tenants.Seed(tenantId, db => db.Orders.Add(order));
        return order.Id;
    }

    private async Task SetSetupStatusAsync(YemeksepetiLinkStatus status)
    {
        await using var central = _storage.Central.CreateContext();
        await central.YemeksepetiRestaurantLinks
            .Where(l => l.RetiredAtUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.Status, status).SetProperty(l => l.MappedAtUtc, DateTime.UtcNow), Ct);
    }

    private static StoreChangeRequest NewRequest(Guid tenantId, Guid connectionId) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenantId,
        Platform = FoodPlatform.TrendyolYemek,
        ConnectionId = connectionId,
        CurrentStoreId = "TY-STORE-1",
        RequestedStoreId = "TY-STORE-8",
        Reason = "synthetic",
        Status = StoreChangeRequestStatus.Open,
        RequestedAtUtc = DateTime.UtcNow,
        UpdatedAtUtc = DateTime.UtcNow
    };

    private List<StoreChangeRequest> StoredRequests()
    {
        using var central = _storage.Central.CreateContext();
        return central.StoreChangeRequests.AsNoTracking().ToList();
    }

    private List<YemeksepetiRestaurantLink> Setups()
    {
        using var central = _storage.Central.CreateContext();
        return central.YemeksepetiRestaurantLinks.AsNoTracking().ToList();
    }

    private PlatformConnection Connection(Guid tenantId, Guid id)
    {
        using var db = _tenants.CreateAsync(tenantId, CancellationToken.None).GetAwaiter().GetResult();
        return db.PlatformConnections.AsNoTracking().Single(c => c.Id == id);
    }

    private PlatformConnection Connection(Guid tenantId, FoodPlatform platform)
    {
        using var db = _tenants.CreateAsync(tenantId, CancellationToken.None).GetAwaiter().GetResult();
        return db.PlatformConnections.AsNoTracking().Single(c => c.Platform == platform);
    }

    private (string StoreId, string? SupplierId) Store(Guid tenantId, Guid id)
    {
        var connection = Connection(tenantId, id);
        return (connection.StoreId, connection.SupplierId);
    }

    private Order ReadOrder(Guid tenantId, Guid id)
    {
        using var db = _tenants.CreateAsync(tenantId, CancellationToken.None).GetAwaiter().GetResult();
        return db.Orders.AsNoTracking().Single(o => o.Id == id);
    }

    private sealed class RecordingEmailSender : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];

        public bool Fail { get; set; }

        public Task SendAsync(EmailMessage message, CancellationToken ct)
        {
            if (Fail)
                throw new InvalidOperationException("Synthetic SMTP failure.");
            Sent.Add(message);
            return Task.CompletedTask;
        }
    }
}
