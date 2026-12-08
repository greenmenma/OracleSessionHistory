// Server API の型定義と呼び出し

export interface Target {
  id: number
  name: string
  provider: string
  connectionString: string
  intervalSeconds: number
  linkIntervalSeconds: number
  includeBackground: boolean
  collectSqlText: boolean
  enabled: boolean
  description: string | null
  lastPollAt: string | null
  lastSuccessAt: string | null
  lastError: string | null
  consecutiveFailures: number
  lastSessionCount: number | null
}

export type TargetInput = Omit<
  Target,
  'id' | 'lastPollAt' | 'lastSuccessAt' | 'lastError' | 'consecutiveFailures' | 'lastSessionCount'
>

export interface TargetSummary {
  id: number
  name: string
  provider: string
  enabled: boolean
  connections: number
  apps: number
  terminals: number
  history: number
  dbLinkSuspects: number
  jobs: number
  lastPollAt: string | null
  lastSuccessAt: string | null
  lastError: string | null
  consecutiveFailures: number
}

export interface NameCount {
  name: string
  count: number
}

export interface Summary {
  connections: number
  apps: number
  terminals: number
  history: number
  todayLogons: number
  dbLinkSuspects: number
  jobs: number
  targets: TargetSummary[]
  topApps: NameCount[]
  topMachines: NameCount[]
}

export interface SessionListItem {
  id: number
  targetId: number
  targetName: string
  instId: number
  sid: number
  serial: number
  logonTime: string
  username: string | null
  schemaName: string | null
  osUser: string | null
  machine: string | null
  program: string | null
  module: string | null
  status: string | null
  processKind: string
  jobName: string | null
  isConnected: boolean
  firstSeenAt: string
  lastSeenAt: string
  disconnectedAt: string | null
  disconnectUncertain: boolean
  dbLinkOriginCount: number
  appName: string
  appDetail: string | null
  procOwner: string | null
  procInfoState: ProcInfoState
  procInfoError: string | null
  /** DB Link の可能性があるセッションで、接続元 DB 上で特定できた利用元のアプリ・端末 */
  linkOriginApp: string | null
  linkOriginMachine: string | null
  /** DB Link 経由で特定した接続元の実行ユーザ */
  linkOriginUser: string | null
}

/** セッション履歴の 1 行：監視対象のセッション、または DB Link 接続元 DB 上の DB Link 利用元 */
export type SessionRow =
  | { type: 'session'; targetName: string; logonTime: string; session: SessionListItem; usage: null }
  | { type: 'dblink'; targetName: string; logonTime: string; session: null; usage: DbLinkUsage }

/** プロセス情報の取得状態 */
export type ProcInfoState = 'Pending' | 'Resolved' | 'NotFound' | 'Mismatch' | 'Failed' | 'NotApplicable'

export interface Paged<T> {
  items: T[]
  total: number
  page: number
  pageSize: number
}

/** Batch・Server のログ（Warning 以上。履歴 DB の AppLogs） */
export interface AppLog {
  id: number
  loggedAt: string
  application: string
  level: string
  category: string
  message: string
  exception: string | null
  machineName: string
}

/** ログの検索結果と、絞り込みに使うアプリの一覧 */
export interface LogPage {
  result: Paged<AppLog>
  applications: string[]
}

export interface TrackedSession {
  id: number
  targetId: number
  instId: number
  sid: number
  serial: number
  logonTime: string
  auditSid: number | null
  username: string | null
  schemaName: string | null
  osUser: string | null
  machine: string | null
  terminal: string | null
  program: string | null
  module: string | null
  action: string | null
  clientInfo: string | null
  clientIdentifier: string | null
  serviceName: string | null
  clientProcess: string | null
  serverProcess: string | null
  port: number | null
  clientDriver: string | null
  clientVersion: string | null
  sessionType: string | null
  status: string | null
  sqlId: string | null
  lastSqlText: string | null
  event: string | null
  processKind: string
  jobType: string | null
  jobOwner: string | null
  jobName: string | null
  jobAction: string | null
  parentInfo: string | null
  firstSeenAt: string
  lastSeenAt: string
  lastActiveAt: string | null
  isConnected: boolean
  disconnectedAt: string | null
  disconnectDetectedAt: string | null
  disconnectUncertain: boolean
  appName: string
  appDetail: string | null
  procInfoState: ProcInfoState
  procInfoError: string | null
  procInfoAt: string | null
  procName: string | null
  procPath: string | null
  procCommandLine: string | null
  procOwner: string | null
  procStartedAt: string | null
  procParentName: string | null
  /** 実行元（親から順に 1 行ずつ） */
  procAncestry: string | null
  iisAppPool: string | null
  iisSite: string | null
}

