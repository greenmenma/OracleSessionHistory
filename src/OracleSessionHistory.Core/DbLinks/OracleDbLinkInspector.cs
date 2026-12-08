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

        // SQL・関数が DB Link と関係するかの照合に使う DB Link とシノニム。
        // DB Link を選んでいればその DB Link だけ（利用元のセッションが別の DB 向けの DB Link も使う場合に、その関数・SQL を紐付けない）。
        // 選んでいなければ接続元 DB のすべての DB Link
        var dictionary = await LoadDictionaryAsync(conn, source.ConnectionString, warnings, ct);
        var synonyms = dictionary.Synonyms;
        IReadOnlySet<string>? restrict = source.SelectedLinks.Count > 0
            ? source.SelectedLinks.Select(DbLinkSqlMatcher.ShortName).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var linkSynonyms = synonyms.Where(x => restrict is null || restrict.Contains(DbLinkRelevance.RefLinkShortName(x.DbLink))).ToList();
        var context = new RelevanceContext(
            restrict ?? dictionary.LinkNames.Select(DbLinkSqlMatcher.ShortName).ToHashSet(StringComparer.OrdinalIgnoreCase),
            linkSynonyms.Select(x => x.Name.ToUpperInvariant()).ToHashSet(),
            linkSynonyms.Select(x => (x.Owner.ToUpperInvariant(), x.Name.ToUpperInvariant())).ToHashSet(),
            restrict);

        if (source.SelectedLinks.Count == 0) return new DbLinkUsageResult(await AddDetailsAsync(conn, source.ConnectionString, result, context, warnings, ct), warnings, hosts);

        if ((await MissingViewsAsync(conn, [SqlAreaView], ct)).Count > 0)
        {
            warnings.Add($"SQL 一致: {SqlAreaView} を参照できないため、SQL テキストでの検索を行いません（ORA-00942）。{GrantHint([SqlAreaView], conn)}");
            return new DbLinkUsageResult(await AddDetailsAsync(conn, source.ConnectionString, result, context, warnings, ct), warnings, hosts);
        }

        // ---- 2. SQL テキスト一致（@DBLINK またはそれを参照するシノニム） ----
        foreach (var link in source.SelectedLinks)
        {
            var shortName = DbLinkSqlMatcher.ShortName(link);
            var synNames = synonyms
                .Where(s => DbLinkRelevance.RefLinkShortName(s.DbLink) == shortName)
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
                return matchType is null ? null : Map(r, link, matchType) with { SqlRefersLink = DbLinkRelevance.RefersSelectedLink(text, context.Restrict) };
            }, ct, 60, prms);
            result.AddRange(rows.OfType<ObservedLinkUsage>());
        }

        return new DbLinkUsageResult(await AddDetailsAsync(conn, source.ConnectionString, result, context, warnings, ct), warnings, hosts);
    }

    /// <summary>SQL・関数が DB Link と関係するかの照合に使う名前</summary>
    /// <param name="Restrict">DB Link 接続元で選んだ DB Link（短い名前）。null は選んでいない（すべての DB Link）</param>
    private sealed record RelevanceContext(
        IReadOnlySet<string> LinkShortNames, IReadOnlySet<string> SynonymNames, IReadOnlySet<(string Owner, string Name)> LinkSynonyms,
        IReadOnlySet<string>? Restrict);

    /// <summary>依存関係をたどる深さ（関数 → パッケージ → ビュー → シノニム → … ）</summary>
    private const int MaxDependencyDepth = 6;
    private const int MaxDependencyObjects = 1000;

    /// <summary>ディクショナリ（DB Link・シノニム・依存関係）を読み直す間隔。ほとんど変わらないため、30 秒ごとの取得のたびには読まない</summary>
    private static readonly TimeSpan DictionaryCacheDuration = TimeSpan.FromMinutes(10);

    private sealed record DictionaryCache(DateTime Expires, List<(string Owner, string Name, string DbLink)> Synonyms, List<string> LinkNames);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DictionaryCache> _dictionaries = new();

    /// <summary>オブジェクトごとの参照先（依存関係とトリガー）。キーは（接続文字列, 所有者, 名前）</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string, string, string), (DateTime Expires, List<PlsqlDependency> Edges)> _edges = new();

    /// <summary>
    /// 利用元に付加情報を付ける（失敗しても警告にとどめ、利用元の記録は続ける）：
    /// ・実行中の PL/SQL の名前（dba_procedures）。依存関係（dba_dependencies）で DB Link を使うと確認できたものだけ残す
    /// ・SQL（実行中／直前）。DB Link・シノニム・DB Link を使う関数を参照するものだけ残し、Oracle 内部の SQL（監査等）は除く
    /// DB Link のセッションは文の実行後もつながったままのため、利用元がその時に実行している SQL・関数は DB Link と無関係なことがある
    /// </summary>
    private async Task<List<ObservedLinkUsage>> AddDetailsAsync(OracleConnection conn, string connectionString, List<ObservedLinkUsage> rows, RelevanceContext context,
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
            ? await LoadLinkUsersAsync(conn, connectionString, objects.Values.Distinct().ToList(), context, warnings, ct)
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
            var picked = DbLinkRelevance.PickSql(
                new[] { r.SqlId, r.PrevSqlId }.OfType<string>().Select(id => texts.TryGetValue(id, out var t) ? ((string?)id, (string?)t.Text, t.Schema) : ((string?)id, (string?)null, (string?)null)),
                r.Username, context.LinkShortNames, context.SynonymNames, [entry, current]);
            return r with
            {
                PlsqlEntry = entry, PlsqlCurrent = current, SqlId = picked?.Id, SqlText = picked?.Text,
                SqlRefersLink = DbLinkRelevance.RefersSelectedLink(picked?.Text, context.Restrict),
            };
        }).ToList();

        // 名前が分からない（権限が無い等）場合はオブジェクト ID で表示する
        string NameOf((long Obj, int Sub) id) =>
            names.GetValueOrDefault(id) ?? names.GetValueOrDefault((id.Obj, 0)) ?? names.GetValueOrDefault((id.Obj, 1)) ?? $"OBJECT_ID={id.Obj}";
    }

    /// <summary>
    /// 指定したオブジェクトから参照先（dba_dependencies と、参照する表のトリガー dba_triggers）をたどり、
    /// 対象の DB Link を使うオブジェクトを返す（<see cref="DbLinkRelevance.LinkUsers"/>）。
    /// 依存関係を参照できなければ警告にとどめ、空（関数を経路に出さない）を返す
    /// </summary>
    private async Task<HashSet<(string Owner, string Name)>> LoadLinkUsersAsync(OracleConnection conn, string connectionString,
        List<(string Owner, string Name)> start, RelevanceContext context, List<string> warnings, CancellationToken ct)
    {
        var deps = new List<PlsqlDependency>();
        var visited = new HashSet<(string, string)>(start);
        var frontier = start;
        try
        {
            for (var depth = 0; depth < MaxDependencyDepth && frontier.Count > 0; depth++)
            {
                var found = await LoadEdgesAsync(conn, connectionString, frontier, warnings, ct);
                if (found is null) return [];
                deps.AddRange(found);
                // 次はローカルの参照先（ビュー・関数・パッケージ・シノニム・トリガー等）をたどる。
                // リモートの参照先はそれ自体が DB Link の利用。SYS のもの（DBMS_* 等）はたどらない
                var next = found.Where(d => string.IsNullOrWhiteSpace(d.RefLink) && d.RefOwner.Length > 0 && d.RefOwner != "SYS")
                    .Select(d => (d.RefOwner, d.RefName))
                    .Where(x => !visited.Contains(x))
                    .Distinct()
                    .ToList();
                if (visited.Count + next.Count > MaxDependencyObjects)
                {
                    warnings.Add($"関数の依存関係: 参照先が多いため {MaxDependencyObjects} 件でたどるのを打ち切りました（DB Link を使う関数を表示できない場合があります）");
                    next = next.Take(Math.Max(0, MaxDependencyObjects - visited.Count)).ToList();
                }
                visited.UnionWith(next);
                frontier = next;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            warnings.Add($"関数の依存関係: {ex.Message}");
            return [];
        }
        return DbLinkRelevance.LinkUsers(deps, context.LinkSynonyms, context.Restrict);
    }

    /// <summary>
    /// オブジェクトの参照先（依存関係と、表・ビューのトリガー）。<see cref="DictionaryCacheDuration"/> の間は前回の値を使う。
    /// 依存関係のビューを参照できなければ null（警告を出す）
    /// </summary>
    private async Task<List<PlsqlDependency>?> LoadEdgesAsync(OracleConnection conn, string connectionString, List<(string Owner, string Name)> objects,
        List<string> warnings, CancellationToken ct)
    {
        var now = DateTime.Now;
        var result = new List<PlsqlDependency>();
        var missing = new List<(string Owner, string Name)>();
        foreach (var o in objects)
        {
            if (_edges.TryGetValue((connectionString, o.Owner, o.Name), out var c) && c.Expires > now) result.AddRange(c.Edges);
            else missing.Add(o);
        }
        if (missing.Count == 0) return result;

        var found = await QueryByObjectsAsync(conn, missing, ["dba_dependencies", "all_dependencies"], "owner", "name",
            "select owner, name, referenced_owner, referenced_name, referenced_type, referenced_link_name from {0} where {1}",
            r => new PlsqlDependency(r.Str("owner")!.ToUpperInvariant(), r.Str("name")!.ToUpperInvariant(),
                (r.Str("referenced_owner") ?? "").ToUpperInvariant(), (r.Str("referenced_name") ?? "").ToUpperInvariant(),
                (r.Str("referenced_type") ?? "").ToUpperInvariant(), r.Str("referenced_link_name")), ct);
        if (found is null)
        {
            warnings.Add($"関数の依存関係: dba_dependencies を参照できないため、DB Link を使った関数を表示しません。{GrantHint(["dba_dependencies"], conn)}");
            return null;
        }
        // 表・ビューに INSERT 等をすると、そのトリガーが実行される（トリガーが DB Link を使う場合）。トリガーは見られなくても続ける
        List<PlsqlDependency> triggers;
        try
        {
            triggers = await QueryByObjectsAsync(conn, missing, ["dba_triggers", "all_triggers"], "table_owner", "table_name",
                "select owner, trigger_name, table_owner, table_name from {0} where status = 'ENABLED' and ({1})",
                r => new PlsqlDependency((r.Str("table_owner") ?? "").ToUpperInvariant(), (r.Str("table_name") ?? "").ToUpperInvariant(),
                    r.Str("owner")!.ToUpperInvariant(), r.Str("trigger_name")!.ToUpperInvariant(), "TRIGGER", null), ct) ?? [];
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            warnings.Add($"トリガー: {ex.Message}");
            triggers = [];
        }

        var expires = now + DictionaryCacheDuration;
        var edges = found.Concat(triggers).ToList();
        foreach (var o in missing)
            _edges[(connectionString, o.Owner, o.Name)] = (expires, edges.Where(e => e.Owner == o.Owner && e.Name == o.Name).ToList());
        // 期限切れを掃除する（DB Link 接続元の数 × 関数の数程度なので、取得のたびでよい）
        foreach (var k in _edges.Where(x => x.Value.Expires <= now).Select(x => x.Key).ToList()) _edges.TryRemove(k, out _);
        result.AddRange(edges);
        return result;
    }

    /// <summary>
    /// （所有者, 名前）の組で絞って照会する。最初のビューが ORA-00942 なら次のビューで再試行し、どれも参照できなければ null
    /// </summary>
    /// <param name="sql">{0} にビュー名、{1} に条件が入る</param>
    private static async Task<List<T>?> QueryByObjectsAsync<T>(OracleConnection conn, List<(string Owner, string Name)> objects, string[] views,
        string ownerColumn, string nameColumn, string sql, Func<System.Data.IDataRecord, T> map, CancellationToken ct)
    {
        foreach (var view in views)
        {
            try
            {
                var list = new List<T>();
                foreach (var chunk in objects.Chunk(100))
                {
                    var cond = string.Join(" or ", chunk.Select((_, i) => $"({ownerColumn} = :w{i} and {nameColumn} = :n{i})"));
                    var prms = chunk.SelectMany((o, i) => new[] { new OracleParameter($"w{i}", o.Owner), new OracleParameter($"n{i}", o.Name) }).ToArray();
                    list.AddRange(await OracleDb.QueryAsync(conn, string.Format(sql, view, cond), map, ct, 30, prms));
                }
                return list;
            }
            catch (OracleException ex) when (ex.Number == 942)
            {
                // 権限が無ければ all_* で再試行（接続ユーザーから見える分だけ）
            }
        }
        return null;
    }

    /// <summary>
    /// 接続元 DB の DB Link とそれを指すシノニム。<see cref="DictionaryCacheDuration"/> の間は前回の値を使う。
    /// 読めなくても警告にとどめ、利用元の特定は続ける（照合に使う名前が減るだけ）
    /// </summary>
    private async Task<DictionaryCache> LoadDictionaryAsync(OracleConnection conn, string connectionString, List<string> warnings, CancellationToken ct)
    {
        var now = DateTime.Now;
        if (_dictionaries.TryGetValue(connectionString, out var cached) && cached.Expires > now) return cached;

        var ok = true;
        List<(string Owner, string Name, string DbLink)> synonyms = [];
        List<string> links = [];
        try
        {
            synonyms = await LoadSynonymsAsync(conn, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            warnings.Add($"シノニム: {ex.Message}");
            ok = false;
        }
        try
        {
            links = await LoadLinkNamesAsync(conn, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            warnings.Add($"DB Link 一覧: {ex.Message}");
            ok = false;
        }
        var result = new DictionaryCache(now + DictionaryCacheDuration, synonyms, links);
        // 接続文字列が変わった（パスワード変更等）古いキーが残らないよう、期限切れを掃除する
        foreach (var k in _dictionaries.Where(x => x.Value.Expires <= now).Select(x => x.Key).ToList()) _dictionaries.TryRemove(k, out _);
        // 読めなかった場合は次の取得で読み直す
        if (ok) _dictionaries[connectionString] = result;
        return result;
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
