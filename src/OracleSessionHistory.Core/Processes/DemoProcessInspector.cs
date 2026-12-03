namespace OracleSessionHistory.Core.Processes;

/// <summary>
/// Demo 監視対象用の疑似プロセス情報（DemoWorld の端末名に合わせて返す）。
/// </summary>
public sealed class DemoProcessInspector : IProcessInspector
{
    public Task<IReadOnlyList<ClientProcessInfo>> InspectAsync(string host, IReadOnlyCollection<int> pids, ProcessInspectorOptions options, CancellationToken ct)
    {
        // 画面で失敗表示を確認できるよう、開発用端末はアクセス拒否にする
        if (host.StartsWith("DEV-PC07", StringComparison.OrdinalIgnoreCase))
            throw new ProcessInspectionException("アクセスが拒否されました（デモ用の疑似エラー）");

        var started = DateTime.Now.AddDays(-1);
        var list = pids.Distinct().Select(pid => Profile(host, pid, started)).OfType<ClientProcessInfo>().ToList();
        return Task.FromResult<IReadOnlyList<ClientProcessInfo>>(list);
    }

    public Task<string> TestAsync(string host, ProcessInspectorOptions options, CancellationToken ct) =>
        Task.FromResult($"{host}（デモ）に接続しました");

    internal static ClientProcessInfo? Profile(string host, int pid, DateTime started)
    {
        var h = host.ToUpperInvariant();
        if (h.StartsWith("APSV"))
        {
            // 同じサーバーで 2 つのプールが動いている想定
            var (pool, site) = pid % 2 == 0 ? ("KoukaiWeb", "Default Web Site/koukai") : ("KoukaiApi", "Default Web Site/koukai-api");
            return new(pid, "w3wp.exe", @"c:\windows\system32\inetsrv\w3wp.exe",
                $"c:\\windows\\system32\\inetsrv\\w3wp.exe -ap \"{pool}\" -v \"v4.0\" -l \"webengine4.dll\"",
                $"IIS APPPOOL\\{pool}", started, "svchost.exe", pool, site);
        }
        if (h.StartsWith("PC-SALES"))
            return new(pid, "販売管理.exe", @"C:\Program Files\Sales\販売管理.exe", @"""C:\Program Files\Sales\販売管理.exe""",
                @"CORP\" + h.ToLowerInvariant(), started, "explorer.exe", null, null);
        if (h.StartsWith("PC-ACC"))
            return new(pid, "会計システム.exe", @"D:\Apps\Account\会計システム.exe", @"D:\Apps\Account\会計システム.exe",
                @"CORP\sato", started, "explorer.exe", null, null);
        if (h == "BATCHSV")
            return new(pid, "JP1Batch.exe", @"D:\Batch\Nightly\JP1Batch.exe", @"D:\Batch\Nightly\JP1Batch.exe /job:集計",
                @"CORP\jp1admin", started, "jp1ajs2.exe", null, null);
        // Access：共有フォルダの .accdb をダブルクリックで開いた／Access を起動してから「開く」で開いた（ファイル不明）
        if (h == "PC-SOUMU01")
            return new(pid, "MSACCESS.EXE", @"C:\Program Files\Microsoft Office\root\Office16\MSACCESS.EXE",
                @"""C:\Program Files\Microsoft Office\root\Office16\MSACCESS.EXE"" ""\\FS01\総務\社員台帳.accdb""",
                @"CORP\kato", started, "explorer.exe", null, null);
        if (h == "PC-SOUMU02")
            return new(pid, "MSACCESS.EXE", @"C:\Program Files\Microsoft Office\root\Office16\MSACCESS.EXE",
                @"""C:\Program Files\Microsoft Office\root\Office16\MSACCESS.EXE""",
                @"CORP\ito", started, "explorer.exe", null, null);
        if (h == "DEV-PC08")
            return new(pid, "java.exe", @"C:\sqldeveloper\jdk\bin\java.exe", @"java.exe -Xmx1g -jar ""C:\sqldeveloper\sqldeveloper.jar""",
                @"CORP\dev08", started, "sqldeveloper64W.exe", null, null);
        // sqlplus.exe：夜間バッチ（JP1 から cmd でバッチを実行）と、運用担当がコマンドプロンプトで手で実行
        if (h == "BATCHSV02")
            return new(pid, "sqlplus.exe", @"C:\oracle\product\19.0.0\client_1\bin\sqlplus.exe",
                @"sqlplus.exe -s batch/********@KOUKAI @D:\Batch\sql\monthly.sql", @"CORP\jp1admin", started, "cmd.exe", null, null,
                [
                    new(pid - 1, "cmd.exe", @"C:\Windows\system32\cmd.exe /c D:\Batch\月次集計.bat", started.AddSeconds(-2)),
                    new(4100, "jp1ajs2.exe", @"""C:\Program Files\HITACHI\JP1AJS2\bin\jp1ajs2.exe""", started.AddDays(-10)),
                ]);
        if (h == "OPE-PC01")
            return new(pid, "sqlplus.exe", @"C:\oracle\product\19.0.0\client_1\bin\sqlplus.exe", "sqlplus ope@KOUKAI",
                @"CORP\ope01", started, "cmd.exe", null, null,
                [
                    new(pid - 1, "cmd.exe", @"""C:\Windows\system32\cmd.exe"" ", started.AddMinutes(-5)),
                    new(5200, "explorer.exe", @"C:\Windows\Explorer.EXE", started.AddDays(-1)),
                ]);
        // DB Link 接続元 DB を使っている端末（DemoWorld.LinkOrigins）
        if (h == "KIKAN-AP01")
            return new(pid, "w3wp.exe", @"c:\windows\system32\inetsrv\w3wp.exe",
                @"c:\windows\system32\inetsrv\w3wp.exe -ap ""JuchuWeb"" -v ""v4.0""",
                @"IIS APPPOOL\JuchuWeb", started, "svchost.exe", "JuchuWeb", "Default Web Site/juchu");
        if (h == "KIKAN-AP02")
            return new(pid, "在庫照会.exe", @"D:\Kikan\Zaiko\在庫照会.exe", @"D:\Kikan\Zaiko\在庫照会.exe",
                @"CORP\kikan02", started, "explorer.exe", null, null);
        if (h == "KIKAN-BAT")
            return new(pid, "日次連携.exe", @"D:\Batch\Renkei\日次連携.exe", @"D:\Batch\Renkei\日次連携.exe /daily",
                @"CORP\batch", started, "jp1ajs2.exe", null, null);
        // その他の端末は、プロセスが終了済みとして扱う
        return null;
    }
}
