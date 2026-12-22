using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartBase.Database.Migrations.Pg
{
    /// <inheritdoc />
    public partial class CollectionViewPropertiesPg : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "inlist",
                table: "column_meta",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "oncard",
                table: "column_meta",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "inlist",
                table: "column_meta");

            migrationBuilder.DropColumn(
                name: "oncard",
                table: "column_meta");
        }
    }
}
