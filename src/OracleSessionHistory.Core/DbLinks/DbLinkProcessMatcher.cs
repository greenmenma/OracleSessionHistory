using OracleSessionHistory.Core.Processes;
using OracleSessionHistory.Core.Tracking;

namespace OracleSessionHistory.Core.DbLinks;

/// <summary>監視対象側の DB Link の可能性があるセッション（接続元 DB のサーバープロセスがクライアントに見える）</summary>
/// <param name="ClientProcess">gv$session.process（接続元のサーバープロセスの SPID。Windows は pid:tid）</param>
/// <param name="Machine">gv$session.machine（接続元 DB サーバー）</param>
/// <param name="Active">最後に取得した時に処理中（gv$session.status = ACTIVE）だったか。待機中なら、接続元のセッションが
/// その時に実行している関数・SQL は DB Link と無関係（DB Link のセッションは文の実行後もつながったまま）</param>
public sealed record DbLinkSuspect(long SessionId, string? ClientProcess, string? Machine, bool Active = false);

/// <summary>
/// DB Link の「プロセス一致」を判定する（純粋関数）。
/// 接続元 DB の gv$process.spid と、監視対象側のセッションの process が一致し、かつ
/// そのセッションの MACHINE が接続元 DB のサーバー（gv$instance.host_name）であるものを利用元とする。
/// SPID は OS のプロセス／スレッド ID のため、別のサーバーでは同じ値がありうる（端末を見ないと別の DB からの接続に誤って紐付ける）。
/// </summary>
public static class DbLinkProcessMatcher
{
    /// <param name="serverProcess">接続元 DB のセッションの gv$process.spid</param>
    /// <param name="hosts">接続元 DB のサーバー名（null・空は取得できなかった＝端末で絞らない）</param>
    /// <returns>一致したセッション。無い・複数あって決められない場合は null</returns>
    public static long? Match(string? serverProcess, IEnumerable<DbLinkSuspect> suspects, IReadOnlyCollection<string>? hosts)
    {
        var spid = serverProcess?.Trim();
        if (string.IsNullOrEmpty(spid)) return null;
        var candidates = suspects
            .Where(s => ProgramClassifier.ProcessIdCandidates(s.ClientProcess).Contains(spid))
            .Where(s => hosts is not { Count: > 0 } || hosts.Any(h => SameHost(s.Machine, h)))
            .Select(s => s.SessionId).Distinct().Take(2).ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }

    /// <summary>
    /// 端末名が同じサーバーか（大文字小文字・ドメイン（DOMAIN\HOST、HOST.example.com）の違いは無視する）。
    /// </summary>
    public static bool SameHost(string? machine, string? hostName)
    {
        var a = ShortHost(machine);
        var b = ShortHost(hostName);
        return a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ShortHost(string? name)
    {
        var h = ClientProcessRules.HostOf(name);
        if (h is null) return null;
        var dot = h.IndexOf('.');
        if (dot > 0) h = h[..dot];
        return h.Length > 0 ? h : null;
    }
}
