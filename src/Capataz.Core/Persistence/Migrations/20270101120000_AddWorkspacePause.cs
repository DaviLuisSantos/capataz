using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Capataz.Core.Persistence.Migrations
{
    /// <summary>The pause of a project: since when, why and until when.</summary>
    [DbContext(typeof(CapatazDbContext))]
    [Migration("20270101120000_AddWorkspacePause")]
    public partial class AddWorkspacePause : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(name: "PausedAt", table: "workspaces", type: "TEXT", nullable: true);
            migrationBuilder.AddColumn<string>(name: "PauseReason", table: "workspaces", type: "TEXT", nullable: true);
            migrationBuilder.AddColumn<DateTimeOffset>(name: "PausedUntil", table: "workspaces", type: "TEXT", nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "PausedAt", table: "workspaces");
            migrationBuilder.DropColumn(name: "PauseReason", table: "workspaces");
            migrationBuilder.DropColumn(name: "PausedUntil", table: "workspaces");
        }
    }
}
