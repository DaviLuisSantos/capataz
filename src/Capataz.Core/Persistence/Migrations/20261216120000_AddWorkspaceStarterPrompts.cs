using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Capataz.Core.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkspaceStarterPrompts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "StarterPromptsJson",
                table: "workspaces",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "StarterPromptsJson",
                table: "workspaces");
        }
    }
}
