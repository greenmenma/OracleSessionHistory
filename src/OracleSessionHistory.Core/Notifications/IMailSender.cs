using System.Net;
using System.Net.Mail;
using System.Text;
using Microsoft.Extensions.Logging;
using OracleSessionHistory.Core.Entities;

namespace OracleSessionHistory.Core.Notifications;

/// <summary>メールの送信。失敗時は例外を投げる</summary>
public interface IMailSender
{
    Task SendAsync(MailSettings settings, IReadOnlyList<string> to, MailContent content, CancellationToken ct);
}

/// <summary>
/// .NET 標準の SmtpClient で送る（社内のリレーサーバー想定）。
/// 送信方式が <see cref="MailDeliveryMethods.Pickup"/> の場合は logs/mail に .eml を保存する（デバッグ用）
/// </summary>
public sealed class SmtpMailSender(ILogger<SmtpMailSender> logger) : IMailSender
{
    /// <summary>フォルダに保存する場合の保存先</summary>
    public static string PickupDirectory => Path.Combine(AppContext.BaseDirectory, "logs", "mail");

    /// <summary>1 通の送信の制限時間</summary>
    public static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(30);

    public async Task SendAsync(MailSettings settings, IReadOnlyList<string> to, MailContent content, CancellationToken ct)
    {
        if (to.Count == 0) throw new ArgumentException("宛先がありません", nameof(to));
        if (string.IsNullOrWhiteSpace(settings.From)) throw new InvalidOperationException("差出人が設定されていません");

        using var message = new MailMessage
        {
            From = new MailAddress(settings.From.Trim()),
            Subject = content.Subject,
            Body = content.Body,
            IsBodyHtml = false,
            SubjectEncoding = Encoding.UTF8,
            BodyEncoding = Encoding.UTF8,
        };
        foreach (var address in to) message.To.Add(address);

        using var client = new SmtpClient();
        if (settings.DeliveryMethod == MailDeliveryMethods.Pickup)
        {
            Directory.CreateDirectory(PickupDirectory);
            client.DeliveryMethod = SmtpDeliveryMethod.SpecifiedPickupDirectory;
            client.PickupDirectoryLocation = PickupDirectory;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(settings.SmtpHost)) throw new InvalidOperationException("SMTP サーバーが設定されていません");
            client.Host = settings.SmtpHost.Trim();
            client.Port = settings.SmtpPort;
            client.EnableSsl = settings.UseSsl;
            client.Timeout = 30_000;
            if (!string.IsNullOrWhiteSpace(settings.UserName))
                client.Credentials = new NetworkCredential(settings.UserName.Trim(), settings.Password ?? "");
        }
        // SmtpClient.Timeout は SendMailAsync に効かないため、応答の無いサーバーで通知のループが止まらないよう時間を区切る
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(SendTimeout);
        try
        {
            await client.SendMailAsync(message, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"SMTP サーバーが {SendTimeout.TotalSeconds:0} 秒以内に応答しませんでした");
        }
        logger.LogDebug("通知メールを送信しました：{Subject}（{Count} 件の宛先）", content.Subject, to.Count);
    }
}
