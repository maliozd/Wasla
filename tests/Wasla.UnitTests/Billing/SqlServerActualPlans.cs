using System.Data.Common;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Wasla.UnitTests.Billing;

/// <summary>
/// Records the actual plan of every query carrying one of <paramref name="tags"/>, in the order they run. Just before such
/// a query runs it turns on <c>SET STATISTICS XML</c> for the query's session; SQL Server then returns the plan the query
/// ran with as a result set after its rows, read here when the caller closes the reader. The query text and its own
/// result are unchanged, and nothing is read from the server's shared plan cache, which a test cannot rely on: SQL Server
/// drops a database's cached plans when it auto-closes the database (LocalDB creates every test database with AUTO_CLOSE
/// on) and evicts cached plans under memory pressure. The setting ends with the session's use: a pooled session is reset
/// when it is handed out again, so it never reaches the pool's next user.
/// </summary>
internal sealed class SqlServerActualPlans(params string[] tags) : DbCommandInterceptor
{
    public static readonly XNamespace Showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    private const string ShowplanColumn = "Microsoft SQL Server 2005 XML Showplan";

    public List<ActualPlanRead> Reads { get; } = [];

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (TagOf(command) is not null)
        {
            await using var statisticsXml = command.Connection!.CreateCommand();
            statisticsXml.Transaction = command.Transaction;
            statisticsXml.CommandText = "SET STATISTICS XML ON;";
            await statisticsXml.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    public override async ValueTask<InterceptionResult> DataReaderClosingAsync(
        DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
    {
        if (TagOf(command) is { } tag)
        {
            XDocument? plan = null;
            var reader = eventData.DataReader;
            while (await reader.NextResultAsync().ConfigureAwait(false))
            {
                while (await reader.ReadAsync().ConfigureAwait(false))
                {
                    if (reader.FieldCount == 1 && reader.GetName(0) == ShowplanColumn)
                        plan = XDocument.Parse(reader.GetString(0));
                }
            }

            Reads.Add(new ActualPlanRead(tag, command.CommandText, plan));
        }

        return result;
    }

    private string? TagOf(DbCommand command) =>
        tags.FirstOrDefault(tag => command.CommandText.Contains("-- " + tag, StringComparison.Ordinal));
}

/// <summary>A query <see cref="SqlServerActualPlans"/> recorded: its tag, its text and the plan it ran with, if SQL Server returned one.</summary>
internal sealed record ActualPlanRead(string Tag, string CommandText, XDocument? Plan)
{
    // A failed assertion names the query by its tag instead of printing its whole plan.
    public override string ToString() => Tag;
}
