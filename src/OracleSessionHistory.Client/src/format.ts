// 表示用の整形

/** Server の日時（タイムゾーン無し・7 桁小数）をローカル時刻として解釈する */
export function parseDate(v: string): Date {
  return new Date(v.replace(/(\.\d{3})\d+/, '$1'))
}

const weekdays = ['日', '月', '火', '水', '木', '金', '土']
const pad = (n: number) => String(n).padStart(2, '0')

/** 日付と曜日（例：2026/11/09(月)） */
function dayLabel(d: Date): string {
  return `${d.getFullYear()}/${pad(d.getMonth() + 1)}/${pad(d.getDate())}(${weekdays[d.getDay()]})`
}

/** 日時（例：2026/11/09(月) 12:34:56） */
export function fmtDateTime(v: string | null | undefined): string {
  if (!v) return ''
  const d = parseDate(v)
  if (Number.isNaN(d.getTime())) return v
  return `${dayLabel(d)} ${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`
}

/** 一覧用の短い日時（今年は年を省く。例：11/09(月) 12:34:56）。年付きの日時は title に出す */
export function fmtDateTimeShort(v: string | null | undefined, now: Date = new Date()): string {
  if (!v) return ''
  const d = parseDate(v)
  if (Number.isNaN(d.getTime())) return v
  const full = fmtDateTime(v)
  return d.getFullYear() === now.getFullYear() ? full.slice(5) : full
}

/** 日付（例：2026/11/09(月)） */
export function fmtDate(v: string | null | undefined): string {
  if (!v) return ''
  const d = parseDate(v)
  return Number.isNaN(d.getTime()) ? v : dayLabel(d)
}

/** 経過時間（例：2時間15分） */
export function fmtDuration(from: string, to: string | null | undefined): string {
  const ms = (to ? parseDate(to) : new Date()).getTime() - parseDate(from).getTime()
  if (!(ms >= 0)) return ''
  const m = Math.floor(ms / 60000)
  if (m < 1) return '1分未満'
  if (m < 60) return `${m}分`
  const h = Math.floor(m / 60)
  if (h < 24) return `${h}時間${m % 60}分`
  return `${Math.floor(h / 24)}日${h % 24}時間`
}

export const kindLabels: Record<string, string> = {
  Client: 'クライアント',
  DbLinkSuspect: 'DB Linkの可能性',
  JobSlave: 'ジョブ',
  ParallelSlave: 'パラレル実行',
  AqSlave: 'AQ',
  DataPump: 'Data Pump',
  OracleInternal: 'Oracle内部',
  Background: 'バックグラウンド',
  Self: 'このシステム',
}

export const matchTypeLabels: Record<string, string> = {
  PROCESS: 'プロセス一致（確定）',
  SQL: 'SQLの@DBLINK',
  SYNONYM: 'シノニム経由',
}

/** プロセス情報の取得状態 */
export const procInfoLabels: Record<string, string> = {
  Pending: '取得待ち',
  Resolved: '取得済み',
  NotFound: '終了済み',
  Mismatch: '不一致',
  Failed: '取得失敗',
  NotApplicable: '対象外',
}

/** Oracle 内部プロセスとこのシステム自身の接続（既定で非表示にする種別） */
export const internalKinds = ['JobSlave', 'ParallelSlave', 'AqSlave', 'DataPump', 'OracleInternal', 'Background', 'Self']
