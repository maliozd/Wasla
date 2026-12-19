using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Tenant.Migrations
{
    /// <inheritdoc />
    public partial class AddPlatformTargetStatesAndCommands : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PlatformCommands",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TargetKind = table.Column<int>(type: "int", nullable: false),
                    ProviderTargetId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    TargetStatus = table.Column<int>(type: "int", nullable: false),
                    DesiredVersion = table.Column<int>(type: "int", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "nvarchar(88)", maxLength: 88, nullable: false),
                    StoreIdSnapshot = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    SupplierIdSnapshot = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Status = table.Column<int>(type: "int", nullable: false),
                    ProviderStatusCode = table.Column<int>(type: "int", nullable: true),
                    Outcome = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    LastError = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    RequestedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ReadBackStatus = table.Column<int>(type: "int", nullable: true),
                    ReadBackAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    UnknownAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    VerificationAttempts = table.Column<int>(type: "int", nullable: false),
                    NextReadAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LockedUntil = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlatformCommands", x => x.Id);
                    table.CheckConstraint("CK_PlatformCommands_DesiredVersion", "DesiredVersion > 0");
                    table.CheckConstraint("CK_PlatformCommands_ReadBack", "(ReadBackStatus IS NULL AND ReadBackAt IS NULL) OR (ReadBackStatus IS NOT NULL AND ReadBackAt IS NOT NULL)");
                    table.CheckConstraint("CK_PlatformCommands_Status", "Status IN (1, 2, 3, 4, 5, 6, 7)");
                    table.CheckConstraint("CK_PlatformCommands_Target", "(TargetKind = 1 AND TargetStatus IN (1, 2) AND (ReadBackStatus IS NULL OR ReadBackStatus IN (1, 2, 5))) OR (TargetKind = 2 AND TargetStatus IN (3, 4) AND (ReadBackStatus IS NULL OR ReadBackStatus IN (3, 4, 5)))");
                    table.CheckConstraint("CK_PlatformCommands_VerificationAttempts", "VerificationAttempts >= 0");
                });

            migrationBuilder.CreateTable(
                name: "PlatformTargetStates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TargetKind = table.Column<int>(type: "int", nullable: false),
                    ProviderTargetId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    StoreIdSnapshot = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    DesiredStatus = table.Column<int>(type: "int", nullable: true),
                    DesiredVersion = table.Column<int>(type: "int", nullable: false),
                    DesiredByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    DesiredAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ObservedStatus = table.Column<int>(type: "int", nullable: true),
                    ObservedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    Reconciliation = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlatformTargetStates", x => x.Id);
                    table.CheckConstraint("CK_PlatformTargetStates_Desired", "(DesiredVersion = 0 AND DesiredStatus IS NULL AND DesiredByUserId IS NULL AND DesiredAt IS NULL) OR (DesiredVersion > 0 AND DesiredStatus IS NOT NULL AND DesiredByUserId IS NOT NULL AND DesiredAt IS NOT NULL)");
                    table.CheckConstraint("CK_PlatformTargetStates_Observed", "(ObservedStatus IS NULL AND ObservedAt IS NULL) OR (ObservedStatus IS NOT NULL AND ObservedAt IS NOT NULL)");
                    table.CheckConstraint("CK_PlatformTargetStates_Reconciliation", "Reconciliation IN (1, 2, 3, 4, 5)");
                    table.CheckConstraint("CK_PlatformTargetStates_Target", "(TargetKind = 1 AND (DesiredStatus IS NULL OR DesiredStatus IN (1, 2)) AND (ObservedStatus IS NULL OR ObservedStatus IN (1, 2, 5))) OR (TargetKind = 2 AND DesiredStatus IS NOT NULL AND DesiredStatus IN (3, 4) AND (ObservedStatus IS NULL OR ObservedStatus IN (3, 4, 5)))");
                });

            migrationBuilder.CreateIndex(
                name: "IX_PlatformCommands_ConnectionId_TargetKind_ProviderTargetId",
                table: "PlatformCommands",
                columns: new[] { "ConnectionId", "TargetKind", "ProviderTargetId" });

            migrationBuilder.CreateIndex(
                name: "IX_PlatformCommands_IdempotencyKey",
                table: "PlatformCommands",
                column: "IdempotencyKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlatformCommands_Status_NextReadAt",
                table: "PlatformCommands",
                columns: new[] { "Status", "NextReadAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PlatformTargetStates_ConnectionId_TargetKind_ProviderTargetId",
                table: "PlatformTargetStates",
                columns: new[] { "ConnectionId", "TargetKind", "ProviderTargetId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PlatformCommands");

            migrationBuilder.DropTable(
                name: "PlatformTargetStates");
        }
    }
}
