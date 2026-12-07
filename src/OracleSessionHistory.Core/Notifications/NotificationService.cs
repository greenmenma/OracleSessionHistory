using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OracleSessionHistory.Core.Data;
using OracleSessionHistory.Core.DbLinks;
using OracleSessionHistory.Core.Entities;
using OracleSessionHistory.Core.Processes;

namespace OracleSessionHistory.Core.Notifications;

/// <summary>1 周期の結果</summary>
/// <param name="Matched">新しく紐付けに当たった接続（通知先ごと）</param>
/// <param name="Sent">送信できた接続</param>
/// <param name="Failed">送信に失敗した接続</param>
/// <param name="Idle">照合しなかった理由（通知が止まっている場合。ログに出して設定の誤りに気づけるようにする）</param>
public sealed record NotificationRunResult(int Matched, int Sent, int Failed, string? Idle = null);

/// <summary>
/// 通知先に紐付けた接続アプリ表の行に当たる接続を探し、メールを送る（Batch の NotificationCollector が定期的に呼ぶ）。
/// セッションの収集とは独立させ、失敗しても収集に影響しない。1 接続は通知先ごとに 1 回だけ通知する（NotifyLogs）。
/// </summary>
public sealed class NotificationService(IDbContextFactory<AppDbContext> dbFactory, IMailSender sender, ILogger<NotificationService> logger)
{
    /// <summary>照合するセッションの範囲（この期間に現れたもの。接続中は期間によらず対象）</summary>
    internal static readonly TimeSpan Window = TimeSpan.FromDays(1);

    public async Task<NotificationRunResult> RunOnceAsync(DateTime now, TimeSpan settle, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var settings = await db.MailSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        if (settings is null) return new(0, 0, 0, IdleReasons.NoSettings);
        if (!settings.Enabled) return new(0, 0, 0, IdleReasons.Disabled);

        var recipients = await db.NotifyRecipients.AsNoTracking().Include(r => r.Rules)
            .Where(r => r.Enabled && r.Rules.Any()).ToListAsync(ct);
        if (recipients.Count == 0) return new(0, 0, 0, IdleReasons.NoRecipients);

        var matched = await MatchAsync(db, recipients, now, settle, ct);
        var (sent, failed) = await SendAsync(db, settings, recipients, now, ct);
        return new(matched, sent, failed);
    }

    /// <summary>通知が止まっている理由（ログに出す文言）</summary>
    public static class IdleReasons
    {
        public const string NoSettings = "メールの送信設定が保存されていないため、通知しません";
        public const string Disabled = "メールの送信設定で「通知メールを送る」がオフのため、通知しません";
        public const string NoRecipients = "有効で、接続アプリ表の行を紐付けた通知先が無いため、通知しません";
    }

