using Microsoft.EntityFrameworkCore;
using OracleSessionHistory.Core.Data;
using OracleSessionHistory.Core.Entities;
using OracleSessionHistory.Core.Notifications;
using OracleSessionHistory.Server.Support;

namespace OracleSessionHistory.Server.Api;

/// <summary>メールの送信設定（パスワードは返さず、設定済みかどうかだけ返す）</summary>
public sealed record MailSettingsDto(
    bool Enabled, string DeliveryMethod, string? SmtpHost, int SmtpPort, bool UseSsl, string? UserName, bool HasPassword,
    string? From, string? BaseUrl, DateTime? UpdatedAt)
{
    public static MailSettingsDto Of(MailSettings? s) => s is null
        ? new(false, MailDeliveryMethods.Smtp, null, 25, false, null, false, null, null, null)
        : new(s.Enabled, s.DeliveryMethod, s.SmtpHost, s.SmtpPort, s.UseSsl, s.UserName, !string.IsNullOrEmpty(s.Password),
            s.From, s.BaseUrl, s.UpdatedAt);
}

/// <param name="Password">null または "********" は変更なし、空文字はクリア</param>
public sealed record MailSettingsInput(
    bool Enabled, string DeliveryMethod, string? SmtpHost, int SmtpPort, bool UseSsl, string? UserName, string? Password,
    string? From, string? BaseUrl);

/// <param name="To">テスト送信の宛先</param>
public sealed record MailTestInput(string To, MailSettingsInput Settings);

public sealed record NotifyRuleDto(int Id, string NodeKey, string Label, DateTime CreatedAt);

public sealed record NotifyRecipientDto(int Id, string Name, string Emails, string Mode, bool Enabled, IReadOnlyList<NotifyRuleDto> Rules);

public sealed record NotifyRecipientInput(string? Name, string? Emails, string? Mode, bool Enabled);

/// <summary>接続アプリ表の行の紐付けを置き換える（RecipientIds の通知先だけに紐付ける）</summary>
public sealed record NotifyRulesInput(string? NodeKey, string? Label, IReadOnlyList<int>? RecipientIds);

public sealed record NotifyLogDto(
    long Id, DateTime MatchedAt, DateTime? SentAt, int Attempts, string? Error, string RecipientName, string? RuleLabel,
    long SessionId, string? Machine, string? AppName, bool GaveUp = false);

/// <summary>接続の通知（メール）の設定・通知先・紐付け・送信履歴の API</summary>
public static class NotificationEndpoints
{
    /// <summary>送信履歴の件数</summary>
    public const int LogLimit = 100;

    public static void MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api");

        g.MapGet("/mail-settings", async (AppDbContext db, CancellationToken ct) => MailSettingsDto.Of(await FindMailAsync(db, ct)));

        g.MapPut("/mail-settings", async (MailSettingsInput input, AppDbContext db, CancellationToken ct) =>
        {
            if (ValidateMail(input) is { } err) return Results.ValidationProblem(err);
            var s = await FindMailAsync(db, ct);
            if (s is null)
            {
                s = new MailSettings { Id = MailSettings.SingletonId };
                db.MailSettings.Add(s);
            }
            ApplyMail(input, s);
            s.UpdatedAt = DateTime.Now;
            await db.SaveChangesAsync(ct);
            return Results.Ok(MailSettingsDto.Of(s));
        });

