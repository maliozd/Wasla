using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Tenant.Migrations
{
    /// <inheritdoc />
    public partial class AddCourierOperations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CourierOperations",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    CourierId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OperationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<int>(type: "int", nullable: false),
                    DeliveryId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ContentHash = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: true),
                    Outcome = table.Column<int>(type: "int", nullable: false),
                    Packages = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    State = table.Column<int>(type: "int", nullable: false),
                    Recipient = table.Column<int>(type: "int", nullable: true),
                    UndeliveredReason = table.Column<int>(type: "int", nullable: true),
                    UndoUntil = table.Column<DateTime>(type: "datetime2", nullable: true),
                    DueAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    FailingSince = table.Column<DateTime>(type: "datetime2", nullable: true),
                    PressedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CourierOperations", x => x.Id);
                    table.CheckConstraint("CK_CourierOperations_Due", "(State IN (2, 3) AND DueAt IS NOT NULL) OR (State NOT IN (2, 3) AND DueAt IS NULL)");
                    table.ForeignKey(
                        name: "FK_CourierOperations_Couriers_CourierId",
                        column: x => x.CourierId,
                        principalTable: "Couriers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CourierOperations_Deliveries_DeliveryId",
                        column: x => x.DeliveryId,
                        principalTable: "Deliveries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CourierOperations_CourierId_OperationId",
                table: "CourierOperations",
                columns: new[] { "CourierId", "OperationId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CourierOperations_DeliveryId_Waiting",
                table: "CourierOperations",
                column: "DeliveryId",
                unique: true,
                filter: "[State] = 2");

            migrationBuilder.CreateIndex(
                name: "IX_CourierOperations_State_DueAt",
                table: "CourierOperations",
                columns: new[] { "State", "DueAt" },
                filter: "[DueAt] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CourierOperations");
        }
    }
}
