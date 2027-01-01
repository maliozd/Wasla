using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Central.Migrations
{
    /// <inheritdoc />
    public partial class AddTermsAcceptances : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TermsAcceptances",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PendingRegistrationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BusinessName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    PrimaryDomain = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    AcceptedByName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    AcceptedByEmail = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    AcceptedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    TermsVersion = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    PrivacyNoticeVersion = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TermsAcceptances", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TermsAcceptances_PendingRegistrationId",
                table: "TermsAcceptances",
                column: "PendingRegistrationId");

            migrationBuilder.CreateIndex(
                name: "IX_TermsAcceptances_PrimaryDomain",
                table: "TermsAcceptances",
                column: "PrimaryDomain");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The rows are the evidence of contracts and are kept for ten years after a business leaves. Refuse while one
            // exists; nothing is changed when this stops.
            migrationBuilder.Sql(
                """
                IF EXISTS (SELECT 1 FROM [TermsAcceptances])
                    THROW 50314, 'WAS-314: TermsAcceptances holds acceptances of the terms of use, which are evidence of contracts. Export them and roll forward instead of rolling back AddTermsAcceptances.', 1;
                """);

            migrationBuilder.DropTable(
                name: "TermsAcceptances");
        }
    }
}
