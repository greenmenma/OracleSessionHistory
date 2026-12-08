using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using OracleSessionHistory.Core.Data;
using OracleSessionHistory.Core.Entities;

namespace OracleSessionHistory.Tests;

/// <summary>履歴 DB のプロバイダー切替と、SQL Server でも作成できるスキーマかの検証</summary>
public sealed class AppDatabaseTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private static AppDbContext SqlServerContext() =>
        // 接続はしない（モデルとスクリプト生成のみ）
        new(AppDatabase.Configure(new DbContextOptionsBuilder<AppDbContext>(), AppDbProviders.SqlServer,
            "Server=localhost;Database=OracleSessionHistory;Integrated Security=true;TrustServerCertificate=true").Options as DbContextOptions<AppDbContext>
            ?? throw new InvalidOperationException());

    private static IRelationalModel SqlServerModel(AppDbContext db) =>
        db.GetService<IDesignTimeModel>().Model.GetRelationalModel();

    [Fact]
    public void Provider未指定ならSqlite()
    {
        Assert.Equal(AppDbProviders.Sqlite, AppDatabase.ResolveProvider(Config()));
    }

    [Fact]
    public void Providerは大文字小文字を区別しない()
    {
        Assert.Equal(AppDbProviders.SqlServer, AppDatabase.ResolveProvider(Config(("AppDb:Provider", "sqlserver"))));
    }

    [Fact]
    public void 不正なProviderはエラー()
    {
        Assert.Throws<InvalidOperationException>(() => AppDatabase.ResolveProvider(Config(("AppDb:Provider", "Postgres"))));
    }

    [Fact]
    public void SqlServerは接続文字列が必須()
    {
        Assert.Throws<InvalidOperationException>(() => AppDatabase.ResolveConnectionString(Config(), AppDbProviders.SqlServer));
    }

    [Fact]
    public void SqlServerの接続文字列はそのまま使う()
    {
        const string cs = "Server=db01;Database=OracleSessionHistory;User Id=osh;Password=secret;";
        Assert.Equal(cs, AppDatabase.ResolveConnectionString(Config(("ConnectionStrings:AppDb", cs)), AppDbProviders.SqlServer));
    }

    [Fact]
    public void SqlServerでインデックス対象の列がmax型でない()
    {
        using var db = SqlServerContext();
        var bad = SqlServerModel(db).Tables
            .SelectMany(t => t.Indexes.SelectMany(i => i.Columns.Select(c => $"{t.Name}.{c.Name} ({c.StoreType})")))
            .Where(x => x.Contains("(max)", StringComparison.OrdinalIgnoreCase))
            .Distinct().ToList();
        Assert.Empty(bad);
    }

    [Fact]
    public void SqlServerで削除の連鎖経路が複数にならない()
    {
        using var db = SqlServerContext();
        // DB 側で動作する削除時アクション（CASCADE / SET NULL 等）を持つ外部キーだけを辿る
        var edges = SqlServerModel(db).Tables
            .SelectMany(t => t.ForeignKeyConstraints)
            .Where(fk => fk.OnDeleteAction != ReferentialAction.NoAction && fk.OnDeleteAction != ReferentialAction.Restrict)
            .Select(fk => (From: fk.PrincipalTable.Name, To: fk.Table.Name))
            .ToList();

        foreach (var root in edges.Select(e => e.From).Distinct())
        {
            // root から各テーブルへの経路数を数える（スキーマは循環しない前提）
            var paths = new Dictionary<string, int>();
            void Walk(string table)
            {
                foreach (var e in edges.Where(e => e.From == table))
                {
                    paths[e.To] = paths.GetValueOrDefault(e.To) + 1;
                    Walk(e.To);
                }
            }
            Walk(root);
            Assert.All(paths, p => Assert.True(p.Value == 1, $"{root} → {p.Key} の連鎖経路が {p.Value} 本あります"));
        }
    }

    [Fact]
    public void SqlServerの作成スクリプトを生成できる()
    {
        using var db = SqlServerContext();
        var script = db.Database.GenerateCreateScript();
        Assert.Contains("CREATE TABLE [Sessions]", script);
    }

    /// <summary>SQLite（外部キー有効）で、参照されているセッションを削除できることを確認する</summary>
    public sealed class Maintenance : IDisposable
    {
        private readonly SqliteConnection _conn = new("Data Source=:memory:");
        private readonly DbContextOptions<AppDbContext> _options;

        public Maintenance()
        {
            _conn.Open();
            _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_conn, o => o.MigrationsAssembly(AppDatabase.SqliteMigrationsAssembly)).Options;
            using var db = new AppDbContext(_options);
            db.Database.Migrate();
        }

        public void Dispose() => _conn.Dispose();

        /// <summary>監視対象 A のセッションを、監視対象 B 配下の DB Link 利用元が参照している状態を作る</summary>
        private (int TargetA, int TargetB, long SessionId, long UsageId) Seed(DateTime sessionLastSeen, DateTime usageLastSeen)
        {
            using var db = new AppDbContext(_options);
            var a = new MonitorTarget { Name = "A", ConnectionString = "x" };
            var b = new MonitorTarget { Name = "B", ConnectionString = "x" };
            db.Targets.AddRange(a, b);
            db.SaveChanges();
            var session = new TrackedSession
            {
                TargetId = a.Id, Sid = 1, Serial = 1, LogonTime = sessionLastSeen.AddHours(-1),
                FirstSeenAt = sessionLastSeen.AddHours(-1), LastSeenAt = sessionLastSeen, IsConnected = false,
            };
            var link = new LinkSource { TargetId = b.Id, Name = "元DB", ConnectionString = "x" };
            db.AddRange(session, link);
            db.SaveChanges();
            var usage = new DbLinkUsage
            {
                LinkSourceId = link.Id, TargetId = b.Id, DbLinkName = "TO_A", Sid = 9, Serial = 9,
                LogonTime = usageLastSeen.AddHours(-1), FirstSeenAt = usageLastSeen.AddHours(-1), LastSeenAt = usageLastSeen,
                MatchedSessionId = session.Id,
            };
            db.DbLinkUsages.Add(usage);
            db.SaveChanges();
            return (a.Id, b.Id, session.Id, usage.Id);
        }

        [Fact]
        public async Task 接続元をすべて作り直すと利用元に無い関数やSQLは消える()
        {
            var now = DateTime.Now;
            var (_, _, sessionId, _) = Seed(sessionLastSeen: now, usageLastSeen: now);
            await using (var db = new AppDbContext(_options))
            {
                // 以前の版で、利用元が実行していた無関係な関数・監査の SQL を経路に入れていた
                await db.Sessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(x => x
                    .SetProperty(s => s.LinkOriginRoute, "db:元DB\nfunc:ZAIKO.PKG_LOG.WRITE\ndblink:TO_A")
                    .SetProperty(s => s.LinkOriginSql, "insert into sys.aud$( action#) values(:1)"));
            }

            await using (var db = new AppDbContext(_options))
            {
                var n = await LinkOriginSync.RefreshAllAsync(db, default);
                Assert.Equal(1, n);
                var s = await db.Sessions.SingleAsync(x => x.Id == sessionId);
                Assert.Null(s.LinkOriginSql);
                Assert.DoesNotContain("func:", s.LinkOriginRoute);
            }
        }

        [Fact]
        public async Task 多段のDBLinkでも接続元をすべて作り直すと上流の古い経路を引き継がない()
        {
            var now = DateTime.Now;
            var logon = now.AddHours(-1);
            long upId, downId;
            await using (var db = new AppDbContext(_options))
            {
                var relay = new MonitorTarget { Name = "中継DB", ConnectionString = "x" };
                var kikan = new MonitorTarget { Name = "基幹DB", ConnectionString = "x" };
                db.Targets.AddRange(relay, kikan);
                db.SaveChanges();
                // 中継DB（監視対象）の ORACLE.EXE のセッション。接続元は端末のアプリ。以前の版で無関係な関数が経路に入っていた
                var up = new TrackedSession
                {
                    TargetId = relay.Id, InstId = 1, Sid = 10, Serial = 20, LogonTime = logon, FirstSeenAt = logon, LastSeenAt = now, IsConnected = false,
                    LinkOriginRoute = "db:端末側DB\nfunc:ZAIKO.PKG_LOG.WRITE\ndblink:L0", LinkOriginApp = "在庫照会.exe", LinkOriginMachine = "PC01",
                };
                // 基幹DB（監視対象）の ORACLE.EXE のセッション。接続元は中継DB の上のセッション（多段）
                var down = new TrackedSession
                {
                    TargetId = kikan.Id, InstId = 1, Sid = 30, Serial = 40, LogonTime = logon, FirstSeenAt = logon, LastSeenAt = now, IsConnected = false,
                    LinkOriginRoute = "db:端末側DB\nfunc:ZAIKO.PKG_LOG.WRITE\ndblink:L0\ndb:中継DB\ndblink:L1",
                };
                var l0 = new LinkSource { TargetId = relay.Id, Name = "端末側DB", ConnectionString = "x" };
                var l1 = new LinkSource { TargetId = kikan.Id, Name = "中継DB", ConnectionString = "x", SourceTargetId = relay.Id };
                db.AddRange(up, down, l0, l1);
                db.SaveChanges();
                db.DbLinkUsages.AddRange(
                    new DbLinkUsage { LinkSourceId = l0.Id, TargetId = relay.Id, DbLinkName = "L0", InstId = 1, Sid = 99, Serial = 99, LogonTime = logon,
                        FirstSeenAt = logon, LastSeenAt = now, MatchedSessionId = up.Id, AppName = "在庫照会.exe", Machine = "PC01" },
                    new DbLinkUsage { LinkSourceId = l1.Id, TargetId = kikan.Id, DbLinkName = "L1", InstId = 1, Sid = 10, Serial = 20, LogonTime = logon,
                        FirstSeenAt = logon, LastSeenAt = now, MatchedSessionId = down.Id, AppName = "ORACLE.EXE" });
                db.SaveChanges();
                (upId, downId) = (up.Id, down.Id);
            }

            await using (var db = new AppDbContext(_options))
            {
                await LinkOriginSync.RefreshAllAsync(db, default);
                var down = await db.Sessions.SingleAsync(x => x.Id == downId);
                Assert.DoesNotContain("PKG_LOG", down.LinkOriginRoute);
                Assert.Equal("在庫照会.exe", down.LinkOriginApp);
                Assert.DoesNotContain("PKG_LOG", (await db.Sessions.SingleAsync(x => x.Id == upId)).LinkOriginRoute);
            }
        }

        [Fact]
        public async Task 経路の関数は同じ利用元の行の組で使う()
        {
            var now = DateTime.Now;
            var (_, _, sessionId, usageId) = Seed(sessionLastSeen: now, usageLastSeen: now);
            await using (var db = new AppDbContext(_options))
            {
                var first = await db.DbLinkUsages.SingleAsync(u => u.Id == usageId);
                // 新しいプロセス一致の行は（A, なし）、古い SQL 一致の行は（B, C）。A → C という呼び出しは実在しない
                first.PlsqlEntry = "ZAIKO.PKG_A.RUN";
                first.PlsqlCurrent = null;
                db.DbLinkUsages.Add(new DbLinkUsage
                {
                    LinkSourceId = first.LinkSourceId, TargetId = first.TargetId, DbLinkName = "PUBLIC.TO_A", MatchType = "SQL",
                    InstId = first.InstId, Sid = first.Sid, Serial = first.Serial, LogonTime = first.LogonTime,
                    FirstSeenAt = now.AddMinutes(-10), LastSeenAt = now.AddMinutes(-5), MatchedSessionId = sessionId,
                    PlsqlEntry = "ZAIKO.PKG_B.RUN", PlsqlCurrent = "ZAIKO.F_C",
                });
                await db.SaveChangesAsync();
            }

            await using (var db = new AppDbContext(_options))
            {
                await LinkOriginSync.RefreshAsync(db, [sessionId], default);
                var route = (await db.Sessions.SingleAsync(x => x.Id == sessionId)).LinkOriginRoute;
                Assert.Contains("PKG_A", route);
                Assert.DoesNotContain("F_C", route);
            }
        }

        [Fact]
        public async Task 期限切れのログだけ削除する()
        {
            var now = DateTime.Now;
            await using var db = new AppDbContext(_options);
            db.AppLogs.AddRange(
                new AppLog { LoggedAt = now.AddDays(-40), Application = "A", Level = "Error", Category = "C", Message = "古い", MachineName = "M" },
                new AppLog { LoggedAt = now.AddDays(-10), Application = "A", Level = "Warning", Category = "C", Message = "新しい", MachineName = "M" });
            await db.SaveChangesAsync();

            var deleted = await AppDbMaintenance.DeleteExpiredLogsAsync(db, now.AddDays(-31), default);

            Assert.Equal(1, deleted);
            Assert.Equal("新しい", (await db.AppLogs.SingleAsync()).Message);
        }

        [Fact]
        public async Task 保持期間切れのセッションは参照されていても削除できる()
        {
            var now = DateTime.Now;
            var (_, _, sessionId, usageId) = Seed(sessionLastSeen: now.AddDays(-200), usageLastSeen: now);

            await using var db = new AppDbContext(_options);
            var deleted = await AppDbMaintenance.DeleteExpiredAsync(db, now.AddDays(-100), default);

            Assert.Equal(1, deleted);
            Assert.False(await db.Sessions.AnyAsync(s => s.Id == sessionId));
            var usage = await db.DbLinkUsages.SingleAsync(u => u.Id == usageId);
            Assert.Null(usage.MatchedSessionId);
        }

        [Fact]
        public async Task 監視対象を削除すると他の対象からの参照は外れて残る()
        {
            var now = DateTime.Now;
            var (targetA, _, _, usageId) = Seed(now, now);

            await using var db = new AppDbContext(_options);
            Assert.True(await AppDbMaintenance.DeleteTargetAsync(db, targetA, default));

            Assert.False(await db.Sessions.AnyAsync());
            var usage = await db.DbLinkUsages.SingleAsync(u => u.Id == usageId);
            Assert.Null(usage.MatchedSessionId);
        }

        [Fact]
        public async Task 監視対象を削除すると配下の接続元と利用元も消える()
        {
            var now = DateTime.Now;
            var (_, targetB, _, _) = Seed(now, now);

            await using var db = new AppDbContext(_options);
            Assert.True(await AppDbMaintenance.DeleteTargetAsync(db, targetB, default));

            Assert.False(await db.LinkSources.AnyAsync());
            Assert.False(await db.DbLinkUsages.AnyAsync());
            Assert.False(await AppDbMaintenance.DeleteTargetAsync(db, targetB, default));
        }

        /// <summary>通知先・紐付けと、セッションへの送信履歴を作る</summary>
        private (int RecipientId, long LogId) SeedNotify(long sessionId)
        {
            using var db = new AppDbContext(_options);
            var r = new NotifyRecipient
            {
                Name = "移行チーム", Emails = "a@example.local", Mode = NotifyModes.Each, Enabled = true,
                CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now,
                Rules = [new NotifyRule { NodeKey = "machine:WEB01", Label = "WEB01", CreatedAt = DateTime.Now }],
            };
            db.NotifyRecipients.Add(r);
            db.SaveChanges();
            var log = new NotifyLog { RecipientId = r.Id, RuleId = r.Rules[0].Id, SessionId = sessionId, MatchedAt = DateTime.Now };
            db.NotifyLogs.Add(log);
            db.SaveChanges();
            return (r.Id, log.Id);
        }

        [Fact]
        public async Task 保持期間切れのセッションの送信履歴も消え紐付けは残る()
        {
            var now = DateTime.Now;
            var (_, _, sessionId, _) = Seed(sessionLastSeen: now.AddDays(-200), usageLastSeen: now);
            SeedNotify(sessionId);

            await using var db = new AppDbContext(_options);
            await AppDbMaintenance.DeleteExpiredAsync(db, now.AddDays(-100), default);

            Assert.False(await db.NotifyLogs.AnyAsync());
            Assert.Equal(1, await db.NotifyRules.CountAsync());
        }

        [Fact]
        public async Task 監視対象を削除するとそのセッションの送信履歴も消える()
        {
            var now = DateTime.Now;
            var (targetA, _, sessionId, _) = Seed(now, now);
            SeedNotify(sessionId);

            await using var db = new AppDbContext(_options);
            Assert.True(await AppDbMaintenance.DeleteTargetAsync(db, targetA, default));

            Assert.False(await db.NotifyLogs.AnyAsync());
        }

        [Fact]
        public async Task 通知先を削除すると紐付けと送信履歴も消える()
        {
            var now = DateTime.Now;
            var (_, _, sessionId, _) = Seed(now, now);
            var (recipientId, _) = SeedNotify(sessionId);

            await using var db = new AppDbContext(_options);
            await db.NotifyRecipients.Where(r => r.Id == recipientId).ExecuteDeleteAsync();

            Assert.False(await db.NotifyRules.AnyAsync());
            Assert.False(await db.NotifyLogs.AnyAsync());
        }
    }
}
