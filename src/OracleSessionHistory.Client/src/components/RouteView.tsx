import type { Route, RouteHop } from '../api'

const kindLabels: Record<RouteHop['kind'], string> = {
  app: 'アプリ',
  sql: 'SQL',
  db: 'DB',
  func: '関数',
  dblink: 'DB Link',
}

/**
 * アプリからの経路（アプリ → SQL → DB → 関数 → DB Link → DB …）を、段ごとの枠と矢印で表示する。
 * SQL の段は本文をツールチップに出す（compact でなければ経路の下にも 1 行で出す）。
 */
export function RouteHops({ hops, compact = false }: { hops: RouteHop[]; compact?: boolean }) {
  const sql = hops.find((h) => h.kind === 'sql')?.detail
  return (
    <div className="route">
      <div className="route-hops">
        {hops.map((h, i) => (
          <span key={i} className="route-step">
            {i > 0 && <span className="route-arrow">→</span>}
            <span className={`route-hop route-${h.kind}`} title={hopTitle(h)}>
              {h.kind !== 'app' && h.kind !== 'sql' && <span className="route-kind">{kindLabels[h.kind]}</span>}
              <span className="route-label">{h.kind === 'dblink' && h.label === 'DB Link' ? '(名前不明)' : h.label}</span>
              {h.kind === 'app' && h.detail && <span className="route-detail">{h.detail}</span>}
            </span>
          </span>
        ))}
      </div>
      {!compact && sql && (
        <div className="route-sql mono" title={sql}>
          {sql.replace(/\s+/g, ' ').trim()}
        </div>
      )}
    </div>
  )
}

/** 複数の経路（件数付き）。1 つだけなら件数は出さない */
export function RouteList({ routes, compact = false }: { routes: Route[]; compact?: boolean }) {
  if (routes.length === 0) return null
  return (
    <div className="route-list">
      {routes.map((r, i) => (
        <div key={i} className="route-item">
          <RouteHops hops={r.hops} compact={compact} />
          {routes.length > 1 && <span className="route-count muted">{r.count.toLocaleString()} 回</span>}
        </div>
      ))}
    </div>
  )
}

function hopTitle(h: RouteHop): string {
  switch (h.kind) {
    case 'app':
      return h.detail ? `アプリ ${h.label}（端末 ${h.detail}）` : `アプリ ${h.label}`
    case 'sql':
      return h.detail ?? 'SQL（未取得）'
    case 'func':
      return `DB の中で実行した関数・プロシージャ（PL/SQL）: ${h.label}`
    case 'dblink':
      return h.label === 'DB Link' ? 'DB Link（名前は特定できていません）' : `DB Link: ${h.label}`
    default:
      return `DB: ${h.label}`
  }
}
