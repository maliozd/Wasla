using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Central.Migrations
{
    /// <inheritdoc />
    public partial class AddAuthenticationBackoff : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AuthenticationFailureCounters",
                columns: table => new
                {
                    KeyHash = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false),
                    Failures = table.Column<int>(type: "int", nullable: false),
                    LastFailureUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Pending = table.Column<int>(type: "int", nullable: false),
                    PendingExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    RunningChecks = table.Column<byte[]>(type: "varbinary(512)", maxLength: 512, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AuthenticationFailureCounters", x => x.KeyHash);
                });

            migrationBuilder.CreateTable(
                name: "AuthenticationKnownNetworks",
                columns: table => new
                {
                    KeyHash = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false),
                    LastSignInUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AuthenticationKnownNetworks", x => x.KeyHash);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AuthenticationFailureCounters_ExpiresAtUtc",
                table: "AuthenticationFailureCounters",
                column: "ExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_AuthenticationKnownNetworks_ExpiresAtUtc",
                table: "AuthenticationKnownNetworks",
                column: "ExpiresAtUtc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AuthenticationFailureCounters");

            migrationBuilder.DropTable(
                name: "AuthenticationKnownNetworks");
        }
    }
}
