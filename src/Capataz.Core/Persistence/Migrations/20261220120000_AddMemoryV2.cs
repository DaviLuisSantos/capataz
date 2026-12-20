using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Capataz.Core.Persistence.Migrations
{
    /// <summary>
    /// Memory v2: new columns in repo_memories, the job_episodes table and the two full-text indexes. The memories that
    /// existed become rejected with origin "legacy": they stop being used, none is deleted.
    /// </summary>
    [DbContext(typeof(CapatazDbContext))]
    [Migration("20261220120000_AddMemoryV2")]
    public partial class AddMemoryV2 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Kind", table: "repo_memories", type: "TEXT", nullable: false, defaultValue: "pitfall");
            migrationBuilder.AddColumn<string>(
                name: "Status", table: "repo_memories", type: "TEXT", nullable: false, defaultValue: "active");
            migrationBuilder.AddColumn<string>(name: "Reason", table: "repo_memories", type: "TEXT", nullable: true);
            migrationBuilder.AddColumn<string>(name: "CitationsJson", table: "repo_memories", type: "TEXT", nullable: true);
            migrationBuilder.AddColumn<long>(name: "SupersededBy", table: "repo_memories", type: "INTEGER", nullable: true);
            migrationBuilder.AddColumn<string>(name: "Origin", table: "repo_memories", type: "TEXT", nullable: true);
            migrationBuilder.AddColumn<int>(
                name: "Helpful", table: "repo_memories", type: "INTEGER", nullable: false, defaultValue: 0);
            migrationBuilder.AddColumn<int>(
                name: "Harmful", table: "repo_memories", type: "INTEGER", nullable: false, defaultValue: 0);
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastConfirmedAt", table: "repo_memories", type: "TEXT", nullable: true);

            migrationBuilder.Sql("UPDATE repo_memories SET Status = 'rejected', Origin = 'legacy';");

            migrationBuilder.CreateTable(
                name: "job_episodes",
                columns: table => new
                {
                    JobId = table.Column<string>(type: "TEXT", nullable: false),
                    RepoKey = table.Column<string>(type: "TEXT", nullable: false),
                    WorkspaceId = table.Column<string>(type: "TEXT", nullable: true),
                    Request = table.Column<string>(type: "TEXT", nullable: false),
                    FilesJson = table.Column<string>(type: "TEXT", nullable: false),
                    Outcome = table.Column<string>(type: "TEXT", nullable: false),
                    TestPassed = table.Column<bool>(type: "INTEGER", nullable: true),
                    RepairsJson = table.Column<string>(type: "TEXT", nullable: false),
                    Detail = table.Column<string>(type: "TEXT", nullable: true),
                    Commit = table.Column<string>(type: "TEXT", nullable: true),
                    FinishedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                },
                constraints: table => table.PrimaryKey("PK_job_episodes", x => x.JobId));

            migrationBuilder.CreateIndex(
                name: "IX_job_episodes_RepoKey_FinishedAt",
                table: "job_episodes",
                columns: new[] { "RepoKey", "FinishedAt" });

            migrationBuilder.Sql(
                "CREATE VIRTUAL TABLE search_text USING fts5(source UNINDEXED, ref UNINDEXED, body, "
                + "tokenize='unicode61 remove_diacritics 2');");
            migrationBuilder.Sql(
                "CREATE VIRTUAL TABLE search_trigram USING fts5(source UNINDEXED, ref UNINDEXED, body, tokenize='trigram');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TABLE search_trigram;");
            migrationBuilder.Sql("DROP TABLE search_text;");
            migrationBuilder.DropTable(name: "job_episodes");

            // Plain SQL: DropColumn would rebuild the table, which needs the target model this migration does not carry.
            foreach (var column in new[]
                     {
                         "Kind", "Status", "Reason", "CitationsJson", "SupersededBy", "Origin", "Helpful", "Harmful",
                         "LastConfirmedAt",
                     })
                migrationBuilder.Sql($"ALTER TABLE repo_memories DROP COLUMN {column};");
        }
    }
}
