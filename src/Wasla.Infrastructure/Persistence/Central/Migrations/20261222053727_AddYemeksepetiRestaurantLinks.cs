using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Central.Migrations
{
    /// <inheritdoc />
    public partial class AddYemeksepetiRestaurantLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "YemeksepetiRestaurantLinks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RemoteId = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    RestaurantReference = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    VendorCode = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    CountryCode = table.Column<string>(type: "char(2)", unicode: false, fixedLength: true, maxLength: 2, nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    Problem = table.Column<int>(type: "int", nullable: true),
                    RequestedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    SentAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    MappedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    FirstOrderAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ProblemAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    RetiredAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_YemeksepetiRestaurantLinks", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "YemeksepetiUnroutedOrders",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RemoteId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ExternalOrderId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    OrderCode = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    VendorCode = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    IsTest = table.Column<bool>(type: "bit", nullable: false),
                    FirstReceivedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    LastReceivedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Attempts = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_YemeksepetiUnroutedOrders", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_YemeksepetiRestaurantLinks_RemoteId",
                table: "YemeksepetiRestaurantLinks",
                column: "RemoteId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_YemeksepetiRestaurantLinks_TenantId_Active",
                table: "YemeksepetiRestaurantLinks",
                column: "TenantId",
                unique: true,
                filter: "[RetiredAtUtc] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_YemeksepetiRestaurantLinks_VendorCode",
                table: "YemeksepetiRestaurantLinks",
                column: "VendorCode");

            migrationBuilder.CreateIndex(
                name: "IX_YemeksepetiUnroutedOrders_LastReceivedAtUtc",
                table: "YemeksepetiUnroutedOrders",
                column: "LastReceivedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_YemeksepetiUnroutedOrders_RemoteId_ExternalOrderId",
                table: "YemeksepetiUnroutedOrders",
                columns: new[] { "RemoteId", "ExternalOrderId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "YemeksepetiRestaurantLinks");

            migrationBuilder.DropTable(
                name: "YemeksepetiUnroutedOrders");
        }
    }
}
