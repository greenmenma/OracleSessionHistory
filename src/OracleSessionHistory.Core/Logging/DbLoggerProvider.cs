using Microsoft.Extensions.Logging;
using OracleSessionHistory.Core.Entities;

namespace OracleSessionHistory.Core.Logging;

/// <summary>
/// ログを履歴 DB（AppLogs）に保存するためにキューへ積む。実際の書き込みは <see cref="DbLogWriter"/>。
/// </summary>
public sealed class DbLoggerProvider(DbLogQueue queue, string application, LogLevel minimumLevel) : ILoggerProvider
{
    private DbLogQueue Queue { get; } = queue;
    private string Application { get; } = application;
    private LogLevel MinimumLevel { get; } = minimumLevel;

    /// <summary>
    /// DB に保存するか。EF Core 自身のログと書き込み処理（<see cref="DbLogWriter"/>）のログは、
    /// 保存すると書き込みがさらにログを生むため除く（ファイルには残る）。
    /// </summary>
    public static bool ShouldWrite(string category, LogLevel level, LogLevel minimumLevel) =>
        level != LogLevel.None && level >= minimumLevel
        && !category.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal)
        && category != typeof(DbLogWriter).FullName;

    public ILogger CreateLogger(string categoryName) => new DbLogger(this, categoryName);

    public void Dispose() { }

    private sealed class DbLogger(DbLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => ShouldWrite(category, logLevel, provider.MinimumLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            provider.Queue.TryEnqueue(new AppLog
            {
                LoggedAt = DateTime.Now,
                Application = Truncate(provider.Application, AppLogLimits.ApplicationLength),
                Level = logLevel.ToString(),
                Category = Truncate(category, AppLogLimits.CategoryLength),
                Message = Truncate(formatter(state, exception) ?? "", AppLogLimits.MessageLength),
                Exception = exception is null ? null : Truncate(exception.ToString(), AppLogLimits.ExceptionLength),
                MachineName = Truncate(Environment.MachineName, AppLogLimits.MachineNameLength),
            });
        }
    }

    private static string Truncate(string s, int max) => s.Length > max ? s[..max] : s;
}
