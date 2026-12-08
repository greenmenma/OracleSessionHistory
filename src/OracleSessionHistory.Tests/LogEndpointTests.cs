using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OracleSessionHistory.Core.Data;
using OracleSessionHistory.Core.Entities;
using OracleSessionHistory.Server.Api;

namespace OracleSessionHistory.Tests;

/// <summary>ログの検索 API（SQLite インメモリ）</summary>
public sealed class LogEndpointTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 8, 10, 0, 0);
    private const string Batch = "OracleSessionHistory.Batch";
    private const string Server = "OracleSessionHistory.Server";
    private readonly SqliteConnection _conn = new("Data Source=:memory:");
    private readonly AppDbContext _db;

    public LogEndpointTests()
    {
        _conn.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_conn, o => o.MigrationsAssembly(AppDatabase.SqliteMigrationsAssembly)).Options);
        _db.Database.Migrate();
    }

    public void Dispose()
    {
        _db.Dispose();
        _conn.Dispose();
    }

    private void Add(DateTime at, string app = Batch, string level = "Warning", string message = "m", string? exception = null)
    {
        _db.AppLogs.Add(new AppLog { LoggedAt = at, Application = app, Level = level, Category = "C", Message = message, Exception = exception, MachineName = "M" });
        _db.SaveChanges();
    }

    private Task<LogPage> Query(string? app = null, string? level = null, DateTime? from = null, DateTime? to = null, string? q = null, int page = 1) =>
        LogEndpoints.QueryAsync(_db, new LogSearch(app, level, from, to, q, page), default);

    [Fact]
    public async Task 新しい順に返す()
    {
        Add(Now.AddMinutes(-2), message: "古い");
        Add(Now, message: "新しい");
        var r = await Query();
        Assert.Equal(["新しい", "古い"], r.Result.Items.Select(x => x.Message));
    }

    [Fact]
    public async Task アプリで絞り込む()
    {
        Add(Now, app: Batch);
        Add(Now, app: Server);
        var r = await Query(app: Server);
        Assert.Equal(Server, Assert.Single(r.Result.Items).Application);
    }

    [Fact]
    public async Task Errorを指定するとWarningを除く()
    {
        Add(Now, level: "Warning");
        Add(Now, level: "Error");
        Add(Now, level: "Critical");
        var r = await Query(level: "Error");
        Assert.Equal(["Critical", "Error"], r.Result.Items.Select(x => x.Level).Order());
    }

    [Fact]
    public async Task 期間で絞り込む()
    {
        Add(Now.AddDays(-2), message: "前");
        Add(Now, message: "中");
        Add(Now.AddDays(2), message: "後");
        var r = await Query(from: Now.AddDays(-1), to: Now.AddDays(1));
        Assert.Equal("中", Assert.Single(r.Result.Items).Message);
    }

    [Fact]
    public async Task キーワードは例外の本文にも一致する()
    {
        Add(Now, message: "取得に失敗", exception: "ORA-12541: TNS:no listener");
        Add(Now, message: "別");
        var r = await Query(q: "ORA-12541");
        Assert.Equal("取得に失敗", Assert.Single(r.Result.Items).Message);
    }

    [Fact]
    public async Task キーワードの百分率記号は文字どおり一致する()
    {
        Add(Now, message: "使用率 100% です");
        Add(Now, message: "使用率 1000 です");
        var r = await Query(q: "100%");
        Assert.Equal("使用率 100% です", Assert.Single(r.Result.Items).Message);
    }

    [Fact]
    public async Task ページングと総件数()
    {
        for (var i = 0; i < 150; i++) _db.AppLogs.Add(new AppLog { LoggedAt = Now.AddSeconds(-i), Application = Batch, Level = "Warning", Category = "C", Message = $"{i}", MachineName = "M" });
        _db.SaveChanges();
        var p1 = await Query();
        var p2 = await Query(page: 2);
        Assert.Equal(150, p1.Result.Total);
        Assert.Equal(100, p1.Result.Items.Count);
        Assert.Equal(50, p2.Result.Items.Count);
        Assert.Equal("100", p2.Result.Items[0].Message);
    }

    [Fact]
    public async Task Applicationsは重複なし()
    {
        Add(Now, app: Server);
        Add(Now, app: Batch);
        Add(Now, app: Batch);
        var r = await Query(app: Batch);
        Assert.Equal([Batch, Server], r.Applications);
    }

    [Fact]
    public void キーワードの角かっこはエスケープする()
    {
        // SQL Server の LIKE では [ が文字クラスになるため
        Assert.Equal("%List`1\\[\\[0]%", OracleSessionHistory.Server.Support.QueryHelpers.Contains("List`1[[0]"));
    }
}
