using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Tenant.Migrations
{
    /// <inheritdoc />
    public partial class AddWaslaOrderNumber : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "OrderNumbering",
                table: "TenantOperationalSettings",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "OrderNumberingChangesAtUtc",
                table: "TenantOperationalSettings",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OrderNumberingUntilChange",
                table: "TenantOperationalSettings",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "WaslaOrderNumber",
                table: "Orders",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "WaslaOrderNumberSequence",
                table: "Orders",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "OrderNumberCounters",
                columns: table => new
                {
                    Sequence = table.Column<int>(type: "int", nullable: false),
                    LastNumber = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderNumberCounters", x => x.Sequence);
                });

            migrationBuilder.InsertData(
                table: "OrderNumberCounters",
                columns: new[] { "Sequence", "LastNumber" },
                values: new object[] { 0, 0 });

            migrationBuilder.CreateIndex(
                name: "IX_Orders_WaslaOrderNumber",
                table: "Orders",
                columns: new[] { "WaslaOrderNumber", "WaslaOrderNumberSequence" },
                unique: true,
                filter: "[WaslaOrderNumber] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Orders_WaslaOrderNumber",
                table: "Orders",
                sql: "(WaslaOrderNumber IS NULL AND WaslaOrderNumberSequence IS NULL) OR (WaslaOrderNumber IS NOT NULL AND WaslaOrderNumberSequence IS NOT NULL AND WaslaOrderNumber >= 1)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OrderNumberCounters");

            migrationBuilder.DropIndex(
                name: "IX_Orders_WaslaOrderNumber",
                table: "Orders");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Orders_WaslaOrderNumber",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "OrderNumbering",
                table: "TenantOperationalSettings");

            migrationBuilder.DropColumn(
                name: "OrderNumberingChangesAtUtc",
                table: "TenantOperationalSettings");

            migrationBuilder.DropColumn(
                name: "OrderNumberingUntilChange",
                table: "TenantOperationalSettings");

            migrationBuilder.DropColumn(
                name: "WaslaOrderNumber",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "WaslaOrderNumberSequence",
                table: "Orders");
        }
    }
}
