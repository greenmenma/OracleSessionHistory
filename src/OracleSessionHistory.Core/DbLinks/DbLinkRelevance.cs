using OracleSessionHistory.Core.Collection;

namespace OracleSessionHistory.Core.DbLinks;

/// <summary>接続元 DB の依存関係（dba_dependencies の 1 行）。名前は大文字</summary>
/// <param name="RefLink">参照先の DB Link（リモートのオブジェクトを参照している場合）</param>
public sealed record PlsqlDependency(string Owner, string Name, string RefOwner, string RefName, string RefType, string? RefLink);

/// <summary>
/// DB Link 利用元のセッションで観測した SQL・PL/SQL が、DB Link と関係するかを判定する（純粋関数）。
/// DB Link のセッションは文の実行が終わってもつながったままのため、利用元のセッションがその時に実行している SQL・関数は
/// DB Link と無関係なことがある。関係が確認できたものだけを経路に使う。
/// </summary>
public static class DbLinkRelevance
{
    /// <summary>
    /// SQL が DB Link（@LINK）・DB Link を指すシノニム・DB Link を使う関数（パッケージ・関数の名前）のいずれかを参照しているか
    /// </summary>
    /// <param name="linkShortNames">DB Link の短い名前（<see cref="DbLinkSqlMatcher.ShortName"/>）</param>
    /// <param name="synonymNames">DB Link を指すシノニムの名前</param>
    /// <param name="plsqlNames">DB Link を使うと確認できた関数（所有者.パッケージ.サブプログラム 等）</param>
    public static bool IsSqlRelated(string? sql, IEnumerable<string> linkShortNames, IEnumerable<string> synonymNames, IEnumerable<string?> plsqlNames)
    {
        if (string.IsNullOrWhiteSpace(sql)) return false;
        return linkShortNames.Any(l => !string.IsNullOrWhiteSpace(l) && DbLinkSqlMatcher.ReferencesLink(sql, l))
               || synonymNames.Any(s => !string.IsNullOrWhiteSpace(s) && DbLinkSqlMatcher.ReferencesWord(sql, s))
               || plsqlNames.Select(ObjectNameOf).OfType<string>().Any(n => DbLinkSqlMatcher.ReferencesWord(sql, n));
    }

    /// <summary>"OWNER.PKG.PROC" → PKG、"OWNER.FUNC" → FUNC。名前が分からない（OBJECT_ID=…）場合は null</summary>
    private static string? ObjectNameOf(string? plsql)
    {
        if (string.IsNullOrWhiteSpace(plsql) || plsql.StartsWith("OBJECT_ID=", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = plsql.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length switch { 0 => null, 1 => parts[0], _ => parts[1] };
    }

    /// <summary>
    /// 依存関係をたどって DB Link を使うオブジェクト（所有者, 名前）を求める。
    /// リモートのオブジェクトを参照するもの、DB Link を指すシノニムを参照するもの、それらを参照するもの（ビュー・関数・パッケージ等）を含む
    /// </summary>
    /// <param name="linkSynonyms">DB Link を指すシノニム（所有者, 名前。パブリックシノニムの所有者は PUBLIC）。対象の DB Link を指すものだけ渡す</param>
    /// <param name="linkShortNames">対象の DB Link（短い名前）。null はすべての DB Link（DB Link 接続元で DB Link を選んでいない場合）</param>
    public static HashSet<(string Owner, string Name)> LinkUsers(IEnumerable<PlsqlDependency> dependencies, IReadOnlySet<(string Owner, string Name)> linkSynonyms,
        IReadOnlySet<string>? linkShortNames = null)
    {
        var deps = dependencies.ToList();
        var users = deps
            .Where(d => (!string.IsNullOrWhiteSpace(d.RefLink) && (linkShortNames is null || linkShortNames.Contains(RefLinkShortName(d.RefLink))))
                        || (d.RefType == "SYNONYM" && linkSynonyms.Contains((d.RefOwner, d.RefName))))
            .Select(d => (d.Owner, d.Name))
            .ToHashSet();
        // DB Link を使うオブジェクトを参照するものを、増えなくなるまで加える（循環しても止まる）
        bool added;
        do
        {
            added = false;
            foreach (var d in deps)
                if (!users.Contains((d.Owner, d.Name)) && users.Contains((d.RefOwner, d.RefName)))
                    added |= users.Add((d.Owner, d.Name));
        } while (added);
        return users;
    }

    /// <summary>
    /// SQL が DB Link 接続元で選んだ DB Link を @ で直接参照しているか。直接参照する SQL は、DB Link のセッションが待機中に観測しても
    /// DB Link を使った SQL として記録する。DB Link を選んでいなければ（どの DB 向けか分からないため）false。
    /// シノニム名の単語一致は同名の表・列の可能性があるため含めない
    /// </summary>
    /// <param name="selectedLinks">選んだ DB Link（短い名前）。null は選んでいない</param>
    public static bool RefersSelectedLink(string? sql, IReadOnlySet<string>? selectedLinks) =>
        selectedLinks is { Count: > 0 } && !string.IsNullOrWhiteSpace(sql)
        && selectedLinks.Any(l => DbLinkSqlMatcher.ReferencesLink(sql, l));

    /// <summary>
    /// dba_dependencies.referenced_link_name・dba_synonyms.db_link（"LINK.WORLD" 形式。所有者は付かない）の短い名前（LINK）
    /// </summary>
    public static string RefLinkShortName(string refLink)
    {
        var name = refLink.Trim();
        if (name.StartsWith('"'))
        {
            var close = name.IndexOf('"', 1);
            if (close > 0) return name[1..close].ToUpperInvariant();
        }
        var dot = name.IndexOf('.');
        return (dot >= 0 ? name[..dot] : name).Trim('"').ToUpperInvariant();
    }

    /// <summary>
    /// 利用元の SQL を選ぶ：候補（実行中、直前の順）のうち、Oracle 内部の SQL（<see cref="SqlTextRules.IsInternal"/>）でなく、
    /// DB Link と関係する（<see cref="IsSqlRelated"/>）最初のもの。無ければ null
    /// </summary>
    public static (string Id, string Text)? PickSql(IEnumerable<(string? Id, string? Text, string? Schema)> candidates, string? sessionUser,
        IEnumerable<string> linkShortNames, IEnumerable<string> synonymNames, IEnumerable<string?> plsqlNames)
    {
        var links = linkShortNames.ToList();
        var synonyms = synonymNames.ToList();
        var plsql = plsqlNames.ToList();
        foreach (var (id, text, schema) in candidates)
            if (id is not null && text is not null && !SqlTextRules.IsInternal(schema, text, sessionUser) && IsSqlRelated(text, links, synonyms, plsql))
                return (id, text);
        return null;
    }

    /// <summary>
    /// 経路に使う関数を決める。実行中の関数は DB Link を使う場合だけ残す。呼び出した関数（最上位）は、
    /// それ自体が DB Link を使うか、実行中の関数が DB Link を使う（その呼び出し元である）場合だけ残す
    /// </summary>
    public static (string? Entry, string? Current) KeepLinkPlsql(
        string? entryName, (string Owner, string Name)? entryObject, string? currentName, (string Owner, string Name)? currentObject,
        IReadOnlySet<(string Owner, string Name)> linkUsers)
    {
        var current = currentObject is { } c && linkUsers.Contains(c) ? currentName : null;
        var entry = (entryObject is { } e && linkUsers.Contains(e)) || current is not null ? entryName : null;
        return (entry, current);
    }
}