    /// <summary>メールアドレス（カンマ・セミコロン・改行区切り）を分ける</summary>
    public static IReadOnlyList<string> ParseEmails(string? emails) =>
        (emails ?? "").Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>確定したセッションを紐付けと照合し、当たったものを記録する</summary>
    private static async Task<int> MatchAsync(AppDbContext db, List<NotifyRecipient> recipients, DateTime now, TimeSpan settle, CancellationToken ct)
    {
        var from = now - Window;
        var settledBefore = now - settle;
        var oldestRule = recipients.SelectMany(r => r.Rules).Min(r => r.CreatedAt);
        var ids = recipients.Select(r => r.Id).ToList();
        // 直近に存在を確認したセッション（接続中は毎回の取得で LastSeenAt が新しくなる。LastSeenAt はインデックスあり）のうち、
        // アプリ名（WMI）・DB Link の接続元（とその利用元のプロセス情報）が確定したもの。
        // 取得失敗（Failed）は再試行で変わり得るため確定とみなさない。確定しないまま settle を過ぎたものはその時点の値で照合する。
        // 有効な通知先すべてに記録済みのセッションは読まない
        var candidates = db.Sessions.AsNoTracking().WhereVisible()
            .Where(s => s.LastSeenAt >= from && s.LastSeenAt >= oldestRule)
            .Where(s => (s.ProcInfoState != ProcInfoStates.Pending && s.ProcInfoState != ProcInfoStates.Failed
                         && (s.ProcessKind != ProcessKinds.DbLinkSuspect
                             || (s.LinkOriginApp != null
                                 && !db.DbLinkUsages.Any(u => u.MatchedSessionId == s.Id
                                     && (u.ProcInfoState == ProcInfoStates.Pending || u.ProcInfoState == ProcInfoStates.Failed)))))
                        || s.FirstSeenAt <= settledBefore)
            .Where(s => db.NotifyLogs.Count(l => l.SessionId == s.Id && ids.Contains(l.RecipientId)) < ids.Count);
        var sessions = await candidates
            .Select(s => new { s.Id, s.LastSeenAt, s.Machine, s.Program, s.AppName, s.LinkOriginSource, s.LinkOriginMachine, s.LinkOriginApp })
            .ToListAsync(ct);
        if (sessions.Count == 0) return 0;
        var done = (await db.NotifyLogs.AsNoTracking().Where(l => candidates.Any(s => s.Id == l.SessionId))
                .Select(l => new { l.RecipientId, l.SessionId }).ToListAsync(ct))
            .Select(l => (l.RecipientId, l.SessionId)).ToHashSet();

        var added = 0;
        foreach (var s in sessions)
        {
            var subject = s.LinkOriginApp is not null
                ? new AccessSubject(s.Machine, s.Program, s.AppName, s.LinkOriginSource, s.LinkOriginMachine, s.LinkOriginApp)
                : new AccessSubject(s.Machine, s.Program, s.AppName, null, null, null);
            foreach (var r in recipients)
            {
                if (done.Contains((r.Id, s.Id))) continue;
                // 紐付けより前に切断したセッションは対象外（登録時点で接続中だったものは対象）
                var rule = r.Rules.FirstOrDefault(x => s.LastSeenAt >= x.CreatedAt && AccessRuleMatcher.Matches(x.NodeKey, subject));
                if (rule is null) continue;
                db.NotifyLogs.Add(new NotifyLog { RecipientId = r.Id, RuleId = rule.Id, SessionId = s.Id, MatchedAt = now });
                added++;
            }
        }
        if (added > 0) await db.SaveChangesAsync(ct);
        return added;
    }

