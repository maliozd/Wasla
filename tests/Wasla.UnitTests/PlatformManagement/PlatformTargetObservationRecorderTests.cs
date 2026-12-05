using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.PlatformManagement;
using static Wasla.UnitTests.PlatformManagement.PlatformCommandTestKit;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-272: <see cref="PlatformTargetObservationRecorder"/>, the one component that records an observation and drift on
/// a <see cref="PlatformTargetState"/> row, on an in-memory SQLite tenant database. Races are made deterministic with a
/// command interceptor that lets another writer commit right before the recorder's own write.
/// </summary>
public sealed class PlatformTargetObservationRecorderTests : IDisposable
{
    private static readonly Guid Tenant = Guid.Parse("6d1e2f3a-4b5c-4d6e-8f70-272000000011");

    private readonly InMemoryTenantDatabases _databases = new();
    private readonly ManualClock _clock = new();
    private readonly CapturedLogs _logs = new();
    private readonly ILoggerFactory _loggerFactory;
    private readonly Guid _connectionId;

    public PlatformTargetObservationRecorderTests()
    {
        _databases.CreateTenantDatabase(Tenant);
        var connection = Connection();
        _connectionId = connection.Id;
        _databases.Seed(Tenant, db => db.PlatformConnections.Add(connection));
        _loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _loggerFactory.Dispose();
        _databases.Dispose();
    }

    [Fact]
    public async Task ABranchWithoutARow_GetsARowThatHoldsOnlyTheObservation()
    {
        var result = await RecordBranchAsync(PlatformTargetStatus.Closed, Start);

        Assert.Equal(PlatformTargetObservationResult.Recorded, result);
        var state = Assert.Single(States());
        Assert.Equal((PlatformTargetKind.Store, "STORE-1", "STORE-1"), (state.TargetKind, state.ProviderTargetId, state.StoreIdSnapshot));
        Assert.Equal((PlatformTargetStatus.Closed, Start), (state.ObservedStatus, state.ObservedAt));
        Assert.Null(state.DesiredStatus);
        Assert.Equal(0, state.DesiredVersion);
        Assert.Equal(PlatformTargetReconciliation.InSync, state.Reconciliation);
    }

    [Fact]
    public async Task AProductWithoutARow_IsNotRecorded_SoNoCatalogCopyIsMade()
    {
        var result = await RecordProductAsync("P-9", PlatformTargetStatus.Passive, Start);

        Assert.Equal(PlatformTargetObservationResult.NotRecorded, result);
        Assert.Empty(States());
    }

    [Fact]
    public async Task ADifferentStateThanTheConfirmedRequest_IsDrift_LoggedOnce_AndEndsWhenTheyMatchAgain()
    {
        SeedState(PlatformTargetKind.Store, "STORE-1", PlatformTargetStatus.Closed, PlatformTargetReconciliation.InSync, observed: PlatformTargetStatus.Closed);

        Assert.Equal(PlatformTargetObservationResult.Drifted, await RecordBranchAsync(PlatformTargetStatus.Open, Start));
        var drifted = Assert.Single(States());
        Assert.Equal((PlatformTargetReconciliation.Drifted, PlatformTargetStatus.Open, Start), (drifted.Reconciliation, drifted.ObservedStatus, drifted.ObservedAt));
        Assert.Equal((PlatformTargetStatus.Closed, 1), (drifted.DesiredStatus, drifted.DesiredVersion));
        var log = Assert.Single(_logs.Containing("Platform target drifted"));
        Assert.Equal(LogLevel.Information, log.Level);
        Assert.Equal(
            new object?[] { _connectionId, PlatformTargetKind.Store, "STORE-1", PlatformTargetStatus.Closed, PlatformTargetStatus.Open },
            new[] { "ConnectionId", "TargetKind", "TargetId", "DesiredStatus", "ObservedStatus" }.Select(name => log.Properties[name]));

        Assert.Equal(PlatformTargetObservationResult.Drifted, await RecordBranchAsync(PlatformTargetStatus.Open, Start.AddMinutes(5)));
        Assert.Single(_logs.Containing("Platform target drifted"));

        Assert.Equal(PlatformTargetObservationResult.Recorded, await RecordBranchAsync(PlatformTargetStatus.Closed, Start.AddMinutes(10)));
        Assert.Equal(PlatformTargetReconciliation.InSync, Assert.Single(States()).Reconciliation);
    }

