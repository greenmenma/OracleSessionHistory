# アクセス通知（メール）設計

## 目的

監視対象の Oracle DB は SQL Server へ移行する予定で、Oracle を使っているアプリを順に改修している。
**改修が終わったアプリから、まだ Oracle への接続が来ていないこと**を確かめるため、
指定したアプリの接続を検知したらメールで知らせる。

- 来るはずのない接続を見つけるのが目的なので、既定は **1 接続ごとに通知**（毎回）。
- 頻繁に来る場合に備えて、通知先ごとに **1 時間ごとにまとめて** も選べるようにする。

## ゴール／非ゴール／やってはいけないこと

- ゴール
  - 通知先（名前・メールアドレス）を登録し、接続アプリ表の行を紐付ける。
  - 紐付けた行に当たる新しい接続を Batch が検知してメールを送る。
  - 送った記録を残し、同じ接続を二重に送らない。設定画面で送信履歴を見られる。
- 非ゴール
  - Teams・Slack 等メール以外への通知。
  - 接続を遮断する機能。
  - DB Link 利用元（`DbLinkUsage`）のうち、監視対象のセッションと対応付けられていないもの（SQL 一致・シノニム）の通知。接続アプリ表に出ない接続のため対象外（接続アプリ表と同じ範囲にする）。
- やってはいけないこと
  - メール送信・照合の失敗がセッション収集に影響すること（`CollectorHost` とは別のループにする）。
  - アプリ名の確定前に照合して、通知が漏れること（下記「照合のタイミング」）。
  - SMTP のパスワードを API で返すこと。

## 方式の比較（決定済み）

| 方式 | 内容 | 判断 |
|---|---|---|
| **Batch の独立した通知ループ** | 1 分ごとに新しいセッションを紐付けと照合し、送信記録で重複を防ぐ | **採用** |
| 収集処理の中で送る | 新規セッションの追加時に送る | 不採用。アプリ名（WMI）・DB Link 接続元が後から確定するため照合できず、失敗が収集に影響する |
| 日次レポートのみ | 1 日 1 回まとめて送る | 不採用。毎回通知の希望に合わない |

紐付けの単位（ユーザーが選択）：**接続アプリ表の行**（端末別・アプリ別のどちらの行でも）。
選んだ行の下の段もすべて対象。アプリ別の行のみに紐付ける案は、プール・実行元を端末ごとに区別できないため不採用。

## 動作

### 紐付けの対象（行の種類と一致条件）

紐付けは行のキーを保存する。照合は Core の純粋関数 `AccessRuleMatcher`（`AccessRuleMatcherTests`）で行い、
キーを段ごとに解釈してセッションの値と比べる（文字列は大文字小文字を区別しない・前後の空白を除く）。

**端末別の行**（キー `machine:…\n exe:…\n …`、`ConnectionTreeKeys.Of` の形）

| 段 | 一致条件 |
|---|---|
| `machine:X`（1 段目） | `Machine` が X（空は `SessionEndpoints.UnknownMachine` と同じ扱い） |
| `exe:E` | `AppIdentifier.SplitForTree(Program, AppName).Exe` が E |
| `app:S` | 同 `.Sub` が S（DB Link 経由でないセッション） |
| `other:…` | 同 `.Sub` が null（DB Link 経由でないセッション） |
| `dblink:L` | DB Link 経由（`LinkOriginApp` あり）で `LinkOriginSource` が L（未設定は UnknownMachine） |
| `dblink` の下の `machine:X` | `LinkOriginMachine` が X |
| その下の `exe:` / `app:` / `other:` | `SplitForTree(null, LinkOriginApp)` で上と同じ |

キーが途中の段で終わる場合は、そこまでの段がすべて一致すれば対象（下の段すべて）。

**アプリ別の行**（キー `byapp:` + `ToAppView` の GroupKey）

| GroupKey | 一致条件（DB Link 経由は接続元のアプリで判定） |
|---|---|
| `appname:A` | `AppIdentifier.AppUnitName(exe, sub)` が A |
| `EXE\nSUB` | exe・sub が一致 |
| `rest\nEXE` | exe が一致し sub が null |

