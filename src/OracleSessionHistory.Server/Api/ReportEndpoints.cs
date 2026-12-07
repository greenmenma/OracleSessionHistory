using OracleSessionHistory.Core.Notifications;
using Microsoft.EntityFrameworkCore;
using OracleSessionHistory.Core.Data;
using OracleSessionHistory.Core.DbLinks;
using OracleSessionHistory.Core.Entities;
using OracleSessionHistory.Core.Processes;
using OracleSessionHistory.Server.Support;

namespace OracleSessionHistory.Server.Api;

public sealed record TargetSummary(
    int Id, string Name, string Provider, bool Enabled, int Connections, int Apps, int Terminals, int History,
    int DbLinkSuspects, int Jobs, DateTime? LastPollAt, DateTime? LastSuccessAt, string? LastError, int ConsecutiveFailures);

public sealed record SummaryResult(
    int Connections, int Apps, int Terminals, int History, int TodayLogons, int DbLinkSuspects, int Jobs,
    IReadOnlyList<TargetSummary> Targets, IReadOnlyList<NameCount> TopApps, IReadOnlyList<NameCount> TopMachines);

public sealed record NameCount(string Name, int Count);

/// <summary>
/// 接続アプリ表の 1 行（木構造）。端末 → 実行ファイル → IIS のプール・sqlplus の実行元、
/// ORACLE.EXE → DB Link（接続元 DB）→ 接続元の端末 → 接続元のアプリ（実行ファイル → プール・実行元）。
/// </summary>
/// <param name="Kind">machine（端末。DB Link の下は接続元の端末）・exe（実行ファイル）・app（プール・実行元等）・dblink（DB Link 接続元）・other（区別できないもの）</param>
/// <param name="Detail">補足（IIS のサイト・フォルダ・DB Link の接続元の端末等）</param>
/// <param name="AuditPeriods">監査証跡の件数を使った列（端末の行のみ。today・d1〜d6・month1・month2）</param>
/// <param name="Open">クリックで開くセッション履歴の検索条件（null は開かない）</param>
/// <param name="Owners">実行ユーザ（ログオンの多い順。DB Link 経由は接続元の実行ユーザ）</param>
/// <param name="Key">行のキー（画面での展開・縮小に使う。端末別は上の段からの経路。<see cref="ConnectionTreeKeys"/>）</param>
/// <param name="Note">画面から設定した日本語名・メモ・対応担当者（未設定は null）</param>
/// <param name="NoteKey">メモ・対応担当者を保存するキー（端末別の経路。null はこの行では設定しない）</param>
/// <param name="NameKey">日本語名を保存するキー（アプリの行はアプリ単位のキー、それ以外は <paramref name="NoteKey"/>。null はこの行では設定しない）</param>
/// <param name="PathAssignees">アプリ別の行の担当者（経路とその上の段に設定した人。端末別は null）</param>
/// <param name="LastSql">最後に実行された SQL（この行のセッションのうち、最後に確認したセッションが実行中／直前に実行した SQL。収集時に取得したもの）</param>
/// <param name="LastSqlAt">その SQL を確認した時刻（セッションを最後に確認した時刻）</param>
/// <param name="Routes">アプリからの経路（アプリ → SQL → DB → 関数 → DB Link → 監視対象。下の段の無い行のみ。件数の多い順）</param>
public sealed record ConnectionCountNode(
    string Kind, string Label, string? Detail, IReadOnlyList<string> Owners, int Connected, DateTime? LastSeenAt,
    int Today, int D1, int D2, int D3, int D4, int D5, int D6, int Month1, int Month2,
    IReadOnlyList<string> AuditPeriods, IReadOnlyDictionary<string, string>? Open, IReadOnlyList<ConnectionCountNode> Children,
    string Key = "", NodeNoteDto? Note = null, string? NoteKey = null, string? NameKey = null,
    IReadOnlyList<AssigneeDto>? PathAssignees = null, string? LastSql = null, DateTime? LastSqlAt = null,
    IReadOnlyList<RouteDto>? Routes = null, IReadOnlyList<string>? NotifyRecipients = null);

/// <summary>アプリからの経路（同じ経路のセッションをまとめたもの）</summary>
/// <param name="Hops">段（<see cref="RouteHopKinds"/>）。SQL の段の補足は最後に確認した SQL</param>
/// <param name="Count">2 ヶ月（本日〜1ヶ月・1ヶ月〜2ヶ月）のログオン数</param>
public sealed record RouteDto(IReadOnlyList<RouteHop> Hops, int Count, int Connected, DateTime LastSeenAt);

/// <summary>監視対象ごとの監査証跡の取得状況（接続アプリ表の注記用）。From〜LastDay（両端を含む）の端末の件数は監査の件数</summary>
public sealed record AuditCoverage(string TargetName, DateTime? From, DateTime? LastDay, DateTime? FetchedAt, string? Error);

public static class ConnectionCountKinds
{
    public const string Machine = ConnectionTreeKinds.Machine;
    public const string Exe = ConnectionTreeKinds.Exe;
    public const string App = ConnectionTreeKinds.App;
    public const string DbLink = ConnectionTreeKinds.DbLink;
    public const string Other = ConnectionTreeKinds.Other;
}

/// <summary>サマリー・接続数表の API</summary>
public static class ReportEndpoints
{
    /// <summary>接続アプリ表のアプリ別の表示（<c>view=app</c>）</summary>
    public const string AppView = "app";

    /// <summary>アプリ別の行のキー（展開・縮小用）の接頭辞</summary>
    private const string AppViewKeyPrefix = ConnectionTreeKinds.AppViewKeyPrefix;

    public static void MapReportEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api");

