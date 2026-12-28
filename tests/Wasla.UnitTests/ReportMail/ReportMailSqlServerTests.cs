using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Orders;
using Wasla.UnitTests.Setup;
using static Wasla.UnitTests.ReportMail.ReportMailTestKit;

namespace Wasla.UnitTests.ReportMail;

/// <summary>
/// WAS-215 on a real SQL Server: several Web processes run the same pass at the same moment and every user gets the period
/// once; and the migration adds only its two tables and reverts.
/// </summary>
public sealed class ReportMailSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string PreviousMigration = "20261227124836_AddPlatformBranchStatusPeriods";
    private const string Migration = "20261227130155_AddUserReportMails";
    private const int Deadlock = 1205;
    private static readonly DateTime Due = new(2026, 12, 28, 5, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SimultaneousPasses_SendEachUserEachPeriodOnce()
    {
        const int Processes = 6, Users = 8;
        await using (var db = database.Open())
        {
            foreach (var user in Enumerable.Range(0, Users).Select(i => User($"user{i}")))
            {
                db.AppUsers.Add(user);
                db.UserReportMailSettings.Add(Settings(user, Due.AddDays(-9)));
            }

            await db.SaveChangesAsync(Ct);
        }

        var sender = new Sender();
        for (var day = 0; day < 3; day++)
        {
            var clock = new OperationalModeTestClock { Now = Due.AddDays(day) };
            using var barrier = new Barrier(Processes);
            await Task.WhenAll(Enumerable.Range(0, Processes).Select(p => Task.Run(async () =>
            {
                var run = Run(database.Instance($"web-{p}"), clock, sender);
                barrier.SignalAndWait(Ct);
                try
                {
                    await run.RunAsync(Tenant, Ct);
                }
                catch (Exception ex) when (ex.GetBaseException() is SqlException { Number: Deadlock })
                {
                    // SQL Server may end a pass that reads the waiting emails while others claim them. ReportMailWorker makes the
                    // pass again a minute later, and still nobody gets an email twice.
                    await Run(database.Instance($"web-{p}"), clock, sender).RunAsync(Tenant, Ct);
                }
            }, Ct)));
        }

        Assert.Equal(Users * 3, sender.Sent.Count);
        Assert.Equal(Users * 3, sender.Sent.Select(m => (m.ToEmail, m.Subject)).Distinct().Count());
        await using var check = database.Open();
        Assert.All(await check.UserReportMails.AsNoTracking().ToListAsync(Ct), m => Assert.Equal((ReportMailStatus.Sent, 1), (m.Status, m.AttemptCount)));
    }

    [Fact]
    public async Task TheMigration_AddsOnlyItsTables_AndReverts()
    {
        await using var throwaway = new SqlServerTenantDatabase();
        await throwaway.InitializeAsync();
        await using var db = throwaway.Open();
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync(PreviousMigration, Ct);
        var before = await ColumnsAsync(db);
        await migrator.MigrateAsync(Migration, Ct);
        var all = await ColumnsAsync(db);
        await migrator.MigrateAsync(PreviousMigration, Ct);

        Assert.Equal(before, await ColumnsAsync(db));
        Assert.Empty(before.Except(all));
        Assert.Equal(["UserReportMailSettings", "UserReportMails"], all.Except(before).Select(c => c.Split('.')[0]).Distinct().Order(StringComparer.Ordinal));
    }

    private static async Task<List<string>> ColumnsAsync(DbContext db) =>
        (await db.Database.SqlQuery<string>($"SELECT t.[name] + '.' + c.[name] AS [Value] FROM sys.tables t JOIN sys.columns c ON c.[object_id] = t.[object_id]").ToListAsync(Ct)).Order(StringComparer.Ordinal).ToList();
}
