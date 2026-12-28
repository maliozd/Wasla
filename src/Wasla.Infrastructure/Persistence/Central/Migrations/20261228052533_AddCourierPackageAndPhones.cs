using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Central.Migrations
{
    /// <inheritdoc />
    public partial class AddCourierPackageAndPhones : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CourierPackage",
                table: "Tenants",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "CourierCodeTries",
                columns: table => new
                {
                    KeyHash = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false),
                    Count = table.Column<int>(type: "int", nullable: false),
                    EndsAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CourierCodeTries", x => x.KeyHash);
                });

            migrationBuilder.CreateTable(
                name: "CourierPackageChanges",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Before = table.Column<int>(type: "int", nullable: false),
                    After = table.Column<int>(type: "int", nullable: false),
                    ActorKind = table.Column<int>(type: "int", nullable: false),
                    ActorId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ChangedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CourierPackageChanges", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CourierPhones",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CourierId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CodeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    QrSecretHash = table.Column<string>(type: "nvarchar(88)", maxLength: 88, nullable: true),
                    DigitsHash = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: true),
                    CodeExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    TokenHash = table.Column<string>(type: "nvarchar(88)", maxLength: 88, nullable: true),
                    ConnectedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CourierPhones", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CourierPhones_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CourierCodeTries_EndsAtUtc",
                table: "CourierCodeTries",
                column: "EndsAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_CourierPackageChanges_TenantId_Id",
                table: "CourierPackageChanges",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_CourierPhones_DigitsHash",
                table: "CourierPhones",
                column: "DigitsHash",
                unique: true,
                filter: "[DigitsHash] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CourierPhones_QrSecretHash",
                table: "CourierPhones",
                column: "QrSecretHash",
                unique: true,
                filter: "[QrSecretHash] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CourierPhones_TenantId_CourierId",
                table: "CourierPhones",
                columns: new[] { "TenantId", "CourierId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CourierPhones_TokenHash",
                table: "CourierPhones",
                column: "TokenHash",
                unique: true,
                filter: "[TokenHash] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CourierCodeTries");

            migrationBuilder.DropTable(
                name: "CourierPackageChanges");

            migrationBuilder.DropTable(
                name: "CourierPhones");

            migrationBuilder.DropColumn(
                name: "CourierPackage",
                table: "Tenants");
        }
    }
}
