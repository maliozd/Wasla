using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.PlatformManagement;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Orders;
using Wasla.UnitTests.Platform;
using Wasla.Web.Models.PlatformManagement;
using Wasla.Web.PlatformManagement;
using static Wasla.UnitTests.PlatformManagement.PlatformCommandTestKit;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-280: a screen's check of a command under way reads the target's latest command and its state row in two
/// statements, and the Worker's verification writes both in one transaction, which can commit between them. Here it
/// does: <see cref="WriteBetweenTheCheckReads"/> runs one real Worker round (<see cref="WorkerProcess"/>) right before
/// the check's second read. The check must never answer the finished command with the state from before it: the screen
/// would stop following on the old state (the branch card's intermittent "The card did not show Closed"). It answers the
/// command still under way with the newer state, and the next check reads both final. The scenarios run on SQLite and on
/// SQL Server.
/// </summary>
public abstract class PlatformCommandCheckReadScenarios
{
    protected static readonly Guid Tenant = Guid.Parse("28000000-0000-4000-8000-0000000000c5");

    private readonly ManualClock _clock = new();
    private readonly ScriptedStoreClient _store = new();
    private readonly ScriptedMenuClient _menu = new();
    private Guid _connectionId;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract TenantDbContext NewContext(string instance, IInterceptor? interceptor = null);

    [Fact]
    public async Task ABranchCheck_MeetingTheWorkersVerificationBetweenItsReads_KeepsFollowingWithTheBranchClosed_AndTheNextCheckEndsIt()
    {
        var command = Seed(PlatformTargetKind.Store, "STORE-1", PlatformTargetStatus.Closed, shownBefore: PlatformTargetStatus.Open);
        _store.Branches["STORE-1"] = PlatformBranchStatus.Closed;
        var between = new WriteBetweenTheCheckReads(RunWorkerRoundAsync);
        between.Arm();

        var check = (await BranchQuery("check", between).ReadStoredAsync(Tenant, _connectionId, Ct)).Branch!;

        Assert.True(between.Ran.Task.IsCompletedSuccessfully, "The Worker's round did not run between the check's two reads.");
        AssertVerified(command.Id, PlatformTargetStatus.Closed);
        // Never the verified command with the branch still open: the card would end its following on the old state.
        Assert.Equal(
            (PlatformCommandStatus.Unknown, PlatformTargetStatus.Closed),
            (check.Request.LatestCommand!.Status, check.LastObservation!.Status));
        var card = PlatformBranchCardPresenter.Status(check, "/status", "key", answer: null, _clock.UtcNow, command.Id);
        Assert.Equal(PlatformBranchShownState.Closed, card.State);
        Assert.Equal(PlatformCommandText.AwaitingVerification, card.Feedback!.ResourceKey);
        Assert.Equal(new[] { PlatformCommandBadgeKind.AwaitingVerification }, card.Badges.Select(b => b.Kind));
        Assert.True(card.ActionsDisabled);
        Assert.NotNull(card.FollowUrl);

        var next = (await BranchQuery("next").ReadStoredAsync(Tenant, _connectionId, Ct)).Branch!;
        var settled = PlatformBranchCardPresenter.Status(next, "/status", "key", answer: null, _clock.UtcNow, command.Id);
        Assert.Equal(
            (PlatformBranchShownState.Closed, PlatformCommandText.VerifiedClosed, false, (string?)null),
            (settled.State, settled.Feedback!.ResourceKey, settled.ActionsDisabled, settled.FollowUrl));
        Assert.Empty(settled.Badges);
    }

