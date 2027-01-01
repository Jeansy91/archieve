using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Archieve.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class Gog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsGog",
                table: "Games",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsGog",
                table: "Games");
        }
    }
}
