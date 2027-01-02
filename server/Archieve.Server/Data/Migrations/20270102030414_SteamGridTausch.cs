using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Archieve.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class SteamGridTausch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AwaitsGridPictures",
                table: "Games",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            // Pictures loaded before SteamGridDB came first are exchanged once, see DetailsFetcher.
            migrationBuilder.Sql("""
                UPDATE Games SET AwaitsGridPictures = 1
                WHERE CoverSource NOT LIKE 'steamgriddb%'
                    OR BannerSource NOT LIKE 'steamgriddb%'
                    OR LogoSource NOT LIKE 'steamgriddb%'
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AwaitsGridPictures",
                table: "Games");
        }
    }
}