    [Fact]
    public async Task AProductCheck_MeetingTheWorkersVerificationBetweenItsReads_KeepsFollowingWithTheProductOffSale_AndTheNextCheckEndsIt()
    {
        var command = Seed(PlatformTargetKind.Product, "P-1", PlatformTargetStatus.Passive, shownBefore: PlatformTargetStatus.Active);
        _menu.AddProduct("STORE-1", "P-1", PlatformSaleStatus.Passive);
        var between = new WriteBetweenTheCheckReads(RunWorkerRoundAsync);
        between.Arm();

        var check = await MenuQuery("check", between).ReadStoredProductAsync(new PlatformStoredProductRequest(Tenant, _connectionId, "P-1"), Ct);

        Assert.True(between.Ran.Task.IsCompletedSuccessfully, "The Worker's round did not run between the check's two reads.");
        AssertVerified(command.Id, PlatformTargetStatus.Passive);
        // Never the verified command with the product still on sale: the screen would end its following on the old status.
        Assert.Equal(
            (PlatformCommandStatus.Unknown, PlatformTargetStatus.Passive),
            (check.Request!.LatestCommand!.Status, check.Observed!.Status));
        Assert.True(check.Request.LatestCommand.IsInProgress(_clock.UtcNow), "The screen would stop following the product.");

        var next = await MenuQuery("next").ReadStoredProductAsync(new PlatformStoredProductRequest(Tenant, _connectionId, "P-1"), Ct);
        Assert.Equal(
            (PlatformCommandStatus.Verified, PlatformTargetStatus.Passive),
            (next.Request!.LatestCommand!.Status, next.Observed!.Status));
        Assert.False(next.Request.LatestCommand.IsInProgress(_clock.UtcNow));
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// One connection and one command whose write the platform took but whose read-back still showed
    /// <paramref name="shownBefore"/>: <c>Unknown</c>, with its next verification read due now.
    /// </summary>
    private PlatformCommand Seed(PlatformTargetKind kind, string targetId, PlatformTargetStatus target, PlatformTargetStatus shownBefore)
    {
        using var db = NewContext("Setup");
        db.PlatformCommands.ExecuteDelete();
        db.PlatformTargetStates.ExecuteDelete();
        db.IntegrationErrors.ExecuteDelete();
        db.PlatformConnections.ExecuteDelete();
        var connection = Connection();
        db.PlatformConnections.Add(connection);
        db.SaveChanges();
        _connectionId = connection.Id;

        var command = WorkerSeed.Unknown(db, connection.Id, Start.AddSeconds(-30), kind, targetId, target);
        var state = db.PlatformTargetStates.Single(s => s.TargetKind == kind && s.ProviderTargetId == targetId);
        state.ObservedStatus = shownBefore;
        state.ObservedAt = command.UnknownAt;
        db.SaveChanges();
        _clock.UtcNow = command.NextReadAt!.Value;
        return command;
    }

    /// <summary>One round of a separate Worker process, on its own contexts, with no interceptor.</summary>
    private async Task RunWorkerRoundAsync()
    {
        await using var worker = WorkerProcess.Create(Databases("worker"), Gate(enabled: true, [Tenant], [Tenant]), _clock, [_store], [_menu]);
        await worker.RunRoundAsync(Ct);
        Assert.Empty(worker.Logs.AtLeast(LogLevel.Error));
    }

    private void AssertVerified(Guid commandId, PlatformTargetStatus shown)
    {
        using var db = NewContext("Check");
        var command = db.PlatformCommands.AsNoTracking().Single(c => c.Id == commandId);
        var state = db.PlatformTargetStates.AsNoTracking().Single(s => s.TargetKind == command.TargetKind && s.ProviderTargetId == command.ProviderTargetId);
        Assert.Equal(
            (PlatformCommandStatus.Verified, (PlatformTargetStatus?)shown, PlatformTargetReconciliation.InSync),
            (command.Status, state.ObservedStatus, state.Reconciliation));
    }

    private PlatformBranchQuery BranchQuery(string instance, IInterceptor? interceptor = null)
    {
        var databases = Databases(instance, interceptor);
        return new PlatformBranchQuery(
            Gate(enabled: true, [Tenant], [Tenant]),
            databases,
            [_store],
            [_menu],
            new PlatformTargetObservationRecorder(databases, _clock, NullLogger<PlatformTargetObservationRecorder>.Instance),
            new PassthroughSecrets(),
            _clock,
            NullLogger<PlatformBranchQuery>.Instance);
    }

    private PlatformMenuQuery MenuQuery(string instance, IInterceptor? interceptor = null)
    {
        var databases = Databases(instance, interceptor);
        return new PlatformMenuQuery(
            Gate(enabled: true, [Tenant], [Tenant]),
            databases,
            [_menu],
            new PlatformTargetObservationRecorder(databases, _clock, NullLogger<PlatformTargetObservationRecorder>.Instance),
            new PassthroughSecrets(),
            new PlatformMenuReadCache(_clock),
            _clock,
            NullLogger<PlatformMenuQuery>.Instance);
    }

    private OpenedDatabases Databases(string instance, IInterceptor? interceptor = null) => new(() => NewContext(instance, interceptor));

    private sealed class OpenedDatabases(Func<TenantDbContext> open) : ITenantDbContextFactory
    {
        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct)
        {
            Assert.Equal(Tenant, tenantId);
            return Task.FromResult(open());
        }
    }
}

