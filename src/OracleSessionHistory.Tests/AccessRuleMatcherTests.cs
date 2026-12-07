using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OracleSessionHistory.Core.Data;
using OracleSessionHistory.Core.Entities;
using OracleSessionHistory.Core.Notifications;
using OracleSessionHistory.Server.Api;

namespace OracleSessionHistory.Tests;

public class AccessRuleMatcherTests
{
    private static AccessSubject Direct(string? machine, string program, string app) => new(machine, program, app, null, null, null);

    private static AccessSubject Linked(string dbMachine, string? source, string originMachine, string originApp) =>
        new(dbMachine, "ORACLE.EXE", "ORACLE.EXE", source, originMachine, originApp);

    private static bool Matches(string key, AccessSubject s) => AccessRuleMatcher.Matches(key, s);

    [Fact]
    public void 端末の行は端末のすべての接続に一致する()
    {
        Assert.True(Matches("machine:WEB01", Direct("WEB01", "w3wp.exe", "IIS: Juchu")));
        Assert.False(Matches("machine:WEB01", Direct("WEB02", "w3wp.exe", "IIS: Juchu")));
    }

    [Fact]
    public void プールの行()
    {
        const string key = "machine:WEB01\nexe:w3wp.exe\napp:Juchu";
        Assert.True(Matches(key, Direct("WEB01", "w3wp.exe", "IIS: Juchu")));
        Assert.False(Matches(key, Direct("WEB01", "w3wp.exe", "IIS: Other")));
        Assert.False(Matches(key, Direct("WEB02", "w3wp.exe", "IIS: Juchu")));
    }

    [Fact]
    public void 区別なしの行はsubが無いものだけ()
    {
        const string key = "machine:WEB01\nexe:w3wp.exe\nother:(プール不明)";
        Assert.True(Matches(key, Direct("WEB01", "w3wp.exe", "w3wp.exe")));
        Assert.False(Matches(key, Direct("WEB01", "w3wp.exe", "IIS: Juchu")));
    }

    [Fact]
    public void DBLink経由は接続元で判定する()
    {
        var s = Linked("DB01", "基幹DB", "AP01", "在庫照会.exe");
        Assert.True(Matches("machine:DB01\nexe:ORACLE.EXE\ndblink:基幹DB\nmachine:AP01\nexe:在庫照会.exe", s));
        Assert.True(Matches("machine:DB01\nexe:ORACLE.EXE\ndblink:基幹DB", s));
        Assert.True(Matches("machine:DB01\nexe:ORACLE.EXE", s));
        Assert.False(Matches("machine:DB01\nexe:ORACLE.EXE\ndblink:中継DB", s));
        Assert.False(Matches("machine:DB01\nexe:ORACLE.EXE\ndblink:基幹DB\nmachine:AP02", s));
        Assert.False(Matches("machine:DB01\nexe:ORACLE.EXE\nother:(接続元不明)", s));
        Assert.False(Matches("machine:AP01", s));
    }

    [Fact]
    public void DBLink経由の接続元のプール()
    {
        var s = Linked("DB01", "基幹DB", "AP01", "IIS: Zaiko");
        Assert.True(Matches("machine:DB01\nexe:ORACLE.EXE\ndblink:基幹DB\nmachine:AP01\nexe:w3wp.exe\napp:Zaiko", s));
        Assert.False(Matches("machine:DB01\nexe:ORACLE.EXE\ndblink:基幹DB\nmachine:AP01\nexe:w3wp.exe\nother:(プール不明)", s));
    }

    [Fact]
    public void 接続元不明のORACLE_EXEはotherに一致しdblinkに一致しない()
    {
        var s = Direct("DB01", "ORACLE.EXE", "ORACLE.EXE");
        Assert.True(Matches("machine:DB01\nexe:ORACLE.EXE\nother:(接続元不明)", s));
        Assert.True(Matches("machine:DB01\nexe:ORACLE.EXE", s));
        Assert.False(Matches("machine:DB01\nexe:ORACLE.EXE\ndblink:基幹DB", s));
    }

    [Fact]
    public void 接続元DBが不明のDBLink経由は不明の名前の行()
    {
        var s = Linked("DB01", null, "AP01", "a.exe");
        Assert.True(Matches("machine:DB01\nexe:ORACLE.EXE\ndblink:(不明)\nmachine:AP01", s));
    }

