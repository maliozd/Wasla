using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Tenant.Migrations
{
    /// <summary>
    /// WAS-369: when Wasla removed an order's customer data, and an index of the orders that still have it. It changes no
    /// stored order and removes nothing. Reverting drops the marks: data that was removed does not come back, and a later
    /// payload of the platform could store a customer again.
    /// </summary>
    public partial class AddOrderCustomerDataRemovedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CustomerDataRemovedAt",
                table: "Orders",
                type: "datetime2",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Orders_OrderedAt_CustomerDataKept",
                table: "Orders",
                column: "OrderedAt",
                filter: "[CustomerDataRemovedAt] IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Orders_OrderedAt_CustomerDataKept",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "CustomerDataRemovedAt",
                table: "Orders");
        }
    }
}
