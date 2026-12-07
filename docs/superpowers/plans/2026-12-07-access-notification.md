# アクセス通知（メール） 実装計画

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 接続アプリ表の行を通知先に紐付け、その行に当たる Oracle への接続を Batch が検知してメールを送る。

**Architecture:** 照合（`AccessRuleMatcher`）と文面（`NotificationMessageBuilder`）は Core の純粋関数。1 周期の処理（`NotificationService`）は Core、ループ（`NotificationCollector`）は Batch。設定・通知先・紐付け・送信履歴は履歴 DB に保存し、Server の API と Client の設定画面・接続アプリ表から編集する。

**Tech Stack:** .NET（EF Core、Minimal API、BackgroundService、`System.Net.Mail`）、xUnit、React + TypeScript（Vite）

**Spec:** `docs/superpowers/specs/2026-12-07-access-notification-design.md`

## Global Constraints

- コメント・ドキュメント・画面文言は日本語、識別子は英語。C# は nullable・ファイルスコープ namespace。
- パッケージを追加しない（メールは `System.Net.Mail`）。
- 通知の失敗をセッション収集に影響させない（`CollectorHost` とは別の BackgroundService）。例外は `ILogger` で Warning 以上。
- 日時は `DateTime.Now`（ローカル時刻）。
- LINQ は SQLite・SQL Server の両方で変換できるもの。エンティティ変更時は両方に同じ名前のマイグレーション `AddAccessNotification`。
- SMTP のパスワードは API で返さない（`HasPassword`、`"********"` / null は変更なし、空文字はクリア ― `ProcessSettingsEndpoints` と同じ規則）。
- Client は相対パス（`api/...`）、外部 UI ライブラリなし、API の型は `src/api.ts`。
- 値：照合周期 `Notification:IntervalSeconds` = 60（0 以下で無効）、確定待ち `Notification:SettleMinutes` = 10、走査範囲 1 日、1 周期 1 通知先あたり個別送信 20 通、送信試行の上限 5 回、送信履歴 100 件、最終 SQL は本文に先頭 500 文字、メールアドレス 1 件 256 文字・最大 10 件。

## Review Focus

1. 端末名・アプリ名の大文字小文字や前後の空白が木と違うセッション → 木で同じ行に入るなら通知される（Task 1 のテスト `大文字小文字と空白を区別しない`）。
2. 紐付け登録より前に接続し、登録後も接続中のプール → 1 回だけ通知される（Task 4 `登録前から接続中のセッションも1回通知する`）。
3. DB Link 経由（ORACLE.EXE）で接続元が確定する前の周期 → 確定前の値で通知せず、確定後に接続元のアプリの行で通知される（Task 4 `DBLinkの接続元が確定するまで待つ`）。
4. SMTP が落ちている間の接続 → 失われず、復旧後の周期で送られる。5 回失敗で打ち切り（Task 4 `送信失敗は再試行し5回で打ち切る`）。
5. 同じ接続が同じ通知先の複数の行に当たる → 1 通だけ（Task 4 `複数の行に当たっても1通`）。

---

### Task 1: 照合の純粋関数 `AccessRuleMatcher`

**Files:**
- Create: `src/OracleSessionHistory.Core/Notifications/ConnectionTreeKinds.cs`
- Create: `src/OracleSessionHistory.Core/Notifications/AccessRuleMatcher.cs`
- Modify: `src/OracleSessionHistory.Server/Api/ReportEndpoints.cs`（`ConnectionCountKinds` の値・`AppViewKeyPrefix` を Core の定数に置き換える）、`SessionEndpoints.cs`（`UnknownMachine` を Core の定数を参照）
- Test: `src/OracleSessionHistory.Tests/AccessRuleMatcherTests.cs`

