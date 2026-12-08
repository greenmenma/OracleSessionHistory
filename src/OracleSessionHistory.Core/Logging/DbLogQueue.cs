using System.Threading.Channels;
using OracleSessionHistory.Core.Entities;

namespace OracleSessionHistory.Core.Logging;

/// <summary>
/// DB に書く前のログを溜めるキュー。ログの出力元を待たせないよう、積むだけで即座に戻る。
/// DB に書けない間に溜まり続けないよう上限を設け、あふれた分は捨てる（ファイルには残る）。
/// </summary>
public sealed class DbLogQueue
{
    public const int Capacity = 5000;

    private readonly Channel<AppLog> _channel = Channel.CreateBounded<AppLog>(new BoundedChannelOptions(Capacity)
    {
        FullMode = BoundedChannelFullMode.Wait, // TryWrite が false を返す（新しいログを捨てる）
        SingleReader = true,
    });

    /// <summary>積めなければ（満杯なら）false</summary>
    public bool TryEnqueue(AppLog log) => _channel.Writer.TryWrite(log);

    /// <summary>最大 <paramref name="max"/> 件を取り出す</summary>
    public IReadOnlyList<AppLog> Drain(int max)
    {
        var list = new List<AppLog>();
        while (list.Count < max && _channel.Reader.TryRead(out var log)) list.Add(log);
        return list;
    }
}
