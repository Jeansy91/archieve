using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Archieve.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class MehrereStartdateien : Migration
    {
        private static readonly (string System, string Column)[] Old =
            [("windows", "StartFileWindows"), ("linux", "StartFileLinux"), ("mac", "StartFileMac")];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "StartEntries",
                table: "Games",
                type: "TEXT",
                nullable: false,
                defaultValue: "[]");

            // With the property names of StartEntry, which the conversion in ArchieveDb reads.
            foreach (var (system, column) in Old)
                migrationBuilder.Sql($"""
                    UPDATE "Games" SET "StartEntries" = json_insert("StartEntries", '$[#]',
                        json_object('System', '{system}', 'Path', "{column}", 'Name', NULL, 'Arguments', NULL))
                    WHERE "{column}" IS NOT NULL;
                    """);

            foreach (var (_, column) in Old)
                migrationBuilder.DropColumn(name: column, table: "Games");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var (system, column) in Old)
            {
                migrationBuilder.AddColumn<string>(
                    name: column,
                    table: "Games",
                    type: "TEXT",
                    nullable: true);

                migrationBuilder.Sql($"""
                    UPDATE "Games" SET "{column}" = (SELECT json_extract(value, '$.Path') FROM json_each("Games"."StartEntries")
                        WHERE json_extract(value, '$.System') = '{system}' ORDER BY key LIMIT 1);
                    """);
            }

            migrationBuilder.DropColumn(
                name: "StartEntries",
                table: "Games");
        }
    }
}
