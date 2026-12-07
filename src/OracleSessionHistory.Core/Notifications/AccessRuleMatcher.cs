using OracleSessionHistory.Core.Entities;
using OracleSessionHistory.Core.Processes;

namespace OracleSessionHistory.Core.Notifications;

/// <summary>通知の照合に使うセッションの値</summary>
/// <param name="LinkSource">DB Link 接続元（DB Link 経由の場合だけ）</param>
/// <param name="OriginMachine">接続元の端末（DB Link 経由の場合だけ）</param>
/// <param name="OriginApp">接続元のアプリ。null でなければ DB Link 経由</param>
public sealed record AccessSubject(
    string? Machine, string? Program, string AppName, string? LinkSource, string? OriginMachine, string? OriginApp)
{
    public bool Linked => OriginApp is not null;

    public static AccessSubject From(TrackedSession s) => s.LinkOriginApp is not null
        ? new(s.Machine, s.Program, s.AppName, s.LinkOriginSource, s.LinkOriginMachine, s.LinkOriginApp)
        : new(s.Machine, s.Program, s.AppName, null, null, null);
}

/// <summary>
/// 接続アプリ表の行（端末別・アプリ別）のキーにセッションが当たるか（純粋関数）。
/// 木の分け方（Server の ReportEndpoints）と同じ規則で判定する。行の下の段もすべて対象。
/// </summary>
public static class AccessRuleMatcher
{
    /// <summary>行のキーの最大長（AppNodeNote と同じ）</summary>
    public const int MaxKeyLength = AppNodeNoteLimits.NodeKeyLength;

    private static readonly HashSet<string> Kinds =
    [
        ConnectionTreeKinds.Machine, ConnectionTreeKinds.Exe, ConnectionTreeKinds.App, ConnectionTreeKinds.DbLink, ConnectionTreeKinds.Other,
    ];

    /// <summary>通知に紐付けられる行のキーか（端末別は「machine:」から始まる段の並び、アプリ別は「byapp:」）</summary>
    public static bool IsValidKey(string? key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > MaxKeyLength) return false;
        if (key.StartsWith(ConnectionTreeKinds.AppViewKeyPrefix, StringComparison.Ordinal))
            return key.Length > ConnectionTreeKinds.AppViewKeyPrefix.Length;
        var segments = key.Split(ConnectionTreeKinds.Separator);
        for (var i = 0; i < segments.Length; i++)
        {
            var (kind, _) = Segment(segments[i]);
            if (kind is null || !Kinds.Contains(kind)) return false;
            if (i == 0 && kind != ConnectionTreeKinds.Machine) return false;
        }
        return true;
    }

    public static bool Matches(string ruleKey, AccessSubject s)
    {
        if (!IsValidKey(ruleKey)) return false;
        return ruleKey.StartsWith(ConnectionTreeKinds.AppViewKeyPrefix, StringComparison.Ordinal)
            ? MatchesAppView(ruleKey[ConnectionTreeKinds.AppViewKeyPrefix.Length..], s)
            : MatchesTree(ruleKey.Split(ConnectionTreeKinds.Separator), s);
    }

    /// <summary>端末別の木：端末 → 実行ファイル → プール等、ORACLE.EXE は → DB Link 接続元 → 接続元の端末 → 実行ファイル → …</summary>
    private static bool MatchesTree(string[] segments, AccessSubject s)
    {
        var (exe, sub) = AppIdentifier.SplitForTree(s.Program, s.AppName);
        var origin = false; // DB Link の段より下（接続元の値で判定する）
        foreach (var seg in segments)
        {
            var (kind, label) = Segment(seg);
            var ok = kind switch
            {
                ConnectionTreeKinds.Machine => Same(MachineLabel(origin ? s.OriginMachine : s.Machine), label),
                ConnectionTreeKinds.Exe => Same(exe, label),
                ConnectionTreeKinds.App => (origin || !s.Linked) && sub is not null && Same(sub, label),
                ConnectionTreeKinds.Other => (origin || !s.Linked) && sub is null,
                ConnectionTreeKinds.DbLink => !origin && s.Linked && Same(MachineLabel(s.LinkSource), label),
                _ => false,
            };
            if (!ok) return false;
            if (kind == ConnectionTreeKinds.DbLink)
            {
                origin = true;
                (exe, sub) = AppIdentifier.SplitForTree(null, s.OriginApp!);
            }
        }
        return true;
    }

    /// <summary>
    /// アプリ別：「appname:アプリ」はアプリ単位の名前、「rest\nEXE」はプール等を特定できていないもの、
    /// 「EXE\nSUB」は実行ファイルとその名前（SUB が空なら下の段の無い実行ファイル）。DB Link 経由は接続元のアプリで判定する
    /// </summary>
    private static bool MatchesAppView(string groupKey, AccessSubject s)
    {
        var (exe, sub) = s.Linked ? AppIdentifier.SplitForTree(null, s.OriginApp!) : AppIdentifier.SplitForTree(s.Program, s.AppName);
        if (groupKey.StartsWith(ConnectionTreeKinds.AppNamePrefix, StringComparison.Ordinal))
            return AppIdentifier.AppUnitName(exe, sub) is { } unit && ConnectionTreeKinds.AppKeyOf(unit) == groupKey;
        var sep = groupKey.IndexOf(ConnectionTreeKinds.Separator);
        if (sep < 0) return false;
        var first = groupKey[..sep];
        var second = groupKey[(sep + 1)..];
        if (first == "rest") return sub is null && Same(exe, second);
        return Same(exe, first) && (second.Length == 0 ? sub is null : sub is not null && Same(sub, second));
    }

    private static (string? Kind, string Label) Segment(string seg)
    {
        var i = seg.IndexOf(':');
        return i <= 0 ? (null, seg) : (seg[..i], seg[(i + 1)..]);
    }

    private static string MachineLabel(string? machine) =>
        string.IsNullOrWhiteSpace(machine) ? ConnectionTreeKinds.UnknownMachine : machine;

    private static bool Same(string? a, string? b) =>
        string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
}
