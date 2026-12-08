using Oracle.ManagedDataAccess.Client;
using OracleSessionHistory.Core.Collection;
using OracleSessionHistory.Core.Collection.Oracle;
using OracleSessionHistory.Core.Entities;

namespace OracleSessionHistory.Core.DbLinks;

public sealed class OracleDbLinkInspector : IDbLinkInspector
{
    public string Provider => SourceProviders.Oracle;

    private const int MaxSynonymPatterns = 100;

    private const string SessionColumns = """
        s.inst_id, s.sid, s.serial# as serial, s.logon_time, s.username, s.schemaname, s.osuser, s.machine,
        s.terminal, s.program, s.module, s.action, s.process, p.spid, s.prev_sql_id,
        s.plsql_entry_object_id, s.plsql_entry_subprogram_id, s.plsql_object_id, s.plsql_subprogram_id
        """;

    public async Task<IReadOnlyList<DbLinkInfo>> ListLinksAsync(string connectionString, CancellationToken ct)
    {
        await using var conn = await OracleDb.OpenAsync(connectionString, ct);
        foreach (var view in new[] { "dba_db_links", "all_db_links" })
        {
            try
            {
                return await OracleDb.QueryAsync(conn,
                    $"select owner, db_link, username, host, created from {view} order by owner, db_link",
                    r => new DbLinkInfo(r.Str("owner")!, r.Str("db_link")!, r.Str("username"), r.Str("host"), r.Date("created")), ct);
            }
            catch (OracleException ex) when (ex.Number == 942)
            {
                // 権限が無ければ all_db_links で再試行
            }
        }
        return [];
    }

    /// <summary>利用元の特定に必須のビュー（参照できなければエラー）</summary>
    private static readonly string[] RequiredViews = ["gv$session", "gv$process"];

    /// <summary>SQL 一致に使うビュー（参照できなければ警告にとどめ、プロセス一致は続ける）</summary>
    private const string SqlAreaView = "gv$sqlarea";

    public async Task<DbLinkUsageResult> FindUsagesAsync(LinkSource source, IReadOnlyCollection<string> processIds, CancellationToken ct)
    {
        await using var conn = await OracleDb.OpenAsync(source.ConnectionString, ct);
        var result = new List<ObservedLinkUsage>();
        var warnings = new List<string>();

        // 権限不足（ORA-00942）のとき、どのビューが足りないか分かるように先に確認する
        var missing = await MissingViewsAsync(conn, RequiredViews, ct);
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"接続元 DB で {string.Join(", ", missing)} を参照できません（ORA-00942: 表またはビューが存在しません）。" +
                $"接続ユーザーに権限を付与してください: {GrantHint(missing, conn)}");

        // 接続元 DB のサーバー名（プロセス一致で、別のサーバーからの同じ SPID に紐付けないよう MACHINE と照合する）
        var hostRows = await OracleDb.TryQueryAsync(conn, "select distinct host_name from gv$instance",
            r => r.Str("host_name"), warnings, "接続元 DB のサーバー名", ct);
        IReadOnlyList<string>? hosts = hostRows.OfType<string>().ToList() is { Count: > 0 } h ? h : null;

        // ---- 1. プロセス ID 一致（監視対象側 gv$session.process = 接続元 gv$process.spid） ----
        if (processIds.Count > 0)
        {
            var ids = processIds.Distinct().Take(500).ToList();
            var binds = ids.Select((_, i) => $":s{i}");
            var sql = $"""
                select {SessionColumns}, s.sql_id, null as sql_text
                  from gv$session s
                  join gv$process p on p.inst_id = s.inst_id and p.addr = s.paddr
                 where s.type = 'USER' and p.spid in ({string.Join(",", binds)})
                """;
            var prms = ids.Select((v, i) => new OracleParameter($"s{i}", v)).ToArray();
            result.AddRange(await OracleDb.QueryAsync(conn, sql, r => Map(r, DbLinkMatchTypes.ProcessOnlyLinkName, DbLinkMatchTypes.Process), ct, 30, prms));
        }

