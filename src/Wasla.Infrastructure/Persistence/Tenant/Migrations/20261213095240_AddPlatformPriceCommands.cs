using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Tenant.Migrations
{
    /// <inheritdoc />
    public partial class AddPlatformPriceCommands : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_PlatformTargetStates_Desired",
                table: "PlatformTargetStates");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PlatformTargetStates_Observed",
                table: "PlatformTargetStates");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PlatformTargetStates_Target",
                table: "PlatformTargetStates");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PlatformCommands_ReadBack",
                table: "PlatformCommands");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PlatformCommands_Target",
                table: "PlatformCommands");

            migrationBuilder.AddColumn<decimal>(
                name: "DesiredPrice",
                table: "PlatformTargetStates",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ObservedPrice",
                table: "PlatformTargetStates",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "TargetStatus",
                table: "PlatformCommands",
                type: "int",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "int");

            migrationBuilder.AddColumn<string>(
                name: "ProviderRequestId",
                table: "PlatformCommands",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ReadBackPrice",
                table: "PlatformCommands",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "TargetPrice",
                table: "PlatformCommands",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PlatformTargetStates_Desired",
                table: "PlatformTargetStates",
                sql: "(DesiredVersion = 0 AND DesiredStatus IS NULL AND DesiredPrice IS NULL AND DesiredByUserId IS NULL AND DesiredAt IS NULL) OR (DesiredVersion > 0 AND (DesiredStatus IS NOT NULL OR DesiredPrice IS NOT NULL) AND DesiredByUserId IS NOT NULL AND DesiredAt IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PlatformTargetStates_Observed",
                table: "PlatformTargetStates",
                sql: "(ObservedStatus IS NULL AND ObservedPrice IS NULL AND ObservedAt IS NULL) OR ((ObservedStatus IS NOT NULL OR ObservedPrice IS NOT NULL) AND ObservedAt IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PlatformTargetStates_Target",
                table: "PlatformTargetStates",
                sql: "(TargetKind = 1 AND (DesiredStatus IS NULL OR DesiredStatus IN (1, 2)) AND (ObservedStatus IS NULL OR ObservedStatus IN (1, 2, 5)) AND DesiredPrice IS NULL AND ObservedPrice IS NULL) OR (TargetKind = 2 AND DesiredStatus IS NOT NULL AND DesiredStatus IN (3, 4) AND (ObservedStatus IS NULL OR ObservedStatus IN (3, 4, 5)) AND DesiredPrice IS NULL AND ObservedPrice IS NULL) OR (TargetKind = 3 AND DesiredStatus IS NULL AND ObservedStatus IS NULL AND DesiredPrice IS NOT NULL AND DesiredPrice > 0 AND (ObservedPrice IS NULL OR ObservedPrice >= 0))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PlatformCommands_ReadBack",
                table: "PlatformCommands",
                sql: "(ReadBackStatus IS NULL AND ReadBackPrice IS NULL AND ReadBackAt IS NULL) OR ((ReadBackStatus IS NOT NULL OR ReadBackPrice IS NOT NULL) AND ReadBackAt IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PlatformCommands_Target",
                table: "PlatformCommands",
                sql: "(TargetKind = 1 AND TargetStatus IS NOT NULL AND TargetStatus IN (1, 2) AND (ReadBackStatus IS NULL OR ReadBackStatus IN (1, 2, 5)) AND TargetPrice IS NULL AND ReadBackPrice IS NULL AND ProviderRequestId IS NULL) OR (TargetKind = 2 AND TargetStatus IS NOT NULL AND TargetStatus IN (3, 4) AND (ReadBackStatus IS NULL OR ReadBackStatus IN (3, 4, 5)) AND TargetPrice IS NULL AND ReadBackPrice IS NULL AND ProviderRequestId IS NULL) OR (TargetKind = 3 AND TargetStatus IS NULL AND ReadBackStatus IS NULL AND TargetPrice IS NOT NULL AND TargetPrice > 0 AND (ReadBackPrice IS NULL OR ReadBackPrice >= 0))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_PlatformTargetStates_Desired",
                table: "PlatformTargetStates");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PlatformTargetStates_Observed",
                table: "PlatformTargetStates");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PlatformTargetStates_Target",
                table: "PlatformTargetStates");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PlatformCommands_ReadBack",
                table: "PlatformCommands");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PlatformCommands_Target",
                table: "PlatformCommands");

            migrationBuilder.DropColumn(
                name: "DesiredPrice",
                table: "PlatformTargetStates");

            migrationBuilder.DropColumn(
                name: "ObservedPrice",
                table: "PlatformTargetStates");

            migrationBuilder.DropColumn(
                name: "ProviderRequestId",
                table: "PlatformCommands");

            migrationBuilder.DropColumn(
                name: "ReadBackPrice",
                table: "PlatformCommands");

            migrationBuilder.DropColumn(
                name: "TargetPrice",
                table: "PlatformCommands");

            migrationBuilder.AlterColumn<int>(
                name: "TargetStatus",
                table: "PlatformCommands",
                type: "int",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "int",
                oldNullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PlatformTargetStates_Desired",
                table: "PlatformTargetStates",
                sql: "(DesiredVersion = 0 AND DesiredStatus IS NULL AND DesiredByUserId IS NULL AND DesiredAt IS NULL) OR (DesiredVersion > 0 AND DesiredStatus IS NOT NULL AND DesiredByUserId IS NOT NULL AND DesiredAt IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PlatformTargetStates_Observed",
                table: "PlatformTargetStates",
                sql: "(ObservedStatus IS NULL AND ObservedAt IS NULL) OR (ObservedStatus IS NOT NULL AND ObservedAt IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PlatformTargetStates_Target",
                table: "PlatformTargetStates",
                sql: "(TargetKind = 1 AND (DesiredStatus IS NULL OR DesiredStatus IN (1, 2)) AND (ObservedStatus IS NULL OR ObservedStatus IN (1, 2, 5))) OR (TargetKind = 2 AND DesiredStatus IS NOT NULL AND DesiredStatus IN (3, 4) AND (ObservedStatus IS NULL OR ObservedStatus IN (3, 4, 5)))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PlatformCommands_ReadBack",
                table: "PlatformCommands",
                sql: "(ReadBackStatus IS NULL AND ReadBackAt IS NULL) OR (ReadBackStatus IS NOT NULL AND ReadBackAt IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PlatformCommands_Target",
                table: "PlatformCommands",
                sql: "(TargetKind = 1 AND TargetStatus IN (1, 2) AND (ReadBackStatus IS NULL OR ReadBackStatus IN (1, 2, 5))) OR (TargetKind = 2 AND TargetStatus IN (3, 4) AND (ReadBackStatus IS NULL OR ReadBackStatus IN (3, 4, 5)))");
        }
    }
}