    [Fact]
    public void アプリ別_アプリ単位()
    {
        Assert.True(Matches("byapp:appname:販売管理.EXE", Direct("PC1", "販売管理.exe", "販売管理.exe")));
        Assert.False(Matches("byapp:appname:販売管理.EXE", Direct("PC1", "受注.exe", "受注.exe")));
    }

    [Fact]
    public void アプリ別_DBLink経由も接続元のアプリで一致する()
    {
        Assert.True(Matches("byapp:appname:在庫照会.EXE", Linked("DB01", "基幹DB", "AP01", "在庫照会.exe")));
        Assert.False(Matches("byapp:appname:ORACLE.EXE", Linked("DB01", "基幹DB", "AP01", "在庫照会.exe")));
    }

    [Fact]
    public void アプリ別_プールは実行ファイルと名前()
    {
        Assert.True(Matches("byapp:W3WP.EXE\nJUCHU", Direct("WEB01", "w3wp.exe", "IIS: Juchu")));
        Assert.True(Matches("byapp:W3WP.EXE\nJUCHU", Direct("WEB09", "w3wp.exe", "IIS: juchu")));
        Assert.False(Matches("byapp:W3WP.EXE\nJUCHU", Direct("WEB01", "w3wp.exe", "IIS: Other")));
    }

    [Fact]
    public void アプリ別_不明の行()
    {
        Assert.True(Matches("byapp:rest\nW3WP.EXE", Direct("WEB01", "w3wp.exe", "w3wp.exe")));
        Assert.False(Matches("byapp:rest\nW3WP.EXE", Direct("WEB01", "w3wp.exe", "IIS: Juchu")));
    }

    [Fact]
    public void アプリ別_共通の名前の実行ファイル()
    {
        Assert.True(Matches("byapp:JDBC THIN CLIENT\n", Direct("AP1", "JDBC Thin Client", "JDBC Thin Client")));
    }

    [Fact]
    public void 大文字小文字と空白を区別しない()
    {
        Assert.True(Matches("machine:web01\nexe:W3WP.EXE", Direct(" WEB01 ", "w3wp.exe", "w3wp.exe")));
    }

    [Fact]
    public void 端末名が空は不明の行()
    {
        Assert.True(Matches("machine:(不明)", Direct("", "a.exe", "a.exe")));
        Assert.True(Matches("machine:(不明)", Direct(null, "a.exe", "a.exe")));
    }

    [Theory]
    [InlineData("machine:WEB01", true)]
    [InlineData("machine:WEB01\nexe:w3wp.exe\napp:Juchu", true)]
    [InlineData("byapp:appname:A.EXE", true)]
    [InlineData("byapp:rest\nW3WP.EXE", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("appname:X", false)]
    [InlineData("machine:A\nfoo:B", false)]
    [InlineData("exe:a.exe", false)]
    [InlineData("byapp:", false)]
    public void 行のキーの検証(string? key, bool expected)
    {
        Assert.Equal(expected, AccessRuleMatcher.IsValidKey(key));
    }

    [Fact]
    public void 長すぎるキーは不正()
    {
        Assert.False(AccessRuleMatcher.IsValidKey("machine:" + new string('a', 450)));
    }

    [Fact]
    public void セッションから照合の値を作る()
    {
        var direct = AccessSubject.From(new TrackedSession
        {
            Machine = "WEB01", Program = "w3wp.exe", AppName = "IIS: Juchu", LinkOriginSource = "X", LinkOriginMachine = "Y",
        });
        Assert.Equal(new AccessSubject("WEB01", "w3wp.exe", "IIS: Juchu", null, null, null), direct);
        Assert.False(direct.Linked);
        var linked = AccessSubject.From(new TrackedSession
        {
            Machine = "DB01", Program = "ORACLE.EXE", AppName = "ORACLE.EXE", LinkOriginSource = "基幹DB", LinkOriginMachine = "AP01",
            LinkOriginApp = "a.exe",
        });
        Assert.True(linked.Linked);
        Assert.Equal(("基幹DB", "AP01"), (linked.LinkSource, linked.OriginMachine));
    }
}

/// <summary>照合が接続アプリ表の木（端末別・アプリ別）の行と同じ分け方になっていること</summary>
public sealed class AccessRuleTreeConsistencyTests : IDisposable
{
    private static readonly DateTime Today = new(2026, 11, 5);
    private readonly SqliteConnection _conn = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly int _targetId;
    private int _sid;

