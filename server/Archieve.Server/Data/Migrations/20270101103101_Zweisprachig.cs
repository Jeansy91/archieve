using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Archieve.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class Zweisprachig : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DescriptionLanguage",
                table: "Users",
                type: "TEXT",
                nullable: false,
                defaultValue: "de");

            migrationBuilder.AddColumn<string>(
                name: "DescriptionBy",
                table: "Games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DescriptionEn",
                table: "Games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DescriptionSources",
                table: "Games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OwnDescriptionEn",
                table: "Games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "TextsCheckedAt",
                table: "Games",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "WriterCheckedAt",
                table: "Games",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DescriptionLanguage",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "DescriptionBy",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "DescriptionEn",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "DescriptionSources",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "OwnDescriptionEn",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "TextsCheckedAt",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "WriterCheckedAt",
                table: "Games");
        }
    }
}
