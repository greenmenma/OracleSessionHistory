using OracleSessionHistory.Core.Entities;

namespace OracleSessionHistory.Core.DbLinks;

/// <summary>経路の 1 段</summary>
/// <param name="Kind"><see cref="RouteHopKinds"/></param>
/// <param name="Label">表示名（アプリ名・DB 名・関数名・DB Link 名。SQL の段は「SQL」）</param>
/// <param name="Detail">補足（アプリの端末・SQL の本文等）</param>
public sealed record RouteHop(string Kind, string Label, string? Detail = null);

public static class RouteHopKinds
{
    /// <summary>接続元のアプリ（補足は端末）</summary>
    public const string App = "app";
    /// <summary>アプリが実行した SQL（補足は SQL の本文）</summary>
    public const string Sql = "sql";
    /// <summary>DB（監視対象・DB Link 接続元）</summary>
    public const string Db = "db";
    /// <summary>DB の中で実行した関数・プロシージャ（PL/SQL）</summary>
    public const string Func = "func";
    /// <summary>DB Link（次の段の DB へ接続する）</summary>
    public const string DbLink = "dblink";
}

/// <summary>DB Link 経由の接続元（<see cref="TrackedSession"/> の LinkOrigin* に書く値）</summary>
public sealed record LinkOrigin(string? Machine, string? App, string? User, string? Route, string? Sql);

/// <summary>DB Link 接続元 DB 上の利用元（経路の 1 段分の材料）</summary>
/// <param name="SourceName">DB Link 接続元の名前（経路の DB の段）</param>
/// <param name="DbLink">使った DB Link（分からなければ null）</param>
public sealed record LinkUsageFacts(
    string? Machine, string AppName, string? User, string SourceName, string? PlsqlEntry, string? PlsqlCurrent, string? DbLink, string? Sql);

/// <summary>接続元 DB が監視対象でもある場合の、その監視対象の側のセッション（利用元と同じセッション）</summary>
public sealed record UpstreamSessionFacts(
    string? Machine, string AppName, string? User, string? LastSql,
    string? LinkOriginMachine, string? LinkOriginApp, string? LinkOriginUser, string? LinkOriginRoute, string? LinkOriginSql);

/// <summary>
/// アプリから見た経路（アプリ → SQL → DB → 関数 → DB Link → DB …）を組み立てる（純粋関数）。
/// セッションには、接続元のアプリと監視対象の間の段（DB・関数・DB Link）だけを「種類:名前」の行で保存する（<see cref="Encode"/>）。
/// 経路の先頭（アプリ・SQL）と最後（監視対象）は表示するときに付ける（<see cref="Full"/>）。
/// </summary>
public static class LinkRoute
{
    private const char Separator = '\n';
    /// <summary>保存する列の長さ（AppDbContext の LinkOriginRoute と同じ）</summary>
    public const int MaxLength = 1000;
    private const int MaxLabelLength = 200;

    public static string? Encode(IEnumerable<RouteHop> hops)
    {
        var lines = hops.Select(h => $"{h.Kind}:{Clean(h.Label)}").ToList();
        if (lines.Count == 0) return null;
        // 長すぎる（多段が深い）場合は、監視対象に近い段を残して先頭を省く
        while (lines.Count > 1 && string.Join(Separator, lines).Length > MaxLength) lines.RemoveAt(0);
        var s = string.Join(Separator, lines);
        return s.Length <= MaxLength ? s : s[..MaxLength];

        static string Clean(string label)
        {
            var l = label.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return l.Length <= MaxLabelLength ? l : l[..MaxLabelLength];
        }
    }

    public static List<RouteHop> Decode(string? route)
    {
        if (string.IsNullOrEmpty(route)) return [];
        return route.Split(Separator, StringSplitOptions.RemoveEmptyEntries)
            .Select(line =>
            {
                var i = line.IndexOf(':');
                return i < 0 ? new RouteHop(RouteHopKinds.Db, line) : new RouteHop(line[..i], line[(i + 1)..]);
            })
            .ToList();
    }

