using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Capataz.Core.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkspacesAndThreads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "WorkspaceId",
                table: "repo_memories",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "workspaces",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    Description = table.Column<string>(type: "TEXT", nullable: true),
                    Icon = table.Column<string>(type: "TEXT", nullable: true),
                    Color = table.Column<string>(type: "TEXT", nullable: true),
                    RepoPath = table.Column<string>(type: "TEXT", nullable: true),
                    DefaultBaseRef = table.Column<string>(type: "TEXT", nullable: true),
                    Instructions = table.Column<string>(type: "TEXT", nullable: true),
                    MemoryMode = table.Column<string>(type: "TEXT", nullable: false),
                    DefaultWorker = table.Column<string>(type: "TEXT", nullable: true),
                    DefaultModel = table.Column<string>(type: "TEXT", nullable: true),
                    TestCommand = table.Column<string>(type: "TEXT", nullable: true),
                    BuildCommand = table.Column<string>(type: "TEXT", nullable: true),
                    AutoMerge = table.Column<bool>(type: "INTEGER", nullable: true),
                    ArchivedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workspaces", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "workspace_context_items",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    WorkspaceId = table.Column<string>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    Label = table.Column<string>(type: "TEXT", nullable: false),
                    Value = table.Column<string>(type: "TEXT", nullable: false),
                    Pinned = table.Column<bool>(type: "INTEGER", nullable: false),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workspace_context_items", x => x.Id);
                    table.ForeignKey(
                        name: "FK_workspace_context_items_workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "thread_metadata",
                columns: table => new
                {
                    RootJobId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    WorkspaceId = table.Column<string>(type: "TEXT", nullable: true),
                    Title = table.Column<string>(type: "TEXT", nullable: true),
                    Pinned = table.Column<bool>(type: "INTEGER", nullable: false),
                    Archived = table.Column<bool>(type: "INTEGER", nullable: false),
                    MovedFromWorkspaceId = table.Column<string>(type: "TEXT", nullable: true),
                    SummaryCheckpoint = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_thread_metadata", x => x.RootJobId);
                    table.ForeignKey(
                        name: "FK_thread_metadata_workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.DropIndex(
                name: "IX_repo_memories_RepoKey_ExpiresAt",
                table: "repo_memories");

            migrationBuilder.CreateIndex(
                name: "IX_repo_memories_RepoKey_WorkspaceId_ExpiresAt",
                table: "repo_memories",
                columns: new[] { "RepoKey", "WorkspaceId", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_workspace_context_items_WorkspaceId_SortOrder",
                table: "workspace_context_items",
                columns: new[] { "WorkspaceId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_thread_metadata_WorkspaceId_Archived_Pinned_UpdatedAt",
                table: "thread_metadata",
                columns: new[] { "WorkspaceId", "Archived", "Pinned", "UpdatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_workspaces_ArchivedAt_UpdatedAt",
                table: "workspaces",
                columns: new[] { "ArchivedAt", "UpdatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "workspace_context_items");

            migrationBuilder.DropTable(
                name: "thread_metadata");

            migrationBuilder.DropTable(
                name: "workspaces");

            migrationBuilder.DropIndex(
                name: "IX_repo_memories_RepoKey_WorkspaceId_ExpiresAt",
                table: "repo_memories");

            migrationBuilder.CreateIndex(
                name: "IX_repo_memories_RepoKey_ExpiresAt",
                table: "repo_memories",
                columns: new[] { "RepoKey", "ExpiresAt" });

            migrationBuilder.DropColumn(
                name: "WorkspaceId",
                table: "repo_memories");
        }
    }
}
