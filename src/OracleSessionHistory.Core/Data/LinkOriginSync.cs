using Microsoft.EntityFrameworkCore;
using OracleSessionHistory.Core.DbLinks;
using OracleSessionHistory.Core.Entities;

namespace OracleSessionHistory.Core.Data;

/// <summary>
/// DB Link の可能性があるセッション（監視対象側）に、接続元 DB 上で特定した利用元の端末・アプリを反映する。
/// 接続アプリ表・ランキングで接続元のアプリ単位にまとめるため、利用元（DbLinkUsage）からセッションの列へ写す。
/// 利用元の記録（CollectionService）とアプリの確定（ProcessInfoService）のたびに呼ぶ。
/// </summary>
public static class LinkOriginSync
{
    private const int Chunk = 500;

    /// <summary>
    /// 指定したセッションの接続元を、最後に観測した利用元の値にする（利用元が無ければ null）。
    /// 経路（DB・関数・DB Link の段）も作り、接続元 DB が監視対象でもあれば、その監視対象のセッションの接続元までさかのぼる（<see cref="LinkRoute.Resolve"/>）。
    /// </summary>
    public static async Task<int> RefreshAsync(AppDbContext db, IReadOnlyCollection<long> sessionIds, CancellationToken ct)
    {
        var n = 0;
        foreach (var chunk in sessionIds.Distinct().Chunk(Chunk))
        {
            var usages = await db.DbLinkUsages.AsNoTracking()
                .Where(u => u.MatchedSessionId != null && chunk.Contains(u.MatchedSessionId.Value))
                .Select(u => new UsageRow(u.Id, u.MatchedSessionId!.Value, u.LastSeenAt, u.LinkSourceId, u.LinkSource!.Name, u.LinkSource.SourceTargetId,
                    u.LinkSource.SelectedLinks, u.DbLinkName, u.InstId, u.Sid, u.Serial, u.LogonTime, u.Machine, u.AppName, u.ProcOwner ?? u.OsUser,
                    u.PlsqlEntry, u.PlsqlCurrent, u.SqlText))
                .ToListAsync(ct);
            var bySession = usages.GroupBy(u => u.SessionId).ToDictionary(g => g.Key, g => g.ToList());

            // 接続元 DB が監視対象でもある利用元：その監視対象の同じセッション（キーが同じもの）
            var latest = bySession.Values.Select(Latest).ToList();
            var upstreamTargets = latest.Where(u => u.SourceTargetId is not null).Select(u => u.SourceTargetId!.Value).Distinct().ToList();
            var upstream = new Dictionary<(int, int, int, int, DateTime), UpstreamSessionFacts>();
            if (upstreamTargets.Count > 0)
            {
                var sids = latest.Where(u => u.SourceTargetId is not null).Select(u => u.Sid).Distinct().ToList();
                var rows = await db.Sessions.AsNoTracking()
                    .Where(s => upstreamTargets.Contains(s.TargetId) && sids.Contains(s.Sid))
                    .Select(s => new
                    {
                        s.TargetId, s.InstId, s.Sid, s.Serial, s.LogonTime,
                        Facts = new UpstreamSessionFacts(s.Machine, s.AppName, s.ProcOwner ?? s.OsUser, s.LastSqlText,
                            s.LinkOriginMachine, s.LinkOriginApp, s.LinkOriginUser, s.LinkOriginRoute, s.LinkOriginSql),
                    })
                    .ToListAsync(ct);
                foreach (var r in rows) upstream.TryAdd((r.TargetId, r.InstId, r.Sid, r.Serial, r.LogonTime), r.Facts);
            }

            var current = await db.Sessions.AsNoTracking().Where(s => chunk.Contains(s.Id))
                .Select(s => new { s.Id, Origin = new LinkOrigin(s.LinkOriginMachine, s.LinkOriginApp, s.LinkOriginUser, s.LinkOriginRoute, s.LinkOriginSql), s.LinkOriginSource })
                .ToListAsync(ct);
            foreach (var c in current)
            {
                LinkOrigin origin;
                string? sourceName;
                if (bySession.TryGetValue(c.Id, out var list))
                {
                    var u = Latest(list);
                    // 同じ接続元セッションの行（SQL 一致の行）から、DB Link の名前・関数・SQL を補う
                    var same = list.Where(x => x.LinkSourceId == u.LinkSourceId && x.InstId == u.InstId && x.Sid == u.Sid && x.Serial == u.Serial && x.LogonTime == u.LogonTime)
                        .OrderByDescending(x => x.LastSeenAt).ThenByDescending(x => x.Id).ToList();
                    // 関数は同じ行の組（呼び出した関数・実行中の関数）で使う（別の行から取ると実在しない呼び出しになる）
                    var plsql = same.FirstOrDefault(x => x.PlsqlEntry is not null || x.PlsqlCurrent is not null);
                    var facts = new LinkUsageFacts(u.Machine?.Trim(), u.AppName, u.User, u.SourceName,
                        plsql?.PlsqlEntry,
                        plsql?.PlsqlCurrent,
                        LinkRoute.LinkNameOf(same.Select(x => x.DbLinkName), u.SelectedLinks),
                        // SQL もなるべく関数と同じ行（同じ時点の観測）から取る
                        plsql?.SqlText ?? same.Select(x => x.SqlText).FirstOrDefault(x => x is not null));
                    UpstreamSessionFacts? up = null;
                    if (u.SourceTargetId is { } tid) upstream.TryGetValue((tid, u.InstId, u.Sid, u.Serial, u.LogonTime), out up);
                    origin = LinkRoute.Resolve(facts, up);
                    sourceName = u.SourceName;
                }
                else
                {
                    origin = new LinkOrigin(null, null, null, null, null);
                    sourceName = null;
                }
                if (origin == c.Origin && sourceName == c.LinkOriginSource) continue;
                n += await db.Sessions.Where(s => s.Id == c.Id).ExecuteUpdateAsync(x => x
                    .SetProperty(s => s.LinkOriginMachine, origin.Machine)
                    .SetProperty(s => s.LinkOriginApp, origin.App)
                    .SetProperty(s => s.LinkOriginUser, origin.User)
                    .SetProperty(s => s.LinkOriginRoute, origin.Route)
                    .SetProperty(s => s.LinkOriginSql, origin.Sql)
                    .SetProperty(s => s.LinkOriginSource, sourceName), ct);
            }
        }
        return n;

        static UsageRow Latest(List<UsageRow> rows) => rows.OrderByDescending(u => u.LastSeenAt).ThenByDescending(u => u.Id).First();
    }