/// <summary>The checks on in-memory SQLite.</summary>
public sealed class PlatformCommandCheckReadTests : PlatformCommandCheckReadScenarios, IDisposable
{
    private readonly InMemoryTenantDatabases _databases = new();

    public PlatformCommandCheckReadTests() => _databases.CreateTenantDatabase(Tenant);

    public void Dispose() => _databases.Dispose();

    protected override TenantDbContext NewContext(string instance, IInterceptor? interceptor = null)
    {
        var builder = new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(_databases.ConnectionStringFor(Tenant));
        return new TenantDbContext((interceptor is null ? builder : builder.AddInterceptors(interceptor)).Options);
    }
}

/// <summary>
/// The checks on a real SQL Server (a throwaway LocalDB database) at its default read committed isolation, the check and
/// the Worker each on their own connection pool, as the Web and Worker processes are.
/// </summary>
public sealed class PlatformCommandCheckReadSqlServerTests : PlatformCommandCheckReadScenarios, IClassFixture<SqlServerTenantDatabase>
{
    private readonly SqlServerTenantDatabase _database;

    public PlatformCommandCheckReadSqlServerTests(SqlServerTenantDatabase database) => _database = database;

    protected override TenantDbContext NewContext(string instance, IInterceptor? interceptor = null)
    {
        var builder = new DbContextOptionsBuilder<TenantDbContext>().UseSqlServer(_database.ConnectionString(instance));
        return new TenantDbContext((interceptor is null ? builder : builder.AddInterceptors(interceptor)).Options);
    }
}

/// <summary>
/// Runs a write once, right before the second of the two reads one check makes on one context: the target's latest
/// command and its state row, in either order, so the write commits between them. Until <see cref="Arm"/>, and once the
/// write ran, every statement passes; so do the write's own statements when it opens contexts with this interceptor.
/// </summary>
internal sealed class WriteBetweenTheCheckReads(Func<Task> write) : DbCommandInterceptor
{
    private const string Commands = "PlatformCommands";
    private const string States = "PlatformTargetStates";

    private readonly object _gate = new();
    private DbContext? _context;
    private string? _firstRead;
    private int _armed;

    /// <summary>Completes, with the table the check read next, once the write has committed.</summary>
    public TaskCompletionSource<string> Ran { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Arm() => Volatile.Write(ref _armed, 1);

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (IsSecondRead(command.CommandText, eventData.Context, out var table) && Interlocked.Exchange(ref _armed, 0) == 1)
        {
            try
            {
                await write();
            }
            catch (Exception ex)
            {
                Ran.TrySetException(ex);
                throw;
            }

            Ran.TrySetResult(table);
        }

        return result;
    }

    private bool IsSecondRead(string sql, DbContext? context, out string table)
    {
        table = sql.Contains(States, StringComparison.Ordinal) ? States
            : sql.Contains(Commands, StringComparison.Ordinal) ? Commands
            : string.Empty;
        if (table.Length == 0 || context is null || Volatile.Read(ref _armed) == 0
            || !sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            return false;

        lock (_gate)
        {
            if (ReferenceEquals(_context, context) && _firstRead is not null && _firstRead != table)
                return true;

            _context = context;
            _firstRead = table;
            return false;
        }
    }
}
