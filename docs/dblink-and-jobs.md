# DB Link 利用元の特定とジョブ等の紐付け

## なぜ ORACLE.EXE なのか

別の Oracle から DB Link で接続されると、監視対象側の `gv$session` では接続元 **Oracle のサーバープロセス** がクライアントに見えます。

| 接続元 OS | PROGRAM | MACHINE |
|---|---|---|
| Windows | `ORACLE.EXE` | 接続元 DB サーバー |
| Linux / UNIX | `oracle@host (TNS V1-V3)` | 接続元 DB サーバー |

このため、実際にどのシステム（端末・プログラム）が使っているかは監視対象側だけでは分かりません。OracleSessionHistory はこれらを **「DB Linkの可能性」** として表示します。

なお、Windows の Oracle では全プロセスが ORACLE.EXE のスレッドとして動くため、`ORACLE.EXE (J000)` のように括弧内のプロセス名で種別を判定しています（下表）。

## 接続元の特定方法

設定画面で接続元 DB の接続文字列を登録し、DB Link を選択すると、Batch が 30 秒間隔（変更可）で接続元 DB を調べます。

| 方法 | 確度 | 仕組み |
|---|---|---|
| プロセス一致 | 高（確定） | 監視対象側の DB Link セッションの `gv$session.process` には接続元サーバープロセスの SPID（Windows は `pid:tid`）が入る。接続元 DB の `gv$process.spid` が一致し、かつ監視対象側のセッションの MACHINE が接続元 DB のサーバー（`gv$instance.host_name`）であるセッションが利用元（`DbLinkProcessMatcher`） |
| SQL の @DBLINK | 中 | 接続元 DB のセッションが実行中／直前の SQL に `@DBLINK名` を含む |
| シノニム経由 | 低 | DB Link を参照するシノニム名を SQL に含む（同名の表等で誤検知の可能性） |

SPID は OS のプロセス／スレッド ID のため、別のサーバーでは同じ値がありえます。そのため MACHINE（ドメイン・大文字小文字は無視）も照合し、接続元 DB のサーバー名を取得できない場合は SPID が一意に決まるときだけ紐付けます。照合できなかったプロセス一致の結果は利用元として記録しません。サーバー名の照合を入れる前に記録した紐付けのうち、MACHINE が接続元 DB のサーバーでないものは、次の取得時に整理します（プロセス一致だけの利用元は削除、SQL 一致の利用元は紐付けだけ外し、`ORACLE.EXE` の行に戻す。ログに警告を出す）。

プロセス一致したものはセッション詳細に「特定された接続元」として表示し、一致しない場合は同じ時間帯に DB Link を使っていた接続元セッションを「候補」として表示します。

## 関数経由・多段の DB Link（アプリからの経路）

利用元ごとに、接続元 DB 上で実行していた PL/SQL（関数・プロシージャ）も記録し、「アプリ → SQL → DB → 関数 → DB Link → 監視対象」の経路にします（画面は [screens.md](screens.md) の「アプリからの経路」）。