        g.MapGet("/summary", async (int? targetId, AppDbContext db) =>
        {
            // Oracle 内部プロセス（ジョブ・パラレル実行等）は数えない
            var visible = db.Sessions.AsNoTracking().WhereVisible();
            var sessions = visible;
            if (targetId is { } tid) sessions = sessions.Where(s => s.TargetId == tid);
            var connected = sessions.Where(s => s.IsConnected);
            var today = DateTime.Today;

            var perTarget = await db.Targets.AsNoTracking()
                .Where(t => targetId == null || t.Id == targetId)
                .OrderBy(t => t.Id)
                .Select(t => new TargetSummary(
                    t.Id, t.Name, t.Provider, t.Enabled,
                    visible.Count(s => s.TargetId == t.Id && s.IsConnected),
                    visible.Where(s => s.TargetId == t.Id && s.IsConnected).Select(s => s.LinkOriginApp ?? s.AppName).Distinct().Count(),
                    visible.Where(s => s.TargetId == t.Id && s.IsConnected)
                        .Select(s => s.LinkOriginApp != null ? s.LinkOriginMachine : s.Machine).Distinct().Count(),
                    visible.Count(s => s.TargetId == t.Id && !s.IsConnected),
                    db.Sessions.Count(s => s.TargetId == t.Id && s.IsConnected && s.ProcessKind == ProcessKinds.DbLinkSuspect),
                    db.Sessions.Count(s => s.TargetId == t.Id && s.IsConnected && s.JobName != null),
                    t.LastPollAt, t.LastSuccessAt, t.LastError, t.ConsecutiveFailures))
                .ToListAsync();

            // DB Link 経由で接続元を特定できたセッションは、接続元の端末・アプリとして数える（接続アプリ表と同じ）
            var topApps = (await connected.GroupBy(s => s.LinkOriginApp ?? s.AppName)
                .Select(x => new { x.Key, Count = x.Count() })
                .OrderByDescending(x => x.Count).Take(10).ToListAsync())
                .Select(x => new NameCount(x.Key, x.Count)).ToList();
            var topMachines = (await connected.GroupBy(s => s.LinkOriginApp != null ? s.LinkOriginMachine : s.Machine)
                .Select(x => new { x.Key, Count = x.Count() })
                .OrderByDescending(x => x.Count).Take(10).ToListAsync())
                // 空の端末名も「(不明)」にまとめる（一覧へ遷移したとき完全一致で端末なしの行を開けるように）
                .GroupBy(x => string.IsNullOrEmpty(x.Key) ? SessionEndpoints.UnknownMachine : x.Key)
                .Select(x => new NameCount(x.Key, x.Sum(y => y.Count))).OrderByDescending(x => x.Count).ToList();

            return new SummaryResult(
                await connected.CountAsync(),
                await connected.Select(s => s.LinkOriginApp ?? s.AppName).Distinct().CountAsync(),
                await connected.Select(s => s.LinkOriginApp != null ? s.LinkOriginMachine : s.Machine).Distinct().CountAsync(),
                await sessions.CountAsync(s => !s.IsConnected),
                await sessions.CountAsync(s => s.LogonTime >= today),
                await connected.CountAsync(s => s.ProcessKind == ProcessKinds.DbLinkSuspect),
                await connected.CountAsync(s => s.JobName != null),
                perTarget, topApps, topMachines);
        });

        // 接続アプリ表：実行端末 × アプリごとの日単位の接続回数（ログオン時刻で集計）
        // assignee：担当者（AD のアカウント）で絞り込む（ConnectionTreeKeys.Unassigned は担当者が決まっていない行）
        // view：app はアプリ別（同じ名前のアプリを 1 行にした一覧。下の段は経路）。それ以外は端末別
        g.MapGet("/connection-counts", async (int? targetId, string? q, string? assignee, string? view, AppDbContext db, CancellationToken ct) =>
        {
            var t = await BuildConnectionTablesAsync(db, targetId, q, assignee, DateTime.Today, ct);
            var b = t.Buckets;
            // 通知先に紐付けた行（🔔 表示用）
            var notify = await NotificationEndpoints.RecipientNamesByKeyAsync(db, ct);
            return new
            {
                periods = new
                {
                    today = b.Today, d1 = b.D1, d2 = b.D2, d3 = b.D3, d4 = b.D4, d5 = b.D5, d6 = b.D6,
                    month1Start = b.Month1Start, month2Start = b.Month2Start,
                },
                nodes = NotificationEndpoints.ApplyNotify(view == AppView ? t.AppView : t.MachineView, notify),
                audit = t.Audit,
            };
        });

