using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Archieve.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class GrosseSpielbilder : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "SmallPictures",
                table: "Games",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            // Early versions loaded only the first picture in full size. These are looked up again, see DetailsFetcher.
            migrationBuilder.Sql("""
                UPDATE Games SET SmallPictures = 1, ArtCheckedAt = NULL
                WHERE PictureCount > 1 AND PicturesSource IS NOT NULL
                    AND NOT EXISTS (SELECT 1 FROM json_each(Games.Picks) WHERE json_extract(value, '$.Kind') = 'screenshots')
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SmallPictures",
                table: "Games");
        }
    }
}