端末別の木（`ReportEndpoints`）と同じ分け方であることを、デモデータから木を作り、各最下段の行のキーで
そのセッションが一致することを確かめるテストで保証する。

### 照合の対象とタイミング

- 対象：画面と同じく `SessionQueries.WhereVisible` を通るセッション（Oracle 内部プロセス・このシステム自身を除く）。
- 対象になるセッション：紐付けの登録時刻以降に初めて現れたもの（`FirstSeenAt >= 紐付けの CreatedAt`）と、登録時点で接続中だったもの（改修後も古いプールが残っている場合を拾うため）。
- **アプリ名の確定を待つ**：次のどれかを満たしたセッションから照合する。
  - `ProcInfoState` が `Pending` でない、かつ ORACLE.EXE（DB Link の可能性）なら `LinkOriginApp` が設定済み
  - `FirstSeenAt` から 10 分（`Notification:SettleMinutes`）経過（確定しないまま、その時点の値で照合）
- 確定待ちの間に別の行の条件に当たっていても、確定後の値で 1 回だけ照合する（確定前の値では送らない）。
- 走査範囲：`FirstSeenAt` が直近 1 日のセッション（と接続中のもの）から、送信記録に無いものを探す。Batch が 1 日以上止まっていた分は通知しない（ログに件数を出す）。

### 送信

- **毎回**：照合した接続ごとに 1 通。同じ周期で同じ通知先に複数あれば、1 通にまとめず 1 接続 1 通（件名で区別できるように）。1 周期で 1 通知先あたり 20 通を超える場合は、超えた分を 1 通のまとめにする（メールの洪水を防ぐ）。
- **1 時間ごと**：毎時 0 分以降の最初の周期で、前回以降に照合した接続を 1 通にまとめる。0 件なら送らない。
- 件名：`[Oracle接続通知] {アプリ（日本語名があれば日本語名）} が {監視対象} に接続しました`（まとめは `[Oracle接続通知] {n} 件の接続（{期間}）`）
- 本文（テキスト）：紐付けた行（経路表示 `PathLabel`）、監視対象、ログオン時刻、実行端末、アプリ・補足、実行ユーザ（AD の表示名とアカウント）、接続ユーザ、DB Link 経由なら接続元（アプリからの経路）、最終 SQL（先頭 500 文字）、画面の URL（設定の「画面の URL」+ `#/sessions?...` でそのセッションの履歴を開く）。
- 送信失敗：Warning ログ、送信記録にエラーを残し、次の周期で再送。5 回失敗したらあきらめる（設定画面の送信履歴に「失敗」と表示）。
- SMTP に接続できない場合も、照合と記録は進める（記録は「未送信」として残り、送れるようになったら送る）。

### メール送信の実装

- `IMailSender`（Core）。本番は `SmtpMailSender`（.NET 標準の `System.Net.Mail.SmtpClient`。パッケージ追加なし。社内リレー想定）。
- デバッグ用に「送信方式：SMTP／フォルダに保存」を持ち、フォルダの場合は `logs/mail/` に .eml を保存する（macOS でも確認できるように。`SpecifiedPickupDirectory`）。

## データ

エンティティを追加し、SQLite・SQL Server の両方に同じ名前のマイグレーション（`AddAccessNotification`）を追加する。

| テーブル | 内容 |
|---|---|
| `MailSettings`（1 行） | 有効、送信方式（Smtp／Pickup）、SMTP サーバー・ポート・SSL（StartTLS）・アカウント・パスワード、差出人、画面の URL、UpdatedAt |
| `NotifyRecipients` | 名前、メールアドレス（カンマ区切りで複数可、各 256 文字以内・最大 10 件）、通知方法（`Each`／`Hourly`）、有効、CreatedAt、UpdatedAt |
| `NotifyRules` | 通知先 Id、行のキー（450 文字）、表示用の経路（`PathLabel`）、CreatedAt。同じ通知先に同じキーは 1 つ |
| `NotifyLogs` | 通知先 Id、ルール Id、セッション Id、照合時刻、送信時刻（null は未送信）、試行回数、エラー。一意キー（通知先 Id, セッション Id）＝ 1 接続は通知先ごとに 1 回 |