        // 接続アプリ表の Excel 出力（アプリ別・アプリ別の経路・端末別の 3 シート。絞り込みは画面と同じ）
        g.MapGet("/connection-counts/export", async (int? targetId, string? q, string? assignee, AppDbContext db, CancellationToken ct) =>
        {
            var now = DateTime.Now;
            var t = await BuildConnectionTablesAsync(db, targetId, q, assignee, now.Date, ct);
            var userNames = await db.DirectoryUsers.AsNoTracking().Where(d => d.Found && d.DisplayName != null)
                .ToDictionaryAsync(d => d.Account, d => d.DisplayName!, ct);
            var bytes = ConnectionExport.Create(t, userNames);
            return Results.File(bytes, XlsxWriter.ContentType, $"接続アプリ_{now:yyyyMMdd_HHmm}.xlsx");
        });
    }

    /// <summary>接続アプリ表（端末別・アプリ別。担当者で絞り込み済み）と監査証跡の取得状況</summary>
    internal sealed record ConnectionTables(
        Buckets Buckets, IReadOnlyList<ConnectionCountNode> MachineView, IReadOnlyList<ConnectionCountNode> AppView, IReadOnlyList<AuditCoverage> Audit);

    /// <summary>接続アプリ表を作る（画面と Excel 出力で共通）</summary>
    internal static async Task<ConnectionTables> BuildConnectionTablesAsync(
        AppDbContext db, int? targetId, string? q, string? assignee, DateTime today, CancellationToken ct)
    {
        var b = Buckets.Create(today);
        var (tree, audit) = await QueryConnectionTreeAsync(db, targetId, q, b.Today, ct);
        var notes = (await db.AppNodeNotes.AsNoTracking().Include(n => n.Assignees).ToListAsync(ct))
            .ToDictionary(n => n.NodeKey, NodeNoteDto.From);
        var nodes = ConnectionTreeKeys.FilterByAssignee(ConnectionTreeKeys.Apply(tree, notes), assignee);
        // アプリ別は、端末別の木（担当者で絞り込んだもの）の最下段をアプリごとにまとめて作る
        return new(b, nodes, ToAppView(nodes, notes), audit);
    }

    /// <summary>集計の最小単位（端末 × PROGRAM × アプリ × DB Link の接続元）</summary>
    internal sealed record ConnectionCountRaw(
        string? Machine, string? Program, string AppName, string? LinkSource, string? OriginMachine, string? OriginApp,
        string? AppDetail, string? Owner, int Connected, DateTime LastSeenAt,
        int Today, int D1, int D2, int D3, int D4, int D5, int D6, int Month1, int Month2,
        string? LastSql = null, DateTime? LastSqlAt = null, int TargetId = 0, string? Route = null, string? OriginSql = null)
    {
        /// <summary>監視対象の名前（経路の最後の段。集計後に付ける）</summary>
        public string TargetName { get; init; } = "";
        public bool Linked => OriginApp is not null;
        public int[] Counts => [Today, D1, D2, D3, D4, D5, D6, Month1, Month2];
    }

    /// <summary>端末の行の件数（監査証跡と合わせるため、監視対象 × 端末 × 日のログオン数）</summary>
    internal sealed record MachineDay(int TargetId, string? Machine, DateTime Day, int Count);

    /// <summary>
    /// 接続アプリ表（木構造）。Oracle 内部プロセスは除く。各段は「本日〜1ヶ月」の多い順。
    /// DB Link 経由（ORACLE.EXE）で接続元を特定できたセッションは、DB サーバーの端末の ORACLE.EXE の下に、
    /// DB Link 接続元 → 接続元のアプリの段で置く。
    /// 端末の行の件数は監査証跡（DBA_AUDIT_SESSION）のログオン件数。監査の件数を取得できていない監視対象・期間
    /// （AuditFrom〜AuditTo の外）だけ履歴の件数を使う。監査の件数はアプリを区別できないため下の段は履歴の件数
    /// （絞り込み時は端末名が一致する場合だけ監査の件数を使い、それ以外は絞り込んだ履歴の件数）。
    /// </summary>
    internal static async Task<(List<ConnectionCountNode> Nodes, List<AuditCoverage> Audit)> QueryConnectionTreeAsync(
        AppDbContext db, int? targetId, string? q, DateTime today, CancellationToken ct)
    {
        var b = Buckets.Create(today);
        var targetNames = await db.Targets.AsNoTracking().ToDictionaryAsync(t => t.Id, t => t.Name, ct);
        var raws = (await QueryConnectionCountsAsync(db, targetId, q, today, ct))
            .Select(r => r with { TargetName = targetNames.GetValueOrDefault(r.TargetId) ?? $"#{r.TargetId}" }).ToList();
        var historyDays = await MachineDaysQuery(db, targetId, q, today).ToListAsync(ct);

        var targets = await db.Targets.AsNoTracking()
            .Where(t => targetId == null || t.Id == targetId)
            .Select(t => new { t.Id, t.Name, t.AuditFrom, t.AuditTo, t.AuditFetchedAt, t.AuditError })
            .ToListAsync(ct);
        var coverage = targets.Where(t => t.AuditFrom != null && t.AuditTo != null)
            .ToDictionary(t => t.Id, t => (From: t.AuditFrom!.Value, To: t.AuditTo!.Value));
        var coveredIds = coverage.Keys.ToList();
        var auditDays = await db.AuditLogonCounts.AsNoTracking()
            .Where(a => coveredIds.Contains(a.TargetId) && a.Day >= b.Month2Start)
            .Select(a => new { a.TargetId, a.Day, a.Machine, a.Count })
            .ToListAsync(ct);
        var term = q?.Trim();
        if (!string.IsNullOrEmpty(term))
            auditDays = auditDays.Where(a => a.Machine.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();

        bool Covered(int tid, DateTime day) => coverage.TryGetValue(tid, out var c) && day >= c.From && day < c.To;

        var nodes = new List<ConnectionCountNode>();
        // 端末名は大文字小文字を区別せずにまとめる（監査証跡の USERHOST と突き合わせるため）
        var rawsByMachine = raws.ToLookup(r => MachineKey(r.Machine));
        var historyByMachine = historyDays.ToLookup(h => MachineKey(h.Machine));
        var auditsByMachine = auditDays.ToLookup(a => MachineKey(a.Machine));
        var keys = rawsByMachine.Select(g => g.Key)
            .Concat(historyByMachine.Select(g => g.Key))
            .Concat(auditsByMachine.Select(g => g.Key))
            .Distinct();
        foreach (var key in keys)
        {
            var rows = rawsByMachine[key].ToList();
            var history = historyByMachine[key].ToList();
            var audits = auditsByMachine[key].ToList();
            var machine = rows.Select(r => r.Machine).FirstOrDefault(m => !string.IsNullOrEmpty(m))
                          ?? history.Select(h => h.Machine).FirstOrDefault(m => !string.IsNullOrEmpty(m))
                          ?? audits.Select(a => a.Machine).FirstOrDefault(m => !string.IsNullOrEmpty(m));
            // 端末名で絞り込んでいない（アプリ名等で一致した）端末は、端末全体の監査の件数ではなく絞り込んだ履歴の件数
            var useAudit = string.IsNullOrEmpty(term) || (machine ?? "").Contains(term, StringComparison.OrdinalIgnoreCase);
            var days = history.Where(h => !useAudit || !Covered(h.TargetId, h.Day)).Select(h => (h.Day, h.Count))
                .Concat(audits.Where(a => useAudit && Covered(a.TargetId, a.Day)).Select(a => (a.Day, a.Count)));
            var v = b.Sum(days);
            // 監査の件数を使った列：この端末が現れる監視対象のうち、監査の件数がある期間に重なる列
            var tids = useAudit
                ? history.Select(h => h.TargetId).Concat(audits.Select(a => a.TargetId)).Distinct().Where(coverage.ContainsKey).ToList()
                : [];
            var auditPeriods = b.Periods.Where(p => tids.Any(t => p.Start < coverage[t].To && coverage[t].From < p.End))
                .Select(p => p.Key).ToList();
            var host = string.IsNullOrEmpty(machine) ? SessionEndpoints.UnknownMachine : machine;
            var (lastSql, lastSqlAt) = LastSqlOf(rows);
            nodes.Add(new ConnectionCountNode(ConnectionCountKinds.Machine, machine ?? SessionEndpoints.UnknownMachine, null, OwnersOf(rows),
                rows.Sum(r => r.Connected), rows.Count > 0 ? rows.Max(r => r.LastSeenAt) : null,
                v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7], v[8], auditPeriods,
                new Dictionary<string, string> { ["host"] = host }, ExeNodes(rows, host), LastSql: lastSql, LastSqlAt: lastSqlAt));
        }

        var audit = targets.Where(t => t.AuditFetchedAt != null)
            .Select(t => new AuditCoverage(t.Name, t.AuditFrom, t.AuditTo?.AddDays(-1), t.AuditFetchedAt, t.AuditError)).ToList();
        return (Sort(nodes), audit);
    }

    /// <summary>端末の下：実行ファイルごと（下にプール・実行元、ORACLE.EXE は DB Link 接続元）</summary>
    private static List<ConnectionCountNode> ExeNodes(List<ConnectionCountRaw> rows, string host)
    {
        var list = new List<ConnectionCountNode>();
        foreach (var g in rows.GroupBy(r => AppIdentifier.SplitForTree(r.Program, r.AppName).Exe, StringComparer.OrdinalIgnoreCase))
        {
            var exe = g.Key;
            var all = g.ToList();
            var direct = all.Where(r => !r.Linked).ToList();
            var children = new List<ConnectionCountNode>();
            // プール・実行元・dll 等
            foreach (var s in direct.Select(r => (Row: r, Sub: AppIdentifier.SplitForTree(r.Program, r.AppName).Sub))
                         .Where(x => x.Sub is not null).GroupBy(x => x.Sub!, StringComparer.OrdinalIgnoreCase))
            {
                var sub = s.Select(x => x.Row).ToList();
                children.Add(Leaf(ConnectionCountKinds.App, s.Key, sub,
                    Open(("host", host), ("via", SessionEndpoints.DirectVia), ("app", sub[0].AppName), ("exact", "true"))));
            }
            // DB Link 経由：DB Link 接続元ごと
            foreach (var l in all.Where(r => r.Linked).GroupBy(r => r.LinkSource ?? SessionEndpoints.UnknownMachine))
            {
                var linked = l.ToList();
                var open = Open(("host", host), ("via", host), ("linkSource", l.Key));
                children.Add(Node(ConnectionCountKinds.DbLink, l.Key, null, linked, open, OriginMachineNodes(linked, open)));
            }
            // 区別できないもの（プール・実行元・接続元を特定できていない）。他に下の段がある場合だけ別の行にする
            var rest = direct.Where(r => AppIdentifier.SplitForTree(r.Program, r.AppName).Sub is null).ToList();
            if (children.Count > 0 && rest.Count > 0)
                children.Add(Leaf(ConnectionCountKinds.Other, RestLabel(exe), rest,
                    Open(("host", host), ("via", SessionEndpoints.DirectVia), ("app", rest[0].AppName), ("exact", "true"))));

            var exeOpen = all.Any(r => r.Linked) ? Open(("host", host), ("exe", exe))
                : Open(("host", host), ("via", SessionEndpoints.DirectVia), ("exe", exe));
            list.Add(children.Count == 0
                ? Leaf(ConnectionCountKinds.Exe, exe, all, exeOpen)
                : Node(ConnectionCountKinds.Exe, exe, null, all, exeOpen, Sort(children)));
        }
        return Sort(list);
    }

    /// <summary>DB Link 接続元の下：接続元の端末ごと（その下は端末の下と同じく実行ファイル → プール・実行元）</summary>
    private static List<ConnectionCountNode> OriginMachineNodes(List<ConnectionCountRaw> rows, IReadOnlyDictionary<string, string> linkOpen)
    {
        var list = new List<ConnectionCountNode>();
        foreach (var g in rows.GroupBy(r => MachineKey(r.OriginMachine)))
        {
            var all = g.ToList();
            var machine = all.Select(r => r.OriginMachine).FirstOrDefault(m => !string.IsNullOrEmpty(m));
            var origin = string.IsNullOrEmpty(machine) ? SessionEndpoints.UnknownMachine : machine;
            var open = With(linkOpen, ("origin", origin));
            list.Add(Node(ConnectionCountKinds.Machine, origin, null, all, open, OriginExeNodes(all, open)));
        }
        return Sort(list);
    }

    /// <summary>接続元の端末の下：接続元のアプリを、端末の下と同じく実行ファイル → プール・実行元に分ける</summary>
    private static List<ConnectionCountNode> OriginExeNodes(List<ConnectionCountRaw> rows, IReadOnlyDictionary<string, string> originOpen)
    {
        var list = new List<ConnectionCountNode>();
        foreach (var g in rows.GroupBy(r => AppIdentifier.SplitForTree(null, r.OriginApp!).Exe, StringComparer.OrdinalIgnoreCase))
        {
            var all = g.ToList();
            var children = new List<ConnectionCountNode>();
            foreach (var s in all.Select(r => (Row: r, Sub: AppIdentifier.SplitForTree(null, r.OriginApp!).Sub))
                         .Where(x => x.Sub is not null).GroupBy(x => x.Sub!, StringComparer.OrdinalIgnoreCase))
            {
                var sub = s.Select(x => x.Row).ToList();
                children.Add(Node(ConnectionCountKinds.App, s.Key, null, sub, With(originOpen, ("app", sub[0].OriginApp!), ("exact", "true")), []));
            }
            var rest = all.Where(r => AppIdentifier.SplitForTree(null, r.OriginApp!).Sub is null).ToList();
            if (children.Count > 0 && rest.Count > 0)
                children.Add(Node(ConnectionCountKinds.Other, RestLabel(g.Key), null, rest,
                    With(originOpen, ("app", rest[0].OriginApp!), ("exact", "true")), []));
            // 下の段がある実行ファイルは、w3wp.exe なら「IIS: 」、それ以外は実行ファイル名の部分一致で接続元のアプリを探す
            var open = children.Count == 0 ? With(originOpen, ("app", all[0].OriginApp!), ("exact", "true"))
                : With(originOpen, ("app", g.Key.Equals("w3wp.exe", StringComparison.OrdinalIgnoreCase) ? "IIS: " : g.Key));
            list.Add(Node(ConnectionCountKinds.Exe, g.Key, null, all, open, Sort(children)));
        }
        return Sort(list);
    }

    /// <summary>端末別の木の最下段（アプリ別の経路になる）。Inherited は上の段に設定した担当者</summary>
    private sealed record AppLeaf(string Exe, string? Sub, bool Rest, ConnectionCountNode Node, IReadOnlyList<AssigneeDto> Inherited);

    /// <summary>
    /// 端末別の木（キー・情報を付けたもの）をアプリ別の一覧にする（木にしない）。同じ名前のアプリは端末・経路によらず 1 行にまとめる：
    /// 日本語名をアプリ単位で共通にするアプリ（<see cref="AppIdentifier.AppUnitName"/>）はアプリ名、
    /// IIS のプール・sqlplus の実行元等は実行ファイルとその名前（例：w3wp.exe の JuchuWeb）でまとめる。
    /// DB Link 経由は接続元のアプリとして数える。件数はすべて履歴の件数（監査証跡はアプリを区別できない）。
    /// 各行の下の段（Children）は経路（端末別の最下段の行。ラベルは「端末 → 実行ファイル → …」）で、画面は経路のダイアログに出す
    /// </summary>
    internal static List<ConnectionCountNode> ToAppView(IReadOnlyList<ConnectionCountNode> tree, IReadOnlyDictionary<string, NodeNoteDto> notes)
    {
        var leaves = new List<AppLeaf>();
        void Walk(ConnectionCountNode n, string? exe, IReadOnlyList<ConnectionCountNode> ancestors)
        {
            if (n.Children.Count > 0)
            {
                foreach (var c in n.Children) Walk(c, n.Kind == ConnectionCountKinds.Exe ? n.Label : exe, [.. ancestors, n]);
                return;
            }
            var inherited = ancestors.SelectMany(a => a.Note?.Assignees ?? []).ToList();
            if (n.Kind == ConnectionCountKinds.Exe) leaves.Add(new(n.Label, null, false, n, inherited));
            else if (n.Kind is ConnectionCountKinds.App or ConnectionCountKinds.Other && exe is not null)
                leaves.Add(new(exe, n.Kind == ConnectionCountKinds.Other ? null : n.Label, n.Kind == ConnectionCountKinds.Other, n, inherited));
            // アプリの無い端末（監査証跡の件数だけの端末）は表示しない
        }
        foreach (var m in tree) Walk(m, null, []);

        // 他の端末でプール・実行元に分かれている実行ファイルの、分かれていない行は「(プール不明)」等にまとめる
        var split = leaves.Where(l => l.Sub is not null).Select(l => l.Exe).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var list = new List<ConnectionCountNode>();
        foreach (var g in leaves.GroupBy(l => GroupKey(l, split)))
        {
            var rows = g.ToList();
            var first = rows[0];
            var rest = first.Rest || (first.Sub is null && split.Contains(first.Exe));
            var name = first.Sub ?? first.Exe;
            var nameKey = rest ? null : AppUnitKey(first.Exe, first.Sub);
            var label = rest ? $"{first.Exe} {RestLabel(first.Exe)}" : name;
            var detail = rest || first.Sub is null ? null : SubDetail(first.Exe);
            var paths = Sort(rows.Select(l => PathRow(l.Node)));
            // 日本語名：アプリ単位で設定したもの。無ければ経路に設定した名前（重複を除く）
            var displayName = nameKey is not null ? notes.GetValueOrDefault(nameKey)?.DisplayName : null;
            displayName ??= string.Join("、", rows.Select(l => l.Node.Note?.DisplayName).OfType<string>().Distinct()) is { Length: > 0 } d ? d : null;
            var assignees = rows.SelectMany(l => (l.Node.Note?.Assignees ?? []).Concat(l.Inherited))
                .DistinctBy(a => a.Account, StringComparer.OrdinalIgnoreCase).ToList();
            var app = rows.Select(l => l.Node.Open?.GetValueOrDefault("app")).FirstOrDefault(a => a is not null);
            var open = rest ? null : Open(("app", app ?? name), ("exact", "true"));
            var node = GroupOf(rest ? ConnectionCountKinds.Other : ConnectionCountKinds.App, label, AppViewKeyPrefix + g.Key, nameKey, paths, open, notes);
            list.Add(node with { Detail = detail, Note = NodeNoteDto.WithName(null, displayName), PathAssignees = assignees });
        }
        return Sort(list);

        static string GroupKey(AppLeaf l, HashSet<string> split)
        {
            if (l.Rest || (l.Sub is null && split.Contains(l.Exe))) return $"rest{ConnectionTreeKeys.Separator}{l.Exe.ToUpperInvariant()}";
            // アプリ単位のアプリは名前だけでまとめる（日本語名と同じ単位）
            return AppUnitKey(l.Exe, l.Sub) ?? $"{l.Exe.ToUpperInvariant()}{ConnectionTreeKeys.Separator}{(l.Sub ?? "").ToUpperInvariant()}";
        }

        static string? AppUnitKey(string exe, string? sub) =>
            AppIdentifier.AppUnitName(exe, sub) is { } app ? ConnectionTreeKeys.AppKeyOf(app) : null;

        static string SubDetail(string exe) => exe.ToLowerInvariant() switch
        {
            "w3wp.exe" => "IIS のプール（w3wp.exe）",
            _ when AppIdentifier.LaunchedTools.Contains(exe) => $"{exe} の実行元",
            _ when AppIdentifier.DocumentHosts.ContainsKey(exe) => $"{exe} で開いているファイル",
            _ => exe,
        };

        // 経路の行：端末別の最下段の行。ラベルは経路、メモ・担当者は端末別の行と同じキー。
        // アプリ単位の日本語名はアプリの行で設定するため、経路では設定しない
        ConnectionCountNode PathRow(ConnectionCountNode leaf)
        {
            var shared = leaf.NameKey != leaf.NoteKey;
            return leaf with
            {
                Label = PathLabel(leaf.Key), Detail = leaf.Detail, AuditPeriods = [],
                Note = shared ? NodeNoteDto.WithName(notes.GetValueOrDefault(leaf.Key), null) : leaf.Note,
                NameKey = shared ? null : leaf.NameKey,
            };
        }
    }

    /// <summary>行のキー（「種類:名前」を改行でつないだもの）を「名前 → 名前」の経路にする。DB Link の段には「DB Link」を付ける</summary>
    internal static string PathLabel(string key) =>
        string.Join(" → ", key.Split(ConnectionTreeKeys.Separator).Select(p =>
        {
            var i = p.IndexOf(':');
            var kind = i < 0 ? "" : p[..i];
            var name = i < 0 ? p : p[(i + 1)..];
            return kind == ConnectionCountKinds.DbLink ? $"DB Link {name}" : name;
        }));

    /// <summary>アプリ別の、下の段（経路）をまとめた行（件数は下の段の合計。メモ・担当者は設定しない）</summary>
    private static ConnectionCountNode GroupOf(string kind, string label, string key, string? nameKey, List<ConnectionCountNode> children,
        IReadOnlyDictionary<string, string>? open, IReadOnlyDictionary<string, NodeNoteDto> notes)
    {
        var v = new int[9];
        foreach (var c in children)
        {
            int[] counts = [c.Today, c.D1, c.D2, c.D3, c.D4, c.D5, c.D6, c.Month1, c.Month2];
            for (var i = 0; i < v.Length; i++) v[i] += counts[i];
        }
        // 実行ユーザ：下の段の実行ユーザを、件数の多い行の順に重複を除いて並べる
        var owners = children.OrderByDescending(c => c.Month1 + c.Month2).SelectMany(c => c.Owners)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var last = children.Where(c => c.LastSql is not null).MaxBy(c => c.LastSqlAt);
        return new ConnectionCountNode(kind, label, null, owners, children.Sum(c => c.Connected), children.Max(c => c.LastSeenAt),
            v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7], v[8], [], open, children,
            key, nameKey is null ? null : NodeNoteDto.WithName(null, notes.GetValueOrDefault(nameKey)?.DisplayName), null, nameKey,
            LastSql: last?.LastSql, LastSqlAt: last?.LastSqlAt);
    }

    private static IReadOnlyDictionary<string, string> With(IReadOnlyDictionary<string, string> open, params (string Key, string Value)[] extra) =>
        new Dictionary<string, string>(open.Concat(extra.Select(e => KeyValuePair.Create(e.Key, e.Value))));

    private static string RestLabel(string exe) => exe.ToLowerInvariant() switch
    {
        "w3wp.exe" => "(プール不明)",
        "oracle.exe" => "(接続元不明)",
        _ when AppIdentifier.LaunchedTools.Contains(exe) => "(実行元不明)",
        _ when AppIdentifier.DocumentHosts.ContainsKey(exe) => "(ファイル不明)",
        _ => "(区別なし)",
    };

    /// <summary>下の段の無い行（補足は代表値）</summary>
    private static ConnectionCountNode Leaf(string kind, string label, List<ConnectionCountRaw> rows, IReadOnlyDictionary<string, string>? open) =>
        Node(kind, label, rows.Select(r => r.AppDetail).FirstOrDefault(d => d is not null), rows, open, []);

    /// <summary>実行ユーザ（大文字小文字の違いはまとめる）。ログオンの多い順</summary>
    private static List<string> OwnersOf(IEnumerable<ConnectionCountRaw> rows) =>
        rows.Where(r => !string.IsNullOrWhiteSpace(r.Owner))
            .GroupBy(r => r.Owner!.Trim(), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Sum(r => r.Month1 + r.Month2)).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Key).ToList();

    private static ConnectionCountNode Node(string kind, string label, string? detail, List<ConnectionCountRaw> rows,
        IReadOnlyDictionary<string, string>? open, IReadOnlyList<ConnectionCountNode> children)
    {
        var v = new int[9];
        foreach (var r in rows)
        {
            var c = r.Counts;
            for (var i = 0; i < v.Length; i++) v[i] += c[i];
        }
        var (lastSql, lastSqlAt) = LastSqlOf(rows);
        return new ConnectionCountNode(kind, label, detail, OwnersOf(rows), rows.Sum(r => r.Connected), rows.Max(r => r.LastSeenAt),
            v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7], v[8], [], open, children, LastSql: lastSql, LastSqlAt: lastSqlAt,
            Routes: children.Count == 0 ? RoutesOf(rows) : null);
    }

    /// <summary>
    /// アプリからの経路（件数の多い順）。直接の接続は「アプリ（端末）→ SQL → 監視対象」、
    /// DB Link 経由は「接続元のアプリ（端末）→ SQL → DB Link 接続元 → 関数 → DB Link → … → 監視対象」（<see cref="LinkRoute.Full"/>）
    /// </summary>
    internal static List<RouteDto> RoutesOf(IEnumerable<ConnectionCountRaw> rows) =>
        rows.GroupBy(r => r.Linked
                ? (r.TargetName, App: r.OriginApp!, Machine: MachineKey(r.OriginMachine), Route: r.Route ?? LegacyRoute(r))
                : (r.TargetName, App: r.AppName, Machine: MachineKey(r.Machine), Route: (string?)null))
            .Select(g =>
            {
                var last = g.MaxBy(r => r.LastSeenAt)!;
                var sql = g.Where(r => (r.Linked ? r.OriginSql : r.LastSql) is not null).MaxBy(r => r.LastSqlAt ?? r.LastSeenAt) is { } s
                    ? (s.Linked ? s.OriginSql : s.LastSql) : null;
                var machine = last.Linked ? last.OriginMachine : last.Machine;
                return new RouteDto(LinkRoute.Full(g.Key.App, machine, sql, g.Key.Route, g.Key.TargetName),
                    g.Sum(r => r.Month1 + r.Month2), g.Sum(r => r.Connected), g.Max(r => r.LastSeenAt));
            })
            .OrderByDescending(r => r.Count).ThenByDescending(r => r.LastSeenAt).ToList();

    /// <summary>経路の列を記録する前の DB Link 経由のセッション：DB Link 接続元 → DB Link（関数・名前は分からない）</summary>
    private static string? LegacyRoute(ConnectionCountRaw r) =>
        LinkRoute.Encode(LinkRoute.Hop(r.LinkSource ?? SessionEndpoints.UnknownMachine, null, null, null));

    /// <summary>行のセッションのうち、最後に確認したセッションの SQL（SQL を取得していないセッションは除く）</summary>
    private static (string? Sql, DateTime? At) LastSqlOf(IEnumerable<ConnectionCountRaw> rows) =>
        rows.Where(r => r.LastSql is not null).MaxBy(r => r.LastSqlAt) is { } r ? (r.LastSql, r.LastSqlAt) : (null, null);

    private static IReadOnlyDictionary<string, string> Open(params (string Key, string Value)[] items) =>
        items.ToDictionary(i => i.Key, i => i.Value);

    /// <summary>「本日〜1ヶ月」の多い順。区別できないものは最後</summary>
    private static List<ConnectionCountNode> Sort(IEnumerable<ConnectionCountNode> nodes) =>
        nodes.OrderBy(n => n.Kind == ConnectionCountKinds.Other).ThenByDescending(n => n.Month1).ThenByDescending(n => n.Month2)
            .ThenBy(n => n.Label, StringComparer.OrdinalIgnoreCase).ToList();

    private static string MachineKey(string? machine) => (machine?.Trim() ?? "").ToUpperInvariant();

    private static IQueryable<TrackedSession> CountTarget(AppDbContext db, int? targetId, string? q, DateTime today)
    {
        var b = Buckets.Create(today);
        var sessions = db.Sessions.AsNoTracking().WhereVisible().Where(s => s.LogonTime >= b.Month2Start);
        if (targetId is { } tid) sessions = sessions.Where(s => s.TargetId == tid);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var p = QueryHelpers.Contains(q.Trim());
            sessions = sessions.Where(s => EF.Functions.Like(s.Machine, p, "\\") || EF.Functions.Like(s.AppName, p, "\\")
                                           || EF.Functions.Like(s.AppDetail, p, "\\") || EF.Functions.Like(s.Program, p, "\\")
                                           || EF.Functions.Like(s.LinkOriginMachine, p, "\\") || EF.Functions.Like(s.LinkOriginApp, p, "\\")
                                           || EF.Functions.Like(s.LinkOriginSource, p, "\\"));
        }
        return sessions;
    }

    /// <summary>集計の単位（<see cref="ConnectionCountsQuery"/> の GROUP BY の列）</summary>
    internal class CountGroupKey
    {
        public string? Machine { get; init; }
        public string? Program { get; init; }
        public string AppName { get; init; } = "";
        public string? LinkSource { get; init; }
        public string? OriginMachine { get; init; }
        public string? LinkOriginApp { get; init; }
        public string? Owner { get; init; }
        public int TargetId { get; init; }
        public string? Route { get; init; }
    }

    /// <summary>
    /// 集計の単位のキー（メモリ上で <see cref="ConnectionCountRaw"/> と最後の SQL を突き合わせる）。
    /// SQL Server は照合順序により大文字小文字・末尾の空白を区別せずにまとめるため、比較は <see cref="GroupKeyComparer"/> で行う
    /// </summary>
    private static string KeyOf(string? machine, string? program, string appName, string? linkSource, string? originMachine,
        string? originApp, string? owner, int targetId, string? route) =>
        string.Join('\u001f', new[] { machine, program, appName, linkSource, originMachine, originApp, owner, targetId.ToString(), route }
            .Select(v => v is null ? "\u0000" : v.TrimEnd(' ')));

    private static StringComparer GroupKeyComparer => StringComparer.OrdinalIgnoreCase;

    private static string KeyOf(CountGroupKey k) =>
        KeyOf(k.Machine, k.Program, k.AppName, k.LinkSource, k.OriginMachine, k.LinkOriginApp, k.Owner, k.TargetId, k.Route);

    private static string KeyOf(ConnectionCountRaw r) =>
        KeyOf(r.Machine, r.Program, r.AppName, r.LinkSource, r.OriginMachine, r.OriginApp, r.Owner, r.TargetId, r.Route);

    /// <summary>集計の単位（DB Link 経由は接続元・接続元の実行ユーザ・経路で分ける）</summary>
    private static IQueryable<IGrouping<CountGroupKey, TrackedSession>> GroupForCount(IQueryable<TrackedSession> sessions) =>
        sessions.GroupBy(s => new CountGroupKey
        {
            Machine = s.Machine,
            Program = s.Program,
            AppName = s.AppName,
            LinkSource = s.LinkOriginApp != null ? s.LinkOriginSource : null,
            OriginMachine = s.LinkOriginApp != null ? s.LinkOriginMachine : null,
            LinkOriginApp = s.LinkOriginApp,
            // 実行ユーザ。DB Link 経由は接続元の実行ユーザ（DB サーバー側の OSUSER ではない）
            Owner = s.LinkOriginApp != null ? s.LinkOriginUser : s.ProcOwner ?? s.OsUser,
            // アプリからの経路（監視対象・DB Link 経由の途中の段）
            TargetId = s.TargetId,
            Route = s.LinkOriginApp != null ? s.LinkOriginRoute : null,
        });

    /// <summary>
    /// 接続アプリ表の集計（端末 × PROGRAM × アプリ × DB Link の接続元）に、グループごとの最後の SQL を付ける。
    /// 最後の SQL を集計の SQL に相関サブクエリで入れると、グループごとに履歴を読み直して非常に遅くなる
    /// （NULL を許すキーの比較になり索引・ハッシュ結合が使えない）ため、<see cref="LastSqlCandidatesAsync"/> で別に取得して
    /// メモリ上で突き合わせる
    /// </summary>
    internal static async Task<List<ConnectionCountRaw>> QueryConnectionCountsAsync(
        AppDbContext db, int? targetId, string? q, DateTime today, CancellationToken ct)
    {
        var raws = await ConnectionCountsQuery(db, targetId, q, today).ToListAsync(ct);
        var lastSql = LatestByKey(await LastSqlCandidatesAsync(db, targetId, q, today, origin: false, ct));
        var originSql = LatestByKey(await LastSqlCandidatesAsync(db, targetId, q, today, origin: true, ct));
        return raws.Select(r => r with
        {
            LastSql = lastSql.GetValueOrDefault(KeyOf(r)),
            OriginSql = r.Linked ? originSql.GetValueOrDefault(KeyOf(r)) : null,
        }).ToList();
    }

    /// <summary>キーごとの最後の SQL：最後に確認したセッション（同時刻は Id の大きいもの）。大文字小文字だけ違うキーはまとめる</summary>
    private static Dictionary<string, string?> LatestByKey(IEnumerable<GroupSql> rows) =>
        rows.GroupBy(KeyOf, GroupKeyComparer)
            .ToDictionary(g => g.Key, g => g.MaxBy(x => (x.LastSeenAt, x.Id))!.Sql, GroupKeyComparer);

    /// <summary>最後の SQL の候補（1 セッション分。キーは <see cref="CountGroupKey"/> と同じ列）</summary>
    internal sealed class GroupSql : CountGroupKey
    {
        public long Id { get; init; }
        public DateTime LastSeenAt { get; init; }
        public string? Sql { get; init; }
    }

    /// <summary>1 回の IN に渡す時刻の数（SQL Server のパラメーター数の上限 2100 より十分少なく）</summary>
    private const int InChunkSize = 500;

    /// <summary>
    /// 最後の SQL の候補。集計の単位ごとに「SQL を取得したセッションを最後に確認した時刻」の最大値を集計で求め、
    /// 最後に確認した時刻がそのいずれかと同じセッションだけを取り出す（各単位の最後のセッションは必ず含まれる）。
    /// <paramref name="origin"/> が true は DB Link 経由の接続元のアプリが実行した SQL
    /// </summary>
    internal static async Task<List<GroupSql>> LastSqlCandidatesAsync(
        AppDbContext db, int? targetId, string? q, DateTime today, bool origin, CancellationToken ct)
    {
        var sessions = LastSqlSessions(db, targetId, q, today, origin);
        var times = await LastSqlTimesQuery(db, targetId, q, today, origin).ToListAsync(ct);
        var list = new List<GroupSql>();
        foreach (var chunk in times.Chunk(InChunkSize))
            list.AddRange(await LastSqlRowsQuery(sessions, chunk, origin).ToListAsync(ct));
        return list;
    }

    private static IQueryable<TrackedSession> LastSqlSessions(AppDbContext db, int? targetId, string? q, DateTime today, bool origin)
    {
        var sessions = CountTarget(db, targetId, q, today);
        return origin
            ? sessions.Where(s => s.LinkOriginApp != null && s.LinkOriginSql != null)
            : sessions.Where(s => s.LastSqlText != null);
    }

    /// <summary>集計の単位ごとの、SQL を取得したセッションを最後に確認した時刻（重複を除く）</summary>
    internal static IQueryable<DateTime> LastSqlTimesQuery(AppDbContext db, int? targetId, string? q, DateTime today, bool origin) =>
        GroupForCount(LastSqlSessions(db, targetId, q, today, origin)).Select(g => g.Max(s => s.LastSeenAt)).Distinct();

    /// <summary>最後に確認した時刻が <paramref name="times"/> のいずれかのセッションの SQL とキー</summary>
    internal static IQueryable<GroupSql> LastSqlRowsQuery(IQueryable<TrackedSession> sessions, IReadOnlyCollection<DateTime> times, bool origin) =>
        sessions.Where(s => times.Contains(s.LastSeenAt))
            .Select(s => new GroupSql
            {
                // 集計（GroupForCount）と同じ列
                Machine = s.Machine,
                Program = s.Program,
                AppName = s.AppName,
                LinkSource = s.LinkOriginApp != null ? s.LinkOriginSource : null,
                OriginMachine = s.LinkOriginApp != null ? s.LinkOriginMachine : null,
                LinkOriginApp = s.LinkOriginApp,
                Owner = s.LinkOriginApp != null ? s.LinkOriginUser : s.ProcOwner ?? s.OsUser,
                TargetId = s.TargetId,
                Route = s.LinkOriginApp != null ? s.LinkOriginRoute : null,
                Id = s.Id,
                LastSeenAt = s.LastSeenAt,
                Sql = origin ? s.LinkOriginSql : s.LastSqlText,
            });

    /// <summary>接続アプリ表の集計の SQL（端末 × PROGRAM × アプリ × DB Link の接続元。最後の SQL の本文は含まない）。木構造はメモリ上で組み立てる</summary>
    internal static IQueryable<ConnectionCountRaw> ConnectionCountsQuery(AppDbContext db, int? targetId, string? q, DateTime today)
    {
        var b = Buckets.Create(today);
        return GroupForCount(CountTarget(db, targetId, q, today))
            .Select(gr => new ConnectionCountRaw(
                gr.Key.Machine, gr.Key.Program, gr.Key.AppName, gr.Key.LinkSource, gr.Key.OriginMachine, gr.Key.LinkOriginApp,
                // 補足は代表値（同じアプリでも補足が複数ある場合は 1 つだけ表示する）
                gr.Max(s => s.AppDetail), gr.Key.Owner,
                gr.Sum(s => s.IsConnected ? 1 : 0), gr.Max(s => s.LastSeenAt),
                gr.Sum(s => s.LogonTime >= b.Today ? 1 : 0),
                gr.Sum(s => s.LogonTime >= b.D1 && s.LogonTime < b.Today ? 1 : 0),
                gr.Sum(s => s.LogonTime >= b.D2 && s.LogonTime < b.D1 ? 1 : 0),
                gr.Sum(s => s.LogonTime >= b.D3 && s.LogonTime < b.D2 ? 1 : 0),
                gr.Sum(s => s.LogonTime >= b.D4 && s.LogonTime < b.D3 ? 1 : 0),
                gr.Sum(s => s.LogonTime >= b.D5 && s.LogonTime < b.D4 ? 1 : 0),
                gr.Sum(s => s.LogonTime >= b.D6 && s.LogonTime < b.D5 ? 1 : 0),
                gr.Sum(s => s.LogonTime >= b.Month1Start ? 1 : 0),
                gr.Sum(s => s.LogonTime >= b.Month2Start && s.LogonTime < b.Month1Start ? 1 : 0),
                // 最後に実行された SQL の本文は QueryConnectionCountsAsync で付ける
                null,
                gr.Max(s => s.LastSqlText != null ? (DateTime?)s.LastSeenAt : null),
                gr.Key.TargetId, gr.Key.Route));
    }

    /// <summary>端末の行の件数（監視対象 × 端末 × 日。DB Link 経由も DB サーバーの端末として数える）</summary>
    internal static IQueryable<MachineDay> MachineDaysQuery(AppDbContext db, int? targetId, string? q, DateTime today) =>
        CountTarget(db, targetId, q, today)
            .GroupBy(s => new { s.TargetId, s.Machine, Day = s.LogonTime.Date })
            .Select(g => new MachineDay(g.Key.TargetId, g.Key.Machine, g.Key.Day, g.Count()));

    /// <summary>接続数表の期間区分</summary>
    internal sealed record Buckets(DateTime Today, DateTime D1, DateTime D2, DateTime D3, DateTime D4, DateTime D5, DateTime D6,
        DateTime Month1Start, DateTime Month2Start)
    {
        public static Buckets Create(DateTime today) => new(
            today, today.AddDays(-1), today.AddDays(-2), today.AddDays(-3), today.AddDays(-4), today.AddDays(-5), today.AddDays(-6),
            // 本日〜1ヶ月：1ヶ月前の同日以降（本日を含む）／1ヶ月〜2ヶ月：その前の1ヶ月
            today.AddMonths(-1), today.AddMonths(-2));

        /// <summary>列（画面の列のキー・期間）。終了は含まない</summary>
        public IReadOnlyList<(string Key, DateTime Start, DateTime End)> Periods =>
        [
            ("today", Today, Today.AddDays(1)), ("d1", D1, Today), ("d2", D2, D1), ("d3", D3, D2), ("d4", D4, D3),
            ("d5", D5, D4), ("d6", D6, D5), ("month1", Month1Start, Today.AddDays(1)), ("month2", Month2Start, Month1Start),
        ];

        /// <summary>日ごとの件数を列ごとに合計する（<see cref="Periods"/> の順）</summary>
        public int[] Sum(IEnumerable<(DateTime Day, int Count)> days)
        {
            var periods = Periods;
            var v = new int[periods.Count];
            foreach (var (day, count) in days)
                for (var i = 0; i < periods.Count; i++)
                    if (day >= periods[i].Start && day < periods[i].End) v[i] += count;
            return v;
        }
    }
}
