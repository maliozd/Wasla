using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Tenant.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderRefundAnswers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Answer",
                table: "OrderRefundItems",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AnswerReasonCode",
                table: "OrderRefundItems",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "AnswerSentAt",
                table: "OrderRefundItems",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AnswerState",
                table: "OrderRefundItems",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AnsweredByUserId",
                table: "OrderRefundItems",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "HasPhotosWithoutLink",
                table: "OrderRefundItems",
                type: "bit",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Answer",
                table: "OrderRefundItems");

            migrationBuilder.DropColumn(
                name: "AnswerReasonCode",
                table: "OrderRefundItems");

            migrationBuilder.DropColumn(
                name: "AnswerSentAt",
                table: "OrderRefundItems");

            migrationBuilder.DropColumn(
                name: "AnswerState",
                table: "OrderRefundItems");

            migrationBuilder.DropColumn(
                name: "AnsweredByUserId",
                table: "OrderRefundItems");

            migrationBuilder.DropColumn(
                name: "HasPhotosWithoutLink",
                table: "OrderRefundItems");
        }
    }
}