    [Fact]
    public async Task AProductRowChangedOutsideWasla_IsDriftToo()
    {
        SeedState(PlatformTargetKind.Product, "P-1", PlatformTargetStatus.Passive, PlatformTargetReconciliation.InSync, observed: PlatformTargetStatus.Passive);

        Assert.Equal(PlatformTargetObservationResult.Drifted, await RecordProductAsync("P-1", PlatformTargetStatus.Active, Start));
        Assert.Equal(PlatformTargetReconciliation.Drifted, Assert.Single(States()).Reconciliation);
    }

    [Fact]
    public async Task AnUnrecognizedStatus_IsStoredAsIs_AndIsNotTheConfirmedState()
    {
        SeedState(PlatformTargetKind.Store, "STORE-1", PlatformTargetStatus.Closed, PlatformTargetReconciliation.InSync, observed: PlatformTargetStatus.Closed);

        Assert.Equal(PlatformTargetObservationResult.Drifted, await RecordBranchAsync(PlatformTargetStatus.Unrecognized, Start));
        Assert.Equal(PlatformTargetStatus.Unrecognized, Assert.Single(States()).ObservedStatus);
    }

    [Theory]
    [InlineData(PlatformCommandStatus.Pending, PlatformTargetReconciliation.Pending)]
    [InlineData(PlatformCommandStatus.Sending, PlatformTargetReconciliation.Pending)]
    [InlineData(PlatformCommandStatus.Unknown, PlatformTargetReconciliation.Unknown)]
    public async Task WhileACommandIsOpen_OnlyTheObservationIsStored(PlatformCommandStatus status, PlatformTargetReconciliation reconciliation)
    {
        SeedState(PlatformTargetKind.Store, "STORE-1", PlatformTargetStatus.Closed, reconciliation, observed: PlatformTargetStatus.Open);
        var command = SeedCommand(status, nextReadAt: status == PlatformCommandStatus.Unknown ? Start.AddSeconds(15) : null);

        var result = await RecordBranchAsync(PlatformTargetStatus.Open, Start);

        Assert.Equal(PlatformTargetObservationResult.Recorded, result);
        var state = Assert.Single(States());
        Assert.Equal((reconciliation, PlatformTargetStatus.Open, Start), (state.Reconciliation, state.ObservedStatus, state.ObservedAt));
        Assert.Equal(status, Command(command.Id).Status);
        Assert.Empty(_logs.Containing("Platform target drifted"));
    }

    [Theory]
    [InlineData(PlatformTargetReconciliation.Failed, PlatformCommandStatus.Failed)]
    [InlineData(PlatformTargetReconciliation.Unknown, PlatformCommandStatus.Unknown)]
    [InlineData(PlatformTargetReconciliation.Pending, PlatformCommandStatus.Cancelled)]
    public async Task AnUnconfirmedOrFailedRequest_IsNotDrift_AndBecomesInSyncWhenTheTargetIsSeen_WithoutVerifyingItsCommand(
        PlatformTargetReconciliation reconciliation,
        PlatformCommandStatus finalStatus)
    {
        // The latest command is over (for Unknown: its window ended), and the provider never confirmed it.
        SeedState(PlatformTargetKind.Store, "STORE-1", PlatformTargetStatus.Closed, reconciliation, observed: PlatformTargetStatus.Open);
        var command = SeedCommand(finalStatus, nextReadAt: null);

        Assert.Equal(PlatformTargetObservationResult.Recorded, await RecordBranchAsync(PlatformTargetStatus.Open, Start));
        Assert.Equal(reconciliation, Assert.Single(States()).Reconciliation);

        Assert.Equal(PlatformTargetObservationResult.Recorded, await RecordBranchAsync(PlatformTargetStatus.Closed, Start.AddMinutes(5)));
        Assert.Equal(PlatformTargetReconciliation.InSync, Assert.Single(States()).Reconciliation);
        Assert.Equal(finalStatus, Command(command.Id).Status);
        Assert.Empty(_logs.Containing("Platform target drifted"));
    }

