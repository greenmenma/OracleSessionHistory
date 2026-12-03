using OracleSessionHistory.Core.DbLinks;

namespace OracleSessionHistory.Tests;

public class DbLinkProcessMatcherTests
{
    [Theory]
    [InlineData("DBSRV01", "dbsrv01", true)]
    [InlineData(@"CORP\DBSRV01", "DBSRV01", true)]
    [InlineData("dbsrv01.corp.local", "DBSRV01", true)]
    [InlineData("DBSRV01", "dbsrv01.corp.local", true)]
    [InlineData("DBSRV02", "DBSRV01", false)]
    [InlineData(null, "DBSRV01", false)]
    [InlineData("DBSRV01", "", false)]
    public void 端末名はドメインと大文字小文字を無視して比べる(string? machine, string? host, bool expected) =>
        Assert.Equal(expected, DbLinkProcessMatcher.SameHost(machine, host));

    [Fact]
    public void SPIDとサーバー名が一致したセッションに紐付ける()
    {
        DbLinkSuspect[] suspects = [new(1, "3120:4410", "DBSRV01"), new(2, "3120:5000", "DBSRV01")];
        Assert.Equal(1, DbLinkProcessMatcher.Match("4410", suspects, ["dbsrv01"]));
    }

    [Fact]
    public void 別のサーバーからの同じSPIDには紐付けない()
    {
        // 接続元 DB（DBSRV01）のセッションの SPID 4410 と、別の DB（DBSRV02）からの DB Link セッションの process が偶然同じ
        DbLinkSuspect[] suspects = [new(1, "4410", "DBSRV02")];
        Assert.Null(DbLinkProcessMatcher.Match("4410", suspects, ["DBSRV01"]));
    }

    [Fact]
    public void サーバー名が分からず複数のセッションが一致する場合は紐付けない()
    {
        DbLinkSuspect[] suspects = [new(1, "4410", "DBSRV01"), new(2, "4410", "DBSRV02")];
        Assert.Null(DbLinkProcessMatcher.Match("4410", suspects, null));
        Assert.Equal(2, DbLinkProcessMatcher.Match("4410", suspects, ["DBSRV02"]));
    }

    [Fact]
    public void サーバー名が分からなくても一意なら紐付ける()
    {
        DbLinkSuspect[] suspects = [new(1, "3120:4410", "DBSRV01")];
        Assert.Equal(1, DbLinkProcessMatcher.Match("4410", suspects, []));
        Assert.Null(DbLinkProcessMatcher.Match(null, suspects, []));
        Assert.Null(DbLinkProcessMatcher.Match("9999", suspects, []));
    }
}
