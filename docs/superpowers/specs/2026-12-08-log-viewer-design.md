# ログ表示画面 設計

## 目的

サーバーにログインしてログファイルを開かなくても、ブラウザから Batch・Server のエラー（Warning 以上）を確認できるようにする。

## 目標・対象外

- 目標：メニューの「ログ」画面（`#/logs`）で、Batch・Server の Warning 以上のログを新しい順に見られる。アプリ（Batch／Server）・レベル・期間・キーワードで絞り込める。
- 対象外：ログファイルの閲覧・ダウンロード。Information 以下の表示。ログのリアルタイム配信。
- 失敗にしてはいけないこと：ログの DB 書き込みが失敗・遅延しても、収集や API を止めない・遅くしない。ログ書き込みが自分自身のログを生んで無限に増えない。

## 方式（検討した案）

| 案 | 内容 | 採否 |
|---|---|---|
| 1. 履歴 DB にも書く | Warning 以上をファイルに加えて履歴 DB の `AppLogs` テーブルにも保存し、画面は API 経由で DB から読む | **採用**（ユーザーが選択）。Batch と Server が別サーバーでも見られ、絞り込みが容易 |
| 2. Server がログファイルを読む | Batch のログフォルダを Server の設定に書き、ファイルを解析して表示 | 不採用。別サーバー配置時に共有フォルダ・権限が必要で、ファイル解析が壊れやすい |

DB に接続できないときのエラーは DB に残らない（ファイル・イベントログには従来どおり残る）。画面にその旨を書く。

## 設計

- **エンティティ** `AppLog`（Core/Entities）：`Id`(long)、`LoggedAt`(DateTime、ローカル時刻)、`Application`（`OracleSessionHistory.Batch` 等。`IHostEnvironment.ApplicationName`）、`Level`（`Warning`/`Error`/`Critical`）、`Category`（SourceContext）、`Message`、`Exception`（null 可）、`MachineName`。索引は `LoggedAt`。長さ上限を設けて切り詰める（Message・Exception は SQL Server で nvarchar(max) 可、Category 等は上限付き）。
- **マイグレーション**：SQLite・SQL Server の両方に `AddAppLogs` を追加。
- **書き込み**（Core `Logging/DbLoggerProvider`）：`ILoggerProvider` を実装。`Log` は `Channel` に積むだけで即座に戻る（上限付き・満杯なら捨てる）。バックグラウンドの `HostedService` が数秒ごとにまとめて `AppLogs` に INSERT する。
  - 再帰防止：`Microsoft.EntityFrameworkCore.*` と自分自身のカテゴリは DB に書かない。書き込み失敗は `ILogger` ではなく（DB ロガーを通らない）ファイル側のみに残すか、捨てて次回再試行しない（ログの欠落は許容）。
  - 最低レベルは設定 `DbLog:MinimumLevel`（既定 Warning）、`DbLog:Enabled`（既定 true）。
  - Batch・Server の `Program.cs` で登録する（ServiceDefaults は Core を参照しないため）。
- **削除**：`AppDbMaintenance` に `DeleteExpiredLogsAsync`。保持日数は `DbLog:RetainedDays`（既定 31）。Batch の既存の期限切れ削除と同じタイミングで実行する。
- **API**：`GET /api/logs?app=&level=&from=&to=&q=&page=` → 新しい順に 100 件ずつ（総件数付き）。アプリの一覧は `GET /api/logs/apps`（または結果に含める）。
- **画面**：上部メニューに「ログ」を追加（設定の右）。単体の画面 `pages/LogsPage.tsx`、パス `#/logs`。絞り込み条件はセッション履歴と同様に `replaceQuery` で URL に残す。上に絞り込み（アプリ・レベル・期間・キーワード）、下に表（日時・アプリ・レベル・分類・メッセージ）。行をクリックで例外のスタックトレースを展開。手動の「更新」ボタン。
- **ドキュメント**：`docs/setup.md` のログの節と `docs/screens.md` に追記。

## 実装者に任せること

- バッチの間隔・チャネル上限の具体値、表の列幅・見た目（既存の通知ログ表に合わせる）。
- 自動更新の有無（既存画面の `useAsync` の間隔指定に合わせて可）。