export interface DbLinkUsage {
  id: number
  linkSourceId: number
  linkSourceName: string
  dbLinkName: string
  matchType: string
  instId: number
  sid: number
  serial: number
  logonTime: string
  username: string | null
  schemaName: string | null
  osUser: string | null
  machine: string | null
  terminal: string | null
  program: string | null
  module: string | null
  action: string | null
  serverProcess: string | null
  sqlId: string | null
  sqlText: string | null
  /** 実行中の PL/SQL（アプリが呼び出した最上位の関数・プロシージャ／DB Link を使っている関数） */
  plsqlEntry: string | null
  plsqlCurrent: string | null
  matchedSessionId: number | null
  firstSeenAt: string
  lastSeenAt: string
  hitCount: number
  /** 接続元端末のクライアントプロセス（gv$session.process） */
  clientProcess: string | null
  appName: string
  appDetail: string | null
  procInfoState: ProcInfoState
  procInfoError: string | null
  procInfoAt: string | null
  procName: string | null
  procPath: string | null
  procCommandLine: string | null
  procOwner: string | null
  procStartedAt: string | null
  procParentName: string | null
  /** 実行元（親から順に 1 行ずつ） */
  procAncestry: string | null
  iisAppPool: string | null
  iisSite: string | null
}

export interface SessionDetail {
  session: TrackedSession
  targetName: string
  origins: DbLinkUsage[]
  candidates: DbLinkUsage[]
  hasLinkSource: boolean
  /** アプリからの経路（アプリ → SQL → DB → 関数 → DB Link → … → 監視対象） */
  route: RouteHop[]
}

/** 経路の段：app（アプリ。補足は端末）・sql（補足は SQL）・db（DB）・func（関数・プロシージャ）・dblink（DB Link） */
export interface RouteHop {
  kind: 'app' | 'sql' | 'db' | 'func' | 'dblink'
  label: string
  detail: string | null
}

/** アプリからの経路（同じ経路のセッションをまとめたもの。count は 2 ヶ月のログオン数） */
export interface Route {
  hops: RouteHop[]
  count: number
  connected: number
  lastSeenAt: string
}

/** 接続アプリ表の期間別のログオン数 */
export interface PeriodCounts {
  today: number
  d1: number
  d2: number
  d3: number
  d4: number
  d5: number
  d6: number
  month1: number
  month2: number
}

/**
 * 接続アプリ表の 1 行（木構造）。端末 → 実行ファイル → IIS のプール・sqlplus の実行元、
 * ORACLE.EXE → DB Link（接続元 DB）→ 接続元のアプリ（実行ファイル → プール・実行元）
 */
export interface ConnectionCountNode extends PeriodCounts {
  /** machine（端末。DB Link の下は接続元の端末）・exe（実行ファイル）・app（プール・実行元等）・dblink（DB Link 接続元）・other（区別できないもの） */
  kind: 'machine' | 'exe' | 'app' | 'dblink' | 'other'
  label: string
  /** 補足（IIS のサイト・フォルダ・DB Link の接続元の端末等） */
  detail: string | null
  /** 実行ユーザ（ログオンの多い順。DB Link 経由は接続元の実行ユーザ） */
  owners: string[]
  connected: number
  lastSeenAt: string | null
  /** 監査証跡（DBA_AUDIT_SESSION）の件数を使った列（端末の行のみ） */
  auditPeriods: (keyof PeriodCounts)[]
  /** クリックで開くセッション履歴の検索条件 */
  open: Record<string, string> | null
  children: ConnectionCountNode[]
  /** 行のキー（展開・縮小に使う。端末別は上の段からの経路） */
  key: string
  /** 画面から設定した日本語名・メモ・対応担当者（未設定は null） */
  note: NodeNote | null
  /** メモ・対応担当者を保存するキー（端末別の経路。null はこの行では設定しない） */
  noteKey: string | null
  /** 日本語名を保存するキー（アプリの行はアプリ単位で共通のキー。null はこの行では設定しない） */
  nameKey: string | null
  /** アプリ別の行の担当者（経路とその上の段に設定した人。端末別は null） */
  pathAssignees: Assignee[] | null
  /** 最後に実行された SQL（この行のセッションのうち最後に確認したセッションの、実行中／直前の SQL。取得していなければ null） */
  lastSql: string | null
  /** その SQL を確認した時刻 */
  lastSqlAt: string | null
  /** アプリからの経路（下の段の無い行のみ。件数の多い順） */
  routes: Route[] | null
  /** この行に紐付けた通知先の名前（未設定は null） */
  notifyRecipients: string[] | null
}

