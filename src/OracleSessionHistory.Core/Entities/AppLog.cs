namespace OracleSessionHistory.Core.Entities;

/// <summary>
/// Batch・Server が出力したログ（既定は Warning 以上）。画面の「ログ」で表示する。
/// ファイルのログ（logs/）と同じ内容を、別サーバーからも見られるよう履歴 DB にも保存する（<c>DbLoggerProvider</c>）。
/// </summary>
public class AppLog
{
    public long Id { get; set; }

    /// <summary>出力日時（ローカル時刻）</summary>
    public DateTime LoggedAt { get; set; }

    /// <summary>出力したアプリ（OracleSessionHistory.Batch 等。IHostEnvironment.ApplicationName）</summary>
    public string Application { get; set; } = "";

    /// <summary>レベル（Warning / Error / Critical 等。LogLevel の名前）</summary>
    public string Level { get; set; } = "";

    /// <summary>分類（ロガー名。通常はクラスの完全名）</summary>
    public string Category { get; set; } = "";

    public string Message { get; set; } = "";

    /// <summary>例外（スタックトレースを含む）。無ければ null</summary>
    public string? Exception { get; set; }

    /// <summary>出力したサーバー</summary>
    public string MachineName { get; set; } = "";
}

/// <summary>ログの各列の最大長（超えた分は切り詰めて保存する）</summary>
public static class AppLogLimits
{
    public const int ApplicationLength = 100;
    public const int LevelLength = 20;
    public const int CategoryLength = 256;
    public const int MachineNameLength = 100;
    public const int MessageLength = 4000;
    public const int ExceptionLength = 32000;
}