- セッション削除（`AppDbMaintenance`）で、削除するセッションの `NotifyLogs` も消す（または外部キーを付けず残す。→ 作る人の判断。ただし SQL Server で外部キーの連鎖削除が他と衝突しないこと）。
- 通知先・ルールの削除で、その `NotifyLogs` も消す。

## 画面

### 設定 → 通知

```
通知 ───────────────────────────────────────────────
メール送信  [有効]  SMTP: mail.example.local:25  差出人: oracle-monitor@...
            [編集]  [テスト送信…]

通知先                                              [追加]
 名前          メールアドレス          通知方法    紐付け  状態
 移行チーム    a@x, b@x               毎回        5 行    有効   [編集]
 山田          yamada@x               1時間ごと   1 行    無効   [編集]

送信履歴（直近 100 件）
 照合時刻          通知先      アプリ（紐付けた行）           送信     
 12/07 10:15:03   移行チーム   販売管理.exe（PC-SALES01）    10:15:04
 12/07 10:16:10   移行チーム   WEB01 → w3wp.exe → JuchuWeb   失敗（3 回）
```

- 通知先の編集ダイアログ：名前、メールアドレス、通知方法、有効、紐付けた行の一覧（経路表示・削除ボタン）。
- テスト送信：宛先を入力して 1 通送り、結果（成功・エラー内容）を表示する。送信は Server から行う（Batch を待たない）。

### 接続アプリ表

- 各行の操作（✎ の隣、マウスを載せると表示）に 🔔 を追加。クリックで通知先のチェックリストを出し、チェックした通知先にこの行を紐付ける（外すと削除）。
- 紐付けがある行は 🔔 を常に表示（ツールチップに通知先の名前）。
- 端末別・アプリ別のどちらでも同じ。アプリ別の経路ダイアログの行（端末別の最下段の行）にも付ける。

## API

| メソッド | パス | 内容 |
|---|---|---|
| GET / PUT | `/api/mail-settings` | 送信設定（パスワードは返さず `hasPassword`。空で送ると変更しない） |
| POST | `/api/mail-settings/test` | テスト送信 |
| GET / POST / PUT / DELETE | `/api/notify-recipients` | 通知先（紐付けた行を含む） |
| GET / PUT | `/api/notify-rules?key=…` | 行に紐付けた通知先 Id の一覧／置き換え |
| GET | `/api/notify-logs` | 送信履歴（直近 100 件） |

接続アプリ表の API（`/api/connection-counts`）の各行に、紐付けた通知先の名前を付ける（🔔 表示用）。

## 構成

| 置き場所 | クラス |
|---|---|
| Core | `AccessRuleMatcher`（純粋関数）、`NotificationService`（照合・送信の 1 周期）、`IMailSender` / `SmtpMailSender`、`NotificationMessageBuilder`（件名・本文、純粋関数） |
| Batch | `NotificationCollector`（`UserNameCollector` と同じ形の BackgroundService。`Notification:IntervalSeconds` 既定 60、0 で無効） |
| Server | `NotificationEndpoints` |
| Client | `components/NotifySettingsSection.tsx`、`components/NotifyRuleDialog.tsx`、`api.ts` に型 |
| docs | `docs/notification.md`（新規）、`architecture.md`・`screens.md` に追記 |

## テスト

- `AccessRuleMatcherTests`：各段の一致・途中の段で終わるキー・DB Link 経由・アプリ別の 3 種類、木のキーとの整合。
- `NotificationServiceTests`：確定待ち、二重送信しない、登録前のセッションを送らない（接続中は送る）、送信失敗の再試行と上限、1 時間まとめ、1 周期の上限。
- `NotificationMessageBuilderTests`：件名・本文。
- `AppDatabaseTests` / `AppDbMigrationTests`：スキーマ変更。

## 作る人に任せること

- `NotifyLogs` の削除の扱い（上記）、送信履歴の画面の細かい列。
- 本文の細かい書式。
