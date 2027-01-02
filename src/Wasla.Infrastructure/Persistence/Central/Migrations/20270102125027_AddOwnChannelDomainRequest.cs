using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.Persistence.Central.Migrations
{
    /// <inheritdoc />
    public partial class AddOwnChannelDomainRequest : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DomainName",
                table: "OwnChannelRequests",
                type: "nvarchar(253)",
                maxLength: 253,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "OwnsDomain",
                table: "OwnChannelRequests",
                type: "bit",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // A release without this migration takes every request for one to publish.
            migrationBuilder.Sql("DELETE FROM [OwnChannelRequests] WHERE [Kind] = 2;");

            migrationBuilder.DropColumn(
                name: "DomainName",
                table: "OwnChannelRequests");

            migrationBuilder.DropColumn(
                name: "OwnsDomain",
                table: "OwnChannelRequests");
        }
    }
}
