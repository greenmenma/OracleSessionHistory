import { useEffect, useState } from 'react'
import { api, type NotifyRecipient } from '../api'

/** 接続アプリ表の行を通知先に紐付けるダイアログ（チェックした通知先だけに紐付ける） */
export default function NotifyRuleDialog({
  nodeKey,
  label,
  onClose,
  onSaved,
}: {
  nodeKey: string
  label: string
  onClose: () => void
  onSaved: () => void
}) {
  const [recipients, setRecipients] = useState<NotifyRecipient[]>()
  const [mailEnabled, setMailEnabled] = useState(true)
  const [checked, setChecked] = useState<Set<number>>(new Set())
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string>()

  useEffect(() => {
    let alive = true
    Promise.all([api.notifyRecipients(), api.notifyRulesOf(nodeKey), api.mailSettings()])
      .then(([rs, ids, mail]) => {
        if (!alive) return
        setRecipients(rs)
        setMailEnabled(mail.enabled)
        setChecked(new Set(ids))
      })
      .catch((e: unknown) => alive && setError(e instanceof Error ? e.message : String(e)))
    return () => {
      alive = false
    }
  }, [nodeKey])

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => e.key === 'Escape' && onClose()
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [onClose])

  const toggle = (id: number) => {
    const next = new Set(checked)
    if (next.has(id)) next.delete(id)
    else next.add(id)
    setChecked(next)
  }

  const save = async (e: React.FormEvent) => {
    e.preventDefault()
    setSaving(true)
    try {
      await api.saveNotifyRules(nodeKey, label, [...checked])
      onSaved()
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err))
      setSaving(false)
    }
  }

  return (
    <div className="modal-backdrop" onClick={onClose}>
      <form className="modal" onSubmit={save} onClick={(e) => e.stopPropagation()}>
        <h2>接続の通知</h2>
        <div className="muted node-path">{label}</div>
        <p className="muted">
          チェックした通知先に、この行（下の段を含む）のアプリから Oracle への接続があったときにメールを送ります。
          紐付けた時点で接続中のセッションも 1 回通知します。
        </p>
        {error && <div className="alert error">{error}</div>}
        {!mailEnabled && (
          <div className="alert warn">
            メールの送信設定で「通知メールを送る」がオフのため、通知は送られません。
            <a href="#/settings?tab=notify">設定 → 接続の通知</a> でチェックを付けて保存してください。
          </div>
        )}
        {recipients === undefined && !error && <div className="muted">読み込み中…</div>}
        {recipients?.length === 0 && (
          <div className="alert info">
            通知先がまだありません。<a href="#/settings?tab=notify">設定 → 接続の通知</a> で通知先を登録してください。
          </div>
        )}
        {recipients && recipients.length > 0 && (
          <div className="link-list">
            {recipients.map((r) => (
              <label key={r.id} className="check notify-choice">
                <input type="checkbox" checked={checked.has(r.id)} onChange={() => toggle(r.id)} />
                <span>
                  <strong>{r.name}</strong>
                  {!r.enabled && <span className="badge gray">無効</span>}
                  <span className="muted"> {r.mode === 'Hourly' ? '1時間ごと' : '毎回'}・{r.emails}</span>
                </span>
              </label>
            ))}
          </div>
        )}
        <div className="actions">
          <button type="submit" className="primary" disabled={saving || !recipients}>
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
