import { Fragment, useEffect, useState } from 'react'
import { api, UNASSIGNED, type Assignee, type ConnectionCountNode, type ConnectionView, type PeriodCounts } from '../api'
import { useAsync } from '../hooks'
import { fmtDate, fmtDateTime, fmtDateTimeShort } from '../format'
import { navigate } from '../router'
import { UserList } from './UserName'
import { RouteList } from './RouteView'
import PersonPicker, { PersonChip } from './PersonPicker'
import NotifyRuleDialog from './NotifyRuleDialog'

type CountKey = keyof PeriodCounts

const columns: { key: CountKey; label: string; period: string }[] = [
  { key: 'today', label: '本日', period: 'today' },
  { key: 'd1', label: '1日前', period: 'd1' },
  { key: 'd2', label: '2日前', period: 'd2' },
  { key: 'd3', label: '3日前', period: 'd3' },
  { key: 'd4', label: '4日前', period: 'd4' },
  { key: 'd5', label: '5日前', period: 'd5' },
  { key: 'd6', label: '6日前', period: 'd6' },
  { key: 'month1', label: '本日〜1ヶ月', period: 'month1Start' },
  { key: 'month2', label: '1ヶ月〜2ヶ月', period: 'month2Start' },
]

/** 先頭（実行端末 / アプリ・担当者・実行ユーザ・接続中・最終確認・最終SQL）と末尾（セッション履歴）の列数 */
const leadColumns = 6
const columnCount = leadColumns + columns.length + 1

const auditTitle = 'DBA_AUDIT_SESSION（監査証跡）のログオン件数'
const historyTitle = 'このシステムが取得したセッション数（監査証跡の件数が無い期間・絞り込みで端末名が一致しない端末）'

const machineDescription =
  '実行端末 → 実行ファイル → IIS のプール・sqlplus の実行元の順に、ログオン回数を表示します。' +
  '端末の行は DBA_AUDIT_SESSION（監査証跡）のログオン件数、下の段はこのシステムが取得したセッション数です（短いセッションは取りこぼすため、端末の行より少なくなることがあります）。' +
  'DB Link 経由の接続は、DB サーバーの ORACLE.EXE の下に DB Link 接続元 → 接続元の端末 → 接続元のアプリで表示します。' +
  'Oracle 内部プロセス（ジョブ等）は含みません。▾ / ▸ で展開・縮小（Shift+クリックで下の段もまとめて）、右上のボタンで段ごとに展開・縮小できます。✎ または担当者の欄をクリックすると、日本語名・メモ・担当者（メイン・サブ）を設定できます。' +
  'アプリの行（w3wp.exe・sqlplus.exe 等とプール・実行元を除く）の日本語名はアプリ単位で、どの端末の行でも同じ名前になります'

const appDescription =
  '同じ名前のアプリを、端末・経路によらず 1 行にまとめてログオン回数を表示します（件数はすべてこのシステムが取得したセッション数）。' +
  'IIS のプール・sqlplus の実行元は、実行ファイルとその名前でまとめます。DB Link 経由の接続は接続元のアプリとして数えます。Oracle 内部プロセス（ジョブ等）は含みません。' +
  '「経路」でそのアプリが使われている経路（端末 → 実行ファイル → …）を確認し、経路ごとにメモ・担当者を設定できます。✎ で日本語名（アプリ単位で共通）を設定できます'

/** 表示の切り替えをブラウザに保存するキー */
const viewStorageKey = 'connection-counts-view'

function loadView(): ConnectionView {
  try {
    return localStorage.getItem(viewStorageKey) === 'app' ? 'app' : 'machine'
  } catch {
    return 'machine'
  }
}

function saveView(v: ConnectionView) {
  try {
    localStorage.setItem(viewStorageKey, v)
  } catch {
    // 保存できなくても表示は切り替える
  }
}

