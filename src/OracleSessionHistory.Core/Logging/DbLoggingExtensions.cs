using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace OracleSessionHistory.Core.Logging;

public static class DbLoggingExtensions
{
    /// <summary>
    /// ログを履歴 DB（AppLogs）にも保存する（設定 DbLog。既定は Warning 以上）。画面の「ログ」で表示する。
    /// AddOracleSessionHistoryCore（履歴 DB の登録）と合わせて使う。
    /// </summary>
    public static TBuilder AddDbLogging<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        var section = builder.Configuration.GetSection(DbLogOptions.SectionName);
        var options = new DbLogOptions();
        options.Read(section);
        builder.Services.Configure<DbLogOptions>(o => o.Read(section));
        if (!options.Enabled) return builder;

        var queue = new DbLogQueue();
        builder.Services.AddSingleton(queue);
        builder.Services.AddHostedService<DbLogWriter>();
        builder.Logging.AddProvider(new DbLoggerProvider(queue, builder.Environment.ApplicationName, options.MinimumLevel));
        return builder;
    }
}
