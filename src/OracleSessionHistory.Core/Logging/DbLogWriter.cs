using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OracleSessionHistory.Core.Data;

namespace OracleSessionHistory.Core.Logging;

/// <summary>
/// キュー（<see cref="DbLogQueue"/>）に溜まったログを、数秒ごとにまとめて履歴 DB に書き込む。
/// DB の初期化（マイグレーション）が終わるまでは書かずに溜めておく。
/// 書き込みに失敗したログは捨てる（ファイルには残っている）。このクラスのログは DB に保存しない（<see cref="DbLoggerProvider.ShouldWrite"/>）。
/// </summary>
public sealed class DbLogWriter(DbLogQueue queue, IDbContextFactory<AppDbContext> dbFactory, AppDatabaseReadiness readiness,
    ILogger<DbLogWriter> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);
    private const int BatchSize = 500;
    private bool _failing;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken);
            while (true)
            {
                // 溜まっている分をすべて書く
                while (await FlushAsync(stoppingToken) == BatchSize) { }
                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        // 停止時に残りを書く（DB が準備できていた場合だけ。最大 5 秒）
        if (readiness.IsReady)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                while (await FlushAsync(cts.Token) == BatchSize) { }
            }
            catch (OperationCanceledException)
            {
                // 時間内に書けなかった分は捨てる（ファイルには残っている）
            }
        }
    }

    /// <summary>
    /// キューから最大 <see cref="BatchSize"/> 件を取り出して保存し、保存した件数を返す。失敗しても例外は出さない。
    /// キャンセルされた場合は、取り出したログをキューに戻して OperationCanceledException を投げる（停止時の書き込みで書けるように）
    /// </summary>
    internal async Task<int> FlushAsync(CancellationToken ct)
    {
        var logs = queue.Drain(BatchSize);
        if (logs.Count == 0) return 0;
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            db.AppLogs.AddRange(logs);
            await db.SaveChangesAsync(ct);
            _failing = false;
            return logs.Count;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            foreach (var log in logs) queue.TryEnqueue(log);
            throw;
        }
        catch (Exception ex)
        {
            // DB 停止中に毎回出さないよう、続けて失敗している間は最初の 1 回だけ（ファイルに残る）
            if (!_failing) logger.LogWarning(ex, "ログを履歴 DB に保存できませんでした（{Count} 件を破棄）", logs.Count);
            _failing = true;
            return 0;
        }
    }
}