**Interfaces:**
- Produces:
  - `static class ConnectionTreeKinds { const string Machine="machine", Exe="exe", App="app", DbLink="dblink", Other="other", AppViewKeyPrefix="byapp:", AppNamePrefix="appname:", UnknownMachine="(不明)"; const char Separator='\n'; static string AppKeyOf(string appName) /* AppNamePrefix + Trim().ToUpperInvariant() */; }`（Server の `ConnectionTreeKeys.AppNamePrefix`・`AppKeyOf`、 `ConnectionCountKinds.*`・`ConnectionTreeKeys.Separator`・`SessionEndpoints.UnknownMachine`・`ReportEndpoints.AppViewKeyPrefix` はこれを参照するよう置き換え、値は変えない）
  - `sealed record AccessSubject(string? Machine, string? Program, string AppName, string? LinkSource, string? OriginMachine, string? OriginApp)`、`bool Linked => OriginApp is not null`、`static AccessSubject From(TrackedSession s)`（`LinkSource`・`OriginMachine` は `LinkOriginApp` がある場合だけ入れる）
  - `static class AccessRuleMatcher { static bool Matches(string ruleKey, AccessSubject s); static bool IsValidKey(string? key); }`

一致条件は設計書「紐付けの対象」の表のとおり。端末別キーは段を左から順に評価し、`dblink` 段の後の `machine`/`exe`/`app`/`other` は接続元の値で評価する。`dblink` 段が無いキーで `exe` の下の `app`/`other` は DB Link 経由でないセッションだけ一致（`exe` 段までのキーは DB Link 経由も含む＝木の `exe` 行は `all`）。アプリ別キー（`byapp:` 接頭辞）は `appname:A`／`rest\nEXE`／`EXE\nSUB`（SUB 空は sub null）で、DB Link 経由は `SplitForTree(null, OriginApp)`、それ以外は `SplitForTree(Program, AppName)` の (exe, sub) を使う。比較は Trim + OrdinalIgnoreCase。`IsValidKey` は、`machine:` か `byapp:` で始まり、各段が既知の種類で 450 文字以内なら true。

- [ ] **Step 1: 失敗するテストを書く**（`AccessRuleMatcherTests`）

```csharp
static AccessSubject Direct(string machine, string program, string app) => new(machine, program, app, null, null, null);
static AccessSubject Linked(string dbMachine, string source, string originMachine, string originApp) =>
    new(dbMachine, "ORACLE.EXE", "ORACLE.EXE", source, originMachine, originApp);

[Fact] void 端末の行は端末のすべての接続に一致する()
  => Assert.True(Matches("machine:WEB01", Direct("WEB01", "w3wp.exe", "IIS: Juchu")));
[Fact] void プールの行()
  { Assert.True(Matches("machine:WEB01\nexe:w3wp.exe\napp:Juchu", Direct("WEB01","w3wp.exe","IIS: Juchu")));
    Assert.False(Matches("machine:WEB01\nexe:w3wp.exe\napp:Juchu", Direct("WEB01","w3wp.exe","IIS: Other")));
    Assert.False(Matches("machine:WEB01\nexe:w3wp.exe\napp:Juchu", Direct("WEB02","w3wp.exe","IIS: Juchu"))); }
[Fact] void 区別なしの行はsubが無いものだけ()
  => Assert.True(Matches("machine:WEB01\nexe:w3wp.exe\nother:(プール不明)", Direct("WEB01","w3wp.exe","w3wp.exe")));
[Fact] void DBLink経由は接続元で判定する()
  { var s = Linked("DB01","基幹DB","AP01","在庫照会.exe");
    Assert.True(Matches("machine:DB01\nexe:ORACLE.EXE\ndblink:基幹DB\nmachine:AP01\nexe:在庫照会.exe", s));
    Assert.True(Matches("machine:DB01\nexe:ORACLE.EXE", s));
    Assert.False(Matches("machine:AP01", s)); }
[Fact] void 接続元不明のORACLE_EXEはotherに一致し_dblinkに一致しない()
[Fact] void アプリ別_アプリ単位() => Assert.True(Matches("byapp:appname:販売管理.EXE", Direct("PC1","販売管理.exe","販売管理.exe")));
[Fact] void アプリ別_DBLink経由も接続元のアプリで一致する()
[Fact] void アプリ別_プールは実行ファイルと名前() // "byapp:W3WP.EXE\nJUCHU"
[Fact] void アプリ別_不明の行() // "byapp:rest\nW3WP.EXE" は IIS: 無しの w3wp に一致、IIS: Juchu に不一致
[Fact] void 大文字小文字と空白を区別しない() => Assert.True(Matches("machine:web01\nexe:W3WP.EXE", Direct(" WEB01 ","w3wp.exe","w3wp.exe")));
[Fact] void 端末名が空は不明の行() => Assert.True(Matches("machine:(不明)", Direct("", "a.exe", "a.exe")));
[Theory] 不正なキー: "", "appname:X", "machine:A\nfoo:B", 451 文字 → IsValidKey false
```

