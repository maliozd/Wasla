using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Tenant.Migrations
{
    /// <summary>
    /// WAS-343 (owner decision of 2026-12-23): a connected platform always delivers its orders to Wasla, and no
    /// restaurant switch stops order intake. The tenant's order sync setting is dropped, and every platform connection
    /// becomes active, because no screen can turn an inactive one on again. A restaurant that does not want orders
    /// closes its store on the platform.
    /// <para>
    /// Down adds the setting back as on. It cannot tell which connections were inactive before Up, so it leaves them
    /// all active.
    /// </para>
    /// </summary>
    public partial class RemoveTenantOrderIntakeSetting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "OrderSyncEnabled",
                table: "TenantOperationalSettings");

            migrationBuilder.Sql(
                "UPDATE [PlatformConnections] SET [IsActive] = CAST(1 AS bit), [UpdatedAt] = SYSUTCDATETIME() WHERE [IsActive] = CAST(0 AS bit);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "OrderSyncEnabled",
                table: "TenantOperationalSettings",
                type: "bit",
                nullable: false,
                defaultValue: true);
        }
    }
}