    /// <summary>未送信の記録を通知先ごとに送る</summary>
    private async Task<(int Sent, int Failed)> SendAsync(AppDbContext db, MailSettings settings, List<NotifyRecipient> recipients,
        DateTime now, CancellationToken ct)
    {
        var sent = 0;
        var failed = 0;
        foreach (var r in recipients)
        {
            var hourStart = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, now.Kind);
            if (r.Mode == NotifyModes.Hourly && r.LastDigestAt is { } last && last >= hourStart) continue;

            // 送れないまま GiveUpHours を過ぎたものはあきらめる。失敗したものは間隔を伸ばして送り直す
            var giveUpBefore = now.AddHours(-NotifyLimits.GiveUpHours);
            var logs = (await db.NotifyLogs.Where(l => l.RecipientId == r.Id && l.SentAt == null && l.MatchedAt >= giveUpBefore)
                    .OrderBy(l => l.MatchedAt).ThenBy(l => l.Id).ToListAsync(ct))
                .Where(l => l.LastAttemptAt is not { } last || now >= last + RetryDelay(l.Attempts)).ToList();
            if (logs.Count == 0) continue;
            var to = ParseEmails(r.Emails);
            if (to.Count == 0)
            {
                logger.LogWarning("通知先「{Name}」にメールアドレスが無いため、通知を送れません", r.Name);
                continue;
            }

            var items = await BuildItemsAsync(db, r, logs, ct);
            // セッションが削除済みの記録は送れないため消す
            db.NotifyLogs.RemoveRange(logs.Where(l => !items.ContainsKey(l.Id)));
            var sendable = logs.Where(l => items.ContainsKey(l.Id)).ToList();

            var batches = new List<(List<NotifyLog> Logs, MailContent Content)>();
            if (r.Mode == NotifyModes.Hourly)
            {
                if (sendable.Count > 0) batches.Add((sendable, NotificationMessageBuilder.Digest(sendable.Select(l => items[l.Id]).ToList(), settings.BaseUrl)));
            }
            else
            {
                foreach (var l in sendable.Take(NotifyLimits.MaxEachPerRun))
                    batches.Add(([l], NotificationMessageBuilder.Single(items[l.Id], settings.BaseUrl)));
                var rest = sendable.Skip(NotifyLimits.MaxEachPerRun).ToList();
                if (rest.Count > 0) batches.Add((rest, NotificationMessageBuilder.Digest(rest.Select(l => items[l.Id]).ToList(), settings.BaseUrl)));
            }

            var anySent = false;
            foreach (var (batch, content) in batches)
            {
                try
                {
                    await sender.SendAsync(settings, to, content, ct);
                    foreach (var l in batch)
                    {
                        l.SentAt = now;
                        l.LastAttemptAt = now;
                        l.Attempts++;
                        l.Error = null;
                    }
                    sent += batch.Count;
                    anySent = true;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "通知メールを送れませんでした（通知先「{Name}」、{Count} 件）", r.Name, batch.Count);
                    var error = ex.Message.Length > NotifyLimits.ErrorLength ? ex.Message[..NotifyLimits.ErrorLength] : ex.Message;
                    foreach (var l in batch)
                    {
                        l.Attempts++;
                        l.LastAttemptAt = now;
                        l.Error = error;
                    }
                    failed += batch.Count;
                    // 同じ通知先の残りは次の機会に送る（応答の無いサーバーで 1 通ずつ待たないように）
                    break;
                }
            }
            if (r.Mode == NotifyModes.Hourly && anySent)
                await db.NotifyRecipients.Where(x => x.Id == r.Id)
                    .ExecuteUpdateAsync(x => x.SetProperty(y => y.LastDigestAt, now), ct);
            await db.SaveChangesAsync(ct);
        }
        return (sent, failed);
    }

    /// <summary>送信に失敗した通知を次に送るまでの間隔（失敗回数に応じて 1・2・4・8・16・30 分）</summary>
    internal static TimeSpan RetryDelay(int attempts) =>
        TimeSpan.FromMinutes(Math.Min(NotifyLimits.MaxRetryMinutes, 1 << Math.Clamp(attempts - 1, 0, 5)));

    /// <summary>記録ごとのメールの内容（キーは NotifyLog.Id）</summary>
    private static async Task<Dictionary<long, NotifyItem>> BuildItemsAsync(AppDbContext db, NotifyRecipient r, List<NotifyLog> logs,
        CancellationToken ct)
    {
        var ids = logs.Select(l => l.SessionId).Distinct().ToList();
        var sessions = new Dictionary<long, TrackedSession>();
        // SQL Server のパラメータ数の上限を超えないよう分けて読む
        foreach (var chunk in ids.Chunk(500))
            foreach (var s in await db.Sessions.AsNoTracking().Where(s => chunk.Contains(s.Id)).ToListAsync(ct))
                sessions[s.Id] = s;
        var targets = await db.Targets.AsNoTracking().ToDictionaryAsync(t => t.Id, t => t.Name, ct);
        var names = await db.AppNodeNotes.AsNoTracking().Where(n => n.NodeKey.StartsWith(ConnectionTreeKinds.AppNamePrefix) && n.DisplayName != null)
            .ToDictionaryAsync(n => n.NodeKey, n => n.DisplayName!, ct);
        var users = (await db.DirectoryUsers.AsNoTracking().Where(d => d.Found && d.DisplayName != null).ToListAsync(ct))
            .GroupBy(d => d.Account, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().DisplayName!, StringComparer.OrdinalIgnoreCase);
        var labels = r.Rules.ToDictionary(x => x.Id, x => x.Label);

        var result = new Dictionary<long, NotifyItem>();
        foreach (var l in logs)
        {
            if (!sessions.TryGetValue(l.SessionId, out var s)) continue;
            var linked = s.LinkOriginApp is not null;
            var (exe, sub) = linked ? AppIdentifier.SplitForTree(null, s.LinkOriginApp!) : AppIdentifier.SplitForTree(s.Program, s.AppName);
            var unit = AppIdentifier.AppUnitName(exe, sub);
            var displayName = unit is null ? null : names.GetValueOrDefault(ConnectionTreeKinds.AppKeyOf(unit));
            var user = linked ? s.LinkOriginUser : s.ProcOwner ?? s.OsUser;
            var route = linked && LinkRoute.Decode(s.LinkOriginRoute) is { Count: > 0 } hops ? LinkRoute.Describe(hops) : null;
            result[l.Id] = new NotifyItem(
                s.Id, l.RuleId is { } rid && labels.TryGetValue(rid, out var label) ? label : "(紐付けを外した行)",
                targets.GetValueOrDefault(s.TargetId) ?? $"#{s.TargetId}", s.LogonTime,
                linked ? s.LinkOriginMachine : s.Machine, linked ? s.LinkOriginApp! : s.AppName, linked ? null : s.AppDetail,
                displayName, user, user is null ? null : users.GetValueOrDefault(user.Trim()), s.Username,
                linked ? s.LinkOriginMachine : null, linked ? s.LinkOriginApp : null, route,
                linked ? s.LinkOriginSql ?? s.LastSqlText : s.LastSqlText);
        }
        return result;
    }
}