- 関数は `gv$session` の `plsql_entry_object_id`（アプリが呼び出した最上位）・`plsql_object_id`（実行中）を `dba_procedures`（無ければ `all_procedures`）で名前にします。PL/SQL を実行していない瞬間に観測した場合は前回の値を残します。
- **DB Link と関係するものだけを記録します**（`DbLinkRelevance`）。DB Link のセッションは文の実行が終わってもつながったままのため、利用元のセッションがその時に実行している関数・SQL は DB Link と無関係なことがあります。
  - 監視対象側の DB Link のセッション（ORACLE.EXE）が、最後に取得した時に **処理中（STATUS=ACTIVE）だった場合だけ**、利用元の関数・SQL を記録します。待機中（INACTIVE）なら利用元は DB Link を使っていないため、前回の値を残します（`CollectionService.UpsertUsagesAsync`）。SQL 一致の行の SQL は DB Link を参照しているため、待機中でも記録します。短い処理は ACTIVE の瞬間を観測できず、関数・SQL が出ないことがあります。
  - 対象の DB Link は、DB Link 接続元で選んだ DB Link です（選んでいなければ接続元 DB のすべての DB Link）。利用元のセッションが別の DB 向けの DB Link を使う関数・SQL を実行していても紐付けません。
  - 関数：`dba_dependencies`（無ければ `all_dependencies`）で依存関係をたどり（最大 6 段・1,000 オブジェクト。ビュー・パッケージ・シノニム経由、参照する表のトリガー（`dba_triggers`）経由を含む）、対象の DB Link のリモートのオブジェクト（`referenced_link_name`）か、対象の DB Link を指すシノニムに届くものだけ残します。実行中の関数が DB Link を使っていれば、呼び出した最上位の関数も残します。名前や依存関係が引けない関数は出しません。
  - SQL：実行中、無ければ直前（`prev_sql_id`）の SQL のうち、対象の DB Link（`@名前`）・それを指すシノニム・上で残した関数（パッケージ名・関数名）のいずれかを参照するものだけ残します。
  - DB Link・シノニム・依存関係は、DB Link 接続元ごとに 10 分間キャッシュします（30 秒ごとの取得のたびにはディクショナリを読みません）。DB Link・シノニムが読めない場合は「（警告）」にとどめ、利用元の特定は続けます。
  - **判定の限界**：依存関係はパッケージ単位のため、DB Link を使う手続きと同じパッケージにある別の手続きや、そのパッケージを呼ぶ関数も「DB Link を使う」とみなします。トリガーが DB Link を使う表は、その表を読むだけの関数も「DB Link を使う」とみなします（依存関係からは更新か参照かが分からないため）。これらは上の「処理中だけ記録する」条件で大半を除きます。動的 SQL（`EXECUTE IMMEDIATE`・`DBMS_SQL`）の中だけで DB Link を使う関数は依存関係に出ないため表示しません（SQL に `@名前` があれば SQL は表示します）。アプリがシノニム経由で関数を呼んだ SQL（SQL にパッケージ名が出ない）や、監視対象側のセッションの SQL がシノニム経由で DB Link を使う場合は、経路に SQL を出しません。
  - Oracle が内部で実行した SQL（監査の `insert into sys.aud$` 等、SYS が解析した SQL）は、DB Link 利用元でも監視対象のセッションの「最後の SQL」でも記録しません（`SqlTextRules`。SYS で接続したセッション自身の SQL は残します）。
  - 接続元 DB が監視対象でもある場合、その側のセッションの最後の SQL も、DB Link か経路の関数を参照する場合だけ経路の SQL にします。
- **多段の DB Link**：DB Link 接続元 DB を監視対象にも登録し、DB Link 接続元の設定で「接続元 DB が監視対象の場合」にその監視対象を選ぶと、利用元（接続元 DB 上のセッション）を、その監視対象の同じセッション（INST_ID・SID・SERIAL#・LOGON_TIME が同じもの）とつなぎます。
  - そのセッションのアプリ（監視対象側でプロセス情報を取得したもの）を接続元のアプリにします。
  - そのセッションがさらに DB Link 経由（ORACLE.EXE）で接続元が分かっていれば、その経路の後ろにつなぎ、最初のアプリまでさかのぼります。
  - つなぐのは、利用元の取得（30 秒ごと）のたびです。前の段の接続元が後から分かった場合は、次の取得で反映します。
- 経路の途中の段はセッションの `LinkOriginRoute` に保存します（`LinkRoute`・`LinkOriginSync`）。

## ジョブ・内部プロセスの紐付け

| PROGRAM の括弧内 | 種別 | 紐付ける情報 | 取得元 |
|---|---|---|---|
| `Jnnn` | ジョブ | ジョブ名・所有者・内容（PL/SQL・プログラム名） | `dba_scheduler_running_jobs` + `dba_scheduler_jobs`、`dba_jobs_running` + `dba_jobs`。取れない場合も `MODULE=DBMS_SCHEDULER` なら `ACTION` をジョブ名とする |
| `Pnnn` / `PZnn` | パラレル実行 | コーディネータセッションの端末・プログラム・ユーザ | `gv$px_session` |
| `DMnn` / `DWnn` | Data Pump | Data Pump ジョブ名・所有者 | `dba_datapump_sessions` |
| `Qnnn` | AQ | 種別のみ（キュー処理のスレーブ） | - |
| その他（`Mnnn` 等） | Oracle 内部 | 種別のみ | - |

ジョブ情報は一度取得できたら保持するので、ジョブ終了後も履歴で何のジョブだったかを確認できます。
