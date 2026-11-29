using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Tenant.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderAutomationState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AutoApproveCallStartedAt",
                table: "Orders",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<byte>(
                name: "AutoApproveState",
                table: "Orders",
                type: "tinyint",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "FirstReceiptDue",
                table: "Orders",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_Orders_AutoApproveState",
                table: "Orders",
                column: "AutoApproveState",
                filter: "[AutoApproveState] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Orders_FirstReceiptDue",
                table: "Orders",
                column: "FirstReceiptDue",
                filter: "[FirstReceiptDue] = 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Orders_AutoApproveState",
                table: "Orders");

            migrationBuilder.DropIndex(
                name: "IX_Orders_FirstReceiptDue",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "AutoApproveCallStartedAt",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "AutoApproveState",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "FirstReceiptDue",
                table: "Orders");
        }
    }
}