/**
 * 下の段の無い行（日別の列に件数の背景色を付ける）。
 * 一番上の段の端末（端末別で監査証跡の件数だけの端末）は除く。アプリ別の最下段の端末の行は含む
 */
function isLeaf(n: ConnectionCountNode, depth: number): boolean {
  return n.children.length === 0 && !(n.kind === 'machine' && depth === 0)
}

function leaves(nodes: ConnectionCountNode[], depth = 0): ConnectionCountNode[] {
  return nodes.flatMap((n) => (isLeaf(n, depth) ? [n] : leaves(n.children, depth + 1)))
}

/** 下の段を持つ行のキーと段（0 が端末） */
function branches(nodes: ConnectionCountNode[], depth = 0): { key: string; depth: number }[] {
  return nodes.flatMap((n) => (n.children.length === 0 ? [] : [{ key: n.key, depth }, ...branches(n.children, depth + 1)]))
}

/** 段の名前（展開ボタンの説明。端末別のみ） */
const levelNames = ['端末', '実行ファイル', 'プール・実行元・DB Link', '接続元の端末', '接続元の実行ファイル', '接続元のプール・実行元']

/** 行の ✎ の説明 */
/** 通知の紐付けに保存する行の表示名（端末別は経路、アプリ別はアプリ名） */
function notifyLabel(n: ConnectionCountNode, flat: boolean): string {
  if (flat) return n.note?.displayName ? `${n.note.displayName}（${n.label}）` : n.label
  return n.key
    .split('\n')
    .map((p) => {
      const i = p.indexOf(':')
      const kind = p.slice(0, i)
      const name = p.slice(i + 1)
      return kind === 'dblink' ? `DB Link ${name}` : name
    })
    .join(' → ')
}

/** 行の 🔔（通知先に紐付けた行は常に表示） */
function NotifyBell({ n, onClick }: { n: ConnectionCountNode; onClick: () => void }) {
  const names = n.notifyRecipients ?? []
  return (
    <button
      type="button"
      className={`notify-bell ${names.length > 0 ? 'on' : ''}`}
      onClick={onClick}
      title={names.length > 0 ? `接続を通知：${names.join('、')}` : 'この行の接続をメールで通知する'}
    >
      🔔
    </button>
  )
}

function editTitle(n: ConnectionCountNode): string {
  if (!n.noteKey) return '日本語名（アプリ単位で共通）を設定'
  if (!n.nameKey) return 'メモ・担当者を設定（日本語名はアプリ別の一覧で設定）'
  return n.nameKey !== n.noteKey ? '日本語名（アプリ単位で共通）・メモ・担当者を設定' : '日本語名・メモ・担当者を設定'
}

