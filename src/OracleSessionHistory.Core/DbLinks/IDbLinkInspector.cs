using OracleSessionHistory.Core.Entities;

namespace OracleSessionHistory.Core.DbLinks;

/// <summary>接続元 DB 上の DB Link 定義</summary>
public sealed record DbLinkInfo(string Owner, string DbLink, string? Username, string? Host, DateTime? Created)
{
    /// <summary>OWNER.DB_LINK 形式のキー</summary>
    public string FullName => $"{Owner}.{DbLink}";
}

/// <summary>接続元 DB 上で DB Link を使用していたセッション</summary>
public sealed record ObservedLinkUsage
{
    public required string DbLinkName { get; init; }
    public required string MatchType { get; init; }
    public int InstId { get; init; }
    public int Sid { get; init; }
    public int Serial { get; init; }
    public DateTime LogonTime { get; init; }
    public string? Username { get; init; }
    public string? SchemaName { get; init; }
    public string? OsUser { get; init; }
    public string? Machine { get; init; }
    public string? Terminal { get; init; }
    public string? Program { get; init; }
    public string? Module { get; init; }
    public string? Action { get; init; }
    public string? ServerProcess { get; init; }
    /// <summary>gv$session.process（接続元端末のクライアント PID）</summary>
    public string? ClientProcess { get; init; }
    public string? SqlId { get; init; }
    /// <summary>gv$session.prev_sql_id（直前の SQL。実行中の SQL が DB Link と無関係な場合に照合する）</summary>
    public string? PrevSqlId { get; init; }
    /// <summary>DB Link を使った SQL（DB Link・シノニム・DB Link を使う関数を参照しているものだけ。<see cref="DbLinkRelevance"/>）</summary>
    public string? SqlText { get; init; }
    /// <summary>
    /// SQL が DB Link 接続元で選んだ DB Link を @ で直接参照しているか（<see cref="DbLinkRelevance.RefersSelectedLink"/>）。
    /// 直接参照している SQL は、DB Link のセッションが待機中に観測しても DB Link を使った SQL として記録する
    /// </summary>
    public bool SqlRefersLink { get; init; }
    /// <summary>アプリが呼び出した最上位の PL/SQL（所有者.パッケージ.サブプログラム）。PL/SQL を実行していなければ null</summary>
    public string? PlsqlEntry { get; init; }
    /// <summary>実行中の PL/SQL（DB Link を使っている関数等）</summary>
    public string? PlsqlCurrent { get; init; }
    /// <summary>gv$session の PL/SQL のオブジェクト ID・サブプログラム ID（名前を引くまでの一時的な値）</summary>
    public (long ObjectId, int SubprogramId)? PlsqlEntryId { get; init; }
    public (long ObjectId, int SubprogramId)? PlsqlCurrentId { get; init; }
}

/// <summary>DB Link 利用元の検索結果</summary>
/// <param name="Warnings">一部の検索ができなかった場合の警告（権限不足等）。検索結果は返す</param>
/// <param name="Hosts">接続元 DB のサーバー名（gv$instance.host_name）。プロセス一致で監視対象側のセッションの MACHINE と照合する。
/// null は取得できなかった（端末で絞らず、SPID が一意な場合だけ紐付ける）</param>
public sealed record DbLinkUsageResult(IReadOnlyList<ObservedLinkUsage> Usages, IReadOnlyList<string> Warnings, IReadOnlyList<string>? Hosts = null);

/// <summary>
/// DB Link の接続元 DB を調べる。
/// ・DB Link 一覧の取得
/// ・選択した DB Link を SQL で使っているセッションの取得
/// ・監視対象側のセッションの process と一致するサーバープロセスを持つセッションの取得
/// </summary>
public interface IDbLinkInspector
{
    string Provider { get; }

    Task<IReadOnlyList<DbLinkInfo>> ListLinksAsync(string connectionString, CancellationToken ct);

    /// <param name="source">接続元 DB の設定</param>
    /// <param name="processIds">監視対象側の DB Link 疑いセッションの gv$session.process（接続元の spid）</param>
    /// <exception cref="Exception">接続できない・必須のビューを参照できない場合</exception>
    Task<DbLinkUsageResult> FindUsagesAsync(LinkSource source, IReadOnlyCollection<string> processIds, CancellationToken ct);
}

public sealed class DbLinkInspectorFactory(IEnumerable<IDbLinkInspector> inspectors)
{
    private readonly Dictionary<string, IDbLinkInspector> _map =
        inspectors.ToDictionary(s => s.Provider, StringComparer.OrdinalIgnoreCase);

    public IDbLinkInspector Get(string provider) =>
        _map.TryGetValue(provider, out var s) ? s : throw new NotSupportedException($"未対応の Provider です: {provider}");
}