木との整合（`ApiQueryTests` と同じ SQLite インメモリの作り方で、同ファイル内に `public sealed class AccessRuleTreeConsistencyTests : IDisposable`）：

```csharp
[Fact] async Task 木の各行のキーはその行のセッションに一致し_他の行の最下段のセッションに一致しない()
// 直接接続（exe 単独・w3wp のプール 2 つ＋プール不明・sqlplus の実行元）と DB Link 経由（接続元 2 端末）の
// セッションを入れ、QueryConnectionTreeAsync と ToAppView の全行について、
// その行に数えられるセッション（最下段の行を辿って集めた Id）にはすべて Matches=true、
// それ以外の最下段のセッションには false であることを確かめる（行→セッションの対応はテスト側で
// 各セッション 1 件ずつ固有の端末・アプリ名にして最下段の行のキーから逆引きする）
```

- [ ] **Step 2: 失敗を確認** — `dotnet test src/OracleSessionHistory.sln --filter "FullyQualifiedName~AccessRule"` → コンパイルエラー
- [ ] **Step 3: 実装**（上記 Interfaces。Server の定数を Core 参照に置き換え）
- [ ] **Step 4: 成功を確認** — 同コマンドで PASS、`dotnet test src/OracleSessionHistory.sln` 全体も PASS
- [ ] **Step 5: コミット** `接続アプリ表の行とセッションの照合（AccessRuleMatcher）を追加する`

---

### Task 2: エンティティ・マイグレーション

**Files:**
- Create: `src/OracleSessionHistory.Core/Entities/Notification.cs`（下の 4 クラスと `NotifyLimits`・`NotifyModes`・`MailDeliveryMethods`）
- Modify: `src/OracleSessionHistory.Core/Data/AppDbContext.cs`、`src/OracleSessionHistory.Core/Data/AppDbMaintenance.cs`
- Create: `Migrations.Sqlite` / `Migrations.SqlServer` に `AddAccessNotification`（`docs/development.md` のコマンド）
- Test: `src/OracleSessionHistory.Tests/AppDatabaseTests.cs`

**Interfaces:**
- Produces:
  - `MailSettings { int Id (SingletonId=1, ValueGeneratedNever); bool Enabled; string DeliveryMethod (MailDeliveryMethods.Smtp="Smtp" | Pickup="Pickup"); string? SmtpHost(256); int SmtpPort=25; bool UseSsl; string? UserName(256); string? Password; string? From(256); string? BaseUrl(500); DateTime UpdatedAt }`
  - `NotifyRecipient { int Id; string Name(100); string Emails(2600, カンマ区切り); string Mode (NotifyModes.Each="Each" | Hourly="Hourly"); bool Enabled; DateTime CreatedAt; DateTime UpdatedAt; DateTime? LastDigestAt; List<NotifyRule> Rules }`
  - `NotifyRule { int Id; int RecipientId; string NodeKey(450); string Label(500); DateTime CreatedAt }` 一意 `(RecipientId, NodeKey)`、Recipient 削除で Cascade
  - `NotifyLog { long Id; int RecipientId; int? RuleId; long SessionId; DateTime MatchedAt; DateTime? SentAt; int Attempts; DateTime? LastAttemptAt; string? Error(1000) }` 一意 `(RecipientId, SessionId)`、インデックス `(RecipientId, SentAt)`・`MatchedAt`。Recipient 削除で Cascade。Rule・Session への外部キーは張らない（連鎖経路の衝突を避ける）
  - `NotifyLimits { NodeKeyLength=450; LabelLength=500; NameLength=100; EmailLength=256; MaxEmails=10; MaxAttempts=5; MaxEachPerRun=20 }`
  - DbSet 名：`MailSettings`、`NotifyRecipients`、`NotifyRules`、`NotifyLogs`
  - `AppDbMaintenance`：`DeleteExpiredAsync`・`DeleteTargetAsync` で、削除するセッションの `NotifyLogs` を先に `ExecuteDeleteAsync`

