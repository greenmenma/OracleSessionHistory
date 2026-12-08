using OracleSessionHistory.Core.DbLinks;
using OracleSessionHistory.Core.Entities;

namespace OracleSessionHistory.Tests;

public class LinkRouteTests
{
    private static LinkUsageFacts Usage(string? entry = null, string? current = null, string? link = "KOUKAI_LINK") =>
        new("KIKAN-AP02", "在庫照会.exe", @"CORP\kikan02", "基幹DB", entry, current, link, "select ZAIKO.PKG_STOCK.GET_QTY(:1) from dual");

    [Fact]
    public void 関数経由のDBLinkは関数の段を入れる()
    {
        var o = LinkRoute.Resolve(Usage("ZAIKO.PKG_STOCK.GET_QTY", "ZAIKO.F_REMOTE_QTY"), null);

        Assert.Equal(("KIKAN-AP02", "在庫照会.exe", @"CORP\kikan02"), (o.Machine, o.App, o.User));
        var full = LinkRoute.Full(o.App!, o.Machine, o.Sql, o.Route, "公開DB");
        Assert.Equal("在庫照会.exe（KIKAN-AP02） → SQL → 基幹DB → 関数 ZAIKO.PKG_STOCK.GET_QTY → 関数 ZAIKO.F_REMOTE_QTY → DB Link KOUKAI_LINK → 公開DB",
            LinkRoute.Describe(full));
        Assert.Equal("select ZAIKO.PKG_STOCK.GET_QTY(:1) from dual", full[1].Detail);
    }

    [Fact]
    public void 関数を経由しないDBLinkと名前の分からないDBLink()
    {
        var o = LinkRoute.Resolve(Usage(link: null), null);
        Assert.Equal("基幹DB → DB Link", LinkRoute.Describe(LinkRoute.Decode(o.Route)));
        // 呼び出した関数と実行中の関数が同じなら 1 段
        var same = LinkRoute.Resolve(Usage("ZAIKO.F_QTY", "zaiko.f_qty"), null);
        Assert.Equal("基幹DB → 関数 ZAIKO.F_QTY → DB Link KOUKAI_LINK", LinkRoute.Describe(LinkRoute.Decode(same.Route)));
    }

    [Fact]
    public void 接続元DBが監視対象ならそのセッションのアプリを接続元にする()
    {
        // 基幹DB（監視対象）側で、同じセッションのプロセス情報から IIS のプールが分かっている
        var up = new UpstreamSessionFacts("KIKAN-AP01 ", "IIS: JuchuWeb", @"IIS APPPOOL\JuchuWeb", "select * from STOCK@KOUKAI_LINK", null, null, null, null, null);
        var o = LinkRoute.Resolve(Usage() with { AppName = "w3wp.exe", Sql = null }, up);

        Assert.Equal(("KIKAN-AP01", "IIS: JuchuWeb", @"IIS APPPOOL\JuchuWeb", "select * from STOCK@KOUKAI_LINK"), (o.Machine, o.App, o.User, o.Sql));
        Assert.Equal("基幹DB → DB Link KOUKAI_LINK", LinkRoute.Describe(LinkRoute.Decode(o.Route)));
    }

    [Theory]
    // 監視対象側のセッションの最後の SQL が DB Link・経路の関数と関係なければ、経路の SQL にしない
    [InlineData("insert into sys.aud$( action#,returncode) values(:1,:2)", null, null)]
    [InlineData("select 1 from dual", null, null)]
    // 最後の SQL は今の値、関数は過去に観測した値のため、関数名（パッケージ名）だけの一致では組み合わせない
    [InlineData("begin ZAIKO.PKG_STOCK.LIST(:1); end;", "ZAIKO.PKG_STOCK.GET_QTY", null)]
    [InlineData("select * from STOCK@KOUKAI_LINK", "ZAIKO.PKG_STOCK.GET_QTY", "select * from STOCK@KOUKAI_LINK")]
    public void 監視対象側の最後のSQLはDBLinkを直接参照するときだけ使う(string lastSql, string? entry, string? expected)
    {
        var up = new UpstreamSessionFacts("KIKAN-AP01", "IIS: JuchuWeb", null, lastSql, null, null, null, null, null);
        var o = LinkRoute.Resolve(Usage(entry) with { Sql = null }, up);
        Assert.Equal(expected, o.Sql);
    }

    [Fact]
    public void 多段のDBLinkはアプリまでさかのぼってつなぐ()
    {
        // 端末 C のアプリ → 中継DB → 関数 → DB Link → 基幹DB（監視対象。このセッションは ORACLE.EXE）→ 関数 → DB Link → 公開DB
        var up = new UpstreamSessionFacts("RELAY-DB", "ORACLE.EXE", "SYSTEM", null,
            "PC-C01", "発注.exe", @"CORP\c01", LinkRoute.Encode(LinkRoute.Hop("中継DB", "HACCHU.F_SEND", null, "KIKAN_LINK")), "begin HACCHU.F_SEND(:1); end;");
        var o = LinkRoute.Resolve(Usage("KIKAN.PKG_RECV.RECEIVE", null) with { AppName = "ORACLE.EXE" }, up);

        Assert.Equal(("PC-C01", "発注.exe", @"CORP\c01"), (o.Machine, o.App, o.User));
        Assert.Equal("発注.exe（PC-C01） → SQL → 中継DB → 関数 HACCHU.F_SEND → DB Link KIKAN_LINK → 基幹DB → 関数 KIKAN.PKG_RECV.RECEIVE → DB Link KOUKAI_LINK → 公開DB",
            LinkRoute.Describe(LinkRoute.Full(o.App!, o.Machine, o.Sql, o.Route, "公開DB")));
        Assert.Equal("begin HACCHU.F_SEND(:1); end;", o.Sql);
    }

    [Fact]
    public void 直接の接続はアプリとSQLと監視対象()
    {
        Assert.Equal("販売管理.exe（PC-SALES01） → SQL → 公開DB", LinkRoute.Describe(LinkRoute.Full("販売管理.exe", "PC-SALES01", null, null, "公開DB")));
    }

    [Fact]
    public void DBLinkの名前はSQL一致の名前か選んだDBLinkが1つならその名前()
    {
        Assert.Equal("KOUKAI_LINK", LinkRoute.LinkNameOf([DbLinkMatchTypes.ProcessOnlyLinkName, "PUBLIC.KOUKAI_LINK.WORLD"], ["PUBLIC.A", "PUBLIC.B"]));
        Assert.Equal("A", LinkRoute.LinkNameOf([DbLinkMatchTypes.ProcessOnlyLinkName], ["PUBLIC.A"]));
        Assert.Null(LinkRoute.LinkNameOf([DbLinkMatchTypes.ProcessOnlyLinkName], ["PUBLIC.A", "PUBLIC.B"]));
    }

    [Fact]
    public void 長すぎる経路は監視対象に近い段を残す()
    {
        var hops = Enumerable.Range(1, 30).Select(i => new RouteHop(RouteHopKinds.Func, new string('x', 50) + i)).ToList();
        var s = LinkRoute.Encode(hops)!;
        Assert.True(s.Length <= LinkRoute.MaxLength);
        Assert.EndsWith("x30", s);
        Assert.Equal(new RouteHop(RouteHopKinds.Func, "a:b"), LinkRoute.Decode(LinkRoute.Encode([new(RouteHopKinds.Func, "a:b")]))[0]);
    }
}
