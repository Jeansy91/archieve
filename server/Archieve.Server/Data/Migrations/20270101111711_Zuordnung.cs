using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Archieve.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class Zuordnung : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FoundDeveloper",
                table: "Games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FoundGenre",
                table: "Games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "FoundYear",
                table: "Games",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MatchAddress",
                table: "Games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MatchName",
                table: "Games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MatchState",
                table: "Games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ReloadRequested",
                table: "Games",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "ReplacePictures",
                table: "Games",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "WrittenPictures",
                table: "Games",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FoundDeveloper",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "FoundGenre",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "FoundYear",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "MatchAddress",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "MatchName",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "MatchState",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "ReloadRequested",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "ReplacePictures",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "WrittenPictures",
                table: "Games");
        }
    }
}
