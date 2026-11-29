import { useState } from 'react'
import { Link } from 'react-router-dom'
import { useQuery } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { Badge, Empty, ErrorBox, Field, Loading, PageHead, Tabs } from '../../components/ui'
import { actionLabel } from './shared'

type AuditRow = { occurredAt: string; organisation: string; tenantId?: string | null; actor?: string; action: string; entityType: string; details?: string; ipAddress?: string }
type Security = {
  operators: {
    active: number; withoutAuthenticator: { id: string; displayName: string; email: string }[]
    lockedNow: { id: string; displayName: string; lockedUntil: string }[]; dormant: { id: string; displayName: string; lastLoginAt?: string }[]
  }
  operatorFailedSignIns24h: number
  operatorSignIns: { occurredAt: string; actorName?: string; action: string; ipAddress?: string }[]
  customerFailedSignIns24h: { tenantId: string; organisation?: string; count: number }[]
  mfaRequiredForOperators: boolean
}

export default function SecurityAuditPage() {
  const [tab, setTab] = useState<'audit' | 'security'>('audit')
  return (
    <>
      <PageHead title="Security & audit" sub="What operators did in any organisation, and how the platform's own accounts are being used. Each organisation keeps its own audit log for its staff." />
      <Tabs value={tab} onChange={setTab} tabs={[{ id: 'audit', label: 'Operator audit' }, { id: 'security', label: 'Sign-in security' }]} />
      {tab === 'audit' ? <Audit /> : <SecurityView />}
    </>
  )
}

function Audit() {
  const [f, setF] = useState({ from: '', to: '', action: '', actor: '' })
  const qs = new URLSearchParams(Object.entries(f).filter(([, v]) => v)).toString()
  const q = useQuery({ queryKey: ['platform-audit', qs], queryFn: () => api.get<AuditRow[]>(`/api/platform/audit?${qs}`) })
  const set = (k: keyof typeof f) => (e: { target: { value: string } }) => setF({ ...f, [k]: e.target.value })
  return (
    <div className="card">
      <div className="form-grid">
        <Field label="From"><input type="date" value={f.from} onChange={set('from')} /></Field>
        <Field label="To"><input type="date" value={f.to} onChange={set('to')} /></Field>
        <Field label="Action starts with"><input value={f.action} onChange={set('action')} placeholder="e.g. billing. or tenant.archived" /></Field>
        <Field label="Operator"><input value={f.actor} onChange={set('actor')} placeholder="Name" /></Field>
      </div>
      <div className="toolbar">
        <span className="small muted">Newest first; the screen shows up to 500, a download up to 2,000. Downloads are recorded in the audit log.</span>
        <span style={{ flex: 1 }} />
        <button className="btn sm" onClick={() => api.download(`/api/platform/audit?${qs}${qs ? '&' : ''}format=csv`)}>CSV</button>
        <button className="btn sm" onClick={() => api.download(`/api/platform/audit?${qs}${qs ? '&' : ''}format=xlsx`)}>Excel</button>
      </div>
      <ErrorBox error={q.error} />
      {q.isLoading ? <Loading /> : !q.data?.length ? <Empty>Nothing matches.</Empty> : <div className="table-wrap"><table>
        <thead><tr><th>When</th><th>Organisation</th><th>Operator</th><th>Action</th><th>Details</th></tr></thead>
        <tbody>{q.data.map((r, i) => <tr key={i}>
          <td className="small" style={{ whiteSpace: 'nowrap' }}>{fmt.dateTime(r.occurredAt)}</td>
          <td>{r.tenantId ? <Link to={`/operator/organisations/${r.tenantId}`}>{r.organisation}</Link> : <span className="muted">{r.organisation}</span>}</td>
          <td>{r.actor}</td>
          <td>{actionLabel(r.action)}<div className="mono small muted">{r.action}</div></td>
          <td className="small muted" style={{ whiteSpace: 'normal', maxWidth: 420 }}>{r.details}</td>
        </tr>)}</tbody>
      </table></div>}
    </div>
  )
}

function SecurityView() {
  const q = useQuery({ queryKey: ['platform-security'], queryFn: () => api.get<Security>('/api/platform/security') })
  if (!q.data) return q.error ? <ErrorBox error={q.error} /> : <Loading />
  const s = q.data, o = s.operators
  return (
    <>
      {!s.mfaRequiredForOperators && <div className="alert warn">Authenticator codes are not required on this server (Auth:RequireMfaForPrivilegedRoles is off). Turn it on before operators work with real customers.</div>}
      <div className="grid c2">
        <div className="card">
          <h3>Operator accounts</h3>
          <dl className="kv">
            <dt>Active operators</dt><dd>{o.active}</dd>
            <dt>Failed sign-ins (24 h)</dt><dd>{s.operatorFailedSignIns24h ? <Badge status="Error">{s.operatorFailedSignIns24h}</Badge> : 0}</dd>
            <dt>No authenticator yet</dt><dd>{o.withoutAuthenticator.length ? o.withoutAuthenticator.map(x => x.displayName).join(', ') : 'None'}</dd>
            <dt>Locked now</dt><dd>{o.lockedNow.length ? o.lockedNow.map(x => `${x.displayName} (until ${fmt.dateTime(x.lockedUntil)})`).join(', ') : 'None'}</dd>
            <dt>Unused for 90 days</dt><dd>{o.dormant.length ? o.dormant.map(x => x.displayName).join(', ') : 'None'}</dd>
          </dl>
          <p className="small muted">Deactivate accounts nobody uses, and end sessions or reset an authenticator under <Link to="/operator/operators">Operator accounts</Link>.</p>
        </div>
        <div className="card">
          <h3>Failed sign-ins at customers (24 h)</h3>
          {!s.customerFailedSignIns24h.length ? <Empty>None.</Empty> : <div className="table-wrap"><table>
            <tbody>{s.customerFailedSignIns24h.map(c => <tr key={c.tenantId}><td><Link to={`/operator/organisations/${c.tenantId}`}>{c.organisation}</Link></td>
              <td className="num">{c.count >= 10 ? <Badge status="Error">{c.count}</Badge> : c.count}</td></tr>)}</tbody>
          </table></div>}
          <p className="small muted">Many failures in one organisation can mean someone is guessing passwords. Its administrators can see which accounts in their own audit log.</p>
        </div>
      </div>
      <div className="card" style={{ marginTop: 16 }}>
        <h3>Operator sign-in history</h3>
        {!s.operatorSignIns.length ? <Empty>No sign-ins yet.</Empty> : <div className="table-wrap"><table>
          <thead><tr><th>When</th><th>Operator</th><th>Event</th><th>IP address</th></tr></thead>
          <tbody>{s.operatorSignIns.map((e, i) => <tr key={i}>
            <td className="small">{fmt.dateTime(e.occurredAt)}</td><td>{e.actorName}</td>
            <td>{e.action.includes('failed') || e.action.includes('locked') ? <Badge status="Error">{actionLabel(e.action.replace(/^auth\./, ''))}</Badge> : actionLabel(e.action.replace(/^auth\./, ''))}</td>
            <td className="mono small">{e.ipAddress ?? '—'}</td>
          </tr>)}</tbody>
        </table></div>}
      </div>
    </>
  )
}
