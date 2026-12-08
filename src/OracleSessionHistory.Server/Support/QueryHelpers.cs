namespace OracleSessionHistory.Server.Support;

public static class QueryHelpers
{
    /// <summary>LIKE 用に % _ [ をエスケープして部分一致パターンにする（[ は SQL Server の文字クラス）</summary>
    public static string Contains(string value) =>
        "%" + value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[") + "%";
}

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize);
