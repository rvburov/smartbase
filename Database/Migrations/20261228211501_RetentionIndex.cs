using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartBase.Database.Migrations
{
    /// <inheritdoc />
    public partial class RetentionIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_task_events_Ts",
                table: "task_events",
                column: "Ts");

            migrationBuilder.CreateIndex(
                name: "IX_change_log_Ts",
                table: "change_log",
                column: "Ts");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_task_events_Ts",
                table: "task_events");

            migrationBuilder.DropIndex(
                name: "IX_change_log_Ts",
                table: "change_log");
        }
    }
}
