# ログ表示画面 実装計画

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Batch・Server の Warning 以上のログを履歴 DB にも保存し、メニューの「ログ」画面で絞り込んで見られるようにする。

**Architecture:** Core に `ILoggerProvider`（`DbLoggerProvider`）を作り、ログをメモリ上のキュー（上限付き `Channel`）に積むだけにする。`DbLogWriter`（`BackgroundService`）が DB の準備完了（`AppDatabaseReadiness`）を待ってから数秒ごとにまとめて `AppLogs` に INSERT する。Server に `GET /api/logs`、Client に `#/logs` の画面を追加する。

**Tech Stack:** .NET 10 / EF Core 10（SQLite・SQL Server）/ ASP.NET Core Minimal API / React + TypeScript（Vite）/ xUnit

**Spec:** `docs/superpowers/specs/2026-12-08-log-viewer-design.md`

## Global Constraints

- コメント・ドキュメント・画面文言は日本語、識別子は英語。C# は nullable・ファイルスコープ namespace。
- 日時はローカル時刻（`DateTime.Now`）。
- エンティティ変更時は SQLite・SQL Server の両方に同名のマイグレーション `AddAppLogs` を追加（`docs/development.md` の `dotnet ef migrations add` コマンド）。
- LINQ は SQLite・SQL Server の両方で変換できるものだけ。
- Client は外部 UI ライブラリ・ルーターを使わない。API の型は `src/api.ts`。API は相対パス `api/logs`。
- パッケージ追加時は `dotnet list package --vulnerable` を確認。
- ログの DB 書き込みは収集・API を止めない・遅くしない。自分自身のログで再帰しない。
- 既定値：`DbLog:Enabled`=true、`DbLog:MinimumLevel`=Warning、`DbLog:RetainedDays`=31。

## Review Focus

- DB 未作成・マイグレーション前に出たログ（起動失敗など）→ キューに残り、準備完了後に書かれる（上限を超えた分は捨てる）。Task 2 のテストで確認。
- DB 書き込みが失敗し続ける（DB 停止）→ 例外を外に出さず、警告はファイルにだけ 1 回出して次の周期で再試行。キューは上限で頭打ち。Task 2。
- EF Core 自身のログ（`Microsoft.EntityFrameworkCore.*`）と `DbLogWriter` のログは DB に書かない。Task 2。
- 非常に長いメッセージ・例外（数十 KB のスタックトレース）→ 上限で切り詰めて保存できる。Task 1・2。
- キーワード検索に `%` `_` を含む → 文字どおりに一致（既存の検索と同じエスケープ方法を使う）。Task 3。

---

### Task 1: AppLog エンティティ・マイグレーション・期限切れ削除

**Files:**
- Create: `src/OracleSessionHistory.Core/Entities/AppLog.cs`
- Modify: `src/OracleSessionHistory.Core/Data/AppDbContext.cs`（`DbSet<AppLog> AppLogs`、モデル設定）
- Modify: `src/OracleSessionHistory.Core/Data/AppDbMaintenance.cs`
- Create: マイグレーション `AddAppLogs`（`Migrations.Sqlite` / `Migrations.SqlServer` の両方。ツールで生成）
- Test: `src/OracleSessionHistory.Tests/AppDatabaseTests.cs`

**Interfaces:**
- Produces:
  - `class AppLog { long Id; DateTime LoggedAt; string Application; string Level; string Category; string Message; string? Exception; string MachineName; }`
  - `static class AppLogLimits { ApplicationLength=100; LevelLength=20; CategoryLength=256; MachineNameLength=100; MessageLength=4000; ExceptionLength=32000; }`（`Message`・`Exception` は SQL Server で nvarchar(max) にならないよう上限 4000 は nvarchar(4000)、Exception は max でよい＝索引対象外）
  - 索引：`LoggedAt`、`(Application, LoggedAt)`
  - `AppDbMaintenance.DeleteExpiredLogsAsync(AppDbContext db, DateTime cutoff, CancellationToken ct) : Task<int>`（`LoggedAt < cutoff` を `ExecuteDeleteAsync`）