    [Theory]
    [InlineData("earlier store row")]
    [InlineData("store changed since the read")]
    [InlineData("supplier changed since the read")]
    [InlineData("connection removed")]
    [InlineData("newer observation stored")]
    public async Task NothingIsRecorded_ForAnotherStore_ARemovedConnection_OrAnOlderObservation(string situation)
    {
        var storeOfRow = situation == "earlier store row" ? "STORE-0" : "STORE-1";
        SeedState(PlatformTargetKind.Product, "P-1", PlatformTargetStatus.Passive, PlatformTargetReconciliation.InSync, storeOfRow, PlatformTargetStatus.Passive, Start.AddMinutes(1));
        _databases.Seed(Tenant, db =>
        {
            var connection = db.PlatformConnections.Single();
            if (situation == "store changed since the read")
                connection.StoreId = "STORE-2";
            else if (situation == "supplier changed since the read")
                connection.SupplierId = "SUPPLIER-2";
            else if (situation == "connection removed")
                db.PlatformConnections.Remove(connection);
        });
        var readAt = situation == "newer observation stored" ? Start : Start.AddMinutes(2);

        var result = await RecordProductAsync("P-1", PlatformTargetStatus.Active, readAt);

        Assert.Equal(PlatformTargetObservationResult.NotRecorded, result);
        var state = Assert.Single(States());
        Assert.Equal((PlatformTargetStatus.Passive, Start.AddMinutes(1), PlatformTargetReconciliation.InSync), (state.ObservedStatus, state.ObservedAt, state.Reconciliation));
    }

    [Theory]
    [InlineData(PlatformTargetKind.Store, PlatformTargetStatus.Active)]
    [InlineData(PlatformTargetKind.Product, PlatformTargetStatus.Open)]
    public async Task AStatusOfTheOtherKind_IsRefused(PlatformTargetKind kind, PlatformTargetStatus status)
    {
        var report = new PlatformTargetObservationReport(_connectionId, kind, kind == PlatformTargetKind.Store ? "STORE-1" : "P-1", "STORE-1", "SUPPLIER-1", status, Start);

        await Assert.ThrowsAsync<ArgumentException>(() => Recorder().RecordAsync(Tenant, report, Ct));
        Assert.Empty(States());
    }

    [Fact]
    public async Task ACommandRecordedBetweenTheReadAndTheUpdate_KeepsItsReconciliation()
    {
        SeedState(PlatformTargetKind.Store, "STORE-1", PlatformTargetStatus.Closed, PlatformTargetReconciliation.InSync, observed: PlatformTargetStatus.Closed);
        _databases.Intercept(Tenant, new BeforeFirst("UPDATE \"PlatformTargetStates\"", () => _databases.Seed(Tenant, db =>
        {
            // A request records a new command for the branch, as WAS-269 does under the connection lock.
            var state = db.PlatformTargetStates.Single();
            state.DesiredVersion = 2;
            state.DesiredStatus = PlatformTargetStatus.Open;
            state.Reconciliation = PlatformTargetReconciliation.Pending;
            var command = WorkerSeed.Command(_connectionId, PlatformTargetKind.Store, "STORE-1", PlatformTargetStatus.Open, PlatformCommandStatus.Pending, Start);
            command.DesiredVersion = 2;
            db.PlatformCommands.Add(command);
        })));

        var result = await RecordBranchAsync(PlatformTargetStatus.Open, Start);

        Assert.Equal(PlatformTargetObservationResult.Recorded, result);
        var state = Assert.Single(States());
        Assert.Equal((2, PlatformTargetReconciliation.Pending), (state.DesiredVersion, state.Reconciliation));
        Assert.Equal((PlatformTargetStatus.Open, Start), (state.ObservedStatus, state.ObservedAt));
        Assert.Empty(_logs.Containing("Platform target drifted"));
    }

