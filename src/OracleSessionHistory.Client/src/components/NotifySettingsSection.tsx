import { useEffect, useState } from 'react'
import {
  api,
  type MailSettings,
  type MailSettingsInput,
  type NotifyLog,
  type NotifyRecipient,
  type NotifyRecipientInput,
} from '../api'
import { useAsync } from '../hooks'
import { fmtDateTime } from '../format'

const MASK = '********'

const modeLabel = (m: string) => (m === 'Hourly' ? '1時間ごと' : '毎回')

function toForm(s: MailSettings): MailSettingsInput {
  return {
    enabled: s.enabled,
    deliveryMethod: s.deliveryMethod,
    smtpHost: s.smtpHost ?? '',
    smtpPort: s.smtpPort,
    useSsl: s.useSsl,
    userName: s.userName ?? '',
    // 保存済みのパスワードは返ってこないため、マスクを表示して「変更なし」として扱う
    password: s.hasPassword ? MASK : '',
    from: s.from ?? '',
    baseUrl: s.baseUrl ?? '',
  }
}

/** 設定画面：接続の通知（メールの送信設定・通知先・送信履歴） */
export default function NotifySettingsSection() {
  const recipients = useAsync(() => api.notifyRecipients(), [])
  const logs = useAsync(() => api.notifyLogs(), [], 30000)
  const [editing, setEditing] = useState<{ id?: number; input: NotifyRecipientInput; rules: NotifyRecipient['rules'] }>()
  const [error, setError] = useState<string>()

  const remove = async (r: NotifyRecipient) => {
    if (!window.confirm(`通知先「${r.name}」を削除しますか？（紐付けた行と送信履歴も消えます）`)) return
    try {
      await api.deleteNotifyRecipient(r.id)
      await recipients.reload()
      await logs.reload()
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e))
    }
  }

  return (
    <section className="card">
      <div className="table-head">
        <h2>接続の通知（メール）</h2>
      </div>
      <p className="muted">
        通知先に紐付けた接続アプリ表の行（下の段を含む）のアプリから Oracle に接続があったときに、メールで知らせます。
        改修が済んだアプリの接続が残っていないかの確認に使います。行の紐付けは、サマリーの接続アプリ表で各行の 🔔 から行います。
      </p>

      <MailSettingsForm recipients={recipients.data} />

      <div className="table-head sub-head">
        <h3>通知先</h3>
        <button className="primary" onClick={() => setEditing({ input: { name: '', emails: '', mode: 'Each', enabled: true }, rules: [] })}>
          ＋ 通知先を追加
        </button>
      </div>
      {(error ?? recipients.error) && <div className="alert error">{error ?? recipients.error}</div>}
      <div className="table-wrap">
        <table>
          <thead>
            <tr>
              <th>名前</th>
              <th>メールアドレス</th>
              <th>通知方法</th>
              <th>紐付けた行</th>
              <th>状態</th>
              <th></th>
            </tr>
          </thead>
          <tbody>
            {recipients.data?.length === 0 && (
              <tr>
                <td colSpan={6} className="muted">
                  通知先はまだありません
                </td>
              </tr>
            )}
            {recipients.data?.map((r) => (
              <tr key={r.id}>
                <td>{r.name}</td>
                <td className="ellipsis" title={r.emails}>
                  {r.emails}
                </td>
                <td className="nowrap">{modeLabel(r.mode)}</td>
                <td className="ellipsis" title={r.rules.map((x) => x.label).join('\n')}>
                  {r.rules.length === 0 ? <span className="muted">なし</span> : `${r.rules.length} 行`}
                </td>
                <td>{r.enabled ? <span className="badge green">有効</span> : <span className="badge gray">無効</span>}</td>
                <td className="nowrap">
                  <button
                    onClick={() =>
                      setEditing({ id: r.id, input: { name: r.name, emails: r.emails, mode: r.mode, enabled: r.enabled }, rules: r.rules })
                    }
                  >
                    編集
                  </button>
                  <button className="danger" onClick={() => void remove(r)}>
                    削除
                  </button>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>

      <div className="table-head sub-head">
        <h3>送信履歴（直近 100 件）</h3>
        <button onClick={() => void logs.reload()}>更新</button>
      </div>
      <NotifyLogTable logs={logs.data} error={logs.error} />

      {editing && (
        <RecipientEditor
          id={editing.id}
          initial={editing.input}
          rules={editing.rules}
          onClose={() => setEditing(undefined)}
          onSaved={() => {
            setEditing(undefined)
            void recipients.reload()
          }}
        />
      )}
    </section>
  )
}

/** 保存済みの設定で通知が止まっている理由（画面に警告として出す） */
function idleReasons(saved: MailSettings, dirty: boolean, recipients?: NotifyRecipient[]): string[] {
  const reasons: string[] = []
  if (!saved.updatedAt) reasons.push('メールの送信設定がまだ保存されていません。入力して「保存」してください（テスト送信だけでは保存されません）。')
  else if (!saved.enabled) reasons.push('「通知メールを送る」がオフで保存されているため、接続の照合も送信もしていません。チェックを付けて「保存」してください。')
  if (dirty) reasons.push('変更が保存されていません。テスト送信は入力中の設定で送りますが、通知メール（Batch）は保存した設定で送ります。')
  if (recipients && !recipients.some((r) => r.enabled && r.rules.length > 0))
    reasons.push('有効で、接続アプリ表の行を紐付けた通知先がありません。サマリーの接続アプリ表で、通知したい行の 🔔 から通知先を紐付けてください。')
  return reasons
}

/** メールの送信設定（SMTP・差出人・画面の URL）とテスト送信 */
function MailSettingsForm({ recipients }: { recipients?: NotifyRecipient[] }) {
  const { data, error, reload } = useAsync(() => api.mailSettings(), [])
  const [f, setF] = useState<MailSettingsInput>()
  const [testTo, setTestTo] = useState('')
  const [msg, setMsg] = useState<{ ok: boolean; text: string }>()
  const [busy, setBusy] = useState(false)
  const [clearPassword, setClearPassword] = useState(false)

  useEffect(() => {
    if (data) {
      setF(toForm(data))
      setClearPassword(false)
    }
  }, [data])

  if (!f) return error ? <div className="alert error">{error}</div> : null

  const set = <K extends keyof MailSettingsInput>(k: K, v: MailSettingsInput[K]) => setF({ ...f, [k]: v })
  const smtp = f.deliveryMethod === 'Smtp'
  const dirty = data !== undefined && (clearPassword || JSON.stringify(f) !== JSON.stringify(toForm(data)))
  const reasons = data ? idleReasons(data, dirty, recipients) : []

  const run = async (action: () => Promise<{ ok: boolean; text: string }>) => {
    setBusy(true)
    try {
      setMsg(await action())
    } catch (err) {
      setMsg({ ok: false, text: err instanceof Error ? err.message : String(err) })
    } finally {
      setBusy(false)
    }
  }

  const save = (e: React.FormEvent) => {
    e.preventDefault()
    void run(async () => {
      await api.updateMailSettings(f)
      await reload()
      return f.enabled
        ? { ok: true, text: '保存しました（Batch は次の周期から新しい設定を使います）' }
        : { ok: true, text: '保存しました。「通知メールを送る」がオフのため、通知は送りません' }
    })
  }

  const test = () =>
    run(async () => {
      setMsg({ ok: true, text: '送信中…' })
      const r = await api.testMail(testTo, f)
      return r.ok ? { ok: true, text: `${testTo} に送信しました` } : { ok: false, text: r.error ?? '送信できませんでした' }
    })

  return (
    <form className="stack-form notify-mail" onSubmit={save}>
      <div className="table-head sub-head">
        <h3>メールの送信</h3>
        {data?.updatedAt && <span className="muted">最終更新 {fmtDateTime(data.updatedAt)}</span>}
      </div>
      {reasons.length > 0 && (
        <div className="alert warn">
          通知メールは送られません：
          <ul>
            {reasons.map((r) => (
              <li key={r}>{r}</li>
            ))}
          </ul>
        </div>
      )}
      <label className="check">
        <input type="checkbox" checked={f.enabled} onChange={(e) => set('enabled', e.target.checked)} />
        通知メールを送る（オフの間は接続の照合もしません）
      </label>
      <div className="row">
        <label>
          送信方式
          <select value={f.deliveryMethod} onChange={(e) => set('deliveryMethod', e.target.value as MailSettingsInput['deliveryMethod'])}>
            <option value="Smtp">SMTP サーバーへ送る</option>
            <option value="Pickup">フォルダに保存する（デバッグ用。logs/mail に .eml）</option>
          </select>
        </label>
        <label>
          差出人
          <input value={f.from ?? ''} placeholder="例：oracle-monitor@example.local" onChange={(e) => set('from', e.target.value)} />
        </label>
      </div>
      {smtp && (
        <>
          <div className="row">
            <label>
              SMTP サーバー
              <input value={f.smtpHost ?? ''} placeholder="例：mail.example.local" onChange={(e) => set('smtpHost', e.target.value)} />
            </label>
            <div className="row inner-row">
              <label>
                ポート
                <input type="number" min={1} max={65535} value={f.smtpPort} onChange={(e) => set('smtpPort', Number(e.target.value))} />
              </label>
              <label className="check align-end">
                <input type="checkbox" checked={f.useSsl} onChange={(e) => set('useSsl', e.target.checked)} />
                SSL（STARTTLS）
              </label>
            </div>
          </div>
          <div className="row">
            <label>
              SMTP 認証のアカウント（空欄なら認証しない）
              <input value={f.userName ?? ''} autoComplete="off" onChange={(e) => set('userName', e.target.value)} />
            </label>
            <label>
              パスワード
              <input
                type="password"
                value={f.password ?? ''}
                autoComplete="new-password"
                onFocus={() => f.password === MASK && set('password', '')}
                // 何も入力せずに離れた場合は「変更なし」に戻す（消去はボタンで行う）
                onBlur={() => f.password === '' && data?.hasPassword && !clearPassword && set('password', MASK)}
                onChange={(e) => {
                  setClearPassword(false)
                  set('password', e.target.value)
                }}
              />
              {data?.hasPassword && (
                <button
                  type="button"
                  className="link"
                  onClick={() => {
                    setClearPassword(true)
                    set('password', '')
                  }}
                >
                  {clearPassword ? '保存するとパスワードを消去します' : 'パスワードを消去'}
                </button>
              )}
            </label>
          </div>
        </>
      )}
      <label>
        画面の URL（メールにセッションの詳細へのリンクを入れます。空欄ならリンクなし）
        <input value={f.baseUrl ?? ''} placeholder="例：http://webserver/OracleSessionHistory/" onChange={(e) => set('baseUrl', e.target.value)} />
      </label>
      <div className="actions">
        <input placeholder="テスト送信の宛先" value={testTo} onChange={(e) => setTestTo(e.target.value)} />
        <button type="button" onClick={() => void test()} disabled={busy || !testTo.trim()}>
          テスト送信
        </button>
        <span className="spacer" />
        <button type="submit" className="primary" disabled={busy}>
          保存
        </button>
      </div>
      <small className="muted">テスト送信は画面のサーバー（Server）から行います。通知メールは Batch が送ります。</small>
      {msg && <div className={`alert ${msg.ok ? 'info' : 'error'}`}>{msg.text}</div>}
    </form>
  )
}

/** 送信履歴の表 */
function NotifyLogTable({ logs, error }: { logs?: NotifyLog[]; error?: string }) {
  if (error) return <div className="alert error">{error}</div>
  return (
    <div className="table-wrap notify-logs">
      <table>
        <thead>
          <tr>
            <th>照合</th>
            <th>通知先</th>
            <th>アプリ（端末）</th>
            <th>紐付けた行</th>
            <th>送信</th>
          </tr>
        </thead>
        <tbody>
          {logs?.length === 0 && (
            <tr>
              <td colSpan={5} className="muted">
                まだ通知はありません
              </td>
            </tr>
          )}
          {logs?.map((l) => (
            <tr key={l.id}>
              <td className="nowrap">{fmtDateTime(l.matchedAt)}</td>
              <td>{l.recipientName}</td>
              <td>
                {l.appName ? (
                  <a href={`#/sessions?sessionId=${l.sessionId}`}>
                    {l.appName}
                    {l.machine && <span className="muted">（{l.machine}）</span>}
                  </a>
                ) : (
                  <span className="muted">（削除済みのセッション）</span>
                )}
              </td>
              <td className="ellipsis" title={l.ruleLabel ?? ''}>
                {l.ruleLabel ?? <span className="muted">（紐付けを外した行）</span>}
              </td>
              <td className="nowrap">
                {l.sentAt ? (
                  <span className="badge green">送信済み {fmtDateTime(l.sentAt)}</span>
                ) : l.gaveUp ? (
                  <span className="badge red" title={l.error ?? ''}>
                    失敗（{l.attempts} 回。打ち切り）
                  </span>
                ) : l.attempts > 0 ? (
                  <span className="badge amber" title={l.error ?? ''}>
                    再送待ち（{l.attempts} 回失敗）
                  </span>
                ) : (
                  <span className="badge gray">未送信</span>
                )}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  )
}

/** 通知先の追加・編集（紐付けた行の一覧と外す操作を含む） */
function RecipientEditor({
  id,
  initial,
  rules: initialRules,
  onClose,
  onSaved,
}: {
  id?: number
  initial: NotifyRecipientInput
  rules: NotifyRecipient['rules']
  onClose: () => void
  onSaved: () => void
}) {
  const [f, setF] = useState(initial)
  const [rules, setRules] = useState(initialRules)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string>()

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => e.key === 'Escape' && onClose()
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [onClose])

  const save = async (e: React.FormEvent) => {
    e.preventDefault()
    setSaving(true)
    try {
      if (id === undefined) await api.createNotifyRecipient(f)
      else await api.updateNotifyRecipient(id, f)
      onSaved()
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err))
      setSaving(false)
    }
  }

  const removeRule = async (ruleId: number) => {
    if (id === undefined) return
    try {
      await api.deleteNotifyRule(id, ruleId)
      setRules(rules.filter((r) => r.id !== ruleId))
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err))
    }
  }

  return (
    <div className="modal-backdrop" onClick={onClose}>
      <form className="modal" onSubmit={save} onClick={(e) => e.stopPropagation()}>
        <h2>{id === undefined ? '通知先の追加' : '通知先の編集'}</h2>
        {error && <div className="alert error">{error}</div>}
        <label>
          名前
          <input autoFocus maxLength={100} value={f.name} placeholder="例：SQL Server 移行チーム" onChange={(e) => setF({ ...f, name: e.target.value })} />
        </label>
        <label>
          メールアドレス（カンマ区切りで 10 件まで）
          <input value={f.emails} placeholder="例：a@example.local, b@example.local" onChange={(e) => setF({ ...f, emails: e.target.value })} />
        </label>
        <div className="row">
          <label>
            通知方法
            <select value={f.mode} onChange={(e) => setF({ ...f, mode: e.target.value as NotifyRecipientInput['mode'] })}>
              <option value="Each">毎回（接続ごとに 1 通）</option>
              <option value="Hourly">1 時間ごとにまとめて</option>
            </select>
          </label>
          <label className="check align-end">
            <input type="checkbox" checked={f.enabled} onChange={(e) => setF({ ...f, enabled: e.target.checked })} />
            有効
          </label>
        </div>
        {id !== undefined && (
          <div className="field">
            紐付けた行（下の段を含む）
            {rules.length === 0 ? (
              <div className="muted">なし（サマリーの接続アプリ表で、行の 🔔 から紐付けます）</div>
            ) : (
              <div className="link-list">
                {rules.map((r) => (
                  <div key={r.id} className="notify-rule">
                    <span className="ellipsis" title={r.label}>
                      {r.label}
                    </span>
                    <span className="muted nowrap">{fmtDateTime(r.createdAt)} から</span>
                    <button type="button" className="small danger" onClick={() => void removeRule(r.id)}>
                      外す
                    </button>
                  </div>
                ))}
              </div>
            )}
          </div>
        )}
        <div className="muted">「毎回」でも、1 分間に 20 通を超える分は 1 通にまとめます。</div>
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
