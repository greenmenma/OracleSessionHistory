using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OracleSessionHistory.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddAppRoute : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "LinkOriginRoute",
                table: "Sessions",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LinkOriginSql",
                table: "Sessions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SourceTargetId",
                table: "LinkSources",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PlsqlCurrent",
                table: "DbLinkUsages",
                type: "TEXT",
                maxLength: 400,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PlsqlEntry",
                table: "DbLinkUsages",
                type: "TEXT",
                maxLength: 400,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LinkOriginRoute",
                table: "Sessions");

            migrationBuilder.DropColumn(
                name: "LinkOriginSql",
                table: "Sessions");

            migrationBuilder.DropColumn(
                name: "SourceTargetId",
                table: "LinkSources");

            migrationBuilder.DropColumn(
                name: "PlsqlCurrent",
                table: "DbLinkUsages");

            migrationBuilder.DropColumn(
                name: "PlsqlEntry",
                table: "DbLinkUsages");
        }
    }
}