/** 接続アプリ表の表示：端末別（端末 → 実行ファイル → アプリの木）・アプリ別（同じ名前のアプリを 1 行にした一覧。children は経路） */
export type ConnectionView = 'machine' | 'app'

/** 接続アプリ表の行に設定する情報 */
export interface NodeNote {
  /** 日本語の名前 */
  displayName: string | null
  /** メモ（このアプリは何か等） */
  memo: string | null
  /** メインの対応担当者 */
  mainAssignee: Assignee | null
  /** サブの対応担当者 */
  subAssignees: Assignee[]
}

/** 対応担当者（AD から選んだ人） */
export interface Assignee {
  /** AD のアカウント（userPrincipalName、無ければ sAMAccountName） */
  account: string
  /** 選んだ時点の AD の表示名 */
  displayName: string
}

/** AD で見つけた人 */
export interface DirectoryPerson extends Assignee {
  department: string | null
  mail: string | null
}

/** 担当者での絞り込みで、担当者が決まっていない行を表す値（Server の ConnectionTreeKeys.Unassigned） */
export const UNASSIGNED = '(未設定)'

/** 監視対象ごとの監査証跡の取得状況 */
export interface AuditCoverage {
  targetName: string
  /** 端末の行に監査の件数を使う期間（両端を含む） */
  from: string | null
  lastDay: string | null
  fetchedAt: string | null
  error: string | null
}

export interface ConnectionCounts {
  periods: Record<string, string>
  nodes: ConnectionCountNode[]
  audit: AuditCoverage[]
}

export interface LinkSource {
  id: number
  targetId: number
  name: string
  provider: string
  connectionString: string
  enabled: boolean
  selectedLinks: string[]
  lastPollAt: string | null
  lastSuccessAt: string | null
  lastError: string | null
  /** 接続元 DB が監視対象でもある場合、その監視対象（多段の DB Link の経路をアプリまでさかのぼる） */
  sourceTargetId: number | null
}

export type LinkSourceInput = Pick<LinkSource, 'name' | 'provider' | 'connectionString' | 'enabled' | 'selectedLinks' | 'sourceTargetId'>

export interface DbLinkInfo {
  owner: string
  dbLink: string
  username: string | null
  host: string | null
  created: string | null
  fullName: string
}

export interface ProcessSettings {
  enabled: boolean
  userName: string | null
  hasPassword: boolean
  dnsSuffix: string | null
  timeoutSeconds: number
  excludeMachines: string | null
  updatedAt: string | null
}

/** password は null（変更なし）・''（クリア）・新しい値 */
export interface ProcessSettingsInput {
  enabled: boolean
  userName: string | null
  password: string | null
  dnsSuffix: string | null
  timeoutSeconds: number
  excludeMachines: string | null
}

export class ApiError extends Error {}

/**
 * API を呼び出す。url は 'api/...' の相対パスで指定する。
 * IIS のサブフォルダ（例：/OracleSessionHistory/）に配置しても、画面の URL を基準に解決されるようにするため。
 */
async function request<T>(method: string, url: string, body?: unknown): Promise<T> {
  const res = await fetch(url, {
    method,
    headers: body !== undefined ? { 'Content-Type': 'application/json' } : undefined,
    body: body !== undefined ? JSON.stringify(body) : undefined,
  })
  if (!res.ok) {
    let message = `${res.status} ${res.statusText}`
    try {
      const p = await res.json()
      if (p.errors) message = Object.values(p.errors).flat().join(' / ')
      else if (p.title) message = p.title
    } catch {
      /* JSON 以外のエラー */
    }
    throw new ApiError(message)
  }
  if (res.status === 204) return undefined as T
  return (await res.json()) as T
}

