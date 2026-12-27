using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Tenant.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderItemRemoval : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "ChangedReceiptDue",
                table: "Orders",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ItemRemovalRequestJson",
                table: "Orders",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ItemRemovalRequestedAt",
                table: "Orders",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ItemRemovalSentAt",
                table: "Orders",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ItemRemovalState",
                table: "Orders",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ItemsChangedAt",
                table: "Orders",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PackageClosedAt",
                table: "Orders",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PackageReplacedAt",
                table: "Orders",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PackageStepDue",
                table: "Orders",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PackageStepTriedAt",
                table: "Orders",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PackageStepTries",
                table: "Orders",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "RemovedItemsJson",
                table: "Orders",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "TotalBeforeItemsChanged",
                table: "Orders",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "OrderPreviousPackages",
                columns: table => new
                {
                    Platform = table.Column<int>(type: "int", nullable: false),
                    ExternalOrderId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PreparationMinutes = table.Column<int>(type: "int", nullable: true),
                    ReplacedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderPreviousPackages", x => new { x.Platform, x.ExternalOrderId });
                    table.ForeignKey(
                        name: "FK_OrderPreviousPackages_Orders_OrderId",
                        column: x => x.OrderId,
                        principalTable: "Orders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Orders_ChangedReceiptDue",
                table: "Orders",
                column: "ChangedReceiptDue",
                filter: "[ChangedReceiptDue] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_Orders_ItemRemovalState",
                table: "Orders",
                column: "ItemRemovalState",
                filter: "[ItemRemovalState] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Orders_PackageStepDue",
                table: "Orders",
                column: "PackageStepDue",
                filter: "[PackageStepDue] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_OrderPreviousPackages_OrderId",
                table: "OrderPreviousPackages",
                column: "OrderId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OrderPreviousPackages");

            migrationBuilder.DropIndex(
                name: "IX_Orders_ChangedReceiptDue",
                table: "Orders");

            migrationBuilder.DropIndex(
                name: "IX_Orders_ItemRemovalState",
                table: "Orders");

            migrationBuilder.DropIndex(
                name: "IX_Orders_PackageStepDue",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "ChangedReceiptDue",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "ItemRemovalRequestJson",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "ItemRemovalRequestedAt",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "ItemRemovalSentAt",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "ItemRemovalState",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "ItemsChangedAt",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "PackageClosedAt",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "PackageReplacedAt",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "PackageStepDue",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "PackageStepTriedAt",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "PackageStepTries",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "RemovedItemsJson",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "TotalBeforeItemsChanged",
                table: "Orders");
        }
    }
}