- [ ] **Step 1: 失敗するテストを書く** — `AppDatabaseTests` に `期限切れのログだけ削除する`：SQLite インメモリ（マイグレーション適用）に `LoggedAt` が 40 日前・10 日前の 2 件を入れ、`DeleteExpiredLogsAsync(db, now.AddDays(-31))` が 1 を返し、残りが 10 日前の 1 件であること。
- [ ] **Step 2: `dotnet test --filter 期限切れのログだけ削除する` で失敗（コンパイルエラー）を確認**
- [ ] **Step 3: エンティティ・`AppDbContext`・`DeleteExpiredLogsAsync` を実装**
- [ ] **Step 4: 両プロバイダーに `AddAppLogs` マイグレーションを生成**（`dotnet tool restore` の後、`docs/development.md` の 2 コマンド）。生成内容が `AppLogs` テーブルと索引だけであることを確認
- [ ] **Step 5: `dotnet test src/OracleSessionHistory.sln` が全件 PASS**（`AppDbMigrationTests`・`SqlServerでインデックス対象の列がmax型でない` を含む）
- [ ] **Step 6: コミット** `ログを保存する AppLogs テーブルを追加`

### Task 2: DB へのログ出力（DbLoggerProvider / DbLogWriter）

**Files:**
- Create: `src/OracleSessionHistory.Core/Logging/DbLogOptions.cs`、`DbLogQueue.cs`、`DbLoggerProvider.cs`、`DbLogWriter.cs`、`DbLoggingExtensions.cs`
- Modify: `src/OracleSessionHistory.Core/OracleSessionHistory.Core.csproj`（`Microsoft.Extensions.Hosting.Abstractions` 10.0.x を追加。脆弱性確認）
- Modify: `src/OracleSessionHistory.Batch/Program.cs`、`src/OracleSessionHistory.Server/Program.cs`（`builder.AddDbLogging()`）
- Modify: `src/OracleSessionHistory.Batch/CollectorHost.cs`（6 時間ごとの削除で `DeleteExpiredLogsAsync` も呼ぶ。`IOptions<DbLogOptions>` の `RetainedDays`）
- Modify: `src/OracleSessionHistory.Batch/appsettings.json`、`src/OracleSessionHistory.Server/appsettings.json`（`"DbLog": { "Enabled": true, "MinimumLevel": "Warning", "RetainedDays": 31 }`）
- Test: `src/OracleSessionHistory.Tests/DbLoggingTests.cs`

**Interfaces:**
- Consumes: Task 1 の `AppLog`・`AppLogLimits`・`AppDbContext.AppLogs`、既存の `AppDatabaseReadiness`、`IDbContextFactory<AppDbContext>`
- Produces:
  - `DbLogOptions { bool Enabled = true; LogLevel MinimumLevel = Warning; int RetainedDays = 31; }`（セクション `DbLog`）
  - `DbLogQueue`（singleton）：`bool TryEnqueue(AppLog log)`（容量 5,000、満杯なら false で捨てる）、`IReadOnlyList<AppLog> Drain(int max)`
  - `DbLoggerProvider(DbLogQueue queue, string application, LogLevel minimumLevel)`。`static bool ShouldWrite(string category, LogLevel level, LogLevel minimumLevel)`：`level >= minimumLevel` かつ `level != None` かつ category が `Microsoft.EntityFrameworkCore` で始まらず、`typeof(DbLogWriter).FullName` でもない。Logger は `LoggedAt=DateTime.Now`、`MachineName=Environment.MachineName`、Message・Exception（`exception.ToString()`）を `AppLogLimits` で切り詰めてキューに積む
  - `DbLogWriter(DbLogQueue, IDbContextFactory<AppDbContext>, AppDatabaseReadiness, ILogger<DbLogWriter>) : BackgroundService`。`internal Task<int> FlushAsync(CancellationToken ct)`：最大 500 件を取り出して `AddRange`+`SaveChanges`、件数を返す。失敗時は例外を投げず、取り出した分は捨て、`logger.LogWarning` は連続失敗の 1 回目だけ。`ExecuteAsync` は readiness を待ち、3 秒ごとに `FlushAsync`、停止時に残りを 1 回 Flush
  - `DbLoggingExtensions.AddDbLogging<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder`：`DbLog:Enabled` が false なら何もしない。`DbLogQueue`・`DbLogWriter`（HostedService）を登録し、`builder.Logging.AddProvider(new DbLoggerProvider(queue, builder.Environment.ApplicationName, minLevel))`