    [Fact]
    public async Task ABranchRowARequestInsertsFirst_IsUpdatedInsteadOfInsertedTwice()
    {
        _databases.Intercept(Tenant, new BeforeFirst("INSERT INTO \"PlatformTargetStates\"", () => _databases.Seed(Tenant, db =>
            db.PlatformTargetStates.Add(WorkerSeed.State(_connectionId, PlatformTargetKind.Store, "STORE-1", PlatformTargetStatus.Closed, PlatformTargetReconciliation.InSync, Start.AddMinutes(-1), observed: PlatformTargetStatus.Closed, observedAt: Start.AddMinutes(-1))))));

        var result = await RecordBranchAsync(PlatformTargetStatus.Open, Start);

        Assert.Equal(PlatformTargetObservationResult.Drifted, result);
        var state = Assert.Single(States());
        Assert.Equal((PlatformTargetStatus.Closed, PlatformTargetStatus.Open, PlatformTargetReconciliation.Drifted), (state.DesiredStatus, state.ObservedStatus, state.Reconciliation));
    }

    // ---- The products of one menu read together (WAS-274) --------------------------------------------------------------

    /// <summary>
    /// Every state a product row, its command and a read can be in, recorded twice: one product at a time, and all together.
    /// Both leave the same status, time and reconciliation.
    /// </summary>
    [Fact]
    public async Task ProductsRecordedTogether_EndAsProductsRecordedOneByOne()
    {
        var rows = new List<(PlatformTargetState State, PlatformCommand? Command, PlatformTargetStatus Read)>();
        foreach (var desired in new[] { PlatformTargetStatus.Active, PlatformTargetStatus.Passive })
        foreach (var observed in new PlatformTargetStatus?[] { null, PlatformTargetStatus.Active, PlatformTargetStatus.Passive, PlatformTargetStatus.Unrecognized })
        foreach (var reconciliation in Enum.GetValues<PlatformTargetReconciliation>())
        foreach (var commandStatus in new PlatformCommandStatus?[] { null, PlatformCommandStatus.Pending, PlatformCommandStatus.Unknown, PlatformCommandStatus.Failed })
        foreach (var read in new[] { PlatformTargetStatus.Active, PlatformTargetStatus.Passive, PlatformTargetStatus.Unrecognized })
        {
            var id = $"{rows.Count}";
            var state = WorkerSeed.State(_connectionId, PlatformTargetKind.Product, id, desired, reconciliation, Start.AddHours(-1), observed: observed);
            var command = commandStatus is { } status ? WorkerSeed.Command(_connectionId, PlatformTargetKind.Product, id, desired, status, Start.AddMinutes(-1)) : null;
            if (command?.Status == PlatformCommandStatus.Unknown)
                command.NextReadAt = Start.AddSeconds(15);
            rows.Add((state, command, read));
        }
        _databases.Seed(Tenant, db =>
        {
            db.PlatformTargetStates.AddRange(rows.Select(r => r.State));
            db.PlatformCommands.AddRange(rows.Select(r => r.Command).OfType<PlatformCommand>());
        });
        (string, PlatformTargetStatus?, DateTime?, PlatformTargetReconciliation)[] Result() =>
            [.. States().OrderBy(s => s.ProviderTargetId, StringComparer.Ordinal).Select(s => (s.ProviderTargetId, s.ObservedStatus, s.ObservedAt, s.Reconciliation))];

        foreach (var row in rows)
            await RecordProductAsync(row.State.ProviderTargetId, row.Read, Start);
        var oneByOne = Result();
        _databases.Seed(Tenant, db =>
        {
            db.PlatformTargetStates.ExecuteDelete();
            db.PlatformTargetStates.AddRange(rows.Select(r => r.State));
        });
        await RecordProductsAsync(Start, [.. rows.Select(r => (r.State.ProviderTargetId, r.Read))]);

        Assert.Equal(480, oneByOne.Length);
        Assert.Equal(oneByOne, Result());
    }