- [ ] **Step 1: 失敗するテストを書く** — `AppDatabaseTests` に `通知の表を保存し_セッション削除で送信履歴も消える`（SQLite で Recipient＋Rule＋Log を保存 → `DeleteExpiredAsync` で対象セッションの Log が消え、Rule は残る）。SQL Server を使う既存テストがあれば同じ形で追加。
- [ ] **Step 2: 失敗を確認** — `dotnet test src/OracleSessionHistory.sln --filter "FullyQualifiedName~AppDatabase"` → コンパイルエラー
- [ ] **Step 3: エンティティ・DbContext・AppDbMaintenance を実装し、両プロバイダーにマイグレーションを追加**
- [ ] **Step 4: 成功を確認** — `dotnet test src/OracleSessionHistory.sln`（`AppDbMigrationTests` 含む）PASS
- [ ] **Step 5: コミット** `通知先・紐付け・送信履歴・メール設定の表を追加する`

---

### Task 3: 文面 `NotificationMessageBuilder`

**Files:**
- Create: `src/OracleSessionHistory.Core/Notifications/NotificationMessageBuilder.cs`
- Test: `src/OracleSessionHistory.Tests/NotificationMessageBuilderTests.cs`

**Interfaces:**
- Produces:
  - `sealed record NotifyItem(long SessionId, string RuleLabel, string TargetName, DateTime LogonTime, string? Machine, string AppName, string? AppDetail, string? AppDisplayName, string? OsUser, string? OsUserDisplayName, string? Username, string? LinkOriginMachine, string? LinkOriginApp, string? LinkOriginRoute, string? LastSqlText)` — DB Link 経由なら `AppName` 等は接続元のアプリを入れる（Task 4 が組み立てる）
  - `sealed record MailContent(string Subject, string Body)`
  - `static class NotificationMessageBuilder { MailContent Single(NotifyItem item, string? baseUrl); MailContent Digest(IReadOnlyList<NotifyItem> items, string? baseUrl); string? SessionUrl(string? baseUrl, long sessionId); }`

件名（固定文言）：Single は `[Oracle接続通知] {AppDisplayName ?? AppName} が {TargetName} に接続しました`、Digest は `[Oracle接続通知] {n} 件の接続（{最小LogonTime:MM/dd HH:mm}〜{最大:MM/dd HH:mm}）`。本文はラベル付きの行（紐付けた行・監視対象・ログオン `yyyy/MM/dd HH:mm:ss`・実行端末・アプリ（補足）・実行ユーザ `表示名（アカウント）`・接続ユーザ・DB Link 経由・最終SQL）。最終 SQL は先頭 500 文字＋「…」。`SessionUrl` は `baseUrl` が空なら null、それ以外は `baseUrl.TrimEnd('/') + "/#/sessions?sessionId=" + id`。Digest は各接続を区切り線で並べる。

- [ ] **Step 1: 失敗するテスト** — `件名に日本語名と監視対象`、`日本語名が無ければアプリ名`、`本文に実行ユーザの表示名とアカウント`、`最終SQLは500文字で切る`、`URLはbaseUrlがあるときだけ`（`http://srv/osh/` → `http://srv/osh/#/sessions?sessionId=5`）、`まとめの件名に件数と期間`
- [ ] **Step 2: 失敗を確認** — `--filter "FullyQualifiedName~NotificationMessageBuilder"`
- [ ] **Step 3: 実装**
- [ ] **Step 4: PASS を確認**
- [ ] **Step 5: コミット** `通知メールの文面を作る（NotificationMessageBuilder）`

---

### Task 4: 送信と 1 周期の処理 `NotificationService`

**Files:**
- Create: `src/OracleSessionHistory.Core/Notifications/IMailSender.cs`（`IMailSender`、`SmtpMailSender`）
- Create: `src/OracleSessionHistory.Core/Notifications/NotificationService.cs`
- Modify: `src/OracleSessionHistory.Core/CoreServiceCollectionExtensions.cs`（`IMailSender`→`SmtpMailSender`、`NotificationService` を Singleton 登録）
- Test: `src/OracleSessionHistory.Tests/NotificationServiceTests.cs`

