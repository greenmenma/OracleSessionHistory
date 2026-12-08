import { Fragment, useEffect, useRef, useState } from 'react'
import { api, type AppLog } from '../api'
import { useAsync } from '../hooks'
import { fmtDateTime } from '../format'
import Pager from '../components/Pager'
import { replaceQuery } from '../router'

interface Filters {
  app: string
  /** Warning（既定。Warning 以上）／Error（Error 以上） */
  level: string
  /** 日付（yyyy-MM-dd）。その日の 0:00 から */
  from: string
  /** 日付（yyyy-MM-dd）。その日の終わりまで */
  to: string
  q: string
}

function fromQuery(query: URLSearchParams): Filters {
  return {
    app: query.get('app') ?? '',
    level: query.get('level') ?? '',
    from: query.get('from') ?? '',
    to: query.get('to') ?? '',
    q: query.get('q') ?? '',
  }
}

/** 終了日の翌日 0:00（API の to は「より前」） */
function nextDay(date: string): string | undefined {
  if (!date) return undefined
  const d = new Date(`${date}T00:00:00`)
  if (Number.isNaN(d.getTime())) return undefined
  d.setDate(d.getDate() + 1)
  const pad = (n: number) => String(n).padStart(2, '0')
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T00:00:00`
}

/** OracleSessionHistory.Batch → Batch */
function appLabel(app: string): string {
  return app.replace(/^OracleSessionHistory\./, '')
}

/** クラスの完全名の最後の部分（CollectionService など） */
function shortCategory(category: string): string {
  return category.slice(category.lastIndexOf('.') + 1)
}

function LevelBadge({ level }: { level: string }) {
  const cls = level === 'Warning' ? 'amber' : level === 'Error' || level === 'Critical' ? 'red' : 'gray'
  return <span className={`badge ${cls}`}>{level}</span>
}

export default function LogsPage({ query }: { query: URLSearchParams }) {
  const queryKey = query.toString()
  const [form, setForm] = useState<Filters>(() => fromQuery(query))
  const [filters, setFilters] = useState<Filters>(() => fromQuery(query))
  const [page, setPage] = useState(1)
  const [opened, setOpened] = useState<number>()

  // 他の画面からの遷移でクエリが変わった場合だけ条件を置き換える（自分で URL に書いた場合は何もしない）
  const filtersRef = useRef(filters)
  filtersRef.current = filters
  useEffect(() => {
    const f = fromQuery(new URLSearchParams(queryKey))
    if (JSON.stringify(f) === JSON.stringify(filtersRef.current)) return
    setForm(f)
    setFilters(f)
    setPage(1)
  }, [queryKey])

  const { data, error, loading, reload } = useAsync(
    () =>
      api.logs({
        app: filters.app || undefined,
        level: filters.level || 'Warning',
        from: filters.from ? `${filters.from}T00:00:00` : undefined,
        to: nextDay(filters.to),
        q: filters.q || undefined,
        page,
      }),
    [JSON.stringify(filters), page],
  )

  const apply = (f: Filters) => {
    setFilters(f)
    setPage(1)
    replaceQuery('/logs', { ...f })
  }

  const set = (k: keyof Filters) => (e: React.ChangeEvent<HTMLInputElement | HTMLSelectElement>) =>
    setForm({ ...form, [k]: e.target.value })

  const search = (e: React.FormEvent) => {
    e.preventDefault()
    apply(form)
  }

  const clear = () => {
    const empty = fromQuery(new URLSearchParams())
    setForm(empty)
    apply(empty)
  }

  const result = data?.result

  return (
    <div className="page">
      <div className="page-head">
        <h1>ログ</h1>
        <button type="button" onClick={() => void reload()}>
          更新
        </button>
      </div>
      <p className="muted">
        Batch・Server の Warning 以上のログ（31 日分）。履歴 DB に接続できないときのエラーは、各アプリの logs フォルダのファイルにだけ記録されます。
      </p>

      <form className="card filters" onSubmit={search}>
        <div className="filter-main">
          <input
            type="search"
            className="keyword"
            aria-label="キーワード"
            placeholder="キーワード（メッセージ・分類・例外）"
            value={form.q}
            onChange={set('q')}
          />
          <button type="submit" className="primary">
            検索
          </button>
          <button type="button" onClick={clear}>
            クリア
          </button>
        </div>
        <div className="filter-grid">
          <label className="field">
            アプリ
            <select value={form.app} onChange={set('app')}>
              <option value="">すべて</option>
              {data?.applications.map((a) => (
                <option key={a} value={a}>
                  {appLabel(a)}
                </option>
              ))}
            </select>
          </label>
          <label className="field">
            レベル
            <select value={form.level} onChange={set('level')}>
              <option value="">Warning 以上</option>
              <option value="Error">Error 以上</option>
            </select>
          </label>
          <fieldset className="field period">
            <legend>期間</legend>
            <span className="period-inputs">
              <input type="date" aria-label="期間の開始" value={form.from} onChange={set('from')} />
              <span aria-hidden>〜</span>
              <input type="date" aria-label="期間の終了" value={form.to} onChange={set('to')} />
            </span>
          </fieldset>
        </div>
      </form>

      {error && <div className="alert error">{error}</div>}

      <section className="card">
        <div className="table-head">
          <span>
            {result ? `${result.total.toLocaleString()} 件` : loading ? '読み込み中…' : ''}
            <span className="muted">（新しい順。行をクリックで全文・例外を表示）</span>
          </span>
          <span className="table-head-actions">
            {result && <Pager page={result.page} pageSize={result.pageSize} total={result.total} onChange={setPage} />}
          </span>
        </div>
        <div className="table-wrap">
          <table className="hover">
            <thead>
              <tr>
                <th>日時</th>
                <th>アプリ</th>
                <th>レベル</th>
                <th>分類</th>
                <th>メッセージ</th>
                <th>サーバー</th>
              </tr>
            </thead>
            <tbody>
              {result?.items.map((l) => (
                <LogRow key={l.id} log={l} open={opened === l.id} onToggle={() => setOpened(opened === l.id ? undefined : l.id)} />
              ))}
              {result && result.items.length === 0 && (
                <tr>
                  <td colSpan={6} className="empty">
                    ログはありません
                  </td>
                </tr>
              )}
            </tbody>
          </table>
        </div>
      </section>
    </div>
  )
}

function LogRow({ log, open, onToggle }: { log: AppLog; open: boolean; onToggle: () => void }) {
  return (
    <Fragment>
      <tr className={open ? 'selected' : ''} onClick={onToggle} style={{ cursor: 'pointer' }}>
        <td className="nowrap">{fmtDateTime(log.loggedAt)}</td>
        <td className="nowrap">{appLabel(log.application)}</td>
        <td>
          <LevelBadge level={log.level} />
        </td>
        <td className="nowrap" title={log.category}>
          {shortCategory(log.category)}
        </td>
        <td>
          <span className="ellipsis" title={log.message} style={{ maxWidth: '60ch', display: 'inline-block' }}>
            {log.message}
          </span>
          {log.exception && <span className="badge gray">例外あり</span>}
        </td>
        <td className="nowrap">{log.machineName}</td>
      </tr>
      {open && (
        <tr>
          <td colSpan={6}>
            <div className="muted">{log.category}</div>
            <pre className="sql">{log.message}</pre>
            {log.exception && <pre className="sql small">{log.exception}</pre>}
          </td>
        </tr>
      )}
    </Fragment>
  )
}
