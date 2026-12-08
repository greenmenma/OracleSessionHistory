using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OracleSessionHistory.Core.Collection;
using OracleSessionHistory.Core.Data;
using OracleSessionHistory.Core.DbLinks;
using OracleSessionHistory.Core.Entities;
using OracleSessionHistory.Core.Services;

namespace OracleSessionHistory.Tests;

/// <summary>SQLite インメモリ DB を使った収集処理のテスト</summary>
public sealed class CollectionServiceTests : IDisposable
{
    private readonly SqliteConnection _conn = new("Data Source=:memory:");
    private readonly TestDbFactory _factory;
    private readonly FakeSource _source = new();
    private readonly FakeInspector _inspector = new();
    private readonly CollectionService _service;
    private readonly int _targetId;
    private readonly BeforeNextSaveInterceptor _beforeSave = new();

    public CollectionServiceTests()
    {
        _conn.Open();
        _factory = new TestDbFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_conn, o => o.MigrationsAssembly(AppDatabase.SqliteMigrationsAssembly)).AddInterceptors(_beforeSave).Options);
        using var db = _factory.CreateDbContext();
        db.Database.Migrate();
        var t = new MonitorTarget { Name = "基幹公開DB", Provider = "Fake", ConnectionString = "x", IntervalSeconds = 5 };
        db.Targets.Add(t);
        db.SaveChanges();
        _targetId = t.Id;

        _service = new CollectionService(_factory, new SessionSourceFactory([_source]),
            new DbLinkInspectorFactory([_inspector]), NullLogger<CollectionService>.Instance);
    }

    public void Dispose() => _conn.Dispose();

    private static ObservedSession Obs(int sid, string program = "app.exe", string? process = null) => new()
    {
        InstId = 1, Sid = sid, Serial = 1, LogonTime = new DateTime(2026, 11, 4, 9, 0, sid % 60),
        Program = program, Machine = "PC" + sid, ClientProcess = process, SessionType = "USER",
    };

    [Fact]
    public async Task 取得を繰り返しても同じセッションは1行()
    {
        _source.Next = [Obs(1), Obs(2)];
        await _service.PollSessionsAsync(_targetId, default);
        await _service.PollSessionsAsync(_targetId, default);
        await _service.PollSessionsAsync(_targetId, default);

        using var db = _factory.CreateDbContext();
        Assert.Equal(2, await db.Sessions.CountAsync());
    }

    [Fact]
    public async Task 収集中にプロセス情報で確定したアプリ名を上書きしない()
    {
        _source.Next = [Obs(1, "w3wp.exe")];
        await _service.PollSessionsAsync(_targetId, default);

        // 収集処理が行を読み込んだ後・保存する前に、プロセス情報の取得処理がアプリ名を確定した状況
        _beforeSave.Arm("UPDATE Sessions SET ProcInfoState = 'Resolved', AppName = 'IIS: Foo', AppDetail = 'Default Web Site/foo'");
        _source.Next = [Obs(1, "w3wp.exe") with { Module = "別のモジュール" }];
        await _service.PollSessionsAsync(_targetId, default);

        using var db = _factory.CreateDbContext();
        var s = await db.Sessions.SingleAsync();
        Assert.Equal("IIS: Foo", s.AppName);
        Assert.Equal("Default Web Site/foo", s.AppDetail);
        Assert.Equal("別のモジュール", s.Module);
    }

    [Fact]
    public async Task 未確定のアプリ名はモジュールの変化を保存する()
    {
        _source.Next = [Obs(1, "販売.exe")];
        await _service.PollSessionsAsync(_targetId, default);
        _source.Next = [Obs(1, "販売.exe") with { Module = "受注入力" }];
        await _service.PollSessionsAsync(_targetId, default);

        using var db = _factory.CreateDbContext();
        Assert.Equal("受注入力", (await db.Sessions.SingleAsync()).AppDetail);
    }

    [Fact]
    public async Task 取得失敗時は切断扱いにしない()
    {
        _source.Next = [Obs(1), Obs(2)];
        await _service.PollSessionsAsync(_targetId, default);

        _source.Fail = true;
        var outcome = await _service.PollSessionsAsync(_targetId, default);
        await _service.PollSessionsAsync(_targetId, default);

        Assert.False(outcome.Success);
        using var db = _factory.CreateDbContext();
        Assert.Equal(2, await db.Sessions.CountAsync(s => s.IsConnected));
        var t = await db.Targets.SingleAsync();
        Assert.Equal(2, t.ConsecutiveFailures);
        Assert.NotNull(t.LastError);
    }

    [Fact]
    public async Task 切断を検知して履歴に残す()
    {
        _source.Next = [Obs(1), Obs(2)];
        await _service.PollSessionsAsync(_targetId, default);
        _source.Next = [Obs(1)];
        var outcome = await _service.PollSessionsAsync(_targetId, default);

        Assert.Equal(1, outcome.Disconnected);
        using var db = _factory.CreateDbContext();
        var history = await db.Sessions.SingleAsync(s => !s.IsConnected);
        Assert.Equal(2, history.Sid);
        Assert.NotNull(history.DisconnectedAt);
    }

    [Fact]
    public async Task DBLink接続元をプロセスIDで監視対象セッションに紐付ける()
    {
        _source.Next = [Obs(1, "ORACLE.EXE", "3120:4410")];
        await _service.PollSessionsAsync(_targetId, default);
        using (var db = _factory.CreateDbContext())
        {
            db.LinkSources.Add(new LinkSource { TargetId = _targetId, Name = "基幹DB", Provider = "Fake", ConnectionString = "y", SelectedLinks = ["PUBLIC.KOUKAI_LINK"] });
            await db.SaveChangesAsync();
        }

        await _service.PollLinkSourcesAsync(_targetId, default);
        await _service.PollLinkSourcesAsync(_targetId, default);

        Assert.Contains("4410", _inspector.LastProcessIds);
        using var db2 = _factory.CreateDbContext();
        var usages = await db2.DbLinkUsages.ToListAsync();
        Assert.Equal(2, usages.Count); // PROCESS 一致と SQL 一致
        var sessionId = await db2.Sessions.Select(s => s.Id).SingleAsync();
        Assert.All(usages, u => Assert.Equal(sessionId, u.MatchedSessionId));
        Assert.All(usages, u => Assert.Equal(2, u.HitCount));
        var session = await db2.Sessions.SingleAsync();
        Assert.Equal(("KIKAN-AP01", "受注入力.exe", "基幹DB", "yamada"),
            (session.LinkOriginMachine, session.LinkOriginApp, session.LinkOriginSource, session.LinkOriginUser));
    }

    [Fact]
    public async Task DBLink利用元が無くなったセッションは接続元のアプリを外す()
    {
        _source.Next = [Obs(1, "ORACLE.EXE", "3120:4410")];
        await _service.PollSessionsAsync(_targetId, default);
        int linkSourceId;
        using (var db = _factory.CreateDbContext())
        {
            var l = new LinkSource { TargetId = _targetId, Name = "基幹DB", Provider = "Fake", ConnectionString = "y" };
            db.LinkSources.Add(l);
            await db.SaveChangesAsync();
            linkSourceId = l.Id;
        }
        await _service.PollLinkSourcesAsync(_targetId, default);

        using (var db = _factory.CreateDbContext())
        {
            // DB Link 接続元の削除（利用元は連鎖削除）・保持期間による削除の後
            await db.LinkSources.Where(l => l.Id == linkSourceId).ExecuteDeleteAsync();
            await LinkOriginSync.ClearOrphansAsync(db, default);
        }

        using var db2 = _factory.CreateDbContext();
        var s = await db2.Sessions.SingleAsync();
        Assert.Null(s.LinkOriginApp);
        Assert.Null(s.LinkOriginMachine);
    }

    [Fact]
    public async Task 保持期間で利用元だけ削除されたら接続元のアプリを外す()
    {
        _source.Next = [Obs(1, "ORACLE.EXE", "3120:4410")];
        await _service.PollSessionsAsync(_targetId, default);
        using (var db = _factory.CreateDbContext())
        {
            db.LinkSources.Add(new LinkSource { TargetId = _targetId, Name = "基幹DB", Provider = "Fake", ConnectionString = "y" });
            await db.SaveChangesAsync();
        }
        await _service.PollLinkSourcesAsync(_targetId, default);
        using (var db = _factory.CreateDbContext())
            await db.DbLinkUsages.ExecuteUpdateAsync(x => x.SetProperty(u => u.LastSeenAt, DateTime.Now.AddDays(-200)));

        using (var db = _factory.CreateDbContext())
            await AppDbMaintenance.DeleteExpiredAsync(db, DateTime.Now.AddDays(-100), default);

        using var db2 = _factory.CreateDbContext();
        Assert.Null((await db2.Sessions.SingleAsync()).LinkOriginApp);
    }

    [Fact]
    public async Task DBLink利用元の付け替えで前のセッションの接続元のアプリを外す()
    {
        _source.Next = [Obs(1, "ORACLE.EXE", "3120:4410"), Obs(2, "ORACLE.EXE", "3120:9999")];
        await _service.PollSessionsAsync(_targetId, default);
        using (var db = _factory.CreateDbContext())
        {
            db.LinkSources.Add(new LinkSource { TargetId = _targetId, Name = "基幹DB", Provider = "Fake", ConnectionString = "y" });
            await db.SaveChangesAsync();
        }
        await _service.PollLinkSourcesAsync(_targetId, default);
        // 同じ接続元セッションが、監視対象側の別のセッション（spid 9999）と一致するようになった
        _inspector.ServerProcess = "9999";

        await _service.PollLinkSourcesAsync(_targetId, default);

        using var db2 = _factory.CreateDbContext();
        var rows = await db2.Sessions.OrderBy(s => s.Sid).ToListAsync();
        Assert.Null(rows[0].LinkOriginApp);
        Assert.Equal("受注入力.exe", rows[1].LinkOriginApp);
    }

    [Fact]
    public async Task DBLink接続元DBとは別のサーバーからの同じSPIDには紐付けない()
    {
        // 監視対象側の ORACLE.EXE（PC1 からの DB Link）の process と、接続元 DB（DBSRV01）のセッションの SPID が偶然同じ
        _source.Next = [Obs(1, "ORACLE.EXE", "3120:4410")];
        await _service.PollSessionsAsync(_targetId, default);
        using (var db = _factory.CreateDbContext())
        {
            db.LinkSources.Add(new LinkSource { TargetId = _targetId, Name = "基幹DB", Provider = "Fake", ConnectionString = "y" });
            await db.SaveChangesAsync();
        }
        _inspector.Hosts = ["DBSRV01"];

        await _service.PollLinkSourcesAsync(_targetId, default);

        using (var db2 = _factory.CreateDbContext())
        {
            Assert.Empty(await db2.DbLinkUsages.ToListAsync());
            Assert.Null((await db2.Sessions.SingleAsync()).LinkOriginApp);
        }

        // 接続元 DB のサーバー（ドメイン付きの表記）からの接続なら紐付ける
        _inspector.Hosts = ["pc1.corp.local"];
        await _service.PollLinkSourcesAsync(_targetId, default);
        using var db3 = _factory.CreateDbContext();
        Assert.Equal("受注入力.exe", (await db3.Sessions.SingleAsync()).LinkOriginApp);
    }

    [Fact]
    public async Task 過去に別のサーバーからのセッションへ紐付けた利用元を整理する()
    {
        // サーバー名を照合する前（Hosts 不明）に PC1 からのセッションへ紐付けた
        _source.Next = [Obs(1, "ORACLE.EXE", "3120:4410")];
        await _service.PollSessionsAsync(_targetId, default);
        using (var db = _factory.CreateDbContext())
        {
            db.LinkSources.Add(new LinkSource { TargetId = _targetId, Name = "基幹DB", Provider = "Fake", ConnectionString = "y", SelectedLinks = ["PUBLIC.KOUKAI_LINK"] });
            await db.SaveChangesAsync();
        }
        await _service.PollLinkSourcesAsync(_targetId, default);
        using (var db = _factory.CreateDbContext())
        {
            Assert.Equal(2, await db.DbLinkUsages.CountAsync(u => u.MatchedSessionId != null));
            Assert.Equal("受注入力.exe", (await db.Sessions.SingleAsync()).LinkOriginApp);
        }

        // 接続元 DB のサーバーは DBSRV01 と分かった（この回の検索結果は照合で除かれ、過去の紐付けも外す）
        _inspector.Hosts = ["DBSRV01"];
        await _service.PollLinkSourcesAsync(_targetId, default);

        using var db2 = _factory.CreateDbContext();
        // プロセス一致だけの利用元は消し、SQL 一致の利用元は紐付けだけ外す
        var rest = await db2.DbLinkUsages.SingleAsync();
        Assert.Equal(DbLinkMatchTypes.Sql, rest.MatchType);
        Assert.Null(rest.MatchedSessionId);
        Assert.Null((await db2.Sessions.SingleAsync()).LinkOriginApp);
    }

    [Fact]
    public async Task DBLinkのセッションが待機中に観測した関数とSQLは記録しない()
    {
        using (var db = _factory.CreateDbContext())
        {
            db.LinkSources.Add(new LinkSource { TargetId = _targetId, Name = "基幹DB", Provider = "Fake", ConnectionString = "y" });
            await db.SaveChangesAsync();
        }
        // 1. DB Link のセッション（監視対象側の ORACLE.EXE）が処理中：利用元が実行している関数・SQL は DB Link の利用
        _source.Next = [Obs(1, "ORACLE.EXE", "3120:4410") with { Status = "ACTIVE" }];
        await _service.PollSessionsAsync(_targetId, default);
        _inspector.PlsqlEntry = "ZAIKO.PKG_STOCK.GET_QTY";
        _inspector.ProcessSqlText = "select ZAIKO.PKG_STOCK.GET_QTY(:1) from dual";
        await _service.PollLinkSourcesAsync(_targetId, default);

        // 2. DB Link のセッションは待機中（文の実行が終わってもつながったまま）：利用元は無関係な処理をしている
        _source.Next = [Obs(1, "ORACLE.EXE", "3120:4410") with { Status = "INACTIVE" }];
        await _service.PollSessionsAsync(_targetId, default);
        _inspector.PlsqlEntry = "ZAIKO.PKG_LOG.WRITE";
        _inspector.ProcessSqlText = "update APP_LOG set msg = :1";
        await _service.PollLinkSourcesAsync(_targetId, default);

        using var db2 = _factory.CreateDbContext();
        var u = await db2.DbLinkUsages.SingleAsync();
        Assert.Equal(("ZAIKO.PKG_STOCK.GET_QTY", "select ZAIKO.PKG_STOCK.GET_QTY(:1) from dual"), (u.PlsqlEntry, u.SqlText));
        var s = await db2.Sessions.SingleAsync();
        Assert.Contains("PKG_STOCK", s.LinkOriginRoute);
        Assert.Equal("select ZAIKO.PKG_STOCK.GET_QTY(:1) from dual", s.LinkOriginSql);
    }

    [Fact]
    public async Task 照合できなかった回の関数は紐付け済みのセッションが待機中なら記録しない()
    {
        using (var db = _factory.CreateDbContext())
        {
            db.LinkSources.Add(new LinkSource { TargetId = _targetId, Name = "基幹DB", Provider = "Fake", ConnectionString = "y", SelectedLinks = ["PUBLIC.KOUKAI_LINK"] });
            await db.SaveChangesAsync();
        }
        _source.Next = [Obs(1, "ORACLE.EXE", "3120:4410") with { Status = "ACTIVE" }];
        await _service.PollSessionsAsync(_targetId, default);
        _inspector.PlsqlEntry = "ZAIKO.PKG_STOCK.GET_QTY";
        await _service.PollLinkSourcesAsync(_targetId, default);

        // DB Link のセッションは待機中。利用元のサーバープロセスも照合できない（2 本目の DB Link 等）が、直前の SQL は @KOUKAI_LINK
        _source.Next = [Obs(1, "ORACLE.EXE", "3120:4410") with { Status = "INACTIVE" }];
        await _service.PollSessionsAsync(_targetId, default);
        _inspector.ServerProcess = "9999";
        _inspector.PlsqlEntry = "ZAIKO.PKG_LOG.WRITE";
        await _service.PollLinkSourcesAsync(_targetId, default);

        using var db2 = _factory.CreateDbContext();
        var sqlRow = await db2.DbLinkUsages.SingleAsync(u => u.MatchType == DbLinkMatchTypes.Sql);
        Assert.Equal("ZAIKO.PKG_STOCK.GET_QTY", sqlRow.PlsqlEntry);
        Assert.Contains("PKG_STOCK", (await db2.Sessions.SingleAsync()).LinkOriginRoute);
    }

    [Fact]
    public async Task 一度も照合できない利用元には関数を記録しない()
    {
        using (var db = _factory.CreateDbContext())
        {
            db.LinkSources.Add(new LinkSource { TargetId = _targetId, Name = "基幹DB", Provider = "Fake", ConnectionString = "y", SelectedLinks = ["PUBLIC.KOUKAI_LINK"] });
            await db.SaveChangesAsync();
        }
        _source.Next = [Obs(1, "ORACLE.EXE", "3120:4410") with { Status = "ACTIVE" }];
        await _service.PollSessionsAsync(_targetId, default);
        _inspector.ServerProcess = "9999";
        _inspector.PlsqlEntry = "ZAIKO.PKG_LOG.WRITE";
        await _service.PollLinkSourcesAsync(_targetId, default);

        using var db2 = _factory.CreateDbContext();
        var sqlRow = await db2.DbLinkUsages.SingleAsync();
        Assert.Null(sqlRow.MatchedSessionId);
        Assert.Null(sqlRow.PlsqlEntry);
        Assert.Equal("select * from T@KOUKAI_LINK", sqlRow.SqlText);
    }

    [Fact]
    public async Task DBLinkを直接参照するSQLは待機中でも記録する()
    {
        using (var db = _factory.CreateDbContext())
        {
            db.LinkSources.Add(new LinkSource { TargetId = _targetId, Name = "基幹DB", Provider = "Fake", ConnectionString = "y" });
            await db.SaveChangesAsync();
        }
        _source.Next = [Obs(1, "ORACLE.EXE", "3120:4410") with { Status = "INACTIVE" }];
        await _service.PollSessionsAsync(_targetId, default);
        _inspector.ProcessSqlText = "select * from STOCK@KOUKAI_LINK";
        _inspector.ProcessSqlRefersLink = true;
        await _service.PollLinkSourcesAsync(_targetId, default);

        using var db2 = _factory.CreateDbContext();
        Assert.Equal("select * from STOCK@KOUKAI_LINK", (await db2.DbLinkUsages.SingleAsync()).SqlText);
        Assert.Equal("select * from STOCK@KOUKAI_LINK", (await db2.Sessions.SingleAsync()).LinkOriginSql);
    }

    [Fact]
    public async Task 最初から待機中のDBLinkのセッションには関数とSQLを付けない()
    {
        using (var db = _factory.CreateDbContext())
        {
            db.LinkSources.Add(new LinkSource { TargetId = _targetId, Name = "基幹DB", Provider = "Fake", ConnectionString = "y" });
            await db.SaveChangesAsync();
        }
        _source.Next = [Obs(1, "ORACLE.EXE", "3120:4410") with { Status = "INACTIVE" }];
        await _service.PollSessionsAsync(_targetId, default);
        _inspector.PlsqlEntry = "ZAIKO.PKG_LOG.WRITE";
        _inspector.ProcessSqlText = "update APP_LOG set msg = :1";
        await _service.PollLinkSourcesAsync(_targetId, default);

        using var db2 = _factory.CreateDbContext();
        var u = await db2.DbLinkUsages.SingleAsync();
        Assert.Equal(((string?)null, (string?)null), (u.PlsqlEntry, u.SqlText));
        // 接続元のアプリ・端末は紐付ける（プロセス一致は確定）
        Assert.Equal("受注入力.exe", (await db2.Sessions.SingleAsync()).LinkOriginApp);
    }

    [Fact]
    public async Task 接続元DBが監視対象ならそのセッションのアプリまでさかのぼり経路に関数を入れる()
    {
        int kikanId;
        using (var db = _factory.CreateDbContext())
        {
            // 接続元 DB（基幹DB）も監視対象で、利用元と同じセッションのアプリをプロセス情報で特定済み
            var kikan = new MonitorTarget { Name = "基幹DB", Provider = "Fake", ConnectionString = "k", IntervalSeconds = 5 };
            db.Targets.Add(kikan);
            await db.SaveChangesAsync();
            kikanId = kikan.Id;
            db.Sessions.Add(new TrackedSession
            {
                TargetId = kikanId, InstId = 1, Sid = 77, Serial = 7, LogonTime = new DateTime(2026, 11, 4, 8, 0, 0), Machine = "KIKAN-AP01",
                Program = "w3wp.exe", AppName = "IIS: JuchuWeb", ProcOwner = @"IIS APPPOOL\JuchuWeb", ProcessKind = ProcessKinds.Client,
                ProcInfoState = ProcInfoStates.Resolved, FirstSeenAt = DateTime.Now, LastSeenAt = DateTime.Now,
            });
            db.LinkSources.Add(new LinkSource { TargetId = _targetId, Name = "基幹DB", Provider = "Fake", ConnectionString = "y", SourceTargetId = kikanId, SelectedLinks = ["PUBLIC.KOUKAI_LINK"] });
            await db.SaveChangesAsync();
        }
        _source.Next = [Obs(1, "ORACLE.EXE", "3120:4410") with { Status = "ACTIVE" }];
        await _service.PollSessionsAsync(_targetId, default);
        _inspector.PlsqlEntry = "JUCHU.PKG_ORDER.REGISTER";

        await _service.PollLinkSourcesAsync(_targetId, default);

        using var db2 = _factory.CreateDbContext();
        var s = await db2.Sessions.SingleAsync(x => x.TargetId == _targetId);
        Assert.Equal(("IIS: JuchuWeb", "KIKAN-AP01", @"IIS APPPOOL\JuchuWeb"), (s.LinkOriginApp, s.LinkOriginMachine, s.LinkOriginUser));
        Assert.Equal("基幹DB → 関数 JUCHU.PKG_ORDER.REGISTER → DB Link KOUKAI_LINK", LinkRoute.Describe(LinkRoute.Decode(s.LinkOriginRoute)));
        Assert.Equal("select * from T@KOUKAI_LINK", s.LinkOriginSql);
    }

    [Fact]
    public async Task DBLink接続元のクライアントPIDと仮のアプリ名を記録する()
    {
        _source.Next = [Obs(1, "ORACLE.EXE", "3120:4410")];
        await _service.PollSessionsAsync(_targetId, default);
        using (var db = _factory.CreateDbContext())
        {
            db.LinkSources.Add(new LinkSource { TargetId = _targetId, Name = "基幹DB", Provider = "Fake", ConnectionString = "y" });
            await db.SaveChangesAsync();
        }

        await _service.PollLinkSourcesAsync(_targetId, default);

        using var db2 = _factory.CreateDbContext();
        var u = await db2.DbLinkUsages.SingleAsync();
        Assert.Equal("5120:88", u.ClientProcess);
        Assert.Equal("受注入力.exe", u.AppName);
        Assert.Equal("受注", u.AppDetail);
        // w3wp.exe・sqlplus.exe 以外はプロセス情報を取得しない
        Assert.Equal(ProcInfoStates.NotApplicable, u.ProcInfoState);
    }

    [Fact]
    public async Task DBLink接続元の確定したアプリ名は再観測で上書きしない()
    {
        _source.Next = [Obs(1, "ORACLE.EXE", "3120:4410")];
        await _service.PollSessionsAsync(_targetId, default);
        using (var db = _factory.CreateDbContext())
        {
            db.LinkSources.Add(new LinkSource { TargetId = _targetId, Name = "基幹DB", Provider = "Fake", ConnectionString = "y" });
            await db.SaveChangesAsync();
        }
        await _service.PollLinkSourcesAsync(_targetId, default);
        using (var db = _factory.CreateDbContext())
        {
            await db.DbLinkUsages.ExecuteUpdateAsync(x => x
                .SetProperty(u => u.AppName, "IIS: Juchu").SetProperty(u => u.ProcInfoState, ProcInfoStates.Resolved));
        }

        await _service.PollLinkSourcesAsync(_targetId, default);

        using var db2 = _factory.CreateDbContext();
        var row = await db2.DbLinkUsages.SingleAsync();
        Assert.Equal("IIS: Juchu", row.AppName);
        Assert.Equal(ProcInfoStates.Resolved, row.ProcInfoState);
        Assert.Equal(2, row.HitCount);
    }

    [Fact]
    public async Task DBLink接続元の警告は記録して検索結果は保存する()
    {
        _source.Next = [Obs(1, "ORACLE.EXE", "3120:4410")];
        await _service.PollSessionsAsync(_targetId, default);
        using (var db = _factory.CreateDbContext())
        {
            db.LinkSources.Add(new LinkSource { TargetId = _targetId, Name = "基幹DB", Provider = "Fake", ConnectionString = "y", SelectedLinks = ["PUBLIC.KOUKAI_LINK"] });
            await db.SaveChangesAsync();
        }
        _inspector.Warnings.Add("SQL 一致: gv$sqlarea を参照できません");

        await _service.PollLinkSourcesAsync(_targetId, default);

        using var db2 = _factory.CreateDbContext();
        var source = await db2.LinkSources.SingleAsync();
        Assert.StartsWith("（警告）", source.LastError);
        Assert.Contains("gv$sqlarea", source.LastError);
        Assert.NotNull(source.LastSuccessAt);
        Assert.Equal(2, await db2.DbLinkUsages.CountAsync());
    }

    [Fact]
    public async Task 監査証跡のログオン件数を2ヶ月前から本日まで取得する()
    {
        // 履歴の有無にかかわらず、接続アプリ表の期間全体を取得する
        _source.Audit =
        [
            new(DateTime.Today.AddDays(-20), "WEB01", 5),
            new(DateTime.Today.AddDays(-20), " web01 ", 2), // 大文字小文字・空白の違いは同じ端末
            new(DateTime.Today, null, 3),
        ];

        var r = await _service.PollAuditLogonsAsync(_targetId, default);

        Assert.True(r is { Success: true, Rows: 2 });
        var from = DateTime.Today.AddMonths(-2);
        var to = DateTime.Today.AddDays(1);
        Assert.Equal((from, to), _source.AuditCalls.Single());
        using var db2 = _factory.CreateDbContext();
        var rows = await db2.AuditLogonCounts.OrderBy(a => a.Day).ToListAsync();
        Assert.Equal([("WEB01", 7), ("", 3)], rows.Select(a => (a.Machine, a.Count)));
        var t = await db2.Targets.SingleAsync();
        Assert.Equal((from, to, (string?)null), (t.AuditFrom, t.AuditTo, t.AuditError));
    }

    [Fact]
    public async Task 監査証跡は前回取得した日以降だけ取り直し期間より古い件数を消す()
    {
        var today = DateTime.Today;
        using (var db = _factory.CreateDbContext())
        {
            var t = db.Targets.Single();
            // 前回は 2 日前に取得（2 日前は途中までの件数）
            (t.AuditFrom, t.AuditTo) = (today.AddMonths(-2).AddDays(-2), today.AddDays(-1));
            db.AuditLogonCounts.AddRange(
                new AuditLogonCount { TargetId = _targetId, Day = today.AddMonths(-2).AddDays(-1), Machine = "OLD", Count = 9 },
                new AuditLogonCount { TargetId = _targetId, Day = today.AddDays(-3), Machine = "WEB01", Count = 4 },
                new AuditLogonCount { TargetId = _targetId, Day = today.AddDays(-2), Machine = "WEB01", Count = 1 });
            db.SaveChanges();
        }
        _source.Audit = [new(today.AddDays(-2), "WEB01", 6), new(today, "WEB01", 2)];

        await _service.PollAuditLogonsAsync(_targetId, default);

        Assert.Equal((today.AddDays(-2), today.AddDays(1)), _source.AuditCalls.Single());
        using var db2 = _factory.CreateDbContext();
        var rows = await db2.AuditLogonCounts.OrderBy(a => a.Day).ToListAsync();
        Assert.Equal([(today.AddDays(-3), 4), (today.AddDays(-2), 6), (today, 2)], rows.Select(a => (a.Day, a.Count)));
        var target = await db2.Targets.SingleAsync();
        Assert.Equal((today.AddMonths(-2), today.AddDays(1)), (target.AuditFrom!.Value, target.AuditTo!.Value));
    }

    [Fact]
    public async Task 監査証跡の取得に失敗したら理由を残し保存済みの件数は消さない()
    {
        using (var db = _factory.CreateDbContext())
        {
            db.AuditLogonCounts.Add(new AuditLogonCount { TargetId = _targetId, Day = DateTime.Today.AddDays(-3), Machine = "WEB01", Count = 4 });
            db.SaveChanges();
        }
        _source.AuditFail = true;

        var r = await _service.PollAuditLogonsAsync(_targetId, default);

        Assert.False(r.Success);
        using var db2 = _factory.CreateDbContext();
        Assert.Contains("ORA-00942", (await db2.Targets.SingleAsync()).AuditError);
        Assert.Equal(1, await db2.AuditLogonCounts.CountAsync());
    }

    private sealed class TestDbFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }

    private sealed class FakeSource : ISessionSource
    {
        public List<ObservedSession> Next { get; set; } = [];
        public bool Fail { get; set; }
        public string Provider => "Fake";

        public Task<SessionSnapshot> CaptureAsync(MonitorTarget target, CancellationToken ct)
        {
            if (Fail) throw new InvalidOperationException("ORA-03113");
            return Task.FromResult(new SessionSnapshot
            {
                CapturedAt = DateTime.Now,
                RespondedInstances = new HashSet<int> { 1 },
                Sessions = Next.ToList(),
            });
        }

        public Task<string> TestConnectionAsync(string connectionString, CancellationToken ct) => Task.FromResult("ok");

        public List<AuditLogonDay> Audit { get; set; } = [];
        public bool AuditFail { get; set; }
        public List<(DateTime From, DateTime To)> AuditCalls { get; } = [];

        public Task<IReadOnlyList<AuditLogonDay>> CaptureAuditLogonsAsync(MonitorTarget target, DateTime from, DateTime to, CancellationToken ct)
        {
            AuditCalls.Add((from, to));
            if (AuditFail) throw new InvalidOperationException("ORA-00942: 表またはビューが存在しません");
            return Task.FromResult<IReadOnlyList<AuditLogonDay>>(Audit.Where(a => a.Day >= from && a.Day < to).ToList());
        }
    }

    private sealed class FakeInspector : IDbLinkInspector
    {
        public IReadOnlyCollection<string> LastProcessIds { get; private set; } = [];
        public string ServerProcess { get; set; } = "4410";
        public string Provider => "Fake";

        public Task<IReadOnlyList<DbLinkInfo>> ListLinksAsync(string connectionString, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DbLinkInfo>>([]);

        public List<string> Warnings { get; } = [];
        public List<string>? Hosts { get; set; }
        public string? PlsqlEntry { get; set; }
        /// <summary>プロセス一致の行の SQL（実際の Inspector では DB Link と関係するものだけ入る）</summary>
        public string? ProcessSqlText { get; set; }
        /// <summary>プロセス一致の行の SQL が DB Link・シノニムを直接参照しているか</summary>
        public bool ProcessSqlRefersLink { get; set; }

        public Task<DbLinkUsageResult> FindUsagesAsync(LinkSource source, IReadOnlyCollection<string> processIds, CancellationToken ct)
        {
            LastProcessIds = processIds.ToList();
            var u = new ObservedLinkUsage
            {
                DbLinkName = DbLinkMatchTypes.ProcessOnlyLinkName, MatchType = DbLinkMatchTypes.Process,
                InstId = 1, Sid = 77, Serial = 7, LogonTime = new DateTime(2026, 11, 4, 8, 0, 0),
                Machine = "KIKAN-AP01", Program = "受注入力.exe", Module = "受注", ServerProcess = ServerProcess, ClientProcess = "5120:88",
                OsUser = "yamada", PlsqlEntry = PlsqlEntry, SqlText = ProcessSqlText, SqlRefersLink = ProcessSqlRefersLink,
            };
            List<ObservedLinkUsage> list = [u];
            if (source.SelectedLinks.Count > 0)
                list.Add(u with { DbLinkName = "PUBLIC.KOUKAI_LINK", MatchType = DbLinkMatchTypes.Sql, SqlText = "select * from T@KOUKAI_LINK", SqlRefersLink = true });
            return Task.FromResult(new DbLinkUsageResult(list, Warnings.ToList(), Hosts));
        }
    }
}
