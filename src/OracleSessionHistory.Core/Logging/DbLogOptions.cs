using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace OracleSessionHistory.Core.Logging;

/// <summary>ログの履歴 DB への保存の設定（設定セクション DbLog）</summary>
public sealed class DbLogOptions
{
    public const string SectionName = "DbLog";

    /// <summary>false で履歴 DB に保存しない（ファイルへの出力はそのまま）</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>保存する最低レベル</summary>
    public LogLevel MinimumLevel { get; set; } = LogLevel.Warning;

    /// <summary>保持日数（Batch が期限切れを削除する）</summary>
    public int RetainedDays { get; set; } = 31;

    /// <summary>設定セクションの値を読む（不正な値・未指定は既定値）</summary>
    public void Read(IConfiguration section)
    {
        if (bool.TryParse(section[nameof(Enabled)], out var enabled)) Enabled = enabled;
        if (Enum.TryParse<LogLevel>(section[nameof(MinimumLevel)], ignoreCase: true, out var level)) MinimumLevel = level;
        if (int.TryParse(section[nameof(RetainedDays)], out var days) && days > 0) RetainedDays = days;
    }
}
