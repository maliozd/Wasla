using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Tenant.Migrations
{
    /// <summary>
    /// WAS-47 (owner decision of 2026-12-29): there is no Setup period any more, and a new tenant starts Live. A tenant an
    /// earlier release left in Setup (1) goes Live (0) with automatic approval and automatic receipts off. In Setup both
    /// were held back whatever the switches said, so nothing starts to run by itself and the switches tell the truth
    /// afterwards; the restaurant turns on what it wants. A Live tenant keeps its settings, and a tenant without a
    /// settings row is Live already.
    /// <para>
    /// Down changes nothing: it cannot tell which tenants were in Setup, and putting a working restaurant back there
    /// would stop its automations.
    /// </para>
    /// </summary>
    public partial class MoveSetupTenantsLive : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                UPDATE [TenantOperationalSettings]
                SET [OperationalMode] = 0,
                    [AutoApproveNewOrders] = CAST(0 AS bit),
                    [AutoPrintReceiptOnAutoApprove] = CAST(0 AS bit),
                    [UpdatedAt] = SYSUTCDATETIME()
                WHERE [OperationalMode] = 1;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