/** 接続アプリ表（サマリーのメイン。表の中でスクロールし、見出し・合計・スクロールバーは常に見える） */
export default function ConnectionCountsSection({ targetId }: { targetId?: number }) {
  const [input, setInput] = useState('')
  const [q, setQ] = useState('')
  const [assignee, setAssignee] = useState('')
  const [view, setView] = useState<ConnectionView>(loadView)
  const { data, error, loading, reload } = useAsync(
    // 取得したときの表示を一緒に持つ（切り替え直後に前の表示のデータを新しい表示の形で描かないように）
    () => api.connectionCounts(targetId, q, assignee || undefined, view).then((d) => ({ ...d, view })),
    [targetId, q, assignee, view],
    60000,
  )
  const suggestions = useAsync(() => api.assignees(), [], undefined)
  const [editing, setEditing] = useState<ConnectionCountNode>()
  // 通知の紐付けを編集している行
  const [notifying, setNotifying] = useState<{ key: string; label: string }>()
  // 経路を表示しているアプリ別の行のキー（再読み込み後も最新の行を表示する）
  const [pathsOf, setPathsOf] = useState<string>()
  // アプリ別は木にしない（下の段は経路のダイアログで表示する）
  const flat = view === 'app'
  // 縮小している行のキー（既定は全展開）
  const [collapsed, setCollapsed] = useState<Set<string>>(() => new Set())

  const current = data?.view === view ? data : undefined
  const nodes = current?.nodes ?? []
  const totals = columns.map((c) => nodes.reduce((a, n) => a + n[c.key], 0))
  const max = Math.max(1, ...(flat ? nodes : leaves(nodes)).flatMap((n) => columns.slice(0, 7).map((c) => n[c.key])))
  // アプリ別は監査証跡の件数を使わない
  const audits = view === 'machine' ? (data?.audit ?? []) : []
  const names = suggestions.data ?? []
  const allBranches = flat ? [] : branches(nodes)
  const pathsNode = flat && pathsOf ? nodes.find((n) => n.key === pathsOf) : undefined
  const levels = allBranches.length === 0 ? 0 : Math.max(...allBranches.map((b) => b.depth)) + 1

  const changeView = (v: ConnectionView) => {
    setView(v)
    setPathsOf(undefined)
    saveView(v)
  }

  /** level 段目まで表示する（それより下の段を持つ行を縮小する。0 は端末だけ） */
  const showLevel = (level: number) => setCollapsed(new Set(allBranches.filter((b) => b.depth >= level).map((b) => b.key)))

  /** 行の展開・縮小。deep のときはその行の下の段もまとめて同じ状態にする */
  const toggle = (n: ConnectionCountNode, deep: boolean) => {
    const next = new Set(collapsed)
    const close = !collapsed.has(n.key)
    for (const k of deep ? [n.key, ...branches(n.children).map((b) => b.key)] : [n.key]) {
      if (close) next.add(k)
      else next.delete(k)
    }
    setCollapsed(next)
  }

  /**
   * 1 行と、その下の段を再帰的に描く。
   * guides は上の段ごとに「その段がまだ続くか」（続く段は │ を引く）
   */
  const renderNode = (n: ConnectionCountNode, guides: boolean[], last: boolean): React.ReactNode => (
    <Fragment key={n.key}>
      <tr className={`tree-${n.kind} depth-${Math.min(guides.length, 4)}`}>
        <td>
          <div className="tree-cell">
            {guides.length > 0 && (
              <span className="tree-line">
                {guides.slice(1).map((g) => (g ? '│ ' : '  ')).join('')}
                {last ? '└ ' : '├ '}
              </span>
            )}
            {flat ? null : n.children.length > 0 ? (
              <button
                type="button"
                className="tree-toggle"
                onClick={(e) => toggle(n, e.shiftKey)}
                title={`${collapsed.has(n.key) ? '展開' : '縮小'}（Shift+クリックで下の段もまとめて）`}
                aria-expanded={!collapsed.has(n.key)}
              >
                {collapsed.has(n.key) ? '▸' : '▾'}
              </button>
            ) : (
              <span className="tree-toggle-space" />
            )}
            <div className="tree-label">
              {n.kind === 'dblink' && <span className="tree-kind">DB Link</span>}
              {n.note?.displayName && <span className="tree-display-name">{n.note.displayName}</span>}
              <span className={`tree-name ${n.note?.displayName ? 'sub-name' : ''}`} title={n.label}>
                {n.label}
              </span>
              {(n.nameKey || n.noteKey) && (
                <button type="button" className="note-edit" onClick={() => setEditing(n)} title={editTitle(n)}>
                  ✎
                </button>
              )}
              <NotifyBell n={n} onClick={() => setNotifying({ key: n.key, label: notifyLabel(n, flat) })} />
              {n.detail && (
                <div className="app-detail" title={n.detail}>
                  {n.detail}
                </div>
              )}
              {n.note?.memo && (
                <div className="tree-memo" title={n.note.memo}>
                  {n.note.memo}
                </div>
              )}
            </div>
            {flat && (
              <button type="button" className="small path-button" onClick={() => setPathsOf(n.key)} title="このアプリから DB までの経路（アプリ → SQL → DB → 関数 → DB Link → …）を表示">
                経路 {n.children.length}
              </button>
            )}
          </div>
        </td>
        <td className="assignee-cell">
          {flat && (
            <button
              type="button"
              className={`assignee ${n.pathAssignees?.length ? '' : 'empty'}`}
              onClick={() => setPathsOf(n.key)}
              title={n.pathAssignees?.length ? `${n.pathAssignees.map((a) => `${a.displayName}（${a.account}）`).join('\n')}\n（経路ごとに設定。クリックで経路を表示）` : 'クリックして経路ごとに担当者を設定'}
            >
              {n.pathAssignees?.length ? <span className="assignee-main">{n.pathAssignees.map((a) => a.displayName).join('、')}</span> : '＋'}
            </button>
          )}
          {n.noteKey && (
            <button type="button" className={`assignee ${n.note?.mainAssignee || n.note?.subAssignees.length ? '' : 'empty'}`} onClick={() => setEditing(n)} title="クリックして担当者を設定">
              <Assignees n={n} />
            </button>
          )}
        </td>
        <td className="nowrap">
          <UserList accounts={n.owners} />
        </td>
        <td className={`num ${n.connected === 0 ? 'zero' : ''}`}>{n.connected}</td>
        {/* 日ごとの件数を接続中の直後に置く（移行の確認でいちばん見る列。最終確認・最終SQL はその後ろ） */}
        {columns.map((c, i) => {
          const v = n[c.key]
          const audit = n.auditPeriods.includes(c.key)
          // 端末の行で監査の件数を使えなかった列（履歴の件数）には ※ を付ける
          const fromHistory = n.kind === 'machine' && guides.length === 0 && !audit
          const leaf = flat || isLeaf(n, guides.length)
          const heat = leaf && i < 7 && v > 0 ? 0.08 + (v / max) * 0.5 : 0
          return (
            <td
              key={c.key}
              className={`num ${i >= 7 ? 'sep' : ''} ${v === 0 ? 'zero' : ''}`}
              style={heat ? { background: `rgb(var(--heat) / ${heat})` } : undefined}
              title={audit ? auditTitle : fromHistory ? historyTitle : undefined}
            >
              {fromHistory && audits.length > 0 && <span className="audit-mark">※</span>}
              {v.toLocaleString()}
            </td>
          )
        })}
        <td className="nowrap sep" title={fmtDateTime(n.lastSeenAt)}>
          {fmtDateTimeShort(n.lastSeenAt)}
        </td>
        <LastSqlCell n={n} />
        <td className="nowrap sep sticky-right">
          {n.open && (
            <button type="button" className="small" onClick={() => navigate('/sessions', n.open!)} title="この行のセッション履歴を表示">
              履歴 →
            </button>
          )}
        </td>
      </tr>
      {!flat && !collapsed.has(n.key) && n.children.map((c, i) => renderNode(c, [...guides, !last], i === n.children.length - 1))}
    </Fragment>
  )

  return (
    <div id="connection-counts" className="counts-section">
      <div className="page-head">
        <h2>接続アプリ</h2>
        <span className="view-switch" role="group" aria-label="表示">
          <button type="button" className={`small ${view === 'machine' ? 'active' : ''}`} aria-pressed={view === 'machine'} onClick={() => changeView('machine')}>
            端末別
          </button>
          <button type="button" className={`small ${view === 'app' ? 'active' : ''}`} aria-pressed={view === 'app'} onClick={() => changeView('app')}>
            アプリ別
          </button>
        </span>
        <span className="muted help" title={view === 'app' ? appDescription : machineDescription}>
          ログオン回数（{view === 'app' ? '同じ名前のアプリを 1 行' : '端末 → 実行ファイル → アプリ'}）ⓘ
        </span>
        <form
          className="inline-search"
          onSubmit={(e) => {
            e.preventDefault()
            setQ(input)
          }}
        >
          <select value={assignee} onChange={(e) => setAssignee(e.target.value)} title="担当者（メイン・サブ）で絞り込み">
            <option value="">担当者：すべて</option>
            {names.map((a) => (
              <option key={a.account} value={a.account}>
                {a.displayName}
              </option>
            ))}
            <option value={UNASSIGNED}>担当者：未設定</option>
          </select>
          <input placeholder="実行端末・アプリ・プール名・実行ファイル・DB Link 接続元で絞り込み" value={input} onChange={(e) => setInput(e.target.value)} />
          <button type="submit" className="primary">
            絞り込み
          </button>
        </form>
      </div>
      {error && <div className="alert error">{error}</div>}
      {audits.length > 0 && (
        // 件数の意味の説明はツールチップに出し、画面には期間だけを 1 行で出す
        <div
          className="audit-note muted"
          title={'端末の行の件数は DBA_AUDIT_SESSION（監査証跡）のログオン件数です（下の段はこのシステムが取得したセッション数）。\n※ は監査証跡の件数が無く、このシステムの履歴の件数を表示している列です。'}
        >
          端末の行は監査証跡のログオン件数（<span className="audit-mark">※</span>は履歴の件数）ⓘ
          {audits.map((a) => (
            <span key={a.targetName} className="audit-target">
              {a.targetName}：{a.from && a.lastDay ? `${fmtDate(a.from)} 〜 ${fmtDate(a.lastDay)}` : '監査の件数なし'}（取得 {fmtDateTime(a.fetchedAt)}）
              {a.error && <span className="error-text"> 取得できませんでした：{a.error}</span>}
            </span>
          ))}
        </div>
      )}
      <section className="card counts-card">
        <div className="table-head">
          <span>
            {current ? `${nodes.length} ${view === 'app' ? 'アプリ' : '端末'}` : loading || data ? '読み込み中…' : ''}
            {assignee && (
              <span className="muted">
                （担当者 {assignee === UNASSIGNED ? '未設定' : (names.find((a) => a.account === assignee)?.displayName ?? assignee)} の{view === 'app' ? '' : '行と、'}{view === 'app' ? '経路を含むアプリ。合計は表示しているアプリの件数）' : 'その上の段。合計は表示している端末の件数）'}
              </span>
            )}
          </span>
          <span className="tree-levels">
            {levels > 0 && (
              // 表示する段の切り替え（1 は端末だけ、すべては全展開）
              <span className="segmented" role="group" aria-label="表示する段">
                <span className="segmented-label">表示する段</span>
                {Array.from({ length: levels }, (_, i) => (
                  <button
                    key={i}
                    type="button"
                    className="small"
                    onClick={() => showLevel(i)}
                    title={i === 0 ? '端末だけを表示（全縮小）' : `${levelNames[i] ?? `${i + 1} 段目`}までを表示`}
                  >
                    {i + 1}
                  </button>
                ))}
                <button type="button" className="small" onClick={() => setCollapsed(new Set())} title="すべての段を表示（全展開）">
                  すべて
                </button>
              </span>
            )}
            <a
              className="button-link small"
              href={api.connectionCountsExportUrl(targetId, q, assignee || undefined)}
              download
              title="アプリ別・アプリ別の経路・端末別のシートを Excel（.xlsx）で保存（絞り込みは画面と同じ）"
            >
              Excel 出力
            </a>
          </span>
        </div>
        <div className="table-wrap">
          <table className="counts tree">
            <thead>
              <tr>
                <th>{view === 'app' ? 'アプリ' : '実行端末 / アプリ'}</th>
                <th>担当者</th>
                <th>実行ユーザ</th>
                <th className="num">接続中</th>
                {columns.map((c, i) => (
                  <th key={c.key} className={`num ${i >= 7 ? 'sep' : ''}`}>
                    {c.label}
                    {data && c.key !== 'month1' && c.key !== 'month2' && (
                      <div className="th-sub">{fmtDate(data.periods[c.period]).slice(5)}</div>
                    )}
                  </th>
                ))}
                <th className="sep">最終確認</th>
                <th title="この行のセッションのうち、最後に確認したセッションが実行中／直前に実行した SQL（収集時に取得したもの）">最終SQL</th>
                <th className="sep sticky-right">セッション履歴</th>
              </tr>
            </thead>
            <tbody>
              {nodes.map((n, i) => renderNode(n, [], i === nodes.length - 1))}
              {current && nodes.length === 0 && (
                <tr>
                  <td colSpan={columnCount} className="empty">
                    データがありません
                  </td>
                </tr>
              )}
            </tbody>
            {nodes.length > 0 && (
              <tfoot>
                <tr>
                  <td colSpan={3}>合計</td>
                  <td className="num">{nodes.reduce((a, n) => a + n.connected, 0).toLocaleString()}</td>
                  {totals.map((t, i) => (
                    <td key={i} className={`num ${i >= 7 ? 'sep' : ''}`}>
                      {t.toLocaleString()}
                    </td>
                  ))}
                  <td className="sep" />
                  <td />
                  <td className="sep sticky-right" />
                </tr>
              </tfoot>
            )}
          </table>
        </div>
      </section>

      {pathsNode && (
        <PathDialog
          app={pathsNode}
          max={max}
          blocked={!!editing || !!notifying}
          onEdit={setEditing}
          onNotify={(p) => setNotifying({ key: p.key, label: p.label })}
          onClose={() => setPathsOf(undefined)}
        />
      )}
      {notifying && (
        <NotifyRuleDialog
          nodeKey={notifying.key}
          label={notifying.label}
          onClose={() => setNotifying(undefined)}
          onSaved={() => {
            setNotifying(undefined)
            void reload()
          }}
        />
      )}
      {editing && (
        <NodeNoteEditor
          node={editing}
          onClose={() => setEditing(undefined)}
          onSaved={() => {
            setEditing(undefined)
            void reload()
            void suggestions.reload()
          }}
        />
      )}
    </div>
  )
}

