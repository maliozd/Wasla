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
            // The name would be lost, and in the release before it the team's page takes every request for one to publish. Refuse
            // while a request for a domain exists; nothing is changed when this stops.
            migrationBuilder.Sql(
                """
                IF EXISTS (SELECT 1 FROM [OwnChannelRequests] WHERE [Kind] = 2)
                    THROW 50424, 'WAS-424: requests for a domain exist that the previous build takes for requests to publish. Roll forward instead of rolling back AddOwnChannelDomainRequest.', 1;
                """);

            migrationBuilder.DropColumn(
                name: "DomainName",
                table: "OwnChannelRequests");

            migrationBuilder.DropColumn(
                name: "OwnsDomain",
                table: "OwnChannelRequests");
        }
    }
}
