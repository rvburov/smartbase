using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartBase.Database.Migrations.Pg
{
    /// <inheritdoc />
    public partial class RetentionIndexPg : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_task_events_ts",
                table: "task_events",
                column: "ts");

            migrationBuilder.CreateIndex(
                name: "IX_change_log_ts",
                table: "change_log",
                column: "ts");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_task_events_ts",
                table: "task_events");

            migrationBuilder.DropIndex(
                name: "IX_change_log_ts",
                table: "change_log");
        }
    }
}
