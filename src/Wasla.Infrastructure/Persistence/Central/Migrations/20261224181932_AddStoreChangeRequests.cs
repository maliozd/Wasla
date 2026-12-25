using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Central.Migrations
{
    /// <inheritdoc />
    public partial class AddStoreChangeRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "StoreChangeRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Platform = table.Column<int>(type: "int", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CurrentStoreId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    CurrentSupplierId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    CurrentReference = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    RequestedStoreId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    RequestedSupplierId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    RequestedReference = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    Reason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    RequestedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RequestedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DecidedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    DecidedByAdminUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    DecisionNote = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    WithdrawnAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StoreChangeRequests", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StoreChangeRequests_Status_RequestedAtUtc",
                table: "StoreChangeRequests",
                columns: new[] { "Status", "RequestedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_StoreChangeRequests_TenantId_ConnectionId_RequestedAtUtc",
                table: "StoreChangeRequests",
                columns: new[] { "TenantId", "ConnectionId", "RequestedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_StoreChangeRequests_TenantId_Platform_Open",
                table: "StoreChangeRequests",
                columns: new[] { "TenantId", "Platform" },
                unique: true,
                filter: "[Status] = 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "StoreChangeRequests");
        }
    }
}