- [ ] **Step 1: 失敗するテストを書く**（`DbLoggingTests`）
  - `ShouldWriteはWarning以上だけ`：`ShouldWrite("X", Information, Warning)` false、`Warning`/`Error` true
  - `ShouldWriteはEFCoreと自分自身を除く`：`"Microsoft.EntityFrameworkCore.Database.Command"` と `typeof(DbLogWriter).FullName!` は Error でも false
  - `Loggerはキューに積み長い値を切り詰める`：provider の logger で `LogError(new Exception(new string('x', 40000)), "{M}", new string('a', 5000))` → `Drain` した 1 件の `Message.Length == AppLogLimits.MessageLength`、`Exception.Length <= AppLogLimits.ExceptionLength`、`Level=="Error"`、`Application` が渡した名前
  - `キューは上限を超えたら捨てる`：5,001 件目の `TryEnqueue` が false
  - `FlushAsyncでDBに保存する`：SQLite インメモリ（マイグレーション適用）の factory で、2 件積んで `FlushAsync` が 2、`AppLogs` が 2 件
  - `FlushAsyncはDB失敗時に例外を出さない`：マイグレーションしていない DB（テーブル無し）で `FlushAsync` が例外を投げず 0 を返し、キューが空になる
- [ ] **Step 2: `dotnet test --filter DbLoggingTests` で失敗を確認**
- [ ] **Step 3: Core に `Microsoft.Extensions.Hosting.Abstractions` を追加し、`dotnet list src/OracleSessionHistory.Core package --vulnerable` で脆弱性なしを確認**
- [ ] **Step 4: `Logging/` の 5 ファイルを実装**
- [ ] **Step 5: Batch・Server の `Program.cs` に `builder.AddDbLogging();`（`AddServiceDefaults()` の直後）、appsettings に `DbLog`、`CollectorHost` の削除に `DeleteExpiredLogsAsync(db, DateTime.Now.AddDays(-RetainedDays))` を追加**（`CollectionService.CleanupAsync` と同様に factory で DbContext を作る。削除件数は既存の Information ログに合算してよい）
- [ ] **Step 6: `dotnet build src/OracleSessionHistory.sln` と `dotnet test src/OracleSessionHistory.sln` が PASS**
- [ ] **Step 7: コミット** `Warning 以上のログを履歴 DB にも保存する`

### Task 3: ログ取得 API

**Files:**
- Create: `src/OracleSessionHistory.Server/Api/LogEndpoints.cs`
- Modify: `src/OracleSessionHistory.Server/Program.cs`（`app.MapLogEndpoints();`）
- Test: `src/OracleSessionHistory.Tests/LogEndpointTests.cs`

**Interfaces:**
- Consumes: `AppDbContext.AppLogs`、既存の `PagedResult<T>`（`Server/Support/QueryHelpers.cs`）とキーワード検索の LIKE エスケープ（`SessionEndpoints` が使っている `QueryHelpers` の関数を再利用）
- Produces:
  - `record LogSearch(string? App, string? Level, DateTime? From, DateTime? To, string? Q, int Page = 1, int PageSize = 100)`
  - `record AppLogDto(long Id, DateTime LoggedAt, string Application, string Level, string Category, string Message, string? Exception, string MachineName)`
  - `record LogPage(PagedResult<AppLogDto> Result, IReadOnlyList<string> Applications)`
  - `internal static Task<LogPage> LogEndpoints.QueryAsync(AppDbContext db, LogSearch s, CancellationToken ct)`：`LoggedAt` 降順・`Id` 降順。`App` 完全一致、`Level` は「その レベル以上」（`Warning` → Warning/Error/Critical、`Error` → Error/Critical）、`From <= LoggedAt < To`、`Q` は Message・Category・Exception の部分一致。PageSize は 1〜500 に丸める。`Applications` は `AppLogs` の `Application` の重複なし一覧（昇順）
  - `GET /api/logs`（クエリ `app, level, from, to, q, page, pageSize`）

