using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OracleSessionHistory.Migrations.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class ClearUnverifiedLinkDetails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // データだけの修正（スキーマは変えない）。以前の版は、DB Link 利用元のセッションがその時に実行していた
            // 無関係な関数・SQL や、Oracle が内部で実行した監査の SQL（insert into sys.aud$ 等）を記録していた。
            // 関係を確認できないため、関数とプロセス一致の行の SQL を消す（接続中の利用元は次の観測で確認したものが入る）。
            // セッションの接続元の経路は、Batch の起動時に利用元から作り直す（LinkOriginSync.RefreshAllAsync）。
            migrationBuilder.Sql("UPDATE DbLinkUsages SET PlsqlEntry = NULL, PlsqlCurrent = NULL");
            migrationBuilder.Sql("UPDATE DbLinkUsages SET SqlText = NULL, SqlId = NULL WHERE MatchType = 'PROCESS'");
            foreach (var table in new[] { "Sessions", "DbLinkUsages" })
            {
                var column = table == "Sessions" ? "LastSqlText" : "SqlText";
                migrationBuilder.Sql($"UPDATE {table} SET {column} = NULL WHERE UPPER(LTRIM({column})) LIKE 'INSERT INTO SYS.AUD$%' " +
                                     $"OR UPPER(LTRIM({column})) LIKE 'INSERT INTO SYS.FGA_LOG$%' OR UPPER(LTRIM({column})) LIKE 'INSERT INTO AUDSYS.%'");
            }
            migrationBuilder.Sql("UPDATE Sessions SET LinkOriginSql = NULL WHERE UPPER(LTRIM(LinkOriginSql)) LIKE 'INSERT INTO SYS.AUD$%' " +
                                 "OR UPPER(LTRIM(LinkOriginSql)) LIKE 'INSERT INTO SYS.FGA_LOG$%' OR UPPER(LTRIM(LinkOriginSql)) LIKE 'INSERT INTO AUDSYS.%'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // 消した値は戻せない

        }
    }
}
