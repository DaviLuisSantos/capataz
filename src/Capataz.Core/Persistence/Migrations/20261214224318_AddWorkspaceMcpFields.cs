using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Capataz.Core.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkspaceMcpFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DefaultMode",
                table: "workspaces",
                type: "TEXT",
                nullable: false,
                defaultValue: "code");

            migrationBuilder.AddColumn<string>(
                name: "McpServersJson",
                table: "workspaces",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DefaultMode",
                table: "workspaces");

            migrationBuilder.DropColumn(
                name: "McpServersJson",
                table: "workspaces");
        }
    }
}