        // SQL・関数が DB Link と関係するかの照合に使う（接続元 DB のすべての DB Link と、DB Link を指すシノニム）
        var synonyms = await LoadSynonymsAsync(conn, ct);
        var context = new RelevanceContext(
            (await LoadLinkNamesAsync(conn, ct)).Concat(source.SelectedLinks).Select(DbLinkSqlMatcher.ShortName).ToHashSet(StringComparer.OrdinalIgnoreCase),
            synonyms.Select(s => s.Name.ToUpperInvariant()).ToHashSet(),
            synonyms.Select(s => (s.Owner.ToUpperInvariant(), s.Name.ToUpperInvariant())).ToHashSet());

        if (source.SelectedLinks.Count == 0) return new DbLinkUsageResult(await AddDetailsAsync(conn, result, context, warnings, ct), warnings, hosts);

        if ((await MissingViewsAsync(conn, [SqlAreaView], ct)).Count > 0)
        {
            warnings.Add($"SQL 一致: {SqlAreaView} を参照できないため、SQL テキストでの検索を行いません（ORA-00942）。{GrantHint([SqlAreaView], conn)}");
            return new DbLinkUsageResult(await AddDetailsAsync(conn, result, context, warnings, ct), warnings, hosts);
        }

        // ---- 2. SQL テキスト一致（@DBLINK またはそれを参照するシノニム） ----
        foreach (var link in source.SelectedLinks)
        {
            var shortName = DbLinkSqlMatcher.ShortName(link);
            var synNames = synonyms
                .Where(s => DbLinkSqlMatcher.ShortName("X." + s.DbLink) == shortName)
                .Select(s => s.Name.ToUpperInvariant())
                .Distinct()
                .Take(MaxSynonymPatterns)
                .ToList();

            var patterns = new List<string> { $"%@{shortName}%", $"%@\"{shortName}%" };
            patterns.AddRange(synNames.Select(n => $"%{n}%"));
            var where = string.Join(" or ", patterns.Select((_, i) => $"upper(a.sql_fulltext) like :p{i}"));

            // セッションが現在または直前に実行した SQL に絞って検索する（共有プール全体を走査しない）
            var sql = $"""
                select {SessionColumns}, a.sql_id, dbms_lob.substr(a.sql_fulltext, 4000, 1) as sql_text
                  from gv$session s
                  join gv$process p on p.inst_id = s.inst_id and p.addr = s.paddr
                  join gv$sqlarea a on a.inst_id = s.inst_id and a.sql_id in (s.sql_id, s.prev_sql_id)
                 where s.type = 'USER'
                   and not (s.inst_id = sys_context('USERENV', 'INSTANCE') and s.sid = sys_context('USERENV', 'SID'))
                   and ({where})
                """;
            var prms = patterns.Select((v, i) => new OracleParameter($"p{i}", v)).ToArray();
            var rows = await OracleDb.QueryAsync(conn, sql, r =>
            {
                var text = r.Str("sql_text");
                var matchType = DbLinkSqlMatcher.ReferencesLink(text, shortName) ? DbLinkMatchTypes.Sql
                    : synNames.Any(n => DbLinkSqlMatcher.ReferencesWord(text, n)) ? DbLinkMatchTypes.Synonym
                    : null;
                return matchType is null ? null : Map(r, link, matchType);
            }, ct, 60, prms);
            result.AddRange(rows.OfType<ObservedLinkUsage>());
        }

