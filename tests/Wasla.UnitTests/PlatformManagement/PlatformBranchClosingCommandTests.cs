using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.StoreMenu;
using static Wasla.UnitTests.PlatformManagement.PlatformCommandTestKit;
using AppCloseReason = Wasla.Application.Abstractions.PlatformManagement.PlatformBranchCloseReason;
using AppClosingKind = Wasla.Application.Abstractions.PlatformManagement.PlatformBranchClosingKind;
using ProviderCloseReason = Wasla.Integrations.Platform.StoreMenu.PlatformBranchCloseReason;
using ProviderClosingKind = Wasla.Integrations.Platform.StoreMenu.PlatformBranchClosingKind;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-334: a close on a platform whose close takes a reason and a duration (Yemeksepeti) goes through the same M1 command
/// path as every branch write, with the reason and duration handed to the one write. On in-memory SQLite, with a scripted
/// branch client; nothing reaches a provider.
/// </summary>
public sealed class PlatformBranchClosingCommandTests : IDisposable
{
    private static readonly Guid Tenant = Guid.Parse("5c4e3a1b-2d3f-4e5a-9b6c-7d8e9f0a1b34");
    private static readonly Guid User = Guid.Parse("c0ffee00-0000-4000-8000-000000000334");

    private readonly InMemoryTenantDatabases _databases = new();
    private readonly ManualClock _clock = new();
    private readonly ClosingStoreClient _yemeksepeti = new();
    private readonly ScriptedStoreClient _trendyol = new();
    private readonly Guid _yemeksepetiConnection;
    private readonly Guid _trendyolConnection;