/** 値が空のパラメータを除いてクエリ文字列を作る */
export function qs(params: Record<string, string | number | boolean | null | undefined>): string {
  const p = new URLSearchParams()
  for (const [k, v] of Object.entries(params)) {
    if (v !== undefined && v !== null && v !== '') p.set(k, String(v))
  }
  const s = p.toString()
  return s ? `?${s}` : ''
}

/** メールの送信方式：SMTP サーバーへ送る／フォルダ（logs/mail）に .eml を保存する（デバッグ用） */
export type MailDeliveryMethod = 'Smtp' | 'Pickup'

/** メールの送信設定（パスワードは返さない） */
export interface MailSettings {
  enabled: boolean
  deliveryMethod: MailDeliveryMethod
  smtpHost: string | null
  smtpPort: number
  useSsl: boolean
  userName: string | null
  hasPassword: boolean
  from: string | null
  /** 画面の URL（通知メールにセッションへのリンクを入れる） */
  baseUrl: string | null
  updatedAt: string | null
}

/** メールの送信設定の入力（password は null・"********" で変更なし、空文字で消去） */
export interface MailSettingsInput {
  enabled: boolean
  deliveryMethod: MailDeliveryMethod
  smtpHost: string | null
  smtpPort: number
  useSsl: boolean
  userName: string | null
  password: string | null
  from: string | null
  baseUrl: string | null
}

/** 通知方法：接続ごと／1 時間ごとにまとめて */
export type NotifyMode = 'Each' | 'Hourly'

/** 通知先に紐付けた接続アプリ表の行 */
export interface NotifyRule {
  id: number
  nodeKey: string
  label: string
  createdAt: string
}

export interface NotifyRecipient {
  id: number
  name: string
  /** メールアドレス（カンマ区切り） */
  emails: string
  mode: NotifyMode
  enabled: boolean
  rules: NotifyRule[]
}

export interface NotifyRecipientInput {
  name: string
  emails: string
  mode: NotifyMode
  enabled: boolean
}

/** 通知の送信履歴 */
export interface NotifyLog {
  id: number
  matchedAt: string
  /** 送信した時刻（null は未送信） */
  sentAt: string | null
  attempts: number
  error: string | null
  recipientName: string
  ruleLabel: string | null
  sessionId: number
  machine: string | null
  appName: string | null
  /** 送れないまま 24 時間を過ぎてあきらめた */
  gaveUp: boolean
}