**Interfaces:**
- Consumes: Task 1 `AccessRuleMatcher`/`AccessSubject`、Task 2 エンティティ、Task 3 `NotificationMessageBuilder`/`NotifyItem`/`MailContent`
- Produces:
  - `interface IMailSender { Task SendAsync(MailSettings settings, IReadOnlyList<string> to, MailContent content, CancellationToken ct); }` 失敗時は例外
  - `SmtpMailSender(ILogger<SmtpMailSender>)`：`DeliveryMethod=Pickup` は `Path.Combine(AppContext.BaseDirectory, "logs", "mail")` を作って `SpecifiedPickupDirectory`、Smtp は Host/Port/EnableSsl/資格情報（UserName があれば）。本文はプレーンテキスト UTF-8。
  - `static IReadOnlyList<string> NotificationService.ParseEmails(string? emails)`（カンマ・セミコロン・改行区切り、Trim、空除去、重複除去）
  - `NotificationService(IDbContextFactory<AppDbContext> dbFactory, IMailSender sender, ILogger<NotificationService> logger)`、`Task<NotificationRunResult> RunOnceAsync(DateTime now, TimeSpan settle, CancellationToken ct)`、`sealed record NotificationRunResult(int Matched, int Sent, int Failed)`

1 周期の手順：
1. `MailSettings` が無いか `Enabled=false` なら何もしない（`new(0,0,0)`）。
2. 照合：有効な通知先（ルールあり）について、候補セッション = `WhereVisible()` かつ (`FirstSeenAt >= now-1日` または `IsConnected`) かつ 確定済み（`(ProcInfoState != Pending && (ProcessKind != DbLinkSuspect || LinkOriginApp != null)) || FirstSeenAt <= now - settle`）。各セッションについて `LastSeenAt >= rule.CreatedAt` のルールのうち最初に `Matches` したものがあり、`(RecipientId, SessionId)` の `NotifyLog` が無ければ `NotifyLog{MatchedAt=now}` を追加して保存。
3. 送信：有効な通知先ごとに `SentAt==null && Attempts<MaxAttempts` の Log を `MatchedAt` 順に取る。`Each` は先頭 20 件を 1 通ずつ（`Single`）、残りを 1 通（`Digest`）。`Hourly` は `LastDigestAt` が null か `now` の時刻の「時」より前（`LastDigestAt < now の 0 分0秒`）なら全件を 1 通（`Digest`）にして成功時 `LastDigestAt=now`。成功した Log は `SentAt=now`。失敗は対象 Log の `Attempts++`・`LastAttemptAt=now`・`Error`（1000 文字に切る）・Warning ログ。宛先は `ParseEmails(Emails)`、空なら送らず Warning。
4. `NotifyItem` の組み立て：監視対象名、アプリ（DB Link 経由は `LinkOriginApp`・`LinkOriginMachine`、それ以外は `AppName`・`AppDetail`・`Machine`）、日本語名（`AppNodeNotes` の `ConnectionTreeKinds.AppKeyOf(AppIdentifier.AppUnitName(exe, sub))`）、実行ユーザ（DB Link 経由は `LinkOriginUser`、他は `ProcOwner ?? OsUser`）と `DirectoryUsers` の表示名、`RuleLabel` はルールの `Label`。

- [ ] **Step 1: 失敗するテスト**（SQLite インメモリ、`FakeMailSender` が送った内容を記録・`Fail` で例外）
  - `確定したセッションを1通送る`（Each、1 件 → Sent=1、Subject にアプリ名）
  - `プロセス情報が未取得の間は送らず_10分経てば送る`
  - `DBLinkの接続元が確定するまで待つ`（DbLinkSuspect・LinkOriginApp null は送らない → LinkOriginApp を設定すると接続元アプリの行で送る）
  - `同じ接続は二度送らない`（2 周期目 Sent=0）
  - `複数の行に当たっても1通`
  - `登録前に切断したセッションは送らない`（LastSeenAt < rule.CreatedAt）
  - `登録前から接続中のセッションも1回通知する`（FirstSeenAt < CreatedAt、IsConnected、LastSeenAt >= CreatedAt）
  - `内部プロセスとこのシステムの接続は送らない`（ProcessKind が Background・Self）
  - `送信失敗は再試行し5回で打ち切る`（Fail=true で 5 周期 → Attempts=5、6 周期目は送信を試みない。Fail=false に戻しても送らない）
  - `SMTPが失敗している間も照合は記録し_復旧後に送る`
  - `1周期20通を超える分は1通にまとめる`（25 件 → 21 通、最後の件名が「5 件の接続」）
  - `1時間ごとは時が変わったら1通にまとめる`（10:30 に照合 → 10:31 は送らない（LastDigestAt=10:05 の場合）→ 11:00 に 1 通）
  - `無効の通知先とメール送信無効は何もしない`
  - `ParseEmails` の Theory（`"a@x, b@x;a@x\n"` → `[a@x, b@x]`）
