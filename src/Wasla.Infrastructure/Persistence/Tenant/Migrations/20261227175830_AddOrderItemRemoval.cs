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

            migrationBuilder.CreateIndex(
                name: "IX_Orders_ChangedReceiptDue",
                table: "Orders",
                column: "ChangedReceiptDue",
                filter: "[ChangedReceiptDue] = 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Orders_ChangedReceiptDue",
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
                name: "ItemRemovalState",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "ItemsChangedAt",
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
