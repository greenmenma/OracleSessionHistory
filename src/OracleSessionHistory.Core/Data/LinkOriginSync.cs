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

    /// <summary>指定したセッションの接続元を、最後に観測した利用元の値にする（利用元が無ければ null）</summary>
    public static async Task<int> RefreshAsync(AppDbContext db, IReadOnlyCollection<long> sessionIds, CancellationToken ct)
    {
        var n = 0;
        foreach (var chunk in sessionIds.Distinct().Chunk(Chunk))
        {
            n += await db.Sessions
                .Where(s => chunk.Contains(s.Id))
                .ExecuteUpdateAsync(x => x
                    .SetProperty(s => s.LinkOriginMachine, s => s.DbLinkOrigins
                        .OrderByDescending(u => u.LastSeenAt).ThenByDescending(u => u.Id).Select(u => u.Machine).FirstOrDefault())
                    .SetProperty(s => s.LinkOriginApp, s => s.DbLinkOrigins
                        .OrderByDescending(u => u.LastSeenAt).ThenByDescending(u => u.Id).Select(u => u.AppName).FirstOrDefault())
                    .SetProperty(s => s.LinkOriginSource, s => s.DbLinkOrigins
                        .OrderByDescending(u => u.LastSeenAt).ThenByDescending(u => u.Id).Select(u => u.LinkSource!.Name).FirstOrDefault())
                    .SetProperty(s => s.LinkOriginUser, s => s.DbLinkOrigins
                        .OrderByDescending(u => u.LastSeenAt).ThenByDescending(u => u.Id).Select(u => u.ProcOwner ?? u.OsUser).FirstOrDefault()), ct);
        }
        return n;
    }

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
                .SetProperty(s => s.LinkOriginUser, (string?)null), ct);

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
