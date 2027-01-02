using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Central.Migrations
{
    /// <inheritdoc />
    public partial class AddTenantPackages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Package",
                table: "Tenants",
                type: "int",
                nullable: false,
                defaultValue: 2);

            migrationBuilder.CreateTable(
                name: "TenantPackageChanges",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Before = table.Column<int>(type: "int", nullable: false),
                    After = table.Column<int>(type: "int", nullable: false),
                    ActorKind = table.Column<int>(type: "int", nullable: false),
                    ActorId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ChangedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TenantPackageChanges", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TenantPackageChanges_TenantId_Id",
                table: "TenantPackageChanges",
                columns: new[] { "TenantId", "Id" });

            // The plan Pro+ is gone: whoever chose it gets Pro. A pilot is always Pro, whatever its invitation named.
            migrationBuilder.Sql(
                """
                UPDATE [PendingRegistrations] SET [PlanCode] = N'Pro'
                WHERE [PlanCode] = N'ProPlus'
                   OR ([PlanCode] <> N'Pro' AND EXISTS (SELECT 1 FROM [PilotInvitations] AS [i] WHERE [i].[PendingRegistrationId] = [PendingRegistrations].[Id]));

                UPDATE [RegistrationDrafts] SET [PlanCode] = N'Pro'
                WHERE [PlanCode] = N'ProPlus' OR ([PlanCode] <> N'Pro' AND [PilotInvitationId] IS NOT NULL);

                UPDATE [TenantMemberships] SET [PlanCode] = N'Pro' WHERE [PlanCode] = N'ProPlus';
                UPDATE [BillingSubscriptions] SET [PlanCode] = N'Pro' WHERE [PlanCode] = N'ProPlus';
                """);

            // A Pro+ price must never become a Pro price. A row no subscription was priced from and nobody corrected is
            // removed; the others are evidence of an agreement or of a correction and stay as they are.
            migrationBuilder.Sql(
                """
                DELETE FROM [BillingPlanPrices]
                WHERE [PlanCode] = N'ProPlus'
                  AND NOT EXISTS (SELECT 1 FROM [BillingSubscriptions] AS [s] WHERE [s].[PlanPriceId] = [BillingPlanPrices].[Id])
                  AND NOT EXISTS (SELECT 1 FROM [BillingPlanPriceCorrections] AS [c] WHERE [c].[PlanPriceId] = [BillingPlanPrices].[Id]);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The changes are the record of who gave or took a package, and a business moved to Starter would silently become
            // Pro again. Refuse while one exists; nothing is changed when this stops. What Up did to Pro+ is not undone.
            migrationBuilder.Sql(
                """
                IF EXISTS (SELECT 1 FROM [TenantPackageChanges]) OR EXISTS (SELECT 1 FROM [Tenants] WHERE [Package] <> 2)
                    THROW 50430, 'WAS-430: businesses hold packages that the previous build does not know. Roll forward instead of rolling back AddTenantPackages.', 1;
                """);

            migrationBuilder.DropTable(
                name: "TenantPackageChanges");

            migrationBuilder.DropColumn(
                name: "Package",
                table: "Tenants");
        }
    }
}
