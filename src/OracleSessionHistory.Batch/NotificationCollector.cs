using Microsoft.Extensions.Options;
using OracleSessionHistory.Core.Data;
using OracleSessionHistory.Core.Notifications;

namespace OracleSessionHistory.Batch;

/// <summary>
/// 通知先に紐付けた行に当たる接続を定期的に探してメールを送る。
/// セッション収集とは独立したループで動かし、SMTP に接続できなくても収集に影響しないようにする。
/// </summary>
public sealed class NotificationCollector(
    NotificationService service,
    AppDatabaseReadiness readiness,
    IOptions<NotificationOptions> options,
    ILogger<NotificationCollector> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.IntervalSeconds <= 0) return;
        // DB の初期化（マイグレーション）は CollectorHost が行うため、終わるまで待つ
        try { await readiness.WaitAsync(stoppingToken); } catch (OperationCanceledException) { return; }

        var settle = TimeSpan.FromMinutes(Math.Max(0, options.Value.SettleMinutes));
        string? lastIdle = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var r = await service.RunOnceAsync(DateTime.Now, settle, stoppingToken);
                // 通知が止まっている理由は変わったときだけ出す（毎周期は出さない）
                if (r.Idle != lastIdle)
                {
                    if (r.Idle is not null) logger.LogInformation("接続の通知：{Reason}", r.Idle);
                    else if (lastIdle is not null) logger.LogInformation("接続の通知：照合を開始します");
                    lastIdle = r.Idle;
                }
                if (r.Sent > 0 || r.Failed > 0)
                    logger.LogInformation("接続の通知：照合 {Matched} 件 / 送信 {Sent} 件 / 失敗 {Failed} 件", r.Matched, r.Sent, r.Failed);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // 履歴 DB の読み書き失敗など。次の周期で再試行する
                logger.LogError(ex, "接続の通知の処理でエラーが発生しました");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(options.Value.IntervalSeconds), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