export const api = {
  providers: () => request<string[]>('GET', 'api/providers'),
  targets: () => request<Target[]>('GET', 'api/targets'),
  createTarget: (t: TargetInput) => request<Target>('POST', 'api/targets', t),
  updateTarget: (id: number, t: TargetInput) => request<Target>('PUT', `api/targets/${id}`, t),
  deleteTarget: (id: number) => request<void>('DELETE', `api/targets/${id}`),
  testConnection: (provider: string, connectionString: string, targetId?: number) =>
    request<{ success: boolean; message: string }>('POST', 'api/targets/test', { provider, connectionString, targetId }),

  summary: (targetId?: number) => request<Summary>('GET', `api/summary${qs({ targetId })}`),
  sessions: (params: Record<string, string | number | boolean | undefined>) =>
    request<Paged<SessionRow>>('GET', `api/sessions${qs(params)}`),
  /** セッション履歴の Excel 出力の URL（相対パス。検索条件は一覧と同じ。page・pageSize は使わない） */
  sessionsExportUrl: (params: Record<string, string | number | boolean | undefined>) => `api/sessions/export${qs(params)}`,
  session: (id: number) => request<SessionDetail>('GET', `api/sessions/${id}`),
  /** 実行ユーザの表示名（アカウントを大文字にした値 → AD の displayName） */
  userNames: () => request<Record<string, string>>('GET', 'api/user-names'),
  /** assignee：担当者（AD のアカウント）で絞り込む（UNASSIGNED は担当者が決まっていない行） */
  connectionCounts: (targetId?: number, q?: string, assignee?: string, view?: ConnectionView) =>
    request<ConnectionCounts>('GET', `api/connection-counts${qs({ targetId, q, assignee, view: view === 'app' ? 'app' : undefined })}`),
  /** 接続アプリ表の Excel 出力の URL（相対パス。アプリ別・経路・端末別のシート） */
  connectionCountsExportUrl: (targetId?: number, q?: string, assignee?: string) =>
    `api/connection-counts/export${qs({ targetId, q, assignee })}`,

  linkSources: (targetId: number) => request<LinkSource[]>('GET', `api/targets/${targetId}/link-sources`),
  createLinkSource: (targetId: number, l: LinkSourceInput) =>
    request<LinkSource>('POST', `api/targets/${targetId}/link-sources`, l),
  updateLinkSource: (id: number, l: LinkSourceInput) => request<LinkSource>('PUT', `api/link-sources/${id}`, l),
  deleteLinkSource: (id: number) => request<void>('DELETE', `api/link-sources/${id}`),
  listDbLinks: (provider: string, connectionString: string, linkSourceId?: number) =>
    request<{ success: boolean; links: DbLinkInfo[]; message: string | null }>('POST', 'api/db-links', {
      provider,
      connectionString,
      linkSourceId,
    }),
  processSettings: () => request<ProcessSettings>('GET', 'api/process-settings'),
  updateProcessSettings: (s: ProcessSettingsInput) => request<ProcessSettings>('PUT', 'api/process-settings', s),
  testProcessSettings: (host: string, settings: ProcessSettingsInput) =>
    request<{ success: boolean; message: string }>('POST', 'api/process-settings/test', { host, settings }),
  /** 接続アプリ表の担当者の絞り込みの候補（設定済みのメイン・サブの担当者） */
  assignees: () => request<Assignee[]>('GET', 'api/assignees'),
  /** 担当者を選ぶための AD の検索（名前・アカウント・メールアドレス） */
  searchPeople: (q: string) => request<DirectoryPerson[]>('GET', `api/directory/people${qs({ q })}`),
  /**
   * 接続アプリ表の行の日本語名・メモ・対応担当者を保存する（すべて空なら設定を外す）。
   * 日本語名は nameKey（アプリ単位のキー等）、メモ・担当者は nodeKey に保存する（nodeKey が null なら日本語名だけ）
   */
  saveNodeNote: (nodeKey: string | null, nameKey: string | null, note: NodeNote) =>
    request<{ note: NodeNote | null }>('PUT', 'api/node-notes', { nodeKey, nameKey, ...note }),

  mailSettings: () => request<MailSettings>('GET', 'api/mail-settings'),
  updateMailSettings: (s: MailSettingsInput) => request<MailSettings>('PUT', 'api/mail-settings', s),
  /** 入力中の設定（未保存）でテスト送信する */
  testMail: (to: string, settings: MailSettingsInput) =>
    request<{ ok: boolean; error: string | null }>('POST', 'api/mail-settings/test', { to, settings }),
  notifyRecipients: () => request<NotifyRecipient[]>('GET', 'api/notify-recipients'),
  createNotifyRecipient: (r: NotifyRecipientInput) => request<NotifyRecipient>('POST', 'api/notify-recipients', r),
  updateNotifyRecipient: (id: number, r: NotifyRecipientInput) => request<NotifyRecipient>('PUT', `api/notify-recipients/${id}`, r),
  deleteNotifyRecipient: (id: number) => request<void>('DELETE', `api/notify-recipients/${id}`),
  deleteNotifyRule: (recipientId: number, ruleId: number) =>
    request<void>('DELETE', `api/notify-recipients/${recipientId}/rules/${ruleId}`),
  /** 接続アプリ表の行に紐付けた通知先の ID */
  notifyRulesOf: (key: string) => request<number[]>('GET', `api/notify-rules${qs({ key })}`),
  /** 接続アプリ表の行の紐付けを、指定した通知先だけにする */
  saveNotifyRules: (nodeKey: string, label: string, recipientIds: number[]) =>
    request<void>('PUT', 'api/notify-rules', { nodeKey, label, recipientIds }),
  logs: (params: { app?: string; level?: string; from?: string; to?: string; q?: string; page?: number }) =>
    request<LogPage>('GET', `api/logs${qs(params)}`),
  notifyLogs: () => request<NotifyLog[]>('GET', 'api/notify-logs'),
}