- [ ] **Step 2: 失敗を確認** — `--filter "FullyQualifiedName~NotificationService"`
- [ ] **Step 3: 実装**
- [ ] **Step 4: PASS を確認**、全体の `dotnet test` も PASS
- [ ] **Step 5: コミット** `紐付けた行の接続を照合してメールを送る（NotificationService）`

---

### Task 5: Batch のループ

**Files:**
- Create: `src/OracleSessionHistory.Batch/NotificationCollector.cs`、`NotificationOptions.cs`（`IntervalSeconds=60`、`SettleMinutes=10`。セクション `"Notification"`）
- Modify: `src/OracleSessionHistory.Batch/Program.cs`（Configure と `AddHostedService<NotificationCollector>()`）、`appsettings.json`（`"Notification": { "IntervalSeconds": 60, "SettleMinutes": 10 }`）

`UserNameCollector` と同じ形（`AppDatabaseReadiness` を待つ、例外は LogError で継続、`IntervalSeconds<=0` で起動しない）。Sent/Failed が 1 以上なら Information ログ。

- [ ] **Step 1: 実装**
- [ ] **Step 2: 確認** — `dotnet build src/OracleSessionHistory.sln` が警告なしで成功
- [ ] **Step 3: コミット** `Batch に通知のループを追加する`

---

### Task 6: Server API

**Files:**
- Create: `src/OracleSessionHistory.Server/Api/NotificationEndpoints.cs`
- Modify: `src/OracleSessionHistory.Server/Program.cs`（`app.MapNotificationEndpoints()`）、`ReportEndpoints.cs`（`ConnectionCountNode` に `IReadOnlyList<string>? NotifyRecipients` を追加し、`/api/connection-counts` で各行の `Key`（端末別）／アプリ別の行のキーに紐付けた有効・無効を問わない通知先名を付ける）
- Test: `src/OracleSessionHistory.Tests/NotificationEndpointTests.cs`

**Interfaces:**
- Consumes: Task 1 `AccessRuleMatcher.IsValidKey`、Task 2 エンティティ、Task 4 `IMailSender`・`NotificationService.ParseEmails`、Task 3 `MailContent`
- Produces（JSON は camelCase）:
  - `GET/PUT /api/mail-settings` — `MailSettingsDto(bool Enabled, string DeliveryMethod, string? SmtpHost, int SmtpPort, bool UseSsl, string? UserName, bool HasPassword, string? From, string? BaseUrl, DateTime? UpdatedAt)`、入力 `MailSettingsInput(... string? Password ...)`。検証：有効時は From 必須、Smtp なら SmtpHost 必須、ポート 1〜65535、BaseUrl は http/https の絶対 URL か空
  - `POST /api/mail-settings/test` — `MailTestInput(string To, MailSettingsInput Settings)` → 成功 `{ ok: true }`／失敗 `{ ok: false, error }`（パスワード未入力なら保存済みを使う）
  - `GET /api/notify-recipients` → `NotifyRecipientDto(int Id, string Name, string Emails, string Mode, bool Enabled, IReadOnlyList<NotifyRuleDto> Rules)`、`NotifyRuleDto(int Id, string NodeKey, string Label)`
  - `POST /api/notify-recipients`・`PUT /api/notify-recipients/{id}` — `NotifyRecipientInput(string Name, string Emails, string Mode, bool Enabled)`。検証：名前必須 100 文字、`ParseEmails` が 1〜10 件で各 256 文字以内・`@` を含む、Mode は Each/Hourly。`DELETE /api/notify-recipients/{id}`、`DELETE /api/notify-recipients/{id}/rules/{ruleId}`
  - `GET /api/notify-rules?key=…` → `int[]`（その行の通知先 Id）、`PUT /api/notify-rules` — `NotifyRulesInput(string NodeKey, string Label, IReadOnlyList<int> RecipientIds)` でその行の紐付けを置き換え（新規の `CreatedAt=now`、既存は維持）。`IsValidKey` で検証
  - `GET /api/notify-logs` → 直近 100 件 `NotifyLogDto(long Id, DateTime MatchedAt, DateTime? SentAt, int Attempts, string? Error, string RecipientName, string? RuleLabel, long SessionId, string? Machine, string? AppName)`（セッションが削除済みなら null）

