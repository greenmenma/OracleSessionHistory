using OracleSessionHistory.Core.Notifications;

namespace OracleSessionHistory.Tests;

public class NotificationMessageBuilderTests
{
    private static NotifyItem Item(long id = 5, string app = "販売管理.exe", string? displayName = null, DateTime? logon = null,
        string? sql = null, string? osUser = @"CORP\yamada", string? osUserName = "山田 太郎") =>
        new(id, "PC-SALES01 → 販売管理.exe", "公開DB", logon ?? new DateTime(2026, 12, 7, 10, 15, 3), "PC-SALES01", app, null,
            displayName, osUser, osUserName, "HANBAI", null, null, null, sql);

    [Fact]
    public void 件名に日本語名と監視対象()
    {
        var m = NotificationMessageBuilder.Single(Item(displayName: "販売管理システム"), null);
        Assert.Equal("[Oracle接続通知] 販売管理システム が 公開DB に接続しました", m.Subject);
    }

    [Fact]
    public void 日本語名が無ければアプリ名()
    {
        Assert.Equal("[Oracle接続通知] 販売管理.exe が 公開DB に接続しました", NotificationMessageBuilder.Single(Item(), null).Subject);
    }

    [Fact]
    public void 本文に接続の内容()
    {
        var body = NotificationMessageBuilder.Single(Item(), null).Body;
        Assert.Contains("紐付けた行: PC-SALES01 → 販売管理.exe", body);
        Assert.Contains("監視対象: 公開DB", body);
        Assert.Contains("ログオン: 2026/12/07 10:15:03", body);
        Assert.Contains("実行端末: PC-SALES01", body);
        Assert.Contains("接続ユーザ: HANBAI", body);
    }

    [Fact]
    public void 本文に実行ユーザの表示名とアカウント()
    {
        Assert.Contains(@"実行ユーザ: 山田 太郎（CORP\yamada）", NotificationMessageBuilder.Single(Item(), null).Body);
        Assert.Contains(@"実行ユーザ: CORP\yamada", NotificationMessageBuilder.Single(Item(osUserName: null), null).Body);
    }

    [Fact]
    public void DBLink経由は接続元を書く()
    {
        var item = Item() with { LinkOriginMachine = "AP01", LinkOriginApp = "在庫照会.exe", LinkOriginRoute = "基幹DB → DB Link KOUKAI_LINK" };
        Assert.Contains("DB Link 経由: 基幹DB → DB Link KOUKAI_LINK", NotificationMessageBuilder.Single(item, null).Body);
    }

    [Fact]
    public void 最終SQLは500文字で切る()
    {
        var body = NotificationMessageBuilder.Single(Item(sql: new string('x', 600)), null).Body;
        Assert.Contains(new string('x', 500) + "…", body);
        Assert.DoesNotContain(new string('x', 501), body);
    }

    [Fact]
    public void URLはbaseUrlがあるときだけ()
    {
        Assert.Equal("http://srv/osh/#/sessions?sessionId=5", NotificationMessageBuilder.SessionUrl("http://srv/osh/", 5));
        Assert.Equal("http://srv/osh/#/sessions?sessionId=5", NotificationMessageBuilder.SessionUrl("http://srv/osh", 5));
        Assert.Null(NotificationMessageBuilder.SessionUrl(" ", 5));
        Assert.Contains("http://srv/osh/#/sessions?sessionId=5", NotificationMessageBuilder.Single(Item(), "http://srv/osh/").Body);
        Assert.DoesNotContain("http", NotificationMessageBuilder.Single(Item(), null).Body);
    }

    [Fact]
    public void まとめの件名に件数と期間()
    {
        var items = new[]
        {
            Item(1, logon: new DateTime(2026, 12, 7, 10, 5, 0)),
            Item(2, app: "受注.exe", logon: new DateTime(2026, 12, 7, 10, 50, 0)),
        };
        var m = NotificationMessageBuilder.Digest(items, "http://srv/");
        Assert.Equal("[Oracle接続通知] 2 件の接続（12/07 10:05〜12/07 10:50）", m.Subject);
        Assert.Contains("受注.exe", m.Body);
        Assert.Contains("http://srv/#/sessions?sessionId=1", m.Body);
        Assert.Contains("http://srv/#/sessions?sessionId=2", m.Body);
    }

    [Fact]
    public void まとめの本文は100件までにする()
    {
        var items = Enumerable.Range(1, 150).Select(i => Item(i, logon: new DateTime(2026, 12, 7, 10, 0, 0).AddSeconds(i))).ToList();
        var m = NotificationMessageBuilder.Digest(items, null);
        Assert.StartsWith("[Oracle接続通知] 150 件の接続", m.Subject);
        Assert.Equal(100, m.Body.Split("ログオン:").Length - 1);
        Assert.Contains("ほか 50 件", m.Body);
    }
}