    /// <summary>DB Link 接続元 DB の 1 段：DB → 関数（呼び出した関数、DB Link を使っている関数）→ DB Link</summary>
    public static List<RouteHop> Hop(string sourceName, string? plsqlEntry, string? plsqlCurrent, string? dbLink)
    {
        var hops = new List<RouteHop> { new(RouteHopKinds.Db, sourceName) };
        if (!string.IsNullOrWhiteSpace(plsqlEntry)) hops.Add(new(RouteHopKinds.Func, plsqlEntry.Trim()));
        if (!string.IsNullOrWhiteSpace(plsqlCurrent) && !string.Equals(plsqlCurrent.Trim(), plsqlEntry?.Trim(), StringComparison.OrdinalIgnoreCase))
            hops.Add(new(RouteHopKinds.Func, plsqlCurrent.Trim()));
        hops.Add(new(RouteHopKinds.DbLink, string.IsNullOrWhiteSpace(dbLink) ? "DB Link" : dbLink.Trim()));
        return hops;
    }

    /// <summary>
    /// 利用元が使った DB Link の名前（短い名前）。SQL 一致で分かった名前、無ければ DB Link 接続元で選んだ DB Link が 1 つならその名前。
    /// プロセス一致だけで、選んだ DB Link が複数（または未選択）の場合は分からない（null）
    /// </summary>
    public static string? LinkNameOf(IEnumerable<string> usedLinks, IReadOnlyCollection<string> selectedLinks)
    {
        var used = usedLinks.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l) && l != DbLinkMatchTypes.ProcessOnlyLinkName);
        if (used is not null) return DbLinkSqlMatcher.ShortName(used);
        return selectedLinks.Count == 1 ? DbLinkSqlMatcher.ShortName(selectedLinks.First()) : null;
    }

    /// <summary>
    /// DB Link 経由のセッションの接続元（アプリ・端末・実行ユーザ・経路・SQL）を決める。
    /// 接続元 DB が監視対象でもあり、その側のセッション（<paramref name="upstream"/>）が分かれば、そのセッションの接続元までさかのぼる：
    /// ・そのセッションも DB Link 経由で接続元が分かっていれば、その接続元とその経路の後ろにこの段をつなぐ（多段）
    /// ・そうでなければ、そのセッションのアプリ（監視対象側でプロセス情報を取得したもの）を接続元にする
    /// </summary>
    public static LinkOrigin Resolve(LinkUsageFacts usage, UpstreamSessionFacts? upstream)
    {
        var here = Hop(usage.SourceName, usage.PlsqlEntry, usage.PlsqlCurrent, usage.DbLink);
        if (upstream is null)
            return new(usage.Machine, usage.AppName, usage.User, Encode(here), usage.Sql);
        if (upstream.LinkOriginApp is not null)
            return new(upstream.LinkOriginMachine, upstream.LinkOriginApp, upstream.LinkOriginUser,
                Encode([.. Decode(upstream.LinkOriginRoute), .. here]), upstream.LinkOriginSql);
        // 監視対象側のセッションの最後の SQL は、DB Link を直接参照する場合だけ使う（監査の SQL 等の無関係なものを出さない）。
        // 最後の SQL は今の値、関数は過去に観測した値のため、関数名（パッケージ名）の一致だけでは組み合わせない
        var upstreamSql = DbLinkRelevance.IsSqlRelated(upstream.LastSql, usage.DbLink is null ? [] : [usage.DbLink], [], [])
            ? upstream.LastSql : null;
        return new(upstream.Machine?.Trim() ?? usage.Machine, upstream.AppName, upstream.User ?? usage.User, Encode(here),
            usage.Sql ?? upstreamSql);
    }

    /// <summary>
    /// アプリからの経路：アプリ（端末）→ SQL → 途中の段 → 監視対象。
    /// </summary>
    /// <param name="route">途中の段（<see cref="Encode"/> したもの。直接の接続は null）</param>
    public static List<RouteHop> Full(string app, string? machine, string? sql, string? route, string target) =>
    [
        new(RouteHopKinds.App, app, string.IsNullOrWhiteSpace(machine) ? null : machine.Trim()),
        new(RouteHopKinds.Sql, "SQL", sql),
        .. Decode(route),
        new(RouteHopKinds.Db, target),
    ];

    /// <summary>経路の文字列（Excel 出力等）。例：在庫照会.exe（AP01）→ SQL → 基幹DB → 関数 PKG.F → DB Link L → 公開DB</summary>
    public static string Describe(IEnumerable<RouteHop> hops) =>
        string.Join(" → ", hops.Select(h => h.Kind switch
        {
            RouteHopKinds.App => h.Detail is null ? h.Label : $"{h.Label}（{h.Detail}）",
            RouteHopKinds.Func => $"関数 {h.Label}",
            RouteHopKinds.DbLink => h.Label == "DB Link" ? h.Label : $"DB Link {h.Label}",
            _ => h.Label,
        }));
}
