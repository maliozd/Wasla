using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Tenant.Migrations
{
    /// <summary>
    /// GetirYemek is no longer a Wasla platform (owner decision of 2026-12-17). It only ever had a mock client, and the
    /// owner confirmed that every stored row of it is test data. This migration deletes every row of platform value 2
    /// and changes no schema: a row of a value the enum no longer has breaks the Live Screen snapshot, the Worker pass
    /// and report labels.
    /// <para>
    /// Ordering: value 2 is to be given to another platform. This migration must run in every database before any code
    /// or migration writes value 2 for that platform; otherwise it would delete that platform's rows. Never move it after
    /// such a change.
    /// </para>
    /// </summary>
    public partial class RemoveGetirYemekPlatformData : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Rows that refer to a connection of value 2 without a foreign key go first, while those connections still
            // exist to find them.
            migrationBuilder.Sql("""
                DELETE FROM [SyncLogs]
                WHERE [PlatformConnectionId] IN (SELECT [Id] FROM [PlatformConnections] WHERE [Platform] = 2);
                """);
            migrationBuilder.Sql("""
                DELETE FROM [PlatformCommands]
                WHERE [ConnectionId] IN (SELECT [Id] FROM [PlatformConnections] WHERE [Platform] = 2);
                """);
            migrationBuilder.Sql("""
                DELETE FROM [PlatformTargetStates]
                WHERE [ConnectionId] IN (SELECT [Id] FROM [PlatformConnections] WHERE [Platform] = 2);
                """);
            migrationBuilder.Sql("""
                DELETE FROM [IntegrationErrors]
                WHERE [Platform] = 2
                   OR [PlatformConnectionId] IN (SELECT [Id] FROM [PlatformConnections] WHERE [Platform] = 2);
                """);
            migrationBuilder.Sql("""
                DELETE FROM [ProviderWebhookEvents]
                WHERE [Platform] = 2
                   OR [OrderId] IN (SELECT [Id] FROM [Orders] WHERE [Platform] = 2);
                """);

            // Orders cascade to OrderItems (and from them to OrderItemOptions) and to PrintJobs. An order's cancellation
            // reason platform always equals its platform (CK_Orders_CancellationMetadata), so it goes with the order.
            migrationBuilder.Sql("DELETE FROM [Orders] WHERE [Platform] = 2;");
            migrationBuilder.Sql("DELETE FROM [PlatformConnections] WHERE [Platform] = 2;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The deleted rows are not restored: no copy of them is kept. Rolling back leaves the data as it is.
        }
    }
}
