using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OracleSessionHistory.Core.Data;
using OracleSessionHistory.Core.Entities;
using OracleSessionHistory.Server.Api;
using OracleSessionHistory.Server.Support;

namespace OracleSessionHistory.Tests;

/// <summary>通知の設定・通知先・紐付けの API（SQLite インメモリ）</summary>
public sealed class NotificationEndpointTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 7, 10, 0, 0);
    private readonly SqliteConnection _conn = new("Data Source=:memory:");
    private readonly AppDbContext _db;

    public NotificationEndpointTests()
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

    private static MailSettingsInput Mail(string? password = null, bool enabled = true, string method = MailDeliveryMethods.Smtp,
        string? host = "mail.example.local", int port = 25, string? from = "osh@example.local", string? baseUrl = null) =>
        new(enabled, method, host, port, false, "smtpuser", password, from, baseUrl);

    private int AddRecipient(string name = "移行チーム")
    {
        var r = new NotifyRecipient { Name = name, Emails = "a@example.local", Mode = NotifyModes.Each, Enabled = true, CreatedAt = Now, UpdatedAt = Now };
        _db.NotifyRecipients.Add(r);
        _db.SaveChanges();
        return r.Id;
    }

    [Fact]
    public void メール設定はパスワードを返さない()
    {
        var dto = MailSettingsDto.Of(new MailSettings { Enabled = true, SmtpHost = "mail", UserName = "u", Password = "secret", From = "a@x" });
        Assert.True(dto.HasPassword);
        Assert.DoesNotContain(typeof(MailSettingsDto).GetProperties(), p => p.Name == "Password");
        Assert.False(MailSettingsDto.Of(null).HasPassword);
    }

    [Fact]
    public void パスワードの変更なしとクリア()
    {
        var s = new MailSettings { Password = "secret", SmtpHost = "mail.example.local", SmtpPort = 25, UserName = "smtpuser" };
        NotificationEndpoints.ApplyMail(Mail(password: null), s);
        Assert.Equal("secret", s.Password);
        NotificationEndpoints.ApplyMail(Mail(password: ConnectionStringMasker.Mask), s);
        Assert.Equal("secret", s.Password);
        NotificationEndpoints.ApplyMail(Mail(password: "new"), s);
        Assert.Equal("new", s.Password);
        NotificationEndpoints.ApplyMail(Mail(password: ""), s);
        Assert.Null(s.Password);
    }

    [Fact]
    public void メール設定を検証する()
    {
        Assert.Null(NotificationEndpoints.ValidateMail(Mail()));
        Assert.Null(NotificationEndpoints.ValidateMail(Mail(enabled: false, host: null, from: null)));
        Assert.Contains("smtpHost", NotificationEndpoints.ValidateMail(Mail(host: " "))!.Keys);
        Assert.Null(NotificationEndpoints.ValidateMail(Mail(method: MailDeliveryMethods.Pickup, host: null)));
        Assert.Contains("from", NotificationEndpoints.ValidateMail(Mail(from: null))!.Keys);
        Assert.Contains("from", NotificationEndpoints.ValidateMail(Mail(from: "abc"))!.Keys);
        Assert.Contains("smtpPort", NotificationEndpoints.ValidateMail(Mail(port: 0))!.Keys);
        Assert.Contains("deliveryMethod", NotificationEndpoints.ValidateMail(Mail(method: "Fax"))!.Keys);
        Assert.Contains("baseUrl", NotificationEndpoints.ValidateMail(Mail(baseUrl: "srv/osh"))!.Keys);
        Assert.Null(NotificationEndpoints.ValidateMail(Mail(baseUrl: "http://srv/osh/")));
    }

    [Fact]
    public void 通知先のメールアドレスを検証する()
    {
        static NotifyRecipientInput R(string emails, string name = "移行チーム", string mode = NotifyModes.Each) => new(name, emails, mode, true);
        Assert.Null(NotificationEndpoints.ValidateRecipient(R("a@x, b@x")));
        Assert.Contains("emails", NotificationEndpoints.ValidateRecipient(R(" "))!.Keys);
        Assert.Contains("emails", NotificationEndpoints.ValidateRecipient(R("a@x, yamada"))!.Keys);
        Assert.Contains("emails", NotificationEndpoints.ValidateRecipient(R(string.Join(",", Enumerable.Range(0, 11).Select(i => $"u{i}@x"))))!.Keys);
        Assert.Contains("emails", NotificationEndpoints.ValidateRecipient(R(new string('a', 260) + "@x"))!.Keys);
        Assert.Contains("name", NotificationEndpoints.ValidateRecipient(R("a@x", name: " "))!.Keys);
        Assert.Contains("mode", NotificationEndpoints.ValidateRecipient(R("a@x", mode: "Daily"))!.Keys);
    }

    [Fact]
    public async Task 行の紐付けを置き換える()
    {
        var a = AddRecipient("A");
        var b = AddRecipient("B");
        const string key = "machine:WEB01\nexe:w3wp.exe\napp:Juchu";

        Assert.Null(await NotificationEndpoints.ReplaceRulesAsync(_db, new NotifyRulesInput(key, "WEB01 → w3wp.exe → Juchu", [a]), Now, default));
        Assert.Null(await NotificationEndpoints.ReplaceRulesAsync(_db, new NotifyRulesInput(key, "WEB01 → w3wp.exe → Juchu", [a, b]), Now.AddHours(1), default));

        var rules = await _db.NotifyRules.AsNoTracking().OrderBy(r => r.RecipientId).ToListAsync();
        Assert.Equal([(a, Now), (b, Now.AddHours(1))], rules.Select(r => (r.RecipientId, r.CreatedAt)));
        Assert.Equal([a, b], await NotificationEndpoints.RecipientIdsOfAsync(_db, key, default));

        Assert.Null(await NotificationEndpoints.ReplaceRulesAsync(_db, new NotifyRulesInput(key, "x", [b]), Now.AddHours(2), default));
        Assert.Equal([b], await NotificationEndpoints.RecipientIdsOfAsync(_db, key, default));
    }

    [Fact]
    public async Task 不正な行のキーと存在しない通知先はエラー()
    {
        var a = AddRecipient();
        Assert.Contains("nodeKey", (await NotificationEndpoints.ReplaceRulesAsync(_db, new NotifyRulesInput("appname:X", "x", [a]), Now, default))!.Keys);
        Assert.Contains("recipientIds", (await NotificationEndpoints.ReplaceRulesAsync(_db, new NotifyRulesInput("machine:A", "x", [a, 999]), Now, default))!.Keys);
        Assert.False(await _db.NotifyRules.AnyAsync());
    }

    [Fact]
    public async Task 接続アプリ表の行に通知先名が付く()
    {
        var a = AddRecipient("A");
        var b = AddRecipient("B");
        await NotificationEndpoints.ReplaceRulesAsync(_db, new NotifyRulesInput("machine:WEB01\nexe:w3wp.exe", "x", [a, b]), Now, default);
        static ConnectionCountNode Node(string key, params ConnectionCountNode[] children) =>
            new("machine", key, null, [], 0, null, 0, 0, 0, 0, 0, 0, 0, 0, 0, [], null, children, Key: key);
        var nodes = new[] { Node("machine:WEB01", Node("machine:WEB01\nexe:w3wp.exe")) };

        var applied = NotificationEndpoints.ApplyNotify(nodes, await NotificationEndpoints.RecipientNamesByKeyAsync(_db, default));

        Assert.Null(applied[0].NotifyRecipients);
        Assert.Equal(["A", "B"], applied[0].Children[0].NotifyRecipients);
    }
    [Fact]
    public async Task 送信履歴は新しい順でセッションと紐付けの名前を付ける()
    {
        var a = AddRecipient("A");
        var t = new MonitorTarget { Name = "T", ConnectionString = "x" };
        _db.Targets.Add(t);
        _db.SaveChanges();
        var s = new TrackedSession { TargetId = t.Id, Sid = 1, Serial = 1, LogonTime = Now, FirstSeenAt = Now, LastSeenAt = Now, Machine = "PC01", AppName = "a.exe" };
        _db.Sessions.Add(s);
        _db.NotifyRules.Add(new NotifyRule { RecipientId = a, NodeKey = "machine:PC01", Label = "PC01", CreatedAt = Now });
        _db.SaveChanges();
        var ruleId = _db.NotifyRules.Single().Id;
        _db.NotifyLogs.AddRange(
            new NotifyLog { RecipientId = a, RuleId = ruleId, SessionId = s.Id, MatchedAt = Now, SentAt = Now },
            new NotifyLog { RecipientId = a, RuleId = 999, SessionId = 999, MatchedAt = Now.AddMinutes(1), Attempts = 2, Error = "x" });
        _db.SaveChanges();

        var logs = await NotificationEndpoints.QueryLogsAsync(_db, Now, default);

        Assert.Equal([(999L, (string?)null, (string?)null), (s.Id, "PC01", "a.exe")], logs.Select(l => (l.SessionId, l.RuleLabel, l.AppName)));
        Assert.Equal("A", logs[0].RecipientName);
        Assert.Equal("PC01", logs[1].Machine);
    }

    [Fact]
    public void SMTPサーバーかアカウントを変えたら保存済みのパスワードは使わない()
    {
        var stored = new MailSettings { Password = "secret", SmtpHost = "mail.example.local", SmtpPort = 25, UserName = "smtpuser" };
        Assert.Equal("secret", NotificationEndpoints.MailPassword(Mail(password: ConnectionStringMasker.Mask), stored));
        Assert.Null(NotificationEndpoints.MailPassword(Mail(password: ConnectionStringMasker.Mask, host: "evil.example.com"), stored));
        Assert.Null(NotificationEndpoints.MailPassword(Mail(password: null, port: 587), stored));
        Assert.Null(NotificationEndpoints.MailPassword(Mail(password: ConnectionStringMasker.Mask) with { UserName = "other" }, stored));
        Assert.Equal("new", NotificationEndpoints.MailPassword(Mail(password: "new", host: "evil.example.com"), stored));

        var s = new MailSettings { Password = "secret", SmtpHost = "mail.example.local", SmtpPort = 25, UserName = "smtpuser" };
        NotificationEndpoints.ApplyMail(Mail(password: ConnectionStringMasker.Mask, host: "other.example.local"), s);
        Assert.Null(s.Password);
    }

    [Fact]
    public async Task 紐付けを外すとその行の未送信の通知は消え送信済みは残る()
    {
        var a = AddRecipient("A");
        await NotificationEndpoints.ReplaceRulesAsync(_db, new NotifyRulesInput("machine:WEB01", "WEB01", [a]), Now, default);
        var ruleId = _db.NotifyRules.Single().Id;
        _db.NotifyLogs.AddRange(
            new NotifyLog { RecipientId = a, RuleId = ruleId, SessionId = 1, MatchedAt = Now, SentAt = Now },
            new NotifyLog { RecipientId = a, RuleId = ruleId, SessionId = 2, MatchedAt = Now });
        _db.SaveChanges();

        await NotificationEndpoints.ReplaceRulesAsync(_db, new NotifyRulesInput("machine:WEB01", "WEB01", []), Now, default);

        Assert.Equal([1L], _db.NotifyLogs.AsNoTracking().Select(l => l.SessionId).ToList());
    }

    [Fact]
    public async Task 送信履歴は24時間送れなかったものを打ち切りとして返す()
    {
        var a = AddRecipient("A");
        _db.NotifyLogs.AddRange(
            new NotifyLog { RecipientId = a, SessionId = 1, MatchedAt = Now.AddHours(-25), Attempts = 9, Error = "x" },
            new NotifyLog { RecipientId = a, SessionId = 2, MatchedAt = Now.AddHours(-1), Attempts = 2, Error = "x" });
        _db.SaveChanges();

        var logs = await NotificationEndpoints.QueryLogsAsync(_db, Now, default);

        Assert.Equal([(2L, false), (1L, true)], logs.Select(l => (l.SessionId, l.GaveUp)));
    }
}
