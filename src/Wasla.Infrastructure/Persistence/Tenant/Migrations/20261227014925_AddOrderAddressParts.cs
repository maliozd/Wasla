using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Tenant.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderAddressParts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CustomerAddressArea",
                table: "Orders",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CustomerAddressBuilding",
                table: "Orders",
                type: "nvarchar(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CustomerAddressCity",
                table: "Orders",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CustomerAddressEntrance",
                table: "Orders",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CustomerAddressFlat",
                table: "Orders",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CustomerAddressFloor",
                table: "Orders",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CustomerAddressHouseNumber",
                table: "Orders",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "CustomerAddressLatitude",
                table: "Orders",
                type: "decimal(9,6)",
                precision: 9,
                scale: 6,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "CustomerAddressLongitude",
                table: "Orders",
                type: "decimal(9,6)",
                precision: 9,
                scale: 6,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CustomerAddressMainArea",
                table: "Orders",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CustomerAddressMapUrl",
                table: "Orders",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CustomerAddressPostcode",
                table: "Orders",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CustomerAddressStreet",
                table: "Orders",
                type: "nvarchar(300)",
                maxLength: 300,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CustomerAddressArea",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "CustomerAddressBuilding",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "CustomerAddressCity",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "CustomerAddressEntrance",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "CustomerAddressFlat",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "CustomerAddressFloor",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "CustomerAddressHouseNumber",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "CustomerAddressLatitude",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "CustomerAddressLongitude",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "CustomerAddressMainArea",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "CustomerAddressMapUrl",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "CustomerAddressPostcode",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "CustomerAddressStreet",
                table: "Orders");
        }
    }
}