    /// <summary>A repeated status gets the time of its read, so an older read that arrives later is not recorded.</summary>
    [Fact]
    public async Task ARepeatedProductStatus_IsDated_SoAnOlderReadCannotUndoIt()
    {
        SeedState(PlatformTargetKind.Product, "101", PlatformTargetStatus.Active, PlatformTargetReconciliation.InSync, observed: PlatformTargetStatus.Active);

        await RecordProductsAsync(Start.AddSeconds(1), ("101", PlatformTargetStatus.Active));
        await RecordProductsAsync(Start, ("101", PlatformTargetStatus.Passive));

        var state = Assert.Single(States());
        Assert.Equal((PlatformTargetStatus.Active, Start.AddSeconds(1), PlatformTargetReconciliation.InSync), (state.ObservedStatus, state.ObservedAt, state.Reconciliation));
        Assert.Empty(_logs.Containing("Platform target drifted"));
    }

    /// <summary>
    /// A command recorded after the rows were read keeps its reconciliation, also when the read only repeats the status: the
    /// row is decided on again and gets the observation alone.
    /// </summary>
    [Fact]
    public async Task ACommandRecordedWhileProductsAreRecorded_KeepsItsReconciliation()
    {
        SeedState(PlatformTargetKind.Product, "101", PlatformTargetStatus.Active, PlatformTargetReconciliation.InSync, observed: PlatformTargetStatus.Active);
        _databases.Intercept(Tenant, new BeforeFirst("UPDATE \"PlatformTargetStates\"", () => _databases.Seed(Tenant, db =>
        {
            var state = db.PlatformTargetStates.Single();
            state.DesiredVersion = 2;
            state.DesiredStatus = PlatformTargetStatus.Passive;
            state.Reconciliation = PlatformTargetReconciliation.Pending;
            var command = WorkerSeed.Command(_connectionId, PlatformTargetKind.Product, "101", PlatformTargetStatus.Passive, PlatformCommandStatus.Pending, Start);
            command.DesiredVersion = 2;
            db.PlatformCommands.Add(command);
        })));

        await RecordProductsAsync(Start, ("101", PlatformTargetStatus.Active));

        var state = Assert.Single(States());
        Assert.Equal((2, PlatformTargetReconciliation.Pending), (state.DesiredVersion, state.Reconciliation));
        Assert.Equal((PlatformTargetStatus.Active, Start), (state.ObservedStatus, state.ObservedAt));
        Assert.Empty(_logs.Containing("Platform target drifted"));
    }

    /// <summary>Products without a row, rows of an earlier store and rows the read did not show stay as they are.</summary>
    [Fact]
    public async Task ProductsRecordedTogether_TouchOnlyRowsOfTheReadAndItsStore()
    {
        SeedState(PlatformTargetKind.Product, "101", PlatformTargetStatus.Active, PlatformTargetReconciliation.InSync, observed: PlatformTargetStatus.Active);
        SeedState(PlatformTargetKind.Product, "102", PlatformTargetStatus.Active, PlatformTargetReconciliation.InSync, storeId: "STORE-0", observed: PlatformTargetStatus.Active);
        SeedState(PlatformTargetKind.Product, "103", PlatformTargetStatus.Active, PlatformTargetReconciliation.InSync, observed: PlatformTargetStatus.Active);

        // The platform may repeat a product; the menu shows its first entry.
        await RecordProductsAsync(Start, ("101", PlatformTargetStatus.Passive), ("101", PlatformTargetStatus.Active), ("102", PlatformTargetStatus.Passive), ("104", PlatformTargetStatus.Passive));

        Assert.Equal(
            [("101", PlatformTargetStatus.Passive, Start), ("102", PlatformTargetStatus.Active, Start.AddHours(-1)), ("103", PlatformTargetStatus.Active, Start.AddHours(-1))],
            States().OrderBy(s => s.ProviderTargetId, StringComparer.Ordinal).Select(s => (s.ProviderTargetId, s.ObservedStatus!.Value, s.ObservedAt!.Value)));
    }