    public AccessRuleTreeConsistencyTests()
    {
        _conn.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_conn, o => o.MigrationsAssembly(AppDatabase.SqliteMigrationsAssembly)).Options);
        _db.Database.Migrate();
        var t = new MonitorTarget { Name = "T", ConnectionString = "x" };
        _db.Targets.Add(t);
        _db.SaveChanges();
        _targetId = t.Id;
    }

    public void Dispose()
    {
        _db.Dispose();
        _conn.Dispose();
    }

    private void Add(string? machine, string program, string app, string? origin = null, string? originApp = null, string? source = null)
    {
        var l = Today.AddHours(9);
        _db.Sessions.Add(new TrackedSession
        {
            TargetId = _targetId, InstId = 1, Sid = ++_sid, Serial = 1, LogonTime = l, Machine = machine, Program = program,
            AppName = app, ProcessKind = program == "ORACLE.EXE" ? ProcessKinds.DbLinkSuspect : ProcessKinds.Client,
            LinkOriginMachine = origin, LinkOriginApp = originApp, LinkOriginSource = source,
            FirstSeenAt = l, LastSeenAt = l.AddMinutes(1),
        });
        _db.SaveChanges();
    }

    [Fact]
    public async Task 木の各行のキーに一致するセッションの数はその行の件数と同じ()
    {
        Add("APP01", "販売管理.exe", "販売管理.exe");
        Add("app01 ", "販売管理.exe", "販売管理.exe");
        Add("APP01", "w3wp.exe", "IIS: Pool1");
        Add("APP01", "w3wp.exe", "IIS: pool1");
        Add("APP01", "w3wp.exe", "IIS: Pool2");
        Add("APP01", "w3wp.exe", "w3wp.exe");
        Add("APP02", "w3wp.exe", "w3wp.exe");
        Add("APP02", "w3wp.exe", "IIS: Pool1");
        Add("APP01", "sqlplus.exe", "sqlplus.exe: 日次.bat");
        Add("APP01", "sqlplus.exe", "sqlplus.exe");
        Add("APP03", "JDBC Thin Client", "JDBC Thin Client");
        Add("APP03", "dotnet.exe", "Api.dll");
        Add(null, "a.exe", "a.exe");
        Add("DB01", "ORACLE.EXE", "ORACLE.EXE");
        Add("DB01", "ORACLE.EXE", "ORACLE.EXE", "AP01", "在庫照会.exe", "基幹DB");
        Add("DB01", "ORACLE.EXE", "ORACLE.EXE", "AP01", "IIS: Zaiko", "基幹DB");
        Add("DB01", "ORACLE.EXE", "ORACLE.EXE", "AP02", "販売管理.exe", "基幹DB");
        Add("DB01", "ORACLE.EXE", "ORACLE.EXE", "AP02", "w3wp.exe", "中継DB");
        Add("DB01", "ORACLE.EXE", "ORACLE.EXE", "AP03", "b.exe", null);

        var (tree, _) = await ReportEndpoints.QueryConnectionTreeAsync(_db, null, null, Today, default);
        var nodes = ConnectionTreeKeys.Apply(tree, new Dictionary<string, NodeNoteDto>());
        var app = ReportEndpoints.ToAppView(nodes, new Dictionary<string, NodeNoteDto>());
        var subjects = _db.Sessions.AsNoTracking().ToList().Select(AccessSubject.From).ToList();

        var checkedKeys = 0;
        void Check(ConnectionCountNode n)
        {
            Assert.True(AccessRuleMatcher.IsValidKey(n.Key), n.Key);
            Assert.True(n.Today == subjects.Count(s => AccessRuleMatcher.Matches(n.Key, s)), $"{n.Key.Replace('\n', '|')} : {n.Today}");
            checkedKeys++;
            foreach (var c in n.Children) Check(c);
        }
        foreach (var n in nodes) Check(n);
        // アプリ別：行のキー（下の段は端末別の経路のキーのため、木で確認済み）
        foreach (var n in app)
        {
            Assert.True(AccessRuleMatcher.IsValidKey(n.Key), n.Key);
            Assert.True(n.Today == subjects.Count(s => AccessRuleMatcher.Matches(n.Key, s)), $"{n.Key.Replace('\n', '|')} : {n.Today}");
            checkedKeys++;
        }
        Assert.True(checkedKeys > 30);
    }
}