- [ ] **Step 1: 失敗するテスト**（`ApiQueryTests` と同じくエンドポイントの処理を静的メソッドに切り出してテストする形に合わせる）：`メール設定はパスワードを返さない`、`パスワードの変更なしとクリア`、`通知先のメールアドレスを検証する`、`行の紐付けを置き換える`（既存の CreatedAt が変わらない）、`不正な行のキーは400`、`接続アプリ表の行に通知先名が付く`
- [ ] **Step 2: 失敗を確認** — `--filter "FullyQualifiedName~NotificationEndpoint"`
- [ ] **Step 3: 実装**
- [ ] **Step 4: PASS を確認**、全体 PASS
- [ ] **Step 5: コミット** `通知の設定・通知先・紐付け・送信履歴の API を追加する`

---

### Task 7: Client

**Files:**
- Modify: `src/OracleSessionHistory.Client/src/api.ts`（Task 6 の DTO の型と呼び出し、`ConnectionCountNode.notifyRecipients?: string[]`）
- Create: `src/OracleSessionHistory.Client/src/components/NotifySettingsSection.tsx`（メール送信の設定・テスト送信、通知先の一覧と編集ダイアログ（紐付けた行の一覧・削除）、送信履歴）
- Create: `src/OracleSessionHistory.Client/src/components/NotifyRuleDialog.tsx`（行のキー・ラベルを受け取り、通知先のチェックリストで `PUT /api/notify-rules`）
- Modify: `pages/SettingsPage.tsx`（`ProcessSettingsSection` の下に `NotifySettingsSection`）、`components/ConnectionCountsSection.tsx`（端末別の行・アプリ別の行・経路ダイアログの行の ✎ の隣に 🔔。`notifyRecipients` があれば常に表示し title に名前、保存後に再読込）、`pages/SessionsPage.tsx`（クエリ `sessionId` があれば `GET api/sessions/{id}` で詳細パネルを開く）、`styles.css`

画面は設計書「画面」のスケッチどおり。送信履歴の状態は「送信済み HH:mm:ss」「未送信」「失敗（n 回）: エラー（title）」。ラベルは端末別は経路表示（`a → b → c`）、アプリ別はアプリ名（日本語名があれば「日本語名（アプリ名）」）。

- [ ] **Step 1: 実装**
- [ ] **Step 2: 確認** — `cd src/OracleSessionHistory.Client && npm run typecheck && npm run build` が成功
- [ ] **Step 3: 動作確認** — `oraclesessionhistory-dev` スキルの手順で起動し、デモデータで：設定で送信方式「フォルダに保存」を有効化 → 通知先を追加 → 接続アプリ表の行の 🔔 で紐付け → 1〜2 分後に `logs/mail/` に .eml ができ、送信履歴に「送信済み」が出ること。メールの URL で詳細パネルが開くこと
- [ ] **Step 4: コミット** `通知の設定画面と接続アプリ表の通知の紐付けを追加する`

---

### Task 8: ドキュメント

**Files:**
- Create: `docs/notification.md`（目的、照合の対象とタイミング、通知方法、送信失敗、設定項目、`Notification:*` の設定値、デバッグ時のフォルダ保存）
- Modify: `docs/architecture.md`（データモデルの表に 4 テーブル、主なクラスに `NotificationCollector`/`NotificationService`/`AccessRuleMatcher`）、`docs/screens.md`（設定の「通知」と接続アプリ表の 🔔）、`CLAUDE.md`（必ず守るルールに 1 行：「通知は `NotificationService`（Batch の `NotificationCollector`）で収集と独立させる。行とセッションの照合は `AccessRuleMatcher`（純粋関数、`AccessRuleMatcherTests`）に置き、接続アプリ表の木の分け方を変えたら合わせて直す。SMTP のパスワードは API で返さない」）

- [ ] **Step 1: 書く**
- [ ] **Step 2: コミット** `アクセス通知のドキュメントを追加する`
