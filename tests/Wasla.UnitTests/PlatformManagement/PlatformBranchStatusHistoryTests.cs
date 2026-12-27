using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.PlatformManagement;
using static Wasla.UnitTests.PlatformManagement.PlatformCommandTestKit;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-282: the branch's status history that <see cref="PlatformTargetObservationRecorder"/> keeps beside the last
/// observation, on SQLite. The races run on SQL Server in <see cref="PlatformBranchStatusHistorySqlServerTests"/>.
/// </summary>
public sealed class PlatformBranchStatusHistoryTests : IDisposable
{
    private const PlatformTargetStatus Open = PlatformTargetStatus.Open;
    private const PlatformTargetStatus Closed = PlatformTargetStatus.Closed;
    private static readonly Guid Tenant = Guid.Parse("6d1e2f3a-4b5c-4d6e-8f70-282000000011");
    private static readonly PlatformWorkingPeriodView[] Week = [new(DayOfWeek.Monday, new TimeOnly(10, 0), new TimeOnly(22, 0))];

    private readonly InMemoryTenantDatabases _databases = new();
    private readonly ManualClock _clock = new();
    private readonly Guid _connectionId;

    public PlatformBranchStatusHistoryTests()
    {
        _databases.CreateTenantDatabase(Tenant);
        var connection = Connection();
        _connectionId = connection.Id;
        _databases.Seed(Tenant, db => db.PlatformConnections.Add(connection));
    }

    public void Dispose() => _databases.Dispose();

    [Fact]
    public async Task EqualReads_AreOneStretch_AndAChangeEndsItAtTheReadThatShowedIt()
    {
        foreach (var minute in new[] { 0, 5, 10 })
            await ReadAsync(Open, minute, Week);
        await ReadAsync(Closed, 15, Week);
        await ReadAsync(Closed, 20, Week);

        var stretches = Stretches();
        Assert.Equal([(Open, 0d, 15d, false), (Closed, 15d, 20d, true)], stretches.Select(Row));
        Assert.All(stretches, s => Assert.Equal(("1 10:00-22:00", "STORE-1", FoodPlatform.TrendyolYemek, _connectionId), (s.WorkingHours, s.StoreId, s.Platform, s.ConnectionId)));
    }

    /// <summary>One missed read is ten minutes without one: that time belongs to no stretch, whatever the state was before and after.</summary>
    [Fact]
    public async Task AMissedRead_LeavesAGap_EvenWhenTheStateIsTheSame()
    {
        await ReadAsync(Open, 0);
        await ReadAsync(Open, 5);
        await ReadAsync(Open, 15);

        Assert.Equal([(Open, 0d, 5d, false), (Open, 15d, 15d, true)], Stretches().Select(Row));
    }

    [Fact]
    public async Task AReadThatIsALittleLate_StillCounts()
    {
        await ReadAsync(Open, 0);
        await ReadAsync(Open, PlatformBranchStatusHistory.LongestPause.TotalMinutes);

        Assert.Equal([(Open, 0d, 7.5d, true)], Stretches().Select(Row));
    }

    [Fact]
    public async Task ChangedWorkingHours_StartANewStretch()
    {
        await ReadAsync(Open, 0, Week);
        await ReadAsync(Open, 5, null);

        Assert.Equal([(Open, 0d, 5d, false), (Open, 5d, 5d, true)], Stretches().Select(Row));
        Assert.Equal(["1 10:00-22:00", null], Stretches().Select(s => s.WorkingHours));
    }

    [Fact]
    public async Task AnOlderRead_AndAProduct_ChangeNothing()
    {
        await ReadAsync(Open, 5);
        await ReadAsync(Closed, 3);
        await Recorder().RecordAsync(Tenant, new PlatformTargetObservationReport(_connectionId, PlatformTargetKind.Product, "P-1", "STORE-1", "SUPPLIER-1", PlatformTargetStatus.Passive, Start.AddMinutes(6)), TestContext.Current.CancellationToken);

        Assert.Equal([(Open, 5d, 5d, true)], Stretches().Select(Row));
    }

    /// <summary>The Worker's own round writes the history, and a failed read writes nothing.</summary>
    [Fact]
    public async Task TheWorkersObservation_WritesTheHistory_AndAFailedReadLeavesTheTimeUnmeasured()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new ScriptedStoreClient(Integrations.Platform.ProviderPlatform.TrendyolYemek);
        await using var process = WorkerProcess.Create(_databases, Gate([Tenant]), _clock, [store], []);
        store.Branches["STORE-1"] = Integrations.Platform.StoreMenu.PlatformBranchStatus.Open;

        await process.RunRoundAsync(ct);
        _clock.UtcNow = Start.AddMinutes(5);
        await process.RunRoundAsync(ct);
        store.OnRead = _ => throw new HttpRequestException("synthetic");
        _clock.UtcNow = Start.AddMinutes(10);
        await process.RunRoundAsync(ct);
        store.OnRead = null;
        _clock.UtcNow = Start.AddMinutes(15);
        await process.RunRoundAsync(ct);

        Assert.Equal([(Open, 0d, 5d, false), (Open, 15d, 15d, true)], Stretches().Select(Row));
    }

    private static (PlatformTargetStatus, double, double, bool) Row(PlatformBranchStatusPeriod p) =>
        (p.Status, (p.StartedAt - Start).TotalMinutes, (p.Until - Start).TotalMinutes, p.IsCurrent);

    private PlatformTargetObservationRecorder Recorder() => new(_databases, _clock, NullLogger<PlatformTargetObservationRecorder>.Instance);

    private Task ReadAsync(PlatformTargetStatus status, double minute, IReadOnlyList<PlatformWorkingPeriodView>? hours = null) =>
        Recorder().RecordAsync(
            Tenant,
            new PlatformTargetObservationReport(_connectionId, PlatformTargetKind.Store, "STORE-1", "STORE-1", "SUPPLIER-1", status, Start.AddMinutes(minute), hours),
            TestContext.Current.CancellationToken);

    private List<PlatformBranchStatusPeriod> Stretches()
    {
        using var db = _databases.Open(Tenant);
        return db.PlatformBranchStatusPeriods.AsNoTracking().OrderBy(p => p.StartedAt).ToList();
    }
}