    [Theory]
    [InlineData("store")]
    [InlineData("supplier")]
    [InlineData("removed")]
    public async Task ProductsOfAnEarlierStoreOrARemovedConnection_AreNotRecorded(string change)
    {
        SeedState(PlatformTargetKind.Product, "101", PlatformTargetStatus.Active, PlatformTargetReconciliation.InSync, observed: PlatformTargetStatus.Active);
        _databases.Seed(Tenant, db =>
        {
            var connection = db.PlatformConnections.Single();
            if (change == "store")
                connection.StoreId = "STORE-2";
            else if (change == "supplier")
                connection.SupplierId = "SUPPLIER-2";
            else
                db.PlatformConnections.Remove(connection);
        });

        await RecordProductsAsync(Start, ("101", PlatformTargetStatus.Passive));

        Assert.Equal((PlatformTargetStatus.Active, Start.AddHours(-1)), (Assert.Single(States()).ObservedStatus, Assert.Single(States()).ObservedAt));
    }

    [Fact]
    public async Task ABranchStatusAmongProducts_IsRefused() =>
        await Assert.ThrowsAsync<ArgumentException>(() => RecordProductsAsync(Start, ("101", PlatformTargetStatus.Open)));

    // ---- Helpers ------------------------------------------------------------------------------------------------------

    private Task RecordProductsAsync(DateTime at, params (string Id, PlatformTargetStatus Status)[] products) =>
        Recorder().RecordProductsAsync(
            Tenant,
            new PlatformProductObservationsReport(_connectionId, "STORE-1", "SUPPLIER-1", at, [.. products.Select(p => new PlatformProductObservation(p.Id, p.Status))]),
            Ct);

    private PlatformTargetObservationRecorder Recorder() =>
        new(_databases, _clock, _loggerFactory.CreateLogger<PlatformTargetObservationRecorder>());

    private Task<PlatformTargetObservationResult> RecordBranchAsync(PlatformTargetStatus status, DateTime at) =>
        Recorder().RecordAsync(Tenant, new PlatformTargetObservationReport(_connectionId, PlatformTargetKind.Store, "STORE-1", "STORE-1", "SUPPLIER-1", status, at), Ct);

    private Task<PlatformTargetObservationResult> RecordProductAsync(string productId, PlatformTargetStatus status, DateTime at) =>
        Recorder().RecordAsync(Tenant, new PlatformTargetObservationReport(_connectionId, PlatformTargetKind.Product, productId, "STORE-1", "SUPPLIER-1", status, at), Ct);

    private void SeedState(
        PlatformTargetKind kind,
        string targetId,
        PlatformTargetStatus desired,
        PlatformTargetReconciliation reconciliation,
        string storeId = "STORE-1",
        PlatformTargetStatus? observed = null,
        DateTime? observedAt = null) =>
        _databases.Seed(Tenant, db => db.PlatformTargetStates.Add(
            WorkerSeed.State(_connectionId, kind, targetId, desired, reconciliation, Start.AddHours(-1), storeId, observed, observedAt ?? Start.AddHours(-1))));

    private PlatformCommand SeedCommand(PlatformCommandStatus status, DateTime? nextReadAt)
    {
        var command = WorkerSeed.Command(_connectionId, PlatformTargetKind.Store, "STORE-1", PlatformTargetStatus.Closed, status, Start.AddMinutes(-1));
        command.NextReadAt = nextReadAt;
        if (status == PlatformCommandStatus.Unknown)
            command.UnknownAt = Start.AddMinutes(-1);
        _databases.Seed(Tenant, db => db.PlatformCommands.Add(command));
        return command;
    }

    private List<PlatformTargetState> States()
    {
        using var db = _databases.Open(Tenant);
        return db.PlatformTargetStates.AsNoTracking().ToList();
    }

    private PlatformCommand Command(Guid id)
    {
        using var db = _databases.Open(Tenant);
        return db.PlatformCommands.AsNoTracking().Single(c => c.Id == id);
    }

    /// <summary>Runs <paramref name="action"/> once, right before the first command whose text starts with <paramref name="sqlStart"/>.</summary>
    private sealed class BeforeFirst(string sqlStart, Action action) : DbCommandInterceptor
    {
        private int _done;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Run(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Run(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Run(DbCommand command)
        {
            if (command.CommandText.TrimStart().StartsWith(sqlStart, StringComparison.Ordinal) && Interlocked.Exchange(ref _done, 1) == 0)
                action();
        }
    }
}
