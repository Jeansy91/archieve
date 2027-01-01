using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Archieve.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class SpielOrdner : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ArtCheckedAt",
                table: "Games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BannerSource",
                table: "Games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LogoSource",
                table: "Games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NfoVersion",
                table: "Games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PicturesSource",
                table: "Games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.Sql("UPDATE Games SET PicturesSource = DetailsSource WHERE PictureCount > 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ArtCheckedAt",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "BannerSource",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "LogoSource",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "NfoVersion",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "PicturesSource",
                table: "Games");
        }
    }
}
