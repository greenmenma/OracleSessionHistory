using System.Text;
using OracleSessionHistory.Core.Entities;

namespace OracleSessionHistory.Core.Notifications;

/// <summary>通知する 1 接続</summary>
/// <param name="RuleLabel">当たった紐付けの行（経路表示）</param>
/// <param name="Machine">実行端末（DB Link 経由は接続元の端末）</param>
/// <param name="AppName">アプリ（DB Link 経由は接続元のアプリ）</param>
/// <param name="AppDisplayName">アプリ単位の日本語名</param>
/// <param name="OsUser">実行ユーザのアカウント（DB Link 経由は接続元の実行ユーザ）</param>
/// <param name="OsUserDisplayName">実行ユーザの AD の表示名</param>
/// <param name="Username">接続ユーザ（Oracle）</param>
/// <param name="LinkOriginApp">DB Link 経由なら接続元のアプリ（null は直接接続）</param>
/// <param name="LinkOriginRoute">DB Link 経由の経路の表示（例：基幹DB → DB Link KOUKAI_LINK）</param>
public sealed record NotifyItem(
    long SessionId, string RuleLabel, string TargetName, DateTime LogonTime, string? Machine, string AppName, string? AppDetail,
    string? AppDisplayName, string? OsUser, string? OsUserDisplayName, string? Username, string? LinkOriginMachine,
    string? LinkOriginApp, string? LinkOriginRoute, string? LastSqlText);

/// <summary>メールの件名と本文（プレーンテキスト）</summary>
public sealed record MailContent(string Subject, string Body);

/// <summary>通知メールの文面（純粋関数）</summary>
public static class NotificationMessageBuilder
{
    private const string SubjectPrefix = "[Oracle接続通知]";

    /// <summary>本文に載せる最終 SQL の長さ</summary>
    public const int MaxSqlLength = 500;

    public static MailContent Single(NotifyItem item, string? baseUrl)
    {
        var subject = $"{SubjectPrefix} {item.AppDisplayName ?? item.AppName} が {item.TargetName} に接続しました";
        var sb = new StringBuilder();
        sb.AppendLine("通知先に紐付けたアプリから Oracle への接続がありました。").AppendLine();
        AppendItem(sb, item, baseUrl);
        return new(subject, sb.ToString());
    }

    public static MailContent Digest(IReadOnlyList<NotifyItem> items, string? baseUrl)
    {
        var from = items.Min(i => i.LogonTime);
        var to = items.Max(i => i.LogonTime);
        var subject = $"{SubjectPrefix} {items.Count} 件の接続（{from:MM/dd HH:mm}〜{to:MM/dd HH:mm}）";
        var sb = new StringBuilder();
        sb.AppendLine($"通知先に紐付けたアプリから Oracle への接続が {items.Count} 件ありました。");
        foreach (var item in items.OrderBy(i => i.LogonTime).Take(NotifyLimits.MaxDigestItems))
        {
            sb.AppendLine().AppendLine(new string('-', 40));
            AppendItem(sb, item, baseUrl);
        }
        if (items.Count > NotifyLimits.MaxDigestItems)
            sb.AppendLine().AppendLine($"ほか {items.Count - NotifyLimits.MaxDigestItems} 件（画面の 設定 → 接続の通知 の送信履歴で確認できます）");
        return new(subject, sb.ToString());
    }

    /// <summary>セッションの詳細を開く画面の URL（画面の URL が未設定なら null）</summary>
    public static string? SessionUrl(string? baseUrl, long sessionId) =>
        string.IsNullOrWhiteSpace(baseUrl) ? null : $"{baseUrl.Trim().TrimEnd('/')}/#/sessions?sessionId={sessionId}";

    private static void AppendItem(StringBuilder sb, NotifyItem item, string? baseUrl)
    {
        var app = item.AppDisplayName is null ? item.AppName : $"{item.AppDisplayName}（{item.AppName}）";
        if (!string.IsNullOrEmpty(item.AppDetail)) app += $" {item.AppDetail}";
        sb.AppendLine($"アプリ: {app}");
        sb.AppendLine($"紐付けた行: {item.RuleLabel}");
        sb.AppendLine($"監視対象: {item.TargetName}");
        sb.AppendLine($"ログオン: {item.LogonTime:yyyy/MM/dd HH:mm:ss}");
        sb.AppendLine($"実行端末: {item.Machine}");
        var user = item.OsUserDisplayName is null ? item.OsUser : $"{item.OsUserDisplayName}（{item.OsUser}）";
        sb.AppendLine($"実行ユーザ: {user}");
        sb.AppendLine($"接続ユーザ: {item.Username}");
        if (item.LinkOriginApp is not null)
            sb.AppendLine($"DB Link 経由: {item.LinkOriginRoute ?? $"{item.LinkOriginApp}（{item.LinkOriginMachine}）"}");
        if (!string.IsNullOrWhiteSpace(item.LastSqlText))
        {
            var sql = item.LastSqlText.Trim();
            sb.AppendLine($"最終SQL: {(sql.Length > MaxSqlLength ? sql[..MaxSqlLength] + "…" : sql)}");
        }
        if (SessionUrl(baseUrl, item.SessionId) is { } url) sb.AppendLine($"詳細: {url}");
    }
}
