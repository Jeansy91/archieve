using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Archieve.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class Startdatei : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "StartFileLinux",
                table: "Games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StartFileMac",
                table: "Games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StartFileWindows",
                table: "Games",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "StartFileLinux",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "StartFileMac",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "StartFileWindows",
                table: "Games");
        }
    }
}
