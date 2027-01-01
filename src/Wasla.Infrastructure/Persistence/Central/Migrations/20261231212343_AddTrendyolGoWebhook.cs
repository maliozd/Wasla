using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Central.Migrations
{
    /// <inheritdoc />
    public partial class AddTrendyolGoWebhook : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TrendyolGoWebhookEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EventType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ExternalOrderId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    DedupKey = table.Column<string>(type: "nvarchar(44)", maxLength: 44, nullable: false),
                    EventTimestampUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    PackageStatus = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    CancelReasonCode = table.Column<int>(type: "int", nullable: true),
                    ReceivedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    LastDeliveredAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DeliveryCount = table.Column<int>(type: "int", nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    NextAttemptAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    LockedUntilUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    Outcome = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    LastError = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ProcessedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TrendyolGoWebhookEvents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TrendyolGoWebhookRoutes",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SellerId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    StoreId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TrendyolGoWebhookRoutes", x => x.TenantId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TrendyolGoWebhookEvents_DedupKey",
                table: "TrendyolGoWebhookEvents",
                column: "DedupKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TrendyolGoWebhookEvents_ExternalOrderId",
                table: "TrendyolGoWebhookEvents",
                column: "ExternalOrderId");

            migrationBuilder.CreateIndex(
                name: "IX_TrendyolGoWebhookEvents_ReceivedAtUtc",
                table: "TrendyolGoWebhookEvents",
                column: "ReceivedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_TrendyolGoWebhookEvents_Status_NextAttemptAtUtc",
                table: "TrendyolGoWebhookEvents",
                columns: new[] { "Status", "NextAttemptAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_TrendyolGoWebhookRoutes_SellerId_StoreId",
                table: "TrendyolGoWebhookRoutes",
                columns: new[] { "SellerId", "StoreId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TrendyolGoWebhookEvents");

            migrationBuilder.DropTable(
                name: "TrendyolGoWebhookRoutes");
        }
    }
}