/** 担当者（メイン・サブ）の表示 */
function Assignees({ n }: { n: ConnectionCountNode }) {
  if (!n.note?.mainAssignee && !n.note?.subAssignees.length) return <>＋</>
  return (
    <>
      {n.note.mainAssignee && (
        <span className="assignee-main" title={n.note.mainAssignee.account}>
          {n.note.mainAssignee.displayName}
        </span>
      )}
      {n.note.subAssignees.length > 0 && (
        <span className="assignee-sub" title={n.note.subAssignees.map((a) => a.account).join('\n')}>
          サブ {n.note.subAssignees.map((a) => a.displayName).join('、')}
        </span>
      )}
    </>
  )
}

/**
 * アプリ別の行の経路（端末 → 実行ファイル → …。端末別の最下段の行）。経路ごとにメモ・担当者（プール等は日本語名も）を設定できる。
 * blocked の間（行の情報の編集中）は Esc で閉じない
 */
function PathDialog({
  app,
  max,
  blocked,
  onEdit,
  onNotify,
  onClose,
}: {
  app: ConnectionCountNode
  max: number
  blocked: boolean
  onEdit: (n: ConnectionCountNode) => void
  onNotify: (n: ConnectionCountNode) => void
  onClose: () => void
}) {
  useEffect(() => {
    if (blocked) return
    const onKey = (e: KeyboardEvent) => e.key === 'Escape' && onClose()
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [blocked, onClose])

  const shown = columns.filter((c) => c.key === 'today' || c.key === 'month1' || c.key === 'month2')
  return (
    <div className="modal-backdrop" onClick={onClose}>
      <div className="modal wide" onClick={(e) => e.stopPropagation()}>
        <h2>
          経路：{app.note?.displayName && <span className="tree-display-name">{app.note.displayName}</span>}
          {app.label}
        </h2>
        <div className="muted">
          このアプリから監視対象の DB までの経路です（{app.children.length} 件。アプリ → SQL → DB → 関数 → DB Link → … → DB の順。件数はこのシステムが取得したセッション数）。✎ または担当者の欄で経路ごとのメモ・担当者を設定できます。
          {app.nameKey ? '日本語名はアプリ単位で、一覧の ✎ で設定します。' : 'この行の日本語名は経路ごとに設定します。'}
        </div>
        <div className="table-wrap path-table">
          <table className="counts">
            <thead>
              <tr>
                <th title="アプリ → SQL → DB → 関数 → DB Link → … → 監視対象。下の小さい文字は端末別の表の位置">経路（アプリから）</th>
                <th>担当者</th>
                <th>実行ユーザ</th>
                <th className="num">接続中</th>
                <th>最終確認</th>
                {shown.map((c) => (
                  <th key={c.key} className="num">
                    {c.label}
                  </th>
                ))}
                <th />
              </tr>
            </thead>
            <tbody>
              {app.children.map((p) => (
                <tr key={p.key}>
                  <td>
                    <div className="tree-label path-label">
                      {p.note?.displayName && <span className="tree-display-name">{p.note.displayName}</span>}
                      {(p.nameKey || p.noteKey) && (
                        <button type="button" className="note-edit" onClick={() => onEdit(p)} title={editTitle(p)}>
                          ✎
                        </button>
                      )}
                      <NotifyBell n={p} onClick={() => onNotify(p)} />
                      {p.routes && p.routes.length > 0 ? (
                        <RouteList routes={p.routes} />
                      ) : (
                        <span className="tree-name">{p.label}</span>
                      )}
                      {p.routes && p.routes.length > 0 && (
                        <div className="path-machine muted" title="端末別の表での位置">
                          端末別：{p.label}
                        </div>
                      )}
                      {p.detail && (
                        <div className="app-detail" title={p.detail}>
                          {p.detail}
                        </div>
                      )}
                      {p.note?.memo && (
                        <div className="tree-memo" title={p.note.memo}>
                          {p.note.memo}
                        </div>
                      )}
                    </div>
                  </td>
                  <td className="assignee-cell">
                    {p.noteKey && (
                      <button
                        type="button"
                        className={`assignee ${p.note?.mainAssignee || p.note?.subAssignees.length ? '' : 'empty'}`}
                        onClick={() => onEdit(p)}
                        title="クリックして担当者を設定"
                      >
                        <Assignees n={p} />
                      </button>
                    )}
                  </td>
                  <td className="nowrap">
                    <UserList accounts={p.owners} />
                  </td>
                  <td className={`num ${p.connected === 0 ? 'zero' : ''}`}>{p.connected}</td>
                  <td className="nowrap" title={fmtDateTime(p.lastSeenAt)}>
                    {fmtDateTimeShort(p.lastSeenAt)}
                  </td>
                  {shown.map((c) => {
                    const v = p[c.key]
                    const heat = c.key === 'today' && v > 0 ? 0.08 + (v / max) * 0.5 : 0
                    return (
                      <td key={c.key} className={`num ${v === 0 ? 'zero' : ''}`} style={heat ? { background: `rgb(var(--heat) / ${heat})` } : undefined}>
                        {v.toLocaleString()}
                      </td>
                    )
                  })}
                  <td className="nowrap">
                    {p.open && (
                      <button type="button" className="small" onClick={() => navigate('/sessions', p.open!)} title="この経路のセッション履歴を表示">
                        履歴 →
                      </button>
                    )}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
        <div className="actions">
          <button type="button" onClick={onClose}>
            閉じる
          </button>
        </div>
      </div>
    </div>
  )
}

/** 行の日本語名・メモ・担当者（AD から選ぶ。メイン 1 人・サブ複数）の編集。すべて空にして保存すると設定を外す */
function NodeNoteEditor({ node, onClose, onSaved }: { node: ConnectionCountNode; onClose: () => void; onSaved: () => void }) {
  const [displayName, setDisplayName] = useState(node.note?.displayName ?? '')
  const [memo, setMemo] = useState(node.note?.memo ?? '')
  const [main, setMain] = useState<Assignee | null>(node.note?.mainAssignee ?? null)
  const [subs, setSubs] = useState<Assignee[]>(node.note?.subAssignees ?? [])
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string>()

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => e.key === 'Escape' && onClose()
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [onClose])

  const chosen = [...(main ? [main.account] : []), ...subs.map((s) => s.account)]
  // 日本語名をアプリ単位で共通にする行（端末の経路とは別のキーに保存する）
  const sharedName = node.nameKey !== null && node.nameKey !== node.noteKey

  const save = async (e: React.FormEvent) => {
    e.preventDefault()
    setSaving(true)
    try {
      await api.saveNodeNote(node.noteKey, node.nameKey, {
        displayName: displayName.trim() || null,
        memo: memo.trim() || null,
        mainAssignee: main,
        subAssignees: subs,
      })
      onSaved()
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err))
      setSaving(false)
    }
  }

  return (
    <div className="modal-backdrop" onClick={onClose}>
      <form className="modal" onSubmit={save} onClick={(e) => e.stopPropagation()}>
        <h2>行の情報</h2>
        <div className="muted node-path">
          {node.noteKey ? node.noteKey.split('\n').map((p) => p.replace(/^[a-z]+:/, '')).join(' → ') : node.label}
        </div>
        {error && <div className="alert error">{error}</div>}
        {node.nameKey && (
          <label>
            日本語名{sharedName && <span className="muted">（アプリ単位で共通。{node.label} のすべての端末の行に表示します）</span>}
            <input autoFocus maxLength={100} value={displayName} placeholder="例：受注管理システム" onChange={(e) => setDisplayName(e.target.value)} />
          </label>
        )}
        {node.noteKey && (
          <>
          <label>
            メモ
            <textarea
              className="memo-input"
              rows={3}
              maxLength={1000}
              value={memo}
              placeholder="例：営業部の受注入力画面。問い合わせは情報システム課"
              onChange={(e) => setMemo(e.target.value)}
            />
          </label>
          <div className="row">
            <div className="field">
              担当者（メイン）
              {main ? <PersonChip person={main} onRemove={() => setMain(null)} /> : <PersonPicker exclude={chosen} onSelect={setMain} />}
            </div>
            <div className="field">
              担当者（サブ・複数可）
              {subs.length > 0 && (
                <div className="person-chips">
                  {subs.map((p) => (
                    <PersonChip key={p.account} person={p} onRemove={() => setSubs(subs.filter((s) => s.account !== p.account))} />
                  ))}
                </div>
              )}
              {subs.length < 10 && <PersonPicker exclude={chosen} onSelect={(p) => setSubs([...subs, p])} />}
            </div>
          </div>
          </>
        )}
        <div className="muted">
          {node.noteKey
            ? '担当者は AD から検索して選びます。すべて空にして保存すると、この行の設定を外します。'
            : '空にして保存すると、日本語名の設定を外します。メモ・担当者は端末の行で設定します。'}
        </div>
        <div className="actions">
          <button type="submit" className="primary" disabled={saving}>
            保存
          </button>
          <button type="button" onClick={onClose}>
            キャンセル
          </button>
        </div>
      </form>
    </div>
  )
}

/** 最終SQL の列（1 行に省略し、全文と確認時刻はツールチップ） */
function LastSqlCell({ n }: { n: ConnectionCountNode }) {
  if (!n.lastSql) return <td className="muted">-</td>
  return (
    <td className="last-sql" title={`${fmtDateTime(n.lastSqlAt)} に確認\n${n.lastSql}`}>
      <div className="last-sql-text mono">{n.lastSql.replace(/\s+/g, ' ').trim()}</div>
    </td>
  )
}