    public PlatformBranchClosingCommandTests()
    {
        _databases.CreateTenantDatabase(Tenant);
        var yemeksepeti = Connection(FoodPlatform.Yemeksepeti, storeId: "remote-1", supplierId: "chain-1");
        var trendyol = Connection();
        _yemeksepetiConnection = yemeksepeti.Id;
        _trendyolConnection = trendyol.Id;
        _databases.Seed(Tenant, db => db.PlatformConnections.AddRange(yemeksepeti, trendyol));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _databases.Dispose();

    [Fact]
    public async Task ACloseWithItsReasonAndDuration_SendsThemWithTheOneWrite_AndIsVerified()
    {
        var result = await Branch(
            _yemeksepetiConnection,
            PlatformTargetStatus.Closed,
            new PlatformBranchClosingRequest(AppCloseReason.BusyKitchen, new PlatformBranchClosingOption(AppClosingKind.ForMinutes, 60)));

        Assert.Equal(PlatformCommandAnswer.CommandRecorded, result.Answer);
        Assert.Equal(PlatformCommandStatus.Verified, result.Command!.Status);
        var close = Assert.Single(_yemeksepeti.Closes);
        Assert.Equal(new PlatformBranchClose(ProviderCloseReason.BusyKitchen, new PlatformBranchClosing(ProviderClosingKind.ForMinutes, 60)), close);
        Assert.Equal(0, _yemeksepeti.PlainWrites);
        var command = Assert.Single(Commands());
        Assert.Equal(PlatformTargetStatus.Closed, command.TargetStatus);
        Assert.Equal("chain-1", command.SupplierIdSnapshot);
    }

    [Fact]
    public async Task AnOpen_OnTheSamePlatform_NeedsNoReason()
    {
        _yemeksepeti.Status = PlatformBranchStatus.Closed;

        var result = await Branch(_yemeksepetiConnection, PlatformTargetStatus.Open);

        Assert.Equal(PlatformCommandStatus.Verified, result.Command!.Status);
        Assert.Equal(1, _yemeksepeti.PlainWrites);
        Assert.Empty(_yemeksepeti.Closes);
    }

    [Fact]
    public async Task ACloseWithoutReasonAndDuration_IsInvalid_AndNothingIsRecordedOrSent()
    {
        var result = await Branch(_yemeksepetiConnection, PlatformTargetStatus.Closed);

        Assert.Equal(PlatformCommandAnswer.InvalidRequest, result.Answer);
        Assert.Empty(Commands());
        Assert.Equal(0, _yemeksepeti.Requests);
    }

    public static TheoryData<string> Malformed => ["open-with-closing", "minutes-without-value", "unrecognized-reason", "undefined-kind"];

    [Theory]
    [MemberData(nameof(Malformed))]
    public async Task AClosingThatIsMalformedOrGoesWithAnOpen_IsInvalid_AndNothingIsRecordedOrSent(string what)
    {
        var (status, closing) = what switch
        {
            "open-with-closing" => (PlatformTargetStatus.Open, new PlatformBranchClosingRequest(AppCloseReason.Other, new PlatformBranchClosingOption(AppClosingKind.UntilReopened))),
            "minutes-without-value" => (PlatformTargetStatus.Closed, new PlatformBranchClosingRequest(AppCloseReason.Other, new PlatformBranchClosingOption(AppClosingKind.ForMinutes))),
            "unrecognized-reason" => (PlatformTargetStatus.Closed, new PlatformBranchClosingRequest(AppCloseReason.Unrecognized, new PlatformBranchClosingOption(AppClosingKind.UntilReopened))),
            _ => (PlatformTargetStatus.Closed, new PlatformBranchClosingRequest(AppCloseReason.Other, new PlatformBranchClosingOption((AppClosingKind)99)))
        };

        var result = await Branch(_yemeksepetiConnection, status, closing);

        Assert.Equal(PlatformCommandAnswer.InvalidRequest, result.Answer);
        Assert.Empty(Commands());
        Assert.Equal(0, _yemeksepeti.Requests);
    }

    [Fact]
    public async Task ACloseTheClientRefusesBeforeSending_IsCancelledAsNotSent()
    {
        // The real client refuses this way when the platform does not let the restaurant change the state, or did not
        // offer the reason or duration.
        _yemeksepeti.RefuseClose = true;

        var result = await Branch(
            _yemeksepetiConnection,
            PlatformTargetStatus.Closed,
            new PlatformBranchClosingRequest(AppCloseReason.Other, new PlatformBranchClosingOption(AppClosingKind.UntilReopened)));

        Assert.Equal(PlatformCommandStatus.Cancelled, result.Command!.Status);
        Assert.Equal(PlatformCommandOutcomes.NotSent, result.Command.Outcome);
        Assert.Equal(PlatformBranchStatus.Open, _yemeksepeti.Status);
    }

    [Fact]
    public async Task OnAPlatformWhoseCloseTakesNoReason_AClosingIsIgnored_AndThePlainCloseIsSent()
    {
        var result = await Branch(
            _trendyolConnection,
            PlatformTargetStatus.Closed,
            new PlatformBranchClosingRequest(AppCloseReason.Other, new PlatformBranchClosingOption(AppClosingKind.UntilReopened)));

        Assert.Equal(PlatformCommandStatus.Verified, result.Command!.Status);
        Assert.Equal(["branch-write", "branch-read"], _trendyol.Calls.Select(c => c.Kind));
        Assert.Equal(nameof(PlatformBranchStatus.Closed), _trendyol.Calls[0].Status);
    }

    private Task<PlatformCommandResult> Branch(Guid connectionId, PlatformTargetStatus status, PlatformBranchClosingRequest? closing = null) =>
        NewService(_databases, Gate(enabled: true, [Tenant], [Tenant]), _clock, [_yemeksepeti, _trendyol], [])
            .SetBranchStatusAsync(new PlatformBranchCommandRequest(Tenant, connectionId, User, status, "press-1", closing), Ct);

    private List<PlatformCommand> Commands()
    {
        using var db = _databases.Open(Tenant);
        return db.PlatformCommands.AsNoTracking().ToList();
    }

    /// <summary>A branch client whose close takes a reason and a duration, as Yemeksepeti's does. A write applies at once.</summary>
    private sealed class ClosingStoreClient : IPlatformStoreClient
    {
        private readonly ConcurrentQueue<PlatformBranchClose> _closes = new();
        private int _plainWrites;
        private int _requests;

        public ProviderPlatform Platform => ProviderPlatform.Yemeksepeti;

        public bool ClosingTakesDetails => true;

        public PlatformBranchStatus Status { get; set; } = PlatformBranchStatus.Open;

        public bool RefuseClose { get; set; }

        public IReadOnlyList<PlatformBranchClose> Closes => [.. _closes];

        public int PlainWrites => Volatile.Read(ref _plainWrites);

        public int Requests => Volatile.Read(ref _requests);

        public Task<PlatformCallResult<PlatformBranch>> ReadBranchAsync(ProviderConnectionContext connection, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
            return Task.FromResult(PlatformCallResult<PlatformBranch>.Success(new PlatformBranch(connection.StoreId, null, Status, null)));
        }

        public Task<PlatformCallResult> SetBranchStatusAsync(ProviderConnectionContext connection, PlatformBranchStatus status, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
            if (status != PlatformBranchStatus.Open)
                throw new ArgumentException("A close needs a reason and a duration.", nameof(status));
            Interlocked.Increment(ref _plainWrites);
            Status = status;
            return Task.FromResult(Ok);
        }

        public Task<PlatformCallResult> CloseBranchAsync(ProviderConnectionContext connection, PlatformBranchClose close, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
            if (RefuseClose)
                throw new InvalidOperationException("Not changeable; nothing was sent.");
            _closes.Enqueue(close);
            Status = PlatformBranchStatus.Closed;
            return Task.FromResult(Ok);
        }
    }
}
