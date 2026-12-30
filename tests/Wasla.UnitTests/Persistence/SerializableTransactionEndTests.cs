using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Wasla.Infrastructure.Persistence;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Persistence;

/// <summary>
/// WAS-383: what <see cref="SerializableTransaction"/> raises when it is disposed without a commit. SQL Server ending the
/// session shows itself to the client in a few ways that depend on the moment, some of them once in hundreds of tries, so a
/// connection that answers as the client was seen to answer stands in for it here. The errors of SQL Server are real ones.
/// <see cref="SerializableTransactionSqlServerTests"/> covers a session that is really killed.
/// </summary>
public sealed class SerializableTransactionEndTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The session is gone while the client still calls the connection open: setting the level back fails with the end of the
    /// session, and so does the rollback of the disposal. The error that ended the work is the one that is seen.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASessionThatHasEnded_NeverHidesTheErrorThatEndedTheWork(bool async)
    {
        foreach (var fromDisposal in new Exception[] { new InvalidOperationException("The connection is closed."), new NullReferenceException() })
        {
            var connection = new ScriptedConnection { FromCommand = await EndOfSessionAsync(), FromDisposal = fromDisposal };

            var seen = await Record.ExceptionAsync(() => WorkAsync(connection, async, _ => throw new ApplicationException("the original error")));
            Assert.Equal("the original error", Assert.IsType<ApplicationException>(seen).Message);
            Assert.Null(await Record.ExceptionAsync(() => WorkAsync(connection, async, _ => Task.CompletedTask)));
            Assert.Equal(2, connection.Disposals);
        }
    }

    /// <summary>The session ends between setting the level back and the rollback of the disposal.</summary>
    [Fact]
    public async Task ASessionThatEndsDuringTheDisposal_RaisesNothing()
    {
        var connection = new ScriptedConnection { FromDisposal = await EndOfSessionAsync() };

        Assert.Null(await Record.ExceptionAsync(() => WorkAsync(connection, async: true, _ => Task.CompletedTask)));
    }

    /// <summary>On a session that still lives nothing is swallowed, whatever kind of error it is.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnErrorOnALivingSession_IsRaised(bool async)
    {
        var fromDisposal = new InvalidOperationException("the disposal failed");
        Assert.Same(fromDisposal, await Record.ExceptionAsync(() =>
            WorkAsync(new ScriptedConnection { FromDisposal = fromDisposal }, async, _ => Task.CompletedTask)));

        foreach (var fromCommand in new Exception[] { new InvalidOperationException("a reader is still open"), await StatementErrorAsync() })
            Assert.Same(fromCommand, await Record.ExceptionAsync(() =>
                WorkAsync(new ScriptedConnection { FromCommand = fromCommand }, async, _ => Task.CompletedTask)));
    }

    /// <summary>A rollback that is asked for and fails is always reported, on an ended session too.</summary>
    [Fact]
    public async Task AFailedRollback_IsRaised_AlsoWhenTheSessionHasEnded()
    {
        var fromRollback = new InvalidOperationException("the rollback failed");
        var connection = new ScriptedConnection { FromCommand = await EndOfSessionAsync(), FromRollback = fromRollback, FromDisposal = new NullReferenceException() };

        Assert.Same(fromRollback, await Record.ExceptionAsync(() => WorkAsync(connection, async: true, tx => tx.RollbackAsync(Ct))));
    }

    private static async Task WorkAsync(ScriptedConnection connection, bool async, Func<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction, Task> work)
    {
        await using var db = new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>().UseSqlServer(connection).Options);
        var tx = await SerializableTransaction.BeginAsync(db.Database, Ct);
        if (async)
        {
            await using (tx)
                await work(tx);
        }
        else
        {
            using (tx)
                await work(tx);
        }
    }

    /// <summary>What a command gets on a session the server has killed: severity 20, the end of the connection.</summary>
    private async Task<SqlException> EndOfSessionAsync()
    {
        // Without the client's own reconnect, which would run the command on a new session.
        await using var connection = new SqlConnection(new SqlConnectionStringBuilder(database.ConnectionString("Ended." + Guid.NewGuid().ToString("N")[..8]))
        {
            ConnectRetryCount = 0
        }.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT @@SPID";
        var spid = Convert.ToInt32(await command.ExecuteScalarAsync(Ct));
        command.CommandText = "WAITFOR DELAY '00:00:30'";
        var waiting = command.ExecuteNonQueryAsync(Ct);
        await using (var inspector = database.Open("Inspector"))
            await inspector.Database.ExecuteSqlAsync($"DECLARE @kill nvarchar(30) = CONCAT(N'KILL ', {spid}); EXEC (@kill);", Ct);
        var error = await Assert.ThrowsAsync<SqlException>(() => waiting);
        Assert.True(error.Class >= 20, $"Severity {error.Class} is not the end of a session.");
        return error;
    }

    private async Task<SqlException> StatementErrorAsync()
    {
        await using var db = database.Open();
        return await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync("SELECT 1 / 0;", Ct));
    }

    /// <summary>A connection that always calls itself open and fails where the test says.</summary>
    private sealed class ScriptedConnection : DbConnection
    {
        public Exception? FromCommand { get; init; }
        public Exception? FromRollback { get; init; }
        public Exception? FromDisposal { get; init; }
        public int Disposals { get; private set; }

        [AllowNull]
        public override string ConnectionString { get; set; } = "";
        public override string Database => "";
        public override string DataSource => "";
        public override string ServerVersion => "16.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Open() { }
        public override void Close() { }
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => new Transaction(this, isolationLevel);
        protected override DbCommand CreateDbCommand() => new Command(this);

        private static void Fail(Exception? error)
        {
            if (error is not null)
                throw error;
        }

        private sealed class Transaction(ScriptedConnection connection, IsolationLevel level) : DbTransaction
        {
            public override IsolationLevel IsolationLevel => level;
            protected override DbConnection DbConnection => connection;
            public override void Commit() { }
            public override void Rollback() => Fail(connection.FromRollback);

            protected override void Dispose(bool disposing)
            {
                connection.Disposals++;
                Fail(connection.FromDisposal);
            }
        }

        private sealed class Command(ScriptedConnection connection) : DbCommand
        {
            [AllowNull]
            public override string CommandText { get; set; } = "";
            public override int CommandTimeout { get; set; }
            public override CommandType CommandType { get; set; }
            public override bool DesignTimeVisible { get; set; }
            public override UpdateRowSource UpdatedRowSource { get; set; }
            protected override DbConnection? DbConnection { get; set; } = connection;
            protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();
            protected override DbTransaction? DbTransaction { get; set; }
            public override void Cancel() { }
            public override void Prepare() { }
            public override object? ExecuteScalar() => throw new NotSupportedException();
            protected override DbParameter CreateDbParameter() => throw new NotSupportedException();
            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();

            public override int ExecuteNonQuery()
            {
                Fail(connection.FromCommand);
                return 0;
            }
        }
    }
}
