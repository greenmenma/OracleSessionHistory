using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OracleSessionHistory.Core.Data;
using OracleSessionHistory.Core.Entities;
using OracleSessionHistory.Core.Logging;

namespace OracleSessionHistory.Tests;

/// <summary>ログの履歴 DB への保存（DbLoggerProvider / DbLogQueue / DbLogWriter）</summary>
public sealed class DbLoggingTests : IDisposable
{
    private readonly SqliteConnection _conn = new("Data Source=:memory:");

    public DbLoggingTests() => _conn.Open();

    public void Dispose() => _conn.Dispose();

    private sealed class Factory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }

    private Factory CreateFactory(bool migrate)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_conn, o => o.MigrationsAssembly(AppDatabase.SqliteMigrationsAssembly)).Options;
        if (migrate)
        {
            using var db = new AppDbContext(options);
            db.Database.Migrate();
        }
        return new Factory(options);
    }

    private static AppLog Log(string message) => new()
    {
        LoggedAt = DateTime.Now, Application = "A", Level = "Error", Category = "C", Message = message, MachineName = "M",
    };

    [Fact]
    public void ShouldWriteはWarning以上だけ()
    {
        Assert.False(DbLoggerProvider.ShouldWrite("X", LogLevel.Information, LogLevel.Warning));
        Assert.True(DbLoggerProvider.ShouldWrite("X", LogLevel.Warning, LogLevel.Warning));
        Assert.True(DbLoggerProvider.ShouldWrite("X", LogLevel.Error, LogLevel.Warning));
        Assert.False(DbLoggerProvider.ShouldWrite("X", LogLevel.None, LogLevel.Warning));
    }

    [Fact]
    public void ShouldWriteはEFCoreと自分自身を除く()
    {
        Assert.False(DbLoggerProvider.ShouldWrite("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Error, LogLevel.Warning));
        Assert.False(DbLoggerProvider.ShouldWrite(typeof(DbLogWriter).FullName!, LogLevel.Error, LogLevel.Warning));
    }

    [Fact]
    public void Loggerはキューに積み長い値を切り詰める()
    {
        var queue = new DbLogQueue();
        using var provider = new DbLoggerProvider(queue, "OracleSessionHistory.Batch", LogLevel.Warning);
        var logger = provider.CreateLogger("OracleSessionHistory.Core.Services.CollectionService");

        logger.LogInformation("書かない");
        logger.LogError(new InvalidOperationException(new string('x', 40000)), "{M}", new string('a', 5000));

        var log = Assert.Single(queue.Drain(10));
        Assert.Equal("Error", log.Level);
        Assert.Equal("OracleSessionHistory.Batch", log.Application);
        Assert.Equal("OracleSessionHistory.Core.Services.CollectionService", log.Category);
        Assert.Equal(AppLogLimits.MessageLength, log.Message.Length);
        Assert.NotNull(log.Exception);
        Assert.True(log.Exception!.Length <= AppLogLimits.ExceptionLength);
        Assert.Equal(Environment.MachineName, log.MachineName);
    }

    [Fact]
    public void キューは上限を超えたら捨てる()
    {
        var queue = new DbLogQueue();
        for (var i = 0; i < DbLogQueue.Capacity; i++) Assert.True(queue.TryEnqueue(Log($"{i}")));
        Assert.False(queue.TryEnqueue(Log("あふれ")));
    }

    [Fact]
    public async Task FlushAsyncでDBに保存する()
    {
        var factory = CreateFactory(migrate: true);
        var queue = new DbLogQueue();
        queue.TryEnqueue(Log("1"));
        queue.TryEnqueue(Log("2"));
        var writer = new DbLogWriter(queue, factory, new AppDatabaseReadiness(), NullLogger<DbLogWriter>.Instance);

        Assert.Equal(2, await writer.FlushAsync(default));

        await using var db = factory.CreateDbContext();
        Assert.Equal(2, await db.AppLogs.CountAsync());
    }

    [Fact]
    public async Task FlushAsyncはDB失敗時に例外を出さない()
    {
        var factory = CreateFactory(migrate: false); // テーブルが無い
        var queue = new DbLogQueue();
        queue.TryEnqueue(Log("1"));
        var writer = new DbLogWriter(queue, factory, new AppDatabaseReadiness(), NullLogger<DbLogWriter>.Instance);

        Assert.Equal(0, await writer.FlushAsync(default));
        Assert.Empty(queue.Drain(10));
    }

    [Fact]
    public async Task FlushAsyncはキャンセル時にログを捨てずに戻す()
    {
        var factory = CreateFactory(migrate: true);
        var queue = new DbLogQueue();
        queue.TryEnqueue(Log("1"));
        var writer = new DbLogWriter(queue, factory, new AppDatabaseReadiness(), NullLogger<DbLogWriter>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.FlushAsync(new CancellationToken(canceled: true)));

        Assert.Equal("1", Assert.Single(queue.Drain(10)).Message);
    }
}