        return new DbLinkUsageResult(await AddDetailsAsync(conn, result, context, warnings, ct), warnings, hosts);
    }

    /// <summary>SQL・関数が DB Link と関係するかの照合に使う名前</summary>
    private sealed record RelevanceContext(
        IReadOnlySet<string> LinkShortNames, IReadOnlySet<string> SynonymNames, IReadOnlySet<(string Owner, string Name)> LinkSynonyms);

    /// <summary>依存関係をたどる深さ（関数 → パッケージ → ビュー → シノニム 程度）</summary>
    private const int MaxDependencyDepth = 4;
    private const int MaxDependencyObjects = 500;

    /// <summary>
    /// 利用元に付加情報を付ける（失敗しても警告にとどめ、利用元の記録は続ける）：
    /// ・実行中の PL/SQL の名前（dba_procedures）。依存関係（dba_dependencies）で DB Link を使うと確認できたものだけ残す
    /// ・SQL（実行中／直前）。DB Link・シノニム・DB Link を使う関数を参照するものだけ残し、Oracle 内部の SQL（監査等）は除く
    /// DB Link のセッションは文の実行後もつながったままのため、利用元がその時に実行している SQL・関数は DB Link と無関係なことがある
    /// </summary>
    private static async Task<List<ObservedLinkUsage>> AddDetailsAsync(OracleConnection conn, List<ObservedLinkUsage> rows, RelevanceContext context,
        List<string> warnings, CancellationToken ct)
    {
        if (rows.Count == 0) return rows;

        // ---- PL/SQL のオブジェクト（名前と所有者） ----
        var ids = rows.SelectMany(r => new[] { r.PlsqlEntryId, r.PlsqlCurrentId }).OfType<(long, int)>().Select(x => x.Item1).Distinct().Take(500).ToList();
        var names = new Dictionary<(long, int), string>();
        var objects = new Dictionary<long, (string Owner, string Name)>();
        if (ids.Count > 0)
        {
            var binds = string.Join(",", ids.Select((_, i) => $":o{i}"));
            List<(long Obj, int Sub, string? Owner, string? Object, string Name)>? found = null;
            foreach (var view in new[] { "dba_procedures", "all_procedures" })
            {
                try
                {
                    found = await OracleDb.QueryAsync(conn,
                        $"select object_id, subprogram_id, owner, object_name, procedure_name from {view} where object_id in ({binds})",
                        r => (Obj: r.LongN("object_id") ?? 0, Sub: r.IntN("subprogram_id") ?? 0, Owner: r.Str("owner"), Object: r.Str("object_name"),
                            Name: string.Join(".", new[] { r.Str("owner"), r.Str("object_name"), r.Str("procedure_name") }.Where(x => !string.IsNullOrEmpty(x)))),
                        ct, 30, ids.Select((v, i) => new OracleParameter($"o{i}", v)).ToArray());
                    break;
                }
                catch (OracleException ex) when (ex.Number == 942)
                {
                    // 権限が無ければ all_procedures で再試行（接続ユーザーから見える分だけ）
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    warnings.Add($"関数名: {ex.Message}");
                    break;
                }
            }
            if (found is null && !warnings.Any(w => w.StartsWith("関数名")))
                warnings.Add($"関数名: dba_procedures を参照できないため、DB Link を使った関数を表示しません。{GrantHint(["dba_procedures"], conn)}");
            foreach (var f in found ?? [])
            {
                names.TryAdd((f.Obj, f.Sub), f.Name);
                if (f.Owner is not null && f.Object is not null) objects.TryAdd(f.Obj, (f.Owner.ToUpperInvariant(), f.Object.ToUpperInvariant()));
            }
        }

        // ---- DB Link を使うオブジェクト（依存関係をたどる） ----
        var linkUsers = objects.Count > 0
            ? await LoadLinkUsersAsync(conn, objects.Values.Distinct().ToList(), context.LinkSynonyms, warnings, ct)
            : [];

        var plsql = rows.Select(r => DbLinkRelevance.KeepLinkPlsql(
            r.PlsqlEntryId is { } e ? NameOf(e) : null, r.PlsqlEntryId is { } eo && objects.TryGetValue(eo.ObjectId, out var eObj) ? eObj : null,
            r.PlsqlCurrentId is { } c ? NameOf(c) : null, r.PlsqlCurrentId is { } co && objects.TryGetValue(co.ObjectId, out var cObj) ? cObj : null,
            linkUsers)).ToList();

        // ---- SQL テキスト（SQL 一致の行は DB Link を参照する SQL を持っている。それ以外は実行中・直前の SQL から探す） ----
        var sqlIds = rows.Where(r => r.SqlText is null).SelectMany(r => new[] { r.SqlId, r.PrevSqlId }).OfType<string>().Distinct().Take(500).ToList();
        var texts = new Dictionary<string, (string Text, string? Schema)>();
        if (sqlIds.Count > 0)
        {
            var binds = string.Join(",", sqlIds.Select((_, i) => $":q{i}"));
            try
            {
                foreach (var t in await OracleDb.QueryAsync(conn,
                             $"select sql_id, parsing_schema_name, dbms_lob.substr(sql_fulltext, 4000, 1) as sql_text from gv$sqlarea where sql_id in ({binds})",
                             r => (Id: r.Str("sql_id")!, Text: r.Str("sql_text"), Schema: r.Str("parsing_schema_name")), ct, 30,
                             sqlIds.Select((v, i) => new OracleParameter($"q{i}", v)).ToArray()))
                    if (t.Text is not null) texts.TryAdd(t.Id, (t.Text, t.Schema));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                warnings.Add($"SQLテキスト: {ex.Message}");
            }
        }

        return rows.Select((r, i) =>
        {
            var (entry, current) = plsql[i];
            if (r.SqlText is not null) return r with { PlsqlEntry = entry, PlsqlCurrent = current };
            // 実行中の SQL、無ければ直前の SQL のうち、DB Link と関係するもの
            var related = new[] { r.SqlId, r.PrevSqlId }.OfType<string>()
                .Select(id => texts.TryGetValue(id, out var t) ? (Id: id, t.Text, t.Schema) : default)
                .FirstOrDefault(t => t.Id is not null && !SqlTextRules.IsInternal(t.Schema, t.Text, r.Username)
                                     && DbLinkRelevance.IsSqlRelated(t.Text, context.LinkShortNames, context.SynonymNames, [entry, current]));
            return r with { PlsqlEntry = entry, PlsqlCurrent = current, SqlId = related.Id, SqlText = related.Text };
        }).ToList();

        // 名前が分からない（権限が無い等）場合はオブジェクト ID で表示する
        string NameOf((long Obj, int Sub) id) =>
            names.GetValueOrDefault(id) ?? names.GetValueOrDefault((id.Obj, 0)) ?? names.GetValueOrDefault((id.Obj, 1)) ?? $"OBJECT_ID={id.Obj}";
    }

    /// <summary>
    /// 指定したオブジェクトから依存関係（dba_dependencies）をたどり、DB Link を使うオブジェクトを返す（<see cref="DbLinkRelevance.LinkUsers"/>）。
    /// 参照できなければ警告にとどめ、空（関数を経路に出さない）を返す
    /// </summary>
    private static async Task<HashSet<(string Owner, string Name)>> LoadLinkUsersAsync(OracleConnection conn, List<(string Owner, string Name)> start,
        IReadOnlySet<(string Owner, string Name)> linkSynonyms, List<string> warnings, CancellationToken ct)
    {
        var deps = new List<PlsqlDependency>();
        var visited = new HashSet<(string, string)>(start);
        var frontier = start;
        foreach (var view in new[] { "dba_dependencies", "all_dependencies" })
        {
            try
            {
                for (var depth = 0; depth < MaxDependencyDepth && frontier.Count > 0; depth++)
                {
                    var found = new List<PlsqlDependency>();
                    foreach (var chunk in frontier.Chunk(100))
                    {
                        var cond = string.Join(" or ", chunk.Select((_, i) => $"(owner = :w{i} and name = :n{i})"));
                        var prms = chunk.SelectMany((o, i) => new[] { new OracleParameter($"w{i}", o.Owner), new OracleParameter($"n{i}", o.Name) }).ToArray();
                        found.AddRange(await OracleDb.QueryAsync(conn,
                            $"select owner, name, referenced_owner, referenced_name, referenced_type, referenced_link_name from {view} where {cond}",
                            r => new PlsqlDependency(r.Str("owner")!.ToUpperInvariant(), r.Str("name")!.ToUpperInvariant(),
                                (r.Str("referenced_owner") ?? "").ToUpperInvariant(), (r.Str("referenced_name") ?? "").ToUpperInvariant(),
                                (r.Str("referenced_type") ?? "").ToUpperInvariant(), r.Str("referenced_link_name")),
                            ct, 30, prms));
                    }
                    deps.AddRange(found);
                    // 次はローカルの参照先（ビュー・関数・パッケージ・シノニム等）をたどる。リモートの参照先はそれ自体が DB Link の利用
                    frontier = found.Where(d => string.IsNullOrWhiteSpace(d.RefLink) && d.RefOwner.Length > 0 && d.RefOwner != "SYS")
                        .Select(d => (d.RefOwner, d.RefName))
                        .Where(visited.Add)
                        .Take(Math.Max(0, MaxDependencyObjects - visited.Count))
                        .ToList();
                }
                return DbLinkRelevance.LinkUsers(deps, linkSynonyms);
            }
            catch (OracleException ex) when (ex.Number == 942)
            {
                // 権限が無ければ all_dependencies で再試行（接続ユーザーから見える分だけ）
                deps.Clear();
                visited = new HashSet<(string, string)>(start);
                frontier = start;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                warnings.Add($"関数の依存関係: {ex.Message}");
                return [];
            }
        }
        warnings.Add($"関数の依存関係: dba_dependencies を参照できないため、DB Link を使った関数を表示しません。{GrantHint(["dba_dependencies"], conn)}");
        return [];
    }

    /// <summary>接続元 DB の DB Link の名前（OWNER.DB_LINK）。参照できなければ空</summary>
    private static async Task<List<string>> LoadLinkNamesAsync(OracleConnection conn, CancellationToken ct)
    {
        foreach (var view in new[] { "dba_db_links", "all_db_links" })
        {
            try
            {
                return (await OracleDb.QueryAsync(conn, $"select owner, db_link from {view}", r => $"{r.Str("owner")}.{r.Str("db_link")}", ct)).ToList();
            }
            catch (OracleException ex) when (ex.Number == 942)
            {
            }
        }
        return [];
    }

    /// <summary>参照できない（ORA-00942）ビューを返す。行は読まないため負荷は無い</summary>
    private static async Task<List<string>> MissingViewsAsync(OracleConnection conn, IEnumerable<string> views, CancellationToken ct)
    {
        var missing = new List<string>();
        foreach (var view in views)
        {
            try
            {
                await OracleDb.QueryAsync(conn, $"select 1 from {view} where 1 = 0", _ => 0, ct);
            }
            catch (OracleException ex) when (ex.Number == 942)
            {
                missing.Add(view);
            }
        }
        return missing;
    }

    /// <summary>付与が必要な GRANT 文（gv$xxx の実体は sys.gv_$xxx）</summary>
    internal static string GrantHint(IEnumerable<string> views, OracleConnection conn)
    {
        var user = new OracleConnectionStringBuilder(conn.ConnectionString).UserID;
        if (string.IsNullOrWhiteSpace(user)) user = "<接続ユーザー>";
        return string.Join(" ", views.Select(v => $"GRANT SELECT ON sys.{v.Replace("v$", "v_$")} TO {user};"));
    }

    private static async Task<List<(string Owner, string Name, string DbLink)>> LoadSynonymsAsync(OracleConnection conn, CancellationToken ct)
    {
        foreach (var view in new[] { "dba_synonyms", "all_synonyms" })
        {
            try
            {
                return await OracleDb.QueryAsync(conn,
                    $"select owner, synonym_name, db_link from {view} where db_link is not null",
                    r => (r.Str("owner")!, r.Str("synonym_name")!, r.Str("db_link")!), ct);
            }
            catch (OracleException ex) when (ex.Number == 942)
            {
            }
        }
        return [];
    }

    private static ObservedLinkUsage Map(System.Data.IDataRecord r, string link, string matchType) => new()
    {
        DbLinkName = link,
        MatchType = matchType,
        InstId = r.Int("inst_id"),
        Sid = r.Int("sid"),
        Serial = r.Int("serial"),
        LogonTime = r.Date("logon_time"),
        Username = r.Str("username"),
        SchemaName = r.Str("schemaname"),
        OsUser = r.Str("osuser"),
        Machine = r.Str("machine"),
        Terminal = r.Str("terminal"),
        Program = r.Str("program"),
        Module = r.Str("module"),
        Action = r.Str("action"),
        ServerProcess = r.Str("spid"),
        ClientProcess = r.Str("process"),
        SqlId = r.Str("sql_id"),
        PrevSqlId = r.Str("prev_sql_id"),
        SqlText = r.Str("sql_text"),
        PlsqlEntryId = PlsqlId(r, "plsql_entry_object_id", "plsql_entry_subprogram_id"),
        PlsqlCurrentId = PlsqlId(r, "plsql_object_id", "plsql_subprogram_id"),
    };

    private static (long, int)? PlsqlId(System.Data.IDataRecord r, string obj, string sub) =>
        r.LongN(obj) is { } o and > 0 ? (o, r.IntN(sub) ?? 0) : null;
}