- [ ] **Step 1: 失敗するテストを書く**（SQLite インメモリ、`NotificationEndpointTests` と同じ準備）
  - `新しい順に返す`、`アプリで絞り込む`、`Errorを指定するとWarningを除く`、`期間で絞り込む`、`キーワードは例外の本文にも一致する`、`キーワードの%は文字どおり一致する`、`ページングと総件数`（150 件 → 1 ページ目 100 件・Total 150）、`Applicationsは重複なし`
- [ ] **Step 2: `dotnet test --filter LogEndpointTests` で失敗を確認**
- [ ] **Step 3: `LogEndpoints.cs` を実装し `Program.cs` に登録**
- [ ] **Step 4: `dotnet test src/OracleSessionHistory.sln` が PASS**
- [ ] **Step 5: コミット** `ログを検索する API を追加`

### Task 4: ログ画面・ドキュメント

**Files:**
- Modify: `src/OracleSessionHistory.Client/src/api.ts`（型 `AppLog`・`LogPage`・`LogSearch`、`api.logs(search)`）
- Create: `src/OracleSessionHistory.Client/src/pages/LogsPage.tsx`
- Modify: `src/OracleSessionHistory.Client/src/App.tsx`（`menus` の「設定」の後に `{ path: '/logs', label: 'ログ' }`、`case '/logs'`）
- Modify: `src/OracleSessionHistory.Client/src/styles.css`（必要な分だけ）
- Modify: `docs/setup.md`（ログの節に `DbLog` 設定と「画面の『ログ』で見られる。DB に接続できないときのエラーはファイルだけ」）、`docs/screens.md`（「ログ」画面の節）、`CLAUDE.md`（構成表の Client の画面一覧に「ログ」を追記）

**Interfaces:**
- Consumes: Task 3 の `GET /api/logs` と DTO（camelCase の JSON）

- [ ] **Step 1: `api.ts` に型と `logs` を追加**（`Paged<T>` を再利用）
- [ ] **Step 2: `LogsPage` を実装**
  - 絞り込み：アプリ（「すべて」＋ `applications`。表示は `OracleSessionHistory.` を除いた `Batch`/`Server`）、レベル（Warning 以上（既定）／Error 以上）、期間（from・to の日付）、キーワード、「検索」ボタン。条件は `replaceQuery('/logs', …)` で URL に残し、`query` から復元（`SessionsPage` と同じ方式）
  - 表：日時（`yyyy/MM/dd HH:mm:ss`）・アプリ・レベル（Error 以上は赤のバッジ、Warning は黄）・分類（`SourceContext` の最後の `.` 以降を表示、全体はツールチップ）・メッセージ（1 行に省略）・端末。行クリックでメッセージ全文と例外を `<pre>` で展開
  - 上に「更新」ボタン、下にページング（前へ／次へ・総件数）、0 件なら「ログはありません」
  - 画面上部の説明 1 行：「Batch・Server の Warning 以上のログ（31 日分）。履歴 DB に接続できないときのエラーは、各アプリの logs フォルダのファイルにだけ記録されます。」
- [ ] **Step 3: `App.tsx` にメニューと `case '/logs'` を追加**
- [ ] **Step 4: `cd src/OracleSessionHistory.Client && npm run typecheck && npm run build` が成功**
- [ ] **Step 5: AppHost で起動し、ブラウザで「ログ」画面を開いて表示・絞り込み・展開を確認**（デモ環境で Warning が無ければ、存在しない接続文字列の監視対象を一時的に追加して取得失敗のログを出す）
- [ ] **Step 6: ドキュメントを更新**
- [ ] **Step 7: コミット** `ログ画面を追加`
