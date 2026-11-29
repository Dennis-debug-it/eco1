import { useState } from 'react'
import { Link } from 'react-router-dom'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { PP, useAuth } from '../../lib/auth'
import { Badge, Empty, ErrorBox, Loading, PageHead, ReasonDialog, Stat } from '../../components/ui'

type Job = {
  job: string; name: string; enabled: boolean; paused: boolean; lastStartedAt?: string; lastSucceededAt?: string; lastFailedAt?: string
  lastError?: string; lastResult?: string; runs: number; failures: number; lastSkippedAt?: string
}
type Health = {
  checkedAt: string
  app: { version?: string; environment: string; startedAt: string; instance: string }
  database: { status: string; latencyMs: number; connections: number; sizeBytes: number }
  requests: { windowMinutes: number; requests: number; p50Ms: number; p95Ms: number; serverErrors: number; clientErrors: number; recentErrors: { at: string; method: string; path: string; type: string }[] }
  jobs: Job[]
  notifications: { channel: string; pending: number; oldestPending?: string; failed24h: number }[]
  webhooks: { pending: number; oldestPending?: string; failed24h: number }
  storage: { bytes: number; files: number; largest: { tenantId: string; organisation?: string; bytes: number; files: number }[] }
  backup: { configured: boolean; lastSuccessAt?: string; lastFailureAt?: string; file?: string; sizeBytes?: number; encrypted?: boolean; overdue?: boolean; error?: string }
}

const size = (b?: number) => b == null ? '—' : b >= 1 << 30 ? `${(b / (1 << 30)).toFixed(1)} GB` : b >= 1 << 20 ? `${(b / (1 << 20)).toFixed(1)} MB` : `${Math.round(b / 1024)} KB`
/** "12 min ago" for queue ages. */
const age = (iso?: string) => {
  if (!iso) return '—'
  const m = Math.round((Date.now() - new Date(iso).getTime()) / 60000)
  return m < 1 ? 'just now' : m < 120 ? `${m} min` : `${Math.round(m / 60)} h`
}

type Alert = {
  id: string; kind: string; kindLabel: string; severity: 'Info' | 'Warning' | 'Critical'; title: string; detail?: string; occurrences: number
  firstSeenAt: string; lastSeenAt: string; acknowledgedAt?: string; acknowledgedByName?: string; acknowledgementNote?: string; tenantId?: string; organisation?: string
}
const tone = { Info: 'Open', Warning: 'Warning', Critical: 'Error' } as const

/** Unusual activity the platform noticed: failed sign-ins, bank-account changes, exports, API spikes, unmatched payments. */
function Alerts() {
  const qc = useQueryClient()
  const [all, setAll] = useState(false)
  const [ack, setAck] = useState<Alert | null>(null)
  const q = useQuery({ queryKey: ['platform-alerts', all], queryFn: () => api.get<Alert[]>(`/api/platform/alerts${all ? '?all=true' : ''}`), refetchInterval: 60_000 })
  const scan = useMutation({ mutationFn: () => api.post('/api/platform/alerts/scan'), onSuccess: () => qc.invalidateQueries({ queryKey: ['platform-alerts'] }) })
  const open = (q.data ?? []).filter(a => !a.acknowledgedAt)
  return (
    <div className="card" style={open.some(a => a.severity === 'Critical') ? { borderColor: 'var(--danger)' } : undefined}>
      <h3>Unusual activity</h3>
      <div className="toolbar">
        <label className="small"><input type="checkbox" checked={all} onChange={e => setAll(e.target.checked)} /> Include acknowledged</label>
        <button className="btn sm" disabled={scan.isPending} onClick={() => scan.mutate()}>{scan.isPending ? 'Checking…' : 'Check now'}</button>
        <span className="small muted">Checked every ten minutes. New warnings are emailed to administrators and operations staff.</span>
      </div>
      <ErrorBox error={q.error ?? scan.error} />
      {q.isLoading ? <Loading /> : !q.data?.length ? <Empty>Nothing unusual.</Empty> : <div className="table-wrap"><table>
        <thead><tr><th>Seen</th><th>Alert</th><th>Organisation</th><th>Status</th><th /></tr></thead>
        <tbody>{q.data.map(a => <tr key={a.id}>
          <td>{fmt.dateTime(a.lastSeenAt)}{a.occurrences > 1 && <div className="small muted">Seen again {a.occurrences - 1}× since {fmt.dateTime(a.firstSeenAt)}</div>}</td>
          <td><Badge status={tone[a.severity]}>{a.severity}</Badge> <b>{a.title}</b><div className="small">{a.detail}</div></td>
          <td>{a.tenantId && a.organisation ? <Link to={`/operator/organisations/${a.tenantId}`}>{a.organisation}</Link> : '—'}</td>
          <td>{a.acknowledgedAt ? <span className="small">Acknowledged by {a.acknowledgedByName}, {fmt.dateTime(a.acknowledgedAt)}{a.acknowledgementNote && <>: <i>{a.acknowledgementNote}</i></>}</span> : <Badge status="Pending">Open</Badge>}</td>
          <td>{!a.acknowledgedAt && <button className="btn sm" onClick={() => setAck(a)}>Acknowledge</button>}</td>
        </tr>)}</tbody>
      </table></div>}
      {ack && <ReasonDialog title={`Acknowledge: ${ack.title}`} label={ack.severity === 'Critical' ? 'What you found or did' : 'Note (optional)'} required={ack.severity === 'Critical'} confirmLabel="Acknowledge"
        onClose={() => setAck(null)} onConfirm={async note => { await api.post(`/api/platform/alerts/${ack.id}/acknowledge`, { note }); setAck(null); qc.invalidateQueries({ queryKey: ['platform-alerts'] }); qc.invalidateQueries({ queryKey: ['platform-overview'] }) }}>
        <p className="small">{ack.detail}</p>
      </ReasonDialog>}
    </div>
  )
}

