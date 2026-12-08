using OracleSessionHistory.Core.Collection;
using OracleSessionHistory.Core.DbLinks;

namespace OracleSessionHistory.Tests;

/// <summary>Oracle が内部で実行した SQL の判定</summary>
public class SqlTextRulesTests
{
    [Theory]
    // 監査の記録（SYS が再帰的に実行する）
    [InlineData("SYS", "insert into sys.aud$( action#,returncode,sessionid) values(:1,:2,:3)", "APPUSER", true)]
    [InlineData(null, "INSERT INTO SYS.AUD$(ACTION#) VALUES(:1)", "APPUSER", true)]
    [InlineData("APPUSER", "insert into sys.fga_log$ (sessionid) values (:1)", "APPUSER", true)]
    [InlineData("SYS", "  insert into audsys.\"CLI_SWP$a1\" values (:1)", "APPUSER", true)]
    // SYS が解析した SQL（データディクショナリの再帰 SQL）は SYS 以外のセッションでは内部の SQL
    [InlineData("SYS", "select obj#, type# from obj$ where name = :1", "APPUSER", true)]
    // アプリの SQL
    [InlineData("APPUSER", "select * from ZAIKO where id = :1", "APPUSER", false)]
    [InlineData(null, "select * from sys.aud$ where sessionid = :1", "DBA01", false)]
    // SYS で接続したセッション自身の SQL は残す
    [InlineData("SYS", "select * from dba_users", "SYS", false)]
    [InlineData("SYS", "select * from dba_users", "sys", false)]
    public void IsInternal(string? parsingSchema, string sql, string? sessionUser, bool expected) =>
        Assert.Equal(expected, SqlTextRules.IsInternal(parsingSchema, sql, sessionUser));

    [Fact]
    public void SQLが無ければ内部ではない() => Assert.False(SqlTextRules.IsInternal("SYS", null, "APP"));
}

/// <summary>DB Link 利用元の SQL・関数が DB Link と関係するかの判定</summary>
public class DbLinkRelevanceTests
{
    private static readonly string[] Links = ["KOUKAI_LINK"];
    private static readonly string[] Synonyms = ["R_ZAIKO"];

    [Theory]
    [InlineData("select * from ZAIKO@KOUKAI_LINK", true)]
    [InlineData("select * from r_zaiko where id = :1", true)]
    [InlineData("select ZAIKO.PKG_STOCK.GET_QTY(:1) from dual", true)]
    [InlineData("begin pkg_stock.get_qty(:1); end;", true)]
    [InlineData("insert into sys.aud$( action#,returncode) values(:1,:2)", false)]
    [InlineData("select * from ZAIKO@OTHER_LINK", false)]
    [InlineData("select GET_QTY2(:1) from dual", false)]
    [InlineData("update HACCHU set qty = :1", false)]
    public void IsSqlRelated(string sql, bool expected) =>
        Assert.Equal(expected, DbLinkRelevance.IsSqlRelated(sql, Links, Synonyms, ["ZAIKO.PKG_STOCK.GET_QTY"]));

    [Fact]
    public void 関数名がオブジェクトIDだけならSQLの照合に使わない() =>
        Assert.False(DbLinkRelevance.IsSqlRelated("select 12345 from dual", [], [], ["OBJECT_ID=12345"]));

    [Fact]
    public void SQLが無ければ関係しない() => Assert.False(DbLinkRelevance.IsSqlRelated(null, Links, Synonyms, []));

    private static PlsqlDependency Dep(string name, string refName, string refType = "TABLE", string? link = null, string refOwner = "ZAIKO") =>
        new("ZAIKO", name, refOwner, refName, refType, link);

    [Fact]
    public void DBLinkを使うオブジェクトを依存関係からたどる()
    {
        var deps = new[]
        {
            Dep("F_REMOTE", "STOCK", link: "KOUKAI_LINK.WORLD"),        // 直接 DB Link
            Dep("PKG_STOCK", "V_REMOTE", "VIEW"),                       // DB Link を使うビュー経由
            Dep("V_REMOTE", "STOCK", link: "KOUKAI_LINK"),
            Dep("F_SYN", "R_ZAIKO", "SYNONYM", refOwner: "PUBLIC"),     // DB Link を指すパブリックシノニム経由
            Dep("PKG_CALLER", "F_REMOTE", "FUNCTION"),                  // DB Link を使う関数を呼ぶパッケージ
            Dep("F_LOCAL", "STOCK"),                                    // ローカルの表だけ
            Dep("F_LOOP1", "F_LOOP2", "FUNCTION"),                      // 循環（DB Link なし）
            Dep("F_LOOP2", "F_LOOP1", "FUNCTION"),
        };
        var users = DbLinkRelevance.LinkUsers(deps, new HashSet<(string, string)> { ("PUBLIC", "R_ZAIKO") });

        Assert.Contains(("ZAIKO", "F_REMOTE"), users);
        Assert.Contains(("ZAIKO", "PKG_STOCK"), users);
        Assert.Contains(("ZAIKO", "F_SYN"), users);
        Assert.Contains(("ZAIKO", "PKG_CALLER"), users);
        Assert.DoesNotContain(("ZAIKO", "F_LOCAL"), users);
        Assert.DoesNotContain(("ZAIKO", "F_LOOP1"), users);
    }

    [Fact]
    public void シノニムは所有者も照合する()
    {
        var users = DbLinkRelevance.LinkUsers([Dep("F", "R_ZAIKO", "SYNONYM")], new HashSet<(string, string)> { ("OTHER", "R_ZAIKO") });
        Assert.Empty(users);
    }

    private static readonly HashSet<(string, string)> Users = [("ZAIKO", "F_REMOTE"), ("ZAIKO", "PKG_STOCK")];

    [Fact]
    public void 実行中の関数がDBLinkを使っていれば呼び出し元も残す()
    {
        var r = DbLinkRelevance.KeepLinkPlsql("ZAIKO.PKG_ORDER.RUN", ("ZAIKO", "PKG_ORDER"), "ZAIKO.F_REMOTE", ("ZAIKO", "F_REMOTE"), Users);
        Assert.Equal(("ZAIKO.PKG_ORDER.RUN", "ZAIKO.F_REMOTE"), r);
    }

    [Fact]
    public void 呼び出した関数がDBLinkを使っていれば実行中の無関係な関数は外す()
    {
        var r = DbLinkRelevance.KeepLinkPlsql("ZAIKO.PKG_STOCK.GET_QTY", ("ZAIKO", "PKG_STOCK"), "ZAIKO.PKG_LOG.WRITE", ("ZAIKO", "PKG_LOG"), Users);
        Assert.Equal(("ZAIKO.PKG_STOCK.GET_QTY", (string?)null), r);
    }

    [Fact]
    public void どちらもDBLinkを使っていなければ両方外す()
    {
        var r = DbLinkRelevance.KeepLinkPlsql("ZAIKO.PKG_ORDER.RUN", ("ZAIKO", "PKG_ORDER"), "ZAIKO.PKG_LOG.WRITE", ("ZAIKO", "PKG_LOG"), Users);
        Assert.Equal(((string?)null, (string?)null), r);
    }

    [Fact]
    public void オブジェクトが分からない関数は外す()
    {
        var r = DbLinkRelevance.KeepLinkPlsql("OBJECT_ID=1", null, "OBJECT_ID=2", null, Users);
        Assert.Equal(((string?)null, (string?)null), r);
    }
}
