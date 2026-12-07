namespace OracleSessionHistory.Core.Notifications;

/// <summary>
/// 接続アプリ表の行のキーの規則（Server の木と、通知の照合で共通に使う）。
/// 行のキーは段ごとの「種類:名前」を <see cref="Separator"/> でつないだもの。
/// </summary>
public static class ConnectionTreeKinds
{
    public const string Machine = "machine";
    public const string Exe = "exe";
    public const string App = "app";
    public const string DbLink = "dblink";
    public const string Other = "other";

    /// <summary>段の区切り（名前に改行は含まれないため、別の経路と同じキーにならない）</summary>
    public const char Separator = '\n';

    /// <summary>アプリ別の行のキーの接頭辞</summary>
    public const string AppViewKeyPrefix = "byapp:";

    /// <summary>アプリ単位の日本語名のキーの接頭辞（行のキーは端末「machine:」から始まるため重ならない）</summary>
    public const string AppNamePrefix = "appname:";

    /// <summary>端末名・DB Link 接続元が無い場合の名前</summary>
    public const string UnknownMachine = "(不明)";

    /// <summary>アプリ単位のキー（大文字小文字は区別しない）</summary>
    public static string AppKeyOf(string appName) => AppNamePrefix + appName.Trim().ToUpperInvariant();
}
