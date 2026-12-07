namespace OracleSessionHistory.Batch;

/// <summary>接続の通知の設定（appsettings.json の "Notification" セクション）</summary>
public sealed class NotificationOptions
{
    /// <summary>照合・送信の間隔（秒）。0 以下で通知しない</summary>
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>アプリ名（プロセス情報）・DB Link の接続元の確定を待つ時間（分）。過ぎたらその時点の値で照合する</summary>
    public int SettleMinutes { get; set; } = 10;
}