export default function MonitoringPage() {
  const { can } = useAuth()
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['platform-health'], queryFn: () => api.get<Health>('/api/platform/health'), refetchInterval: 30_000 })
  const toggle = useMutation({ mutationFn: (j: Job) => api.post(`/api/platform/jobs/${j.job}/${j.paused ? 'resume' : 'pause'}`), onSuccess: () => qc.invalidateQueries({ queryKey: ['platform-health'] }) })
  if (!q.data) return <><PageHead title="System monitoring" />{q.error ? <ErrorBox error={q.error} /> : <Loading />}</>
  const h = q.data, r = h.requests, b = h.backup
  return (
    <>
      <PageHead title="System monitoring" sub={<>Checked {fmt.dateTime(h.checkedAt)} on <span className="mono">{h.app.instance}</span>; refreshes every 30 seconds. Request and job figures cover this server instance.</>} />
      <div className="grid c4" style={{ marginBottom: 16 }}>
        <Stat label="Database" value={<Badge status="Active">Answering</Badge>} hint={`${h.database.latencyMs} ms · ${h.database.connections} connections · ${size(h.database.sizeBytes)}`} />
        <Stat label={`Response time (${r.windowMinutes} min)`} value={`${r.p95Ms} ms`} hint={`95th percentile; median ${r.p50Ms} ms over ${fmt.int(r.requests)} requests`} />
        <Stat label="Server errors" value={r.serverErrors ? <Badge status="Error">{r.serverErrors}</Badge> : 0} hint={`Last ${r.windowMinutes} minutes · ${r.clientErrors} refused requests (4xx)`} />
        <Stat label="Last backup" value={!b.configured ? '—' : b.lastSuccessAt ? fmt.dateTime(b.lastSuccessAt) : 'None yet'}
          hint={!b.configured ? 'Backup status isn’t connected (Backup:StatusDirectory)' : b.error ?? (b.overdue ? 'Overdue: more than 26 hours ago' : `${size(b.sizeBytes)}${b.encrypted ? ', encrypted' : ', NOT encrypted'}`)} />
      </div>
      {b.configured && (b.overdue || (b.lastFailureAt && (!b.lastSuccessAt || b.lastFailureAt > b.lastSuccessAt))) && <div className="alert danger">
        {b.lastFailureAt && (!b.lastSuccessAt || b.lastFailureAt > b.lastSuccessAt) ? `The last backup failed at ${fmt.dateTime(b.lastFailureAt)}. ` : 'No backup has succeeded in the last 26 hours. '}
        Check the backup service's log (docker compose logs backup) and docs/operations.md.
      </div>}
      {b.configured && b.encrypted === false && b.lastSuccessAt && <div className="alert warn">Backups are not encrypted: set BACKUP_PASSPHRASE on the server.</div>}

      <Alerts />

      <div className="card" style={{ marginTop: 16 }}>
        <h3>Background jobs</h3>
        <div className="table-wrap"><table>
          <thead><tr><th>Job</th><th>State</th><th>Last success</th><th>Last failure</th><th>Last result</th><th className="num">Runs</th><th /></tr></thead>
          <tbody>{h.jobs.map(j => <tr key={j.job}>
            <td>{j.name}<div className="mono small muted">{j.job}</div></td>
            <td>{!j.enabled ? <Badge status="neutral">Off on this server</Badge> : j.paused ? <Badge status="Warning">Paused</Badge> : j.lastFailedAt && (!j.lastSucceededAt || j.lastFailedAt > j.lastSucceededAt) ? <Badge status="Error">Failing</Badge> : <Badge status="Active">Running</Badge>}</td>
            <td className="small">{fmt.dateTime(j.lastSucceededAt)}</td>
            <td className="small">{j.lastFailedAt ? <>{fmt.dateTime(j.lastFailedAt)}<div className="muted">{j.lastError}</div></> : '—'}</td>
            <td className="small muted">{j.lastResult ?? '—'}</td>
            <td className="num">{j.runs}{j.failures > 0 && <span className="muted"> ({j.failures} failed)</span>}</td>
            <td>{can(PP.ConfigManage) && j.enabled && <button className={`btn sm${j.paused ? ' primary' : ''}`} disabled={toggle.isPending} onClick={() => toggle.mutate(j)}>{j.paused ? 'Resume' : 'Pause'}</button>}</td>
          </tr>)}</tbody>
        </table></div>
        <ErrorBox error={toggle.error} />
        <p className="small muted">Pausing stops a job on every server within 15 seconds; work it would have done waits and is picked up on resume. Billing runs every six hours, HR reminders daily, deliveries every few seconds.</p>
      </div>

      <div className="grid c2" style={{ marginTop: 16 }}>
        <div className="card">
          <h3>Delivery queues</h3>
          <div className="table-wrap"><table>
            <thead><tr><th>Queue</th><th className="num">Waiting</th><th className="num">Oldest</th><th className="num">Failed (24 h)</th></tr></thead>
            <tbody>
              {h.notifications.map(n => <tr key={n.channel}><td>{n.channel === 'Sms' ? 'SMS' : n.channel}</td><td className="num">{n.pending}</td><td className="num">{age(n.oldestPending)}</td>
                <td className="num">{n.failed24h ? <Badge status="Error">{n.failed24h}</Badge> : 0}</td></tr>)}
              <tr><td>Webhooks</td><td className="num">{h.webhooks.pending}</td><td className="num">{age(h.webhooks.oldestPending)}</td>
                <td className="num">{h.webhooks.failed24h ? <Badge status="Error">{h.webhooks.failed24h}</Badge> : 0}</td></tr>
            </tbody>
          </table></div>
        </div>
        <div className="card">
          <h3>Stored files</h3>
          <p style={{ marginTop: 0 }}><b>{size(h.storage.bytes)}</b> <span className="muted">in {fmt.int(h.storage.files)} files</span></p>
          {!h.storage.largest.length ? <Empty>No files yet.</Empty> : <div className="table-wrap"><table>
            <tbody>{h.storage.largest.map(s => <tr key={s.tenantId}><td><Link to={`/operator/organisations/${s.tenantId}`}>{s.organisation ?? '—'}</Link></td><td className="num">{size(s.bytes)}</td><td className="num muted">{s.files} files</td></tr>)}</tbody>
          </table></div>}
        </div>
      </div>

      <div className="card" style={{ marginTop: 16 }}>
        <h3>Recent server errors</h3>
        {!r.recentErrors.length ? <Empty>No unhandled errors since this instance started ({fmt.dateTime(h.app.startedAt)}).</Empty> : <div className="table-wrap"><table>
          <thead><tr><th>When</th><th>Request</th><th>Error</th></tr></thead>
          <tbody>{r.recentErrors.map((e, i) => <tr key={i}><td className="small">{fmt.dateTime(e.at)}</td><td className="mono small">{e.method} {e.path}</td><td className="mono small">{e.type}</td></tr>)}</tbody>
        </table></div>}
        <p className="small muted">The type of error only; details are in the server log. Version {h.app.version ?? '—'} ({h.app.environment}).</p>
      </div>
    </>
  )
}
