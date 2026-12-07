using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OracleSessionHistory.Core.Data;
using OracleSessionHistory.Core.Entities;
using OracleSessionHistory.Core.Notifications;

namespace OracleSessionHistory.Tests;

/// <summary>紐付けた行の接続の照合とメール送信（SQLite インメモリ）</summary>
public sealed class NotificationServiceTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 7, 10, 30, 0);
    private static readonly TimeSpan Settle = TimeSpan.FromMinutes(10);
    private readonly SqliteConnection _conn = new("Data Source=:memory:");
    private readonly TestDbFactory _factory;
    private readonly FakeMailSender _sender = new();
    private readonly NotificationService _service;
    private readonly int _targetId;
    private int _sid;

    public NotificationServiceTests()
    {
        _conn.Open();
        _factory = new TestDbFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_conn, o => o.MigrationsAssembly(AppDatabase.SqliteMigrationsAssembly)).Options);
        using var db = _factory.CreateDbContext();
        db.Database.Migrate();
        var t = new MonitorTarget { Name = "公開DB", ConnectionString = "x" };
        db.Targets.Add(t);
        db.MailSettings.Add(new MailSettings
        {
            Id = MailSettings.SingletonId, Enabled = true, SmtpHost = "mail", From = "osh@example.local", UpdatedAt = Now,
        });
        db.SaveChanges();
        _targetId = t.Id;
        _service = new NotificationService(_factory, _sender, NullLogger<NotificationService>.Instance);
    }

    public void Dispose() => _conn.Dispose();

    private long Add(string machine = "PC01", string program = "販売管理.exe", string app = "販売管理.exe", DateTime? firstSeen = null,
        DateTime? lastSeen = null, string procState = ProcInfoStates.Resolved, string kind = ProcessKinds.Client, bool connected = true,
        string? originMachine = null, string? originApp = null, string? source = null)
    {
        using var db = _factory.CreateDbContext();
        var first = firstSeen ?? Now.AddMinutes(-2);
        var s = new TrackedSession
        {
            TargetId = _targetId, InstId = 1, Sid = ++_sid, Serial = 1, LogonTime = first, Machine = machine, Program = program,
            AppName = app, ProcInfoState = procState, ProcessKind = kind, IsConnected = connected, OsUser = @"CORP\yamada",
            LinkOriginMachine = originMachine, LinkOriginApp = originApp, LinkOriginSource = source,
            FirstSeenAt = first, LastSeenAt = lastSeen ?? Now.AddMinutes(-1),
        };
        db.Sessions.Add(s);
        db.SaveChanges();
        return s.Id;
    }

    private int Recipient(string mode = NotifyModes.Each, bool enabled = true, DateTime? ruleAt = null, DateTime? lastDigestAt = null,
        params string[] keys)
    {
        using var db = _factory.CreateDbContext();
        var r = new NotifyRecipient
        {
            Name = "移行チーム", Emails = "a@example.local, b@example.local", Mode = mode, Enabled = enabled,
            CreatedAt = Now.AddDays(-1), UpdatedAt = Now.AddDays(-1), LastDigestAt = lastDigestAt,
            Rules = (keys.Length == 0 ? ["machine:PC01"] : keys)
                .Select(k => new NotifyRule { NodeKey = k, Label = k.Replace('\n', '>'), CreatedAt = ruleAt ?? Now.AddHours(-1) }).ToList(),
        };
        db.NotifyRecipients.Add(r);
        db.SaveChanges();
        return r.Id;
    }

    private Task<NotificationRunResult> Run(DateTime? now = null) => _service.RunOnceAsync(now ?? Now, Settle, default);

    private List<NotifyLog> Logs()
    {
        using var db = _factory.CreateDbContext();
        return db.NotifyLogs.AsNoTracking().OrderBy(l => l.Id).ToList();
    }

    [Fact]
    public async Task 確定したセッションを1通送る()
    {
        Recipient();
        var id = Add();

        var r = await Run();

        Assert.Equal(new NotificationRunResult(1, 1, 0), r);
        var mail = Assert.Single(_sender.Sent);
        Assert.Equal(["a@example.local", "b@example.local"], mail.To);
        Assert.Equal("[Oracle接続通知] 販売管理.exe が 公開DB に接続しました", mail.Content.Subject);
        Assert.Contains(@"実行ユーザ: CORP\yamada", mail.Content.Body);
        var log = Assert.Single(Logs());
        Assert.Equal((id, (DateTime?)Now), (log.SessionId, log.SentAt));
    }

    [Fact]
    public async Task 日本語名と実行ユーザの表示名を使う()
    {
        Recipient();
        Add();
        using (var db = _factory.CreateDbContext())
        {
            db.AppNodeNotes.Add(new AppNodeNote { NodeKey = ConnectionTreeKinds.AppKeyOf("販売管理.exe"), DisplayName = "販売管理システム" });
            db.DirectoryUsers.Add(new DirectoryUser { Account = @"CORP\YAMADA", DisplayName = "山田 太郎", Found = true, ResolvedAt = Now });
            db.SaveChanges();
        }

        await Run();

        var mail = Assert.Single(_sender.Sent);
        Assert.Equal("[Oracle接続通知] 販売管理システム が 公開DB に接続しました", mail.Content.Subject);
        Assert.Contains(@"実行ユーザ: 山田 太郎（CORP\yamada）", mail.Content.Body);
    }

    [Fact]
    public async Task プロセス情報が未取得の間は送らず10分経てば送る()
    {
        Recipient();
        Add(firstSeen: Now.AddMinutes(-2), procState: ProcInfoStates.Pending);

        Assert.Equal(0, (await Run()).Matched);
        Assert.Equal(1, (await Run(Now.AddMinutes(9))).Matched);
        Assert.Single(_sender.Sent);
    }

    [Fact]
    public async Task DBLinkの接続元が確定するまで待つ()
    {
        Recipient(keys: "byapp:appname:在庫照会.EXE");
        var id = Add(machine: "DB01", program: "ORACLE.EXE", app: "ORACLE.EXE", kind: ProcessKinds.DbLinkSuspect,
            procState: ProcInfoStates.NotApplicable);

        Assert.Equal(0, (await Run()).Matched);
        using (var db = _factory.CreateDbContext())
        {
            var s = db.Sessions.Single(x => x.Id == id);
            (s.LinkOriginMachine, s.LinkOriginApp, s.LinkOriginSource) = ("AP01", "在庫照会.exe", "基幹DB");
            db.SaveChanges();
        }

        Assert.Equal(1, (await Run()).Matched);
        var mail = Assert.Single(_sender.Sent);
        Assert.Contains("在庫照会.exe", mail.Content.Subject);
        Assert.Contains("実行端末: AP01", mail.Content.Body);
    }

    [Fact]
    public async Task 同じ接続は二度送らない()
    {
        Recipient();
        Add();

        await Run();
        var second = await Run(Now.AddMinutes(1));

        Assert.Equal(new NotificationRunResult(0, 0, 0), second);
        Assert.Single(_sender.Sent);
    }

    [Fact]
    public async Task 複数の行に当たっても1通()
    {
        Recipient(keys: ["machine:PC01", "machine:PC01\nexe:販売管理.exe", "byapp:appname:販売管理.EXE"]);
        Add();

        await Run();

        Assert.Single(_sender.Sent);
        Assert.Single(Logs());
    }

    [Fact]
    public async Task 当たらない行は送らない()
    {
        Recipient(keys: "machine:PC99");
        Add();

        Assert.Equal(0, (await Run()).Matched);
        Assert.Empty(_sender.Sent);
    }

    [Fact]
    public async Task 登録前に切断したセッションは送らない()
    {
        Recipient(ruleAt: Now.AddMinutes(-5));
        Add(firstSeen: Now.AddMinutes(-30), lastSeen: Now.AddMinutes(-10), connected: false);

        Assert.Equal(0, (await Run()).Matched);
    }

    [Fact]
    public async Task 登録前から接続中のセッションも1回通知する()
    {
        Recipient(ruleAt: Now.AddMinutes(-5));
        Add(firstSeen: Now.AddDays(-3), lastSeen: Now.AddMinutes(-1), connected: true);

        Assert.Equal(1, (await Run()).Matched);
        Assert.Equal(0, (await Run(Now.AddMinutes(1))).Matched);
    }

    [Fact]
    public async Task 内部プロセスとこのシステムの接続は送らない()
    {
        Recipient();
        Add(kind: ProcessKinds.Background);
        Add(kind: ProcessKinds.Self);
        Add(kind: ProcessKinds.JobSlave);

        Assert.Equal(0, (await Run()).Matched);
    }

    [Fact]
    public async Task 送信失敗は間隔を伸ばして再試行する()
    {
        Recipient();
        Add();
        _sender.Fail = true;

        Assert.Equal(1, (await Run(Now)).Failed);                  // 1 回目
        Assert.Equal(1, (await Run(Now.AddMinutes(1))).Failed);    // 1 分後に 2 回目
        Assert.Equal(0, (await Run(Now.AddMinutes(2))).Failed);    // 次は 2 分後まで待つ
        Assert.Equal(1, (await Run(Now.AddMinutes(3))).Failed);    // 3 回目
        var log = Assert.Single(Logs());
        Assert.Equal((3, (DateTime?)null), (log.Attempts, log.SentAt));
        Assert.Contains("SMTP エラー", log.Error);

        _sender.Fail = false;
        Assert.Equal(1, (await Run(Now.AddMinutes(7))).Sent);
    }

    [Fact]
    public async Task 長く送れなくても24時間までは再試行し過ぎたら打ち切る()
    {
        Recipient();
        Add();
        _sender.Fail = true;
        await Run(Now);
        for (var m = 30; m < 24 * 60; m += 30) await Run(Now.AddMinutes(m));
        Assert.Null(Assert.Single(Logs()).SentAt);

        // 最後の失敗（23:30）から 30 分後。照合から 24 時間ちょうどまでは送る
        _sender.Fail = false;
        Assert.Equal(1, (await Run(Now.AddHours(24))).Sent);

        // 別の接続：24 時間を過ぎたら送らない
        _sender.Sent.Clear();
        _sender.Fail = true;
        Add(firstSeen: Now.AddHours(23).AddMinutes(58), lastSeen: Now.AddHours(23).AddMinutes(59));
        await Run(Now.AddHours(24));
        _sender.Fail = false;
        Assert.Equal(new NotificationRunResult(0, 0, 0), await Run(Now.AddHours(49)));
        Assert.Empty(_sender.Sent);
    }

    [Fact]
    public async Task 送信に失敗したらその周期は同じ通知先の残りを送らない()
    {
        Recipient();
        Add();
        Add();
        Add();
        _sender.Fail = true;

        var r = await Run();

        Assert.Equal(new NotificationRunResult(3, 0, 1), r);
        Assert.Equal(1, _sender.Calls);
        Assert.Equal([1, 0, 0], Logs().Select(l => l.Attempts));
    }

    [Fact]
    public async Task プロセス情報の取得失敗は確定とみなさず10分待つ()
    {
        Recipient();
        Add(firstSeen: Now.AddMinutes(-2), procState: ProcInfoStates.Failed);

        Assert.Equal(0, (await Run()).Matched);
        Assert.Equal(1, (await Run(Now.AddMinutes(9))).Matched);
    }

    [Fact]
    public async Task DBLink利用元のプロセス情報が確定するまで待つ()
    {
        // 確定前（w3wp.exe のまま）なら「プール不明」の行に当たってしまう
        Recipient(keys: ["byapp:rest\nW3WP.EXE", "byapp:W3WP.EXE\nJUCHUWEB"]);
        var id = Add(machine: "DB01", program: "ORACLE.EXE", app: "ORACLE.EXE", kind: ProcessKinds.DbLinkSuspect,
            procState: ProcInfoStates.NotApplicable, originMachine: "AP01", originApp: "w3wp.exe", source: "基幹DB");
        long usageId;
        using (var db = _factory.CreateDbContext())
        {
            var link = new LinkSource { TargetId = _targetId, Name = "基幹DB", ConnectionString = "x" };
            db.LinkSources.Add(link);
            db.SaveChanges();
            var u = new DbLinkUsage
            {
                LinkSourceId = link.Id, TargetId = _targetId, DbLinkName = "L", Sid = 1, Serial = 1, LogonTime = Now.AddMinutes(-2),
                FirstSeenAt = Now.AddMinutes(-2), LastSeenAt = Now, MatchedSessionId = id, Program = "w3wp.exe", AppName = "w3wp.exe",
                ProcInfoState = ProcInfoStates.Pending,
            };
            db.DbLinkUsages.Add(u);
            db.SaveChanges();
            usageId = u.Id;
        }

        Assert.Equal(0, (await Run()).Matched);
        using (var db = _factory.CreateDbContext())
        {
            db.DbLinkUsages.Single(u => u.Id == usageId).ProcInfoState = ProcInfoStates.Resolved;
            db.Sessions.Single(s => s.Id == id).LinkOriginApp = "IIS: JuchuWeb";
            db.SaveChanges();
        }

        Assert.Equal(1, (await Run()).Matched);
        using var check = _factory.CreateDbContext();
        var ruleId = Assert.Single(Logs()).RuleId;
        Assert.Equal("byapp:W3WP.EXE\nJUCHUWEB", check.NotifyRules.Single(r => r.Id == ruleId).NodeKey);
    }

    [Fact]
    public async Task 一日以内まで接続していた長いセッションも対象()
    {
        Recipient(ruleAt: Now.AddDays(-3));
        Add(firstSeen: Now.AddDays(-2), lastSeen: Now.AddHours(-1), connected: false);

        Assert.Equal(1, (await Run()).Matched);
    }

    [Fact]
    public async Task SMTPが失敗している間も照合は記録し復旧後に送る()
    {
        Recipient();
        Add();
        _sender.Fail = true;
        Assert.Equal(new NotificationRunResult(1, 0, 1), await Run());

        _sender.Fail = false;
        Assert.Equal(new NotificationRunResult(0, 1, 0), await Run(Now.AddMinutes(1)));
        Assert.NotNull(Assert.Single(Logs()).SentAt);
    }

    [Fact]
    public async Task 一周期20通を超える分は1通にまとめる()
    {
        Recipient();
        for (var i = 0; i < 25; i++) Add();

        var r = await Run();

        Assert.Equal(new NotificationRunResult(25, 25, 0), r);
        Assert.Equal(21, _sender.Sent.Count);
        Assert.StartsWith("[Oracle接続通知] 5 件の接続", _sender.Sent[^1].Content.Subject);
        Assert.All(Logs(), l => Assert.NotNull(l.SentAt));
    }

    [Fact]
    public async Task 一時間ごとは時が変わったら1通にまとめる()
    {
        var rid = Recipient(mode: NotifyModes.Hourly, lastDigestAt: new DateTime(2026, 12, 7, 10, 5, 0));
        Add();
        Add();

        Assert.Equal(new NotificationRunResult(2, 0, 0), await Run());
        Assert.Equal(new NotificationRunResult(0, 0, 0), await Run(Now.AddMinutes(1)));
        var r = await Run(new DateTime(2026, 12, 7, 11, 0, 30));

        Assert.Equal(2, r.Sent);
        var mail = Assert.Single(_sender.Sent);
        Assert.StartsWith("[Oracle接続通知] 2 件の接続", mail.Content.Subject);
        using var db = _factory.CreateDbContext();
        Assert.Equal(new DateTime(2026, 12, 7, 11, 0, 30), db.NotifyRecipients.Single(x => x.Id == rid).LastDigestAt);
    }

    [Fact]
    public async Task 無効の通知先は何もしない()
    {
        Recipient(enabled: false);
        Add();

        Assert.Equal(new NotificationRunResult(0, 0, 0, NotificationService.IdleReasons.NoRecipients), await Run());
        Assert.Empty(Logs());
    }

    [Fact]
    public async Task 送信設定が無ければ理由を返す()
    {
        Recipient();
        using (var db = _factory.CreateDbContext())
        {
            db.MailSettings.RemoveRange(db.MailSettings);
            db.SaveChanges();
        }

        Assert.Equal(NotificationService.IdleReasons.NoSettings, (await Run()).Idle);
    }

    [Fact]
    public async Task メール送信が無効なら何もしない()
    {
        Recipient();
        Add();
        using (var db = _factory.CreateDbContext())
        {
            db.MailSettings.Single().Enabled = false;
            db.SaveChanges();
        }

        Assert.Equal(new NotificationRunResult(0, 0, 0, NotificationService.IdleReasons.Disabled), await Run());
        Assert.Empty(Logs());
    }

    [Fact]
    public async Task 一日より前に現れて切断済みのセッションは対象外()
    {
        Recipient(ruleAt: Now.AddDays(-5));
        Add(firstSeen: Now.AddDays(-2), lastSeen: Now.AddDays(-2).AddMinutes(5), connected: false);

        Assert.Equal(0, (await Run()).Matched);
    }

    [Theory]
    [InlineData("a@x, b@x;a@x\n", new[] { "a@x", "b@x" })]
    [InlineData(" ", new string[0])]
    [InlineData(null, new string[0])]
    public void メールアドレスを分ける(string? emails, string[] expected)
    {
        Assert.Equal(expected, NotificationService.ParseEmails(emails));
    }

    private sealed class TestDbFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }

    private sealed class FakeMailSender : IMailSender
    {
        public List<(IReadOnlyList<string> To, MailContent Content)> Sent { get; } = [];
        public bool Fail { get; set; }
        public int Calls { get; private set; }

        public Task SendAsync(MailSettings settings, IReadOnlyList<string> to, MailContent content, CancellationToken ct)
        {
            Calls++;
            if (Fail) throw new InvalidOperationException("SMTP エラー");
            Sent.Add((to, content));
            return Task.CompletedTask;
        }
    }
}