        // 入力中の設定（未保存）でテスト送信する
        g.MapPost("/mail-settings/test", async (MailTestInput input, AppDbContext db, IMailSender sender, ILogger<MailSettingsDto> logger, CancellationToken ct) =>
        {
            var to = NotificationService.ParseEmails(input.To);
            if (to.Count == 0 || to.Any(a => !LooksLikeEmail(a)))
                return Results.Ok(new { ok = false, error = "宛先のメールアドレスを入力してください" });
            if (ValidateMail(input.Settings with { Enabled = true }) is { } err) return Results.ValidationProblem(err);
            var stored = await FindMailAsync(db, ct);
            var s = new MailSettings();
            ApplyMail(input.Settings, s);
            // 保存済みのパスワードは、保存済みと同じサーバー・アカウントの場合だけ使う
            s.Password = MailPassword(input.Settings, stored);
            try
            {
                var content = new MailContent("[Oracle接続通知] テスト送信",
                    $"OracleSessionHistory の通知メールのテストです。\n送信日時: {DateTime.Now:yyyy/MM/dd HH:mm:ss}\n");
                await sender.SendAsync(s, to, content, ct);
                return Results.Ok(new { ok = true, error = (string?)null });
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "通知メールのテスト送信に失敗しました");
                return Results.Ok(new { ok = false, error = ex.Message });
            }
        });

        g.MapGet("/notify-recipients", async (AppDbContext db, CancellationToken ct) =>
            (await db.NotifyRecipients.AsNoTracking().Include(r => r.Rules).OrderBy(r => r.Name).ThenBy(r => r.Id).ToListAsync(ct))
            .Select(ToDto).ToList());

        g.MapPost("/notify-recipients", async (NotifyRecipientInput input, AppDbContext db, CancellationToken ct) =>
        {
            if (ValidateRecipient(input) is { } err) return Results.ValidationProblem(err);
            var now = DateTime.Now;
            var r = new NotifyRecipient { CreatedAt = now };
            ApplyRecipient(input, r, now);
            db.NotifyRecipients.Add(r);
            await db.SaveChangesAsync(ct);
            return Results.Ok(ToDto(r));
        });

        g.MapPut("/notify-recipients/{id:int}", async (int id, NotifyRecipientInput input, AppDbContext db, CancellationToken ct) =>
        {
            if (ValidateRecipient(input) is { } err) return Results.ValidationProblem(err);
            var r = await db.NotifyRecipients.Include(x => x.Rules).SingleOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) return Results.NotFound();
            ApplyRecipient(input, r, DateTime.Now);
            await db.SaveChangesAsync(ct);
            return Results.Ok(ToDto(r));
        });

        g.MapDelete("/notify-recipients/{id:int}", async (int id, AppDbContext db, CancellationToken ct) =>
            await db.NotifyRecipients.Where(r => r.Id == id).ExecuteDeleteAsync(ct) > 0 ? Results.NoContent() : Results.NotFound());

        g.MapDelete("/notify-recipients/{id:int}/rules/{ruleId:int}", async (int id, int ruleId, AppDbContext db, CancellationToken ct) =>
        {
            var rule = await db.NotifyRules.SingleOrDefaultAsync(r => r.Id == ruleId && r.RecipientId == id, ct);
            if (rule is null) return Results.NotFound();
            await RemoveRulesAsync(db, [rule], ct);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        g.MapGet("/notify-rules", async (string? key, AppDbContext db, CancellationToken ct) =>
            string.IsNullOrEmpty(key) ? Results.Ok(Array.Empty<int>()) : Results.Ok(await RecipientIdsOfAsync(db, key, ct)));

        g.MapPut("/notify-rules", async (NotifyRulesInput input, AppDbContext db, CancellationToken ct) =>
            await ReplaceRulesAsync(db, input, DateTime.Now, ct) is { } err ? Results.ValidationProblem(err) : Results.NoContent());

        g.MapGet("/notify-logs", (AppDbContext db, CancellationToken ct) => QueryLogsAsync(db, DateTime.Now, ct));
    }

    /// <summary>送信履歴（新しい順に <see cref="LogLimit"/> 件）</summary>
    internal static Task<List<NotifyLogDto>> QueryLogsAsync(AppDbContext db, DateTime now, CancellationToken ct)
    {
        // 送れないまま NotifyLimits.GiveUpHours を過ぎたものは「打ち切り」
        var giveUpBefore = now.AddHours(-NotifyLimits.GiveUpHours);
        return (from l in db.NotifyLogs.AsNoTracking()
             join r in db.NotifyRecipients on l.RecipientId equals r.Id
             from rule in db.NotifyRules.Where(x => x.Id == l.RuleId).DefaultIfEmpty()
             from s in db.Sessions.Where(x => x.Id == l.SessionId).DefaultIfEmpty()
             orderby l.MatchedAt descending, l.Id descending
             select new NotifyLogDto(l.Id, l.MatchedAt, l.SentAt, l.Attempts, l.Error, r.Name, rule != null ? rule.Label : null,
                 l.SessionId,
                 s == null ? null : s.LinkOriginApp != null ? s.LinkOriginMachine : s.Machine,
                 s == null ? null : s.LinkOriginApp ?? s.AppName,
                 l.SentAt == null && l.MatchedAt < giveUpBefore))
        .Take(LogLimit).ToListAsync(ct);
    }

    /// <summary>
    /// 使うパスワード：入力があればその値（空文字は消去）。null・マスクは保存済みの値だが、SMTP サーバー・ポート・アカウントが
    /// 保存済みと同じ場合だけ使う（サーバーを書き換えて、保存済みのパスワードを別のサーバーに送らせないように）
    /// </summary>
    internal static string? MailPassword(MailSettingsInput i, MailSettings? stored) => i.Password switch
    {
        null or ConnectionStringMasker.Mask => stored is not null && SameText(i.SmtpHost, stored.SmtpHost) && i.SmtpPort == stored.SmtpPort
                                               && SameText(i.UserName, stored.UserName) ? stored.Password : null,
        "" => null,
        _ => i.Password,
    };

    private static bool SameText(string? a, string? b) =>
        string.Equals(Blank(a), Blank(b), StringComparison.OrdinalIgnoreCase);

    internal static Dictionary<string, string[]>? ValidateMail(MailSettingsInput i)
    {
        var e = new Dictionary<string, string[]>();
        if (i.DeliveryMethod is not (MailDeliveryMethods.Smtp or MailDeliveryMethods.Pickup)) e["deliveryMethod"] = ["送信方式が正しくありません"];
        if (i.SmtpPort is < 1 or > 65535) e["smtpPort"] = ["ポートは 1〜65535 で指定してください"];
        if (i.SmtpHost is { Length: > 256 }) e["smtpHost"] = ["SMTP サーバーが長すぎます"];
        if (i.UserName is { Length: > 256 }) e["userName"] = ["アカウントが長すぎます"];
        if (i.From is { Length: > 256 }) e["from"] = ["差出人が長すぎます"];
        if (i.Enabled)
        {
            if (i.DeliveryMethod == MailDeliveryMethods.Smtp && string.IsNullOrWhiteSpace(i.SmtpHost)) e["smtpHost"] = ["SMTP サーバーを入力してください"];
            if (string.IsNullOrWhiteSpace(i.From)) e["from"] = ["差出人を入力してください"];
        }
        if (!string.IsNullOrWhiteSpace(i.From) && !LooksLikeEmail(i.From.Trim())) e["from"] = ["差出人はメールアドレスで入力してください"];
        if (!string.IsNullOrWhiteSpace(i.BaseUrl)
            && (i.BaseUrl.Length > 500 || !Uri.TryCreate(i.BaseUrl.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")))
            e["baseUrl"] = ["画面の URL は http:// または https:// から始まる URL で入力してください"];
        return e.Count > 0 ? e : null;
    }

    internal static void ApplyMail(MailSettingsInput i, MailSettings s)
    {
        // 保存済みの値と比べるため、他の項目を書き換える前に決める
        s.Password = MailPassword(i, s);
        s.Enabled = i.Enabled;
        s.DeliveryMethod = i.DeliveryMethod;
        s.SmtpHost = Blank(i.SmtpHost);
        s.SmtpPort = i.SmtpPort;
        s.UseSsl = i.UseSsl;
        s.UserName = Blank(i.UserName);
        s.From = Blank(i.From);
        s.BaseUrl = Blank(i.BaseUrl);
    }

    internal static Dictionary<string, string[]>? ValidateRecipient(NotifyRecipientInput i)
    {
        var e = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(i.Name)) e["name"] = ["名前を入力してください"];
        else if (i.Name.Trim().Length > NotifyLimits.NameLength) e["name"] = [$"名前は {NotifyLimits.NameLength} 文字以内で入力してください"];
        var emails = NotificationService.ParseEmails(i.Emails);
        if (emails.Count == 0) e["emails"] = ["メールアドレスを入力してください"];
        else if (emails.Count > NotifyLimits.MaxEmails) e["emails"] = [$"メールアドレスは {NotifyLimits.MaxEmails} 件までです"];
        else if (emails.FirstOrDefault(a => a.Length > NotifyLimits.EmailLength || !LooksLikeEmail(a)) is { } bad)
            e["emails"] = [$"メールアドレスが正しくありません：{(bad.Length > 40 ? bad[..40] + "…" : bad)}"];
        if (i.Mode is not (NotifyModes.Each or NotifyModes.Hourly)) e["mode"] = ["通知方法が正しくありません"];
        return e.Count > 0 ? e : null;
    }

    private static void ApplyRecipient(NotifyRecipientInput i, NotifyRecipient r, DateTime now)
    {
        r.Name = i.Name!.Trim();
        r.Emails = string.Join(", ", NotificationService.ParseEmails(i.Emails));
        r.Mode = i.Mode!;
        r.Enabled = i.Enabled;
        r.UpdatedAt = now;
    }

    /// <summary>行の紐付けを、指定した通知先だけにする（既に紐付けている通知先は紐付けた時刻を変えない）</summary>
    internal static async Task<Dictionary<string, string[]>?> ReplaceRulesAsync(AppDbContext db, NotifyRulesInput input, DateTime now, CancellationToken ct)
    {
        var key = input.NodeKey;
        if (!AccessRuleMatcher.IsValidKey(key)) return new() { ["nodeKey"] = ["行のキーが正しくありません"] };
        var ids = (input.RecipientIds ?? []).Distinct().ToList();
        var known = await db.NotifyRecipients.Where(r => ids.Contains(r.Id)).Select(r => r.Id).ToListAsync(ct);
        if (known.Count != ids.Count) return new() { ["recipientIds"] = ["通知先が見つかりません"] };
        var label = string.IsNullOrWhiteSpace(input.Label) ? key! : input.Label.Trim();
        if (label.Length > NotifyLimits.LabelLength) label = label[..NotifyLimits.LabelLength];

        var existing = await db.NotifyRules.Where(r => r.NodeKey == key).ToListAsync(ct);
        await RemoveRulesAsync(db, existing.Where(r => !ids.Contains(r.RecipientId)).ToList(), ct);
        foreach (var r in existing.Where(r => ids.Contains(r.RecipientId))) r.Label = label;
        foreach (var id in ids.Where(id => existing.All(r => r.RecipientId != id)))
            db.NotifyRules.Add(new NotifyRule { RecipientId = id, NodeKey = key!, Label = label, CreatedAt = now });
        await db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>紐付けを外す。その紐付けで照合した未送信の通知も消す（外した後に届かないように。送信済みの記録は残す）</summary>
    private static async Task RemoveRulesAsync(AppDbContext db, IReadOnlyList<NotifyRule> rules, CancellationToken ct)
    {
        if (rules.Count == 0) return;
        var ruleIds = rules.Select(r => (int?)r.Id).ToList();
        await db.NotifyLogs.Where(l => l.SentAt == null && ruleIds.Contains(l.RuleId)).ExecuteDeleteAsync(ct);
        db.NotifyRules.RemoveRange(rules);
    }

    internal static Task<List<int>> RecipientIdsOfAsync(AppDbContext db, string key, CancellationToken ct) =>
        db.NotifyRules.AsNoTracking().Where(r => r.NodeKey == key).Select(r => r.RecipientId).OrderBy(x => x).ToListAsync(ct);

    /// <summary>行のキーごとの、紐付けた通知先の名前（接続アプリ表の 🔔 表示用）</summary>
    internal static async Task<Dictionary<string, string[]>> RecipientNamesByKeyAsync(AppDbContext db, CancellationToken ct) =>
        (await (from rule in db.NotifyRules.AsNoTracking()
                join r in db.NotifyRecipients on rule.RecipientId equals r.Id
                select new { rule.NodeKey, r.Name }).ToListAsync(ct))
        .GroupBy(x => x.NodeKey)
        .ToDictionary(g => g.Key, g => g.Select(x => x.Name).Order(StringComparer.Ordinal).ToArray());

    /// <summary>接続アプリ表の各行（下の段も）に、紐付けた通知先の名前を付ける</summary>
    internal static IReadOnlyList<ConnectionCountNode> ApplyNotify(IReadOnlyList<ConnectionCountNode> nodes, IReadOnlyDictionary<string, string[]> names) =>
        names.Count == 0 ? nodes : nodes.Select(n => n with
        {
            NotifyRecipients = names.GetValueOrDefault(n.Key),
            Children = ApplyNotify(n.Children, names),
        }).ToList();

    private static NotifyRecipientDto ToDto(NotifyRecipient r) =>
        new(r.Id, r.Name, r.Emails, r.Mode, r.Enabled,
            r.Rules.OrderBy(x => x.Label, StringComparer.Ordinal).Select(x => new NotifyRuleDto(x.Id, x.NodeKey, x.Label, x.CreatedAt)).ToList());

    private static Task<MailSettings?> FindMailAsync(AppDbContext db, CancellationToken ct) =>
        db.MailSettings.SingleOrDefaultAsync(x => x.Id == MailSettings.SingletonId, ct);

    /// <summary>メールアドレスの簡易チェック（@ の前後に文字があり、空白を含まない）</summary>
    private static bool LooksLikeEmail(string s)
    {
        var at = s.IndexOf('@');
        return at > 0 && at < s.Length - 1 && !s.Any(char.IsWhiteSpace) && s.IndexOf('@', at + 1) < 0;
    }

    private static string? Blank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
}
