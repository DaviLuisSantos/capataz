using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Capataz.Core.Persistence.Migrations
{
    /// <summary>Indexes only: no row is touched.</summary>
    [DbContext(typeof(CapatazDbContext))]
    [Migration("20261217120000_AddEventReadIndexes")]
    public partial class AddEventReadIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_events_type_occurredAt",
                table: "events",
                columns: new[] { "type", "occurredAt" });

            migrationBuilder.CreateIndex(
                name: "IX_events_taskId",
                table: "events",
                column: "taskId",
                filter: "\"seq\" = 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(name: "IX_events_type_occurredAt", table: "events");
            migrationBuilder.DropIndex(name: "IX_events_taskId", table: "events");
        }
    }
}
