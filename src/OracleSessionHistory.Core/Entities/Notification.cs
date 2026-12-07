namespace OracleSessionHistory.Core.Entities;

/// <summary>メールの送信設定。1 行だけ持つ</summary>
public class MailSettings
{
    /// <summary>常に <see cref="SingletonId"/></summary>
    public int Id { get; set; }
    public const int SingletonId = 1;

    /// <summary>通知メールを送るか（false の間は照合もしない）</summary>
    public bool Enabled { get; set; }

    /// <summary>送信方式（<see cref="MailDeliveryMethods"/>）</summary>
    public string DeliveryMethod { get; set; } = MailDeliveryMethods.Smtp;

    public string? SmtpHost { get; set; }
    public int SmtpPort { get; set; } = 25;

    /// <summary>SSL（STARTTLS）を使うか</summary>
    public bool UseSsl { get; set; }

    /// <summary>SMTP 認証のアカウント。空なら認証しない</summary>
    public string? UserName { get; set; }

    /// <summary>SMTP 認証のパスワード。API では返さない</summary>
    public string? Password { get; set; }

    /// <summary>差出人のメールアドレス</summary>
    public string? From { get; set; }

    /// <summary>画面の URL（メールにセッションへのリンクを入れる。例：http://server/OracleSessionHistory/）</summary>
    public string? BaseUrl { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>メールの送信方式</summary>
public static class MailDeliveryMethods
{
    /// <summary>SMTP サーバーへ送る</summary>
    public const string Smtp = "Smtp";

    /// <summary>フォルダ（logs/mail）に .eml を保存する（デバッグ用）</summary>
    public const string Pickup = "Pickup";
}

/// <summary>通知先（メールアドレスと通知方法）。接続アプリ表の行を紐付ける</summary>
public class NotifyRecipient
{
    public int Id { get; set; }
    public string Name { get; set; } = "";

    /// <summary>メールアドレス（カンマ区切りで複数）</summary>
    public string Emails { get; set; } = "";

    /// <summary>通知方法（<see cref="NotifyModes"/>）</summary>
    public string Mode { get; set; } = NotifyModes.Each;

    public bool Enabled { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    /// <summary>1 時間ごとのまとめを最後に送った時刻</summary>
    public DateTime? LastDigestAt { get; set; }

    public List<NotifyRule> Rules { get; set; } = [];
}

/// <summary>通知方法</summary>
public static class NotifyModes
{
    /// <summary>接続ごとに送る</summary>
    public const string Each = "Each";

    /// <summary>1 時間ごとにまとめて送る</summary>
    public const string Hourly = "Hourly";
}

/// <summary>通知先に紐付けた接続アプリ表の行（下の段も対象）</summary>
public class NotifyRule
{
    public int Id { get; set; }
    public int RecipientId { get; set; }

    /// <summary>行のキー（端末別は「machine:…」の段の並び、アプリ別は「byapp:…」）</summary>
    public string NodeKey { get; set; } = "";

    /// <summary>表示用の名前（経路）</summary>
    public string Label { get; set; } = "";

    /// <summary>紐付けた時刻（これより前に切断したセッションは通知しない）</summary>
    public DateTime CreatedAt { get; set; }
}

/// <summary>通知の記録（1 接続は通知先ごとに 1 回）。SentAt が null は未送信</summary>
public class NotifyLog
{
    public long Id { get; set; }
    public int RecipientId { get; set; }

    /// <summary>当たった紐付け（外部キーにしない。紐付けを外しても記録は残す）</summary>
    public int? RuleId { get; set; }

    /// <summary>セッション（外部キーにしない。削除は AppDbMaintenance で行う）</summary>
    public long SessionId { get; set; }

    public DateTime MatchedAt { get; set; }
    public DateTime? SentAt { get; set; }
    public int Attempts { get; set; }
    public DateTime? LastAttemptAt { get; set; }
    public string? Error { get; set; }
}

/// <summary>通知の列の長さ・上限</summary>
public static class NotifyLimits
{
    public const int NodeKeyLength = AppNodeNoteLimits.NodeKeyLength;
    public const int LabelLength = 500;
    public const int NameLength = 100;
    public const int EmailLength = 256;
    public const int MaxEmails = 10;
    public const int EmailsLength = 2600;
    public const int ErrorLength = 1000;

    /// <summary>送れないまま、照合からこの時間を過ぎた通知はあきらめる（SMTP の長い停止でも失わないように時間で区切る）</summary>
    public const int GiveUpHours = 24;

    /// <summary>送信に失敗した通知を送り直す間隔の上限（分）。1・2・4・8・16・30 分と伸ばす</summary>
    public const int MaxRetryMinutes = 30;

    /// <summary>まとめのメールに載せる接続の数（超えた分は件数だけ書く。メールのサイズ制限で送れなくならないように）</summary>
    public const int MaxDigestItems = 100;

    /// <summary>1 周期で 1 通知先に個別に送る数（超えた分は 1 通にまとめる）</summary>
    public const int MaxEachPerRun = 20;
}