    /// <summary>
    /// 利用元が紐付いているすべてのセッションの接続元を作り直す（Batch の起動時。経路の作り方を変えた後に、保存済みの経路を新しい規則にそろえる）。
    /// 変わったものだけ書き込み、その件数（のべ）を返す。
    /// 多段の DB Link は上流のセッションの接続元を引き継ぐため、上流が変わると下流も変わる。変わらなくなるまで繰り返す（段数の上限まで）
    /// </summary>
    public static async Task<int> RefreshAllAsync(AppDbContext db, CancellationToken ct)
    {
        var ids = await db.DbLinkUsages.AsNoTracking()
            .Where(u => u.MatchedSessionId != null)
            .Select(u => u.MatchedSessionId!.Value)
            .Distinct()
            .ToListAsync(ct);
        var total = 0;
        for (var pass = 0; pass < MaxRefreshPasses && ids.Count > 0; pass++)
        {
            var n = await RefreshAsync(db, ids, ct);
            total += n;
            if (n == 0) break;
        }
        return total;
    }

    /// <summary><see cref="RefreshAllAsync"/> を繰り返す上限（多段の DB Link の段数）</summary>
    private const int MaxRefreshPasses = 5;

    private sealed record UsageRow(long Id, long SessionId, DateTime LastSeenAt, int LinkSourceId, string SourceName, int? SourceTargetId,
        List<string> SelectedLinks, string DbLinkName, int InstId, int Sid, int Serial, DateTime LogonTime, string? Machine, string AppName, string? User,
        string? PlsqlEntry, string? PlsqlCurrent, string? SqlText);

    /// <summary>
    /// 利用元が無くなったセッション（DB Link 接続元の削除・保持期間による利用元の削除の後）の接続元を外す。
    /// 外さないと、接続アプリ表では接続元のアプリとして数え続けるのに、詳細・DB Link 利用元画面には出ず食い違う。
    /// </summary>
    public static Task<int> ClearOrphansAsync(AppDbContext db, CancellationToken ct) =>
        db.Sessions
            .Where(s => s.LinkOriginApp != null && !s.DbLinkOrigins.Any())
            .ExecuteUpdateAsync(x => x
                .SetProperty(s => s.LinkOriginMachine, (string?)null)
                .SetProperty(s => s.LinkOriginApp, (string?)null)
                .SetProperty(s => s.LinkOriginSource, (string?)null)
                .SetProperty(s => s.LinkOriginUser, (string?)null)
                .SetProperty(s => s.LinkOriginRoute, (string?)null)
                .SetProperty(s => s.LinkOriginSql, (string?)null), ct);

    /// <summary>
    /// この接続元 DB の利用元のうち、紐付けた監視対象側のセッションの端末（MACHINE）が接続元 DB のサーバーでないものを整理する
    /// （サーバー名の照合を入れる前に、別のサーバーからの同じ SPID に誤って紐付けたもの）。
    /// プロセス一致だけで見つけた利用元は利用元ではないため消し、SQL 一致等の利用元は紐付けだけを外す。
    /// </summary>
    /// <param name="hosts">接続元 DB のサーバー名（gv$instance.host_name）</param>
    /// <returns>紐付けを外したセッション（接続元の端末・アプリを付け直す）</returns>
    public static async Task<IReadOnlyCollection<long>> DropForeignHostMatchesAsync(AppDbContext db, int linkSourceId,
        IReadOnlyCollection<string> hosts, CancellationToken ct)
    {
        if (hosts.Count == 0) return [];
        var linked = db.DbLinkUsages.Where(u => u.LinkSourceId == linkSourceId && u.MatchedSessionId != null);
        // 端末の種類は少ないため、端末ごとに照合する（照合はドメイン・大文字小文字を無視するので C# 側で行う）
        var machines = await linked.Select(u => u.MatchedSession!.Machine).Distinct().ToListAsync(ct);
        var foreign = machines.Where(m => !hosts.Any(h => DbLinkProcessMatcher.SameHost(m, h))).ToList();
        if (foreign.Count == 0) return [];

        var wrong = linked.Where(u => foreign.Contains(u.MatchedSession!.Machine));
        var sessionIds = await wrong.Select(u => u.MatchedSessionId!.Value).Distinct().ToListAsync(ct);
        await wrong.Where(u => u.MatchType == DbLinkMatchTypes.Process).ExecuteDeleteAsync(ct);
        await wrong.ExecuteUpdateAsync(x => x.SetProperty(u => u.MatchedSessionId, (long?)null), ct);
        await RefreshAsync(db, sessionIds, ct);
        return sessionIds;
    }
}
