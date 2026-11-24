using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Capataz.Core.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialEventLog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "events",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    taskId = table.Column<string>(type: "TEXT", nullable: false),
                    seq = table.Column<int>(type: "INTEGER", nullable: false),
                    type = table.Column<string>(type: "TEXT", nullable: false),
                    occurredAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    payload = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_events", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_events_taskId_seq",
                table: "events",
                columns: new[] { "taskId", "seq" },
                unique: true);

            // The event log is append-only: the database itself refuses updates and deletes.
            migrationBuilder.Sql(
                "CREATE TRIGGER events_no_update BEFORE UPDATE ON events " +
                "BEGIN SELECT RAISE(ABORT, 'events are append-only'); END;");
            migrationBuilder.Sql(
                "CREATE TRIGGER events_no_delete BEFORE DELETE ON events " +
                "BEGIN SELECT RAISE(ABORT, 'events are append-only'); END;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS events_no_delete;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS events_no_update;");
            migrationBuilder.DropTable(
                name: "events");
        }
    }
}
