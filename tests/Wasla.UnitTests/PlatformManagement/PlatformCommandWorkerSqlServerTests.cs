using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.PlatformManagement;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Orders;
using static Wasla.UnitTests.PlatformManagement.PlatformCommandTestKit;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-272: the claim (<c>PlatformCommands.LockedUntil</c>) between Worker processes on a real SQL Server (a throwaway
/// LocalDB database from <see cref="SqlServerTenantDatabase"/>; SQLite proves nothing about it). Each simulated Worker
/// process has its own service provider, DbContexts and connection pool, as separate Wasla.Worker processes would, and
/// they share one scripted menu provider that counts every read. A read held open by the test makes the contested
/// window deterministic; the free race starts every process at one barrier.
/// </summary>
public sealed class PlatformCommandWorkerSqlServerTests : IClassFixture<SqlServerTenantDatabase>
{
    private static readonly Guid Tenant = Guid.Parse("6d1e2f3a-4b5c-4d6e-8f70-272000000021");
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private readonly SqlServerTenantDatabase _database;
    private readonly ManualClock _clock = new();
    private readonly SharedMenu _menu = new();
    private readonly Guid _connectionId;

    public PlatformCommandWorkerSqlServerTests(SqlServerTenantDatabase database)
    {
        _database = database;

        // The class shares one database: start every test from one connection and no command or target row.
        using var db = _database.Open("Setup");
        db.PlatformCommands.ExecuteDelete();
        db.PlatformTargetStates.ExecuteDelete();
        db.IntegrationErrors.ExecuteDelete();
        db.PlatformConnections.ExecuteDelete();
        var connection = Connection();
        db.PlatformConnections.Add(connection);
        db.SaveChanges();
        _connectionId = connection.Id;
        _menu.Products["P-1"] = PlatformSaleStatus.Active;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ACommandOneWorkerClaimed_IsNotReadByAnotherWorkerProcess_WhileTheFirstReadsIt()
    {
        var command = SeedUnknown("P-1");
        _menu.HoldNextRead();
        await using var first = Process("worker-1");
        await using var second = Process("worker-2");

        var firstRound = first.RunRoundAsync(Ct);
        await _menu.Entered.Task.WaitAsync(Deadline, Ct);
        await second.RunRoundAsync(Ct).WaitAsync(Deadline, Ct);
        var whileHeld = Read(command.Id);
        _menu.Release();
        await firstRound.WaitAsync(Deadline, Ct);

        Assert.Equal((1, Start + PlatformCommandWorkerSchedule.ClaimDuration), (whileHeld.VerificationAttempts, whileHeld.LockedUntil));
        Assert.Equal(1, _menu.Reads);
        var after = Read(command.Id);
        Assert.Equal((PlatformCommandStatus.Unknown, 2, (DateTime?)null), (after.Status, after.VerificationAttempts, after.LockedUntil));
    }

    [Fact]
    public async Task FreeRacingWorkerProcesses_ReadEachDueCommandOnce_AndRecordEachAttemptOnce()
    {
        var commands = Enumerable.Range(1, 5).Select(i =>
        {
            _menu.Products[$"P-{i}"] = PlatformSaleStatus.Active;
            return SeedUnknown($"P-{i}");
        }).ToList();
        _menu.Delay = TimeSpan.FromMilliseconds(200);
        var processes = Enumerable.Range(0, 6).Select(i => Process($"race-{i}")).ToList();
        using var start = new Barrier(processes.Count);

        try
        {
            await Task.WhenAll(processes.Select(process => Task.Run(async () =>
            {
                start.SignalAndWait(Ct);
                await process.RunRoundAsync(Ct);
            }, Ct))).WaitAsync(Deadline, Ct);
        }
        finally
        {
            foreach (var process in processes)
                await process.DisposeAsync();
        }

        Assert.Equal(commands.Count, _menu.Reads);
        Assert.All(commands, command =>
        {
            var read = Read(command.Id);
            Assert.Equal((PlatformCommandStatus.Unknown, 2, (DateTime?)null), (read.Status, read.VerificationAttempts, read.LockedUntil));
        });
        Assert.All(processes, process => Assert.Empty(process.Logs.AtLeast(Microsoft.Extensions.Logging.LogLevel.Error)));
    }

    [Fact]
    public async Task AnExpiredClaim_IsTakenUpByAnotherWorkerProcess_AndTheAttemptIsRecordedOnce()
    {
        var command = SeedUnknown("P-1");
        _menu.HoldNextRead();
        await using var first = Process("worker-1");
        await using var second = Process("worker-2");

        // The first Worker's read outlasts its claim.
        var firstRound = first.RunRoundAsync(Ct);
        await _menu.Entered.Task.WaitAsync(Deadline, Ct);
        _clock.Advance(PlatformCommandWorkerSchedule.ClaimDuration);

        // Another Worker picks the expired claim up, and its read shows the target.
        _menu.Products["P-1"] = PlatformSaleStatus.Passive;
        await second.RunRoundAsync(Ct).WaitAsync(Deadline, Ct);
        var takenUp = Read(command.Id);
        _menu.Release();
        await firstRound.WaitAsync(Deadline, Ct);

        Assert.Equal((PlatformCommandStatus.Verified, 2), (takenUp.Status, takenUp.VerificationAttempts));
        Assert.Equal(2, _menu.Reads);
        var after = Read(command.Id);
        Assert.Equal((PlatformCommandStatus.Verified, 2, takenUp.ReadBackAt), (after.Status, after.VerificationAttempts, after.ReadBackAt));
        Assert.Empty(first.Logs.AtLeast(Microsoft.Extensions.Logging.LogLevel.Error));
    }

    [Fact]
    public async Task ALateResultOfAnExpiredClaim_NeverOverwritesTheAttemptsAnotherWorkerRecordedMeanwhile()
    {
        var command = SeedUnknown("P-1");
        _menu.HoldNextRead();
        await using var first = Process("worker-1");
        await using var second = Process("worker-2");

        var firstRound = first.RunRoundAsync(Ct);
        await _menu.Entered.Task.WaitAsync(Deadline, Ct);
        _clock.Advance(PlatformCommandWorkerSchedule.ClaimDuration);

        // Meanwhile another Worker makes attempts 2 and 3, neither showing the target.
        await second.RunRoundAsync(Ct).WaitAsync(Deadline, Ct);
        await second.RunRoundAsync(Ct).WaitAsync(Deadline, Ct);
        var meanwhile = Read(command.Id);
        _menu.Release();
        await firstRound.WaitAsync(Deadline, Ct);

        Assert.Equal((PlatformCommandStatus.Unknown, 3), (meanwhile.Status, meanwhile.VerificationAttempts));
        Assert.Equal(3, _menu.Reads);
        var after = Read(command.Id);
        Assert.Equal(
            (PlatformCommandStatus.Unknown, 3, meanwhile.NextReadAt, meanwhile.ReadBackAt),
            (after.Status, after.VerificationAttempts, after.NextReadAt, after.ReadBackAt));
    }

    [Fact]
    public async Task TheRoundsTakeover_LeavesACommandAlone_WhileARequestHoldsTheConnectionLock_AndTakesItOverOnceFree()
    {
        PlatformCommand sending;
        using (var db = _database.Open("Setup"))
        {
            sending = WorkerSeed.Command(_connectionId, PlatformTargetKind.Product, "P-1", PlatformTargetStatus.Passive, PlatformCommandStatus.Sending, Start.AddMinutes(-3));
            db.PlatformCommands.Add(sending);
            db.PlatformTargetStates.Add(WorkerSeed.State(_connectionId, PlatformTargetKind.Product, "P-1", PlatformTargetStatus.Passive, PlatformTargetReconciliation.Pending, Start.AddMinutes(-3)));
            db.SaveChanges();
        }

        await using var worker = Process("worker");
        var holder = await HoldLockAsync(_connectionId);

        // A request (another process) still holds the connection lock: the round does not wait and changes nothing.
        await worker.RunRoundAsync(Ct).WaitAsync(Deadline, Ct);
        var whileHeld = Read(sending.Id);
        await ReleaseAsync(holder);
        await worker.RunRoundAsync(Ct).WaitAsync(Deadline, Ct);

        Assert.Equal(PlatformCommandStatus.Sending, whileHeld.Status);
        var taken = Read(sending.Id);
        Assert.Equal((PlatformCommandStatus.Unknown, Start, 1), (taken.Status, taken.UnknownAt, taken.VerificationAttempts));
        Assert.Equal(1, _menu.Reads);
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------

    private WorkerProcess Process(string instance) =>
        WorkerProcess.Create(_database.Instance(instance), Gate(enabled: true, [Tenant], [Tenant]), _clock, [], [_menu]);

    /// <summary>An Unknown product command due at <see cref="PlatformCommandTestKit.Start"/>.</summary>
    private PlatformCommand SeedUnknown(string productId)
    {
        using var db = _database.Open("Setup");
        return WorkerSeed.Unknown(db, _connectionId, Start.AddSeconds(-15), targetId: productId);
    }

    private PlatformCommand Read(Guid commandId)
    {
        using var db = _database.Open();
        return db.PlatformCommands.AsNoTracking().Single(c => c.Id == commandId);
    }

    /// <summary>Takes the connection's lock in a session of its own, as a request in another process would hold it.</summary>
    private async Task<SqlConnection> HoldLockAsync(Guid connectionId)
    {
        var holder = new SqlConnection(_database.ConnectionString("lock-holder"));
        await holder.OpenAsync(Ct);
        await using var command = holder.CreateCommand();
        command.CommandText =
            "DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = @resource, @LockMode = N'Exclusive', " +
            "@LockOwner = N'Session', @LockTimeout = 0; SELECT @r;";
        command.Parameters.AddWithValue("@resource", PlatformCommandLock.ResourceFor(connectionId));
        Assert.True(Convert.ToInt32(await command.ExecuteScalarAsync(Ct)) >= 0);
        return holder;
    }

    /// <summary>Ends the holder's session, which releases its lock.</summary>
    private static async Task ReleaseAsync(SqlConnection holder)
    {
        SqlConnection.ClearPool(holder);
        await holder.DisposeAsync();
    }

    /// <summary>
    /// The menu provider every simulated Worker process shares: it counts each read, can hold the next read until the
    /// test releases it, and fails the test on any write.
    /// </summary>
    private sealed class SharedMenu : IPlatformMenuClient
    {
        private int _reads;
        private int _holdNext;

        public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;

        public ConcurrentDictionary<string, PlatformSaleStatus> Products { get; } = new(StringComparer.Ordinal);

        public TimeSpan Delay { get; set; }

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Reads => Volatile.Read(ref _reads);

        public void HoldNextRead() => Volatile.Write(ref _holdNext, 1);

        public void Release() => Released.TrySetResult();

        public async Task<PlatformCallResult<PlatformMenu>> ReadMenuAsync(ProviderConnectionContext connection, CancellationToken ct)
        {
            Interlocked.Increment(ref _reads);
            var products = Products.Select(p => new PlatformMenuProduct(p.Key, p.Key, p.Value, [], [])).ToList();
            if (Interlocked.Exchange(ref _holdNext, 0) == 1)
            {
                Entered.TrySetResult();
                await Released.Task.WaitAsync(ct);
            }

            if (Delay > TimeSpan.Zero)
                await Task.Delay(Delay, ct);
            return PlatformCallResult<PlatformMenu>.Success(new PlatformMenu([], products, [], []));
        }

        public Task<PlatformCallResult> SetProductSaleStatusAsync(ProviderConnectionContext connection, string productId, PlatformSaleStatus status, CancellationToken ct) =>
            throw new InvalidOperationException("A Worker path sent a product write.");
    }
}
