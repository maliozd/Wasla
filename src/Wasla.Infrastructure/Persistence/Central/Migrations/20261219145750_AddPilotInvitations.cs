using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Central.Migrations
{
    /// <summary>
    /// Free pilot invitations: the <c>PilotInvitations</c> table (one per registration, token stored only as its SHA-256
    /// hash) and the nullable <c>RegistrationDrafts.PilotInvitationId</c>. Additive; inserts no row.
    /// </summary>
    public partial class AddPilotInvitations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "PilotInvitationId",
                table: "RegistrationDrafts",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PilotInvitations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PendingRegistrationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TokenHash = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    TokenIssuedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CompletedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    OwnerUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PilotInvitations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PilotInvitations_PendingRegistrations_PendingRegistrationId",
                        column: x => x.PendingRegistrationId,
                        principalTable: "PendingRegistrations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RegistrationDrafts_PilotInvitationId",
                table: "RegistrationDrafts",
                column: "PilotInvitationId",
                filter: "[PilotInvitationId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PilotInvitations_PendingRegistrationId",
                table: "PilotInvitations",
                column: "PendingRegistrationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PilotInvitations_TokenHash",
                table: "PilotInvitations",
                column: "TokenHash",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_RegistrationDrafts_PilotInvitations_PilotInvitationId",
                table: "RegistrationDrafts",
                column: "PilotInvitationId",
                principalTable: "PilotInvitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Rolling back would drop the record of which restaurants were invited as free pilots and leave registrations
            // in a status (PilotInvited = 7) an older build does not know. Refuse while any exists; nothing is changed
            // when this stops.
            migrationBuilder.Sql(
                """
                IF EXISTS (SELECT 1 FROM [PilotInvitations]) OR EXISTS (SELECT 1 FROM [PendingRegistrations] WHERE [Status] = 7)
                    THROW 50901, 'Pilot invitations: PilotInvitations or a PilotInvited registration holds rows. Roll forward, or export and remove them before rolling back AddPilotInvitations.', 1;
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_RegistrationDrafts_PilotInvitations_PilotInvitationId",
                table: "RegistrationDrafts");

            migrationBuilder.DropTable(
                name: "PilotInvitations");

            migrationBuilder.DropIndex(
                name: "IX_RegistrationDrafts_PilotInvitationId",
                table: "RegistrationDrafts");

            migrationBuilder.DropColumn(
                name: "PilotInvitationId",
                table: "RegistrationDrafts");
        }
    }
}
