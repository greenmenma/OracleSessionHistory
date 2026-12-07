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
public sealed record NotificationRunResult(int Matched, int Sent, int Failed);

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
        if (settings is not { Enabled: true }) return new(0, 0, 0);

        var recipients = await db.NotifyRecipients.AsNoTracking().Include(r => r.Rules)
            .Where(r => r.Enabled && r.Rules.Any()).ToListAsync(ct);
        if (recipients.Count == 0) return new(0, 0, 0);

        var matched = await MatchAsync(db, recipients, now, settle, ct);
        var (sent, failed) = await SendAsync(db, settings, recipients, now, ct);
        return new(matched, sent, failed);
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
        // アプリ名（WMI）・DB Link の接続元が確定したもの。確定しないまま settle を過ぎたものはその時点の値で照合する
        var candidates = db.Sessions.AsNoTracking().WhereVisible()
            .Where(s => s.FirstSeenAt >= from || s.IsConnected)
            .Where(s => s.LastSeenAt >= oldestRule)
            .Where(s => (s.ProcInfoState != ProcInfoStates.Pending && (s.ProcessKind != ProcessKinds.DbLinkSuspect || s.LinkOriginApp != null))
                        || s.FirstSeenAt <= settledBefore);
        var sessions = await candidates.ToListAsync(ct);
        if (sessions.Count == 0) return 0;
        var done = (await db.NotifyLogs.AsNoTracking().Where(l => candidates.Any(s => s.Id == l.SessionId))
                .Select(l => new { l.RecipientId, l.SessionId }).ToListAsync(ct))
            .Select(l => (l.RecipientId, l.SessionId)).ToHashSet();

        var added = 0;
        foreach (var s in sessions)
        {
            var subject = AccessSubject.From(s);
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

            var logs = await db.NotifyLogs.Where(l => l.RecipientId == r.Id && l.SentAt == null && l.Attempts < NotifyLimits.MaxAttempts)
                .OrderBy(l => l.MatchedAt).ThenBy(l => l.Id).ToListAsync(ct);
            if (logs.Count == 0) continue;
            var to = ParseEmails(r.Emails);
            if (to.Count == 0)
            {
                logger.LogWarning("通知先「{Name}」にメールアドレスが無いため、通知を送れません", r.Name);
                continue;
            }

            var items = await BuildItemsAsync(db, r, logs, ct);
            // セッションが削除済みの記録は送らない
            foreach (var orphan in logs.Where(l => !items.ContainsKey(l.Id)))
            {
                orphan.Attempts = NotifyLimits.MaxAttempts;
                orphan.Error = "セッションが削除されています";
            }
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
                }
            }
            if (r.Mode == NotifyModes.Hourly && anySent)
                await db.NotifyRecipients.Where(x => x.Id == r.Id)
                    .ExecuteUpdateAsync(x => x.SetProperty(y => y.LastDigestAt, now), ct);
            await db.SaveChangesAsync(ct);
        }
        return (sent, failed);
    }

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
