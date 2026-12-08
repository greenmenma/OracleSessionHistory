using System.Text.RegularExpressions;

namespace OracleSessionHistory.Core.Collection;

/// <summary>セッションの SQL として記録しない、Oracle が内部で実行した SQL の判定（純粋関数）</summary>
public static partial class SqlTextRules
{
    /// <summary>
    /// Oracle が内部（再帰的）に実行した SQL か。セッションの「最後の SQL」や DB Link を使った SQL として記録しない。
    /// ・監査の記録（insert into sys.aud$ / sys.fga_log$ / audsys.*）。ログオン直後などは prev_sql_id がこれを指す
    /// ・SYS が解析した SQL（データディクショナリの再帰 SQL）。ただし SYS で接続したセッション自身の SQL は残す
    /// </summary>
    /// <param name="parsingSchema">gv$sqlarea.parsing_schema_name（分からなければ null）</param>
    /// <param name="sessionUser">セッションの接続ユーザ（gv$session.username）</param>
    public static bool IsInternal(string? parsingSchema, string? sqlText, string? sessionUser)
    {
        if (string.IsNullOrWhiteSpace(sqlText)) return false;
        if (AuditInsert().IsMatch(sqlText)) return true;
        return string.Equals(parsingSchema, "SYS", StringComparison.OrdinalIgnoreCase)
               && !string.Equals(sessionUser?.Trim(), "SYS", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^\s*insert\s+into\s+(sys\s*\.\s*""?(aud|fga_log)\$|audsys\s*\.)", RegexOptions.IgnoreCase)]
    private static partial Regex AuditInsert();
}
