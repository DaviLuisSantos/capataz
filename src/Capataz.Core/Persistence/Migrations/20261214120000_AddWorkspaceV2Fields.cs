using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Capataz.Core.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkspaceV2Fields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "InstructionsMode",
                table: "workspaces",
                type: "TEXT",
                nullable: false,
                defaultValue: "manual");

            migrationBuilder.AddColumn<string>(
                name: "PendingInstructions",
                table: "workspaces",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PendingInstructionsReason",
                table: "workspaces",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PendingInstructionsAt",
                table: "workspaces",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PreviousInstructions",
                table: "workspaces",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "InstructionsUpdatedAt",
                table: "workspaces",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "JobsSinceInstructionsUpdate",
                table: "workspaces",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "InstructionsMode",
                table: "workspaces");

            migrationBuilder.DropColumn(
                name: "PendingInstructions",
                table: "workspaces");

            migrationBuilder.DropColumn(
                name: "PendingInstructionsReason",
                table: "workspaces");

            migrationBuilder.DropColumn(
                name: "PendingInstructionsAt",
                table: "workspaces");

            migrationBuilder.DropColumn(
                name: "PreviousInstructions",
                table: "workspaces");

            migrationBuilder.DropColumn(
                name: "InstructionsUpdatedAt",
                table: "workspaces");

            migrationBuilder.DropColumn(
                name: "JobsSinceInstructionsUpdate",
                table: "workspaces");
        }
    }
}
