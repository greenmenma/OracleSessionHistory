using Microsoft.EntityFrameworkCore;
using OracleSessionHistory.Core.Data;
using OracleSessionHistory.Server.Support;

namespace OracleSessionHistory.Server.Api;

/// <summary>ログの検索条件。Level はその レベル以上（Warning なら Warning・Error・Critical）</summary>
public sealed record LogSearch(string? App, string? Level, DateTime? From, DateTime? To, string? Q, int Page = 1, int PageSize = 100);

public sealed record AppLogDto(long Id, DateTime LoggedAt, string Application, string Level, string Category, string Message,
    string? Exception, string MachineName);

/// <summary>検索結果と、絞り込みに使うアプリの一覧</summary>
public sealed record LogPage(PagedResult<AppLogDto> Result, IReadOnlyList<string> Applications);

/// <summary>ログ（AppLogs。Batch・Server の Warning 以上）の API</summary>
public static class LogEndpoints
{
    public static void MapLogEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/logs", ([AsParameters] LogSearch s, AppDbContext db, CancellationToken ct) => QueryAsync(db, s, ct));
    }

    internal static async Task<LogPage> QueryAsync(AppDbContext db, LogSearch s, CancellationToken ct)
    {
        var q = db.AppLogs.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(s.App)) q = q.Where(x => x.Application == s.App);
        if (Enum.TryParse<LogLevel>(s.Level, ignoreCase: true, out var min))
        {
            var levels = Enum.GetValues<LogLevel>().Where(l => l >= min && l != LogLevel.None).Select(l => l.ToString()).ToList();
            q = q.Where(x => levels.Contains(x.Level));
        }
        if (s.From is { } from) q = q.Where(x => x.LoggedAt >= from);
        if (s.To is { } to) q = q.Where(x => x.LoggedAt < to);
        if (!string.IsNullOrWhiteSpace(s.Q))
        {
            var p = QueryHelpers.Contains(s.Q.Trim());
            q = q.Where(x => EF.Functions.Like(x.Message, p, "\\") || EF.Functions.Like(x.Category, p, "\\")
                             || (x.Exception != null && EF.Functions.Like(x.Exception, p, "\\")));
        }

        var pageSize = Math.Clamp(s.PageSize, 1, 500);
        var page = Math.Max(1, s.Page);
        var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(x => x.LoggedAt).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new AppLogDto(x.Id, x.LoggedAt, x.Application, x.Level, x.Category, x.Message, x.Exception, x.MachineName))
            .ToListAsync(ct);
        var apps = await db.AppLogs.Select(x => x.Application).Distinct().OrderBy(x => x).ToListAsync(ct);
        return new LogPage(new PagedResult<AppLogDto>(items, total, page, pageSize), apps);
    }
}
