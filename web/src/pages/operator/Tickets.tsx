import { useState } from 'react'
import { Link, useParams } from 'react-router-dom'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { Badge, Empty, ErrorBox, Loading, PageHead } from '../../components/ui'
import { categoryLabel, ticketStatus } from '../HelpSupport'

type Ticket = { id: string; tenantId: string; number: string; subject: string; category: string; priority: string; status: string; raisedByName: string; raisedByEmail?: string
  assignedToId?: string; assignedToName?: string; createdAt: string; firstResponseAt?: string; resolvedAt?: string; lastActivityAt: string; escalated: boolean }
const age = (iso: string) => { const h = Math.round((Date.now() - new Date(iso).getTime()) / 3_600_000); return h < 1 ? 'under an hour' : h < 48 ? `${h} h` : `${Math.round(h / 24)} days` }
const priorityTone: Record<string, string> = { Urgent: 'Error', High: 'Warning', Normal: 'neutral', Low: 'neutral' }

export default function TicketsPage() {
  const [filter, setFilter] = useState('active')
  const q = useQuery({ queryKey: ['platform-tickets', filter], queryFn: () => api.get<{ ticket: Ticket; organisation?: string }[]>(`/api/platform/tickets?${filter === 'mine' ? 'status=active&mine=true' : `status=${filter}`}`), refetchInterval: 60_000 })
  return (
    <>
      <PageHead title="Support tickets" sub="Customers' requests for help, most urgent first.">
        <select value={filter} onChange={e => setFilter(e.target.value)} aria-label="Show"><option value="active">Open and in progress</option><option value="mine">Assigned to me</option><option value="WaitingOnCustomer">Waiting on the customer</option><option value="Resolved">Resolved</option><option value="">All</option></select>
      </PageHead>
      <div className="card">
        <ErrorBox error={q.error} />
        {q.isLoading ? <Loading /> : !q.data?.length ? <Empty>No tickets here.</Empty> : <div className="table-wrap"><table>
          <thead><tr><th>Ticket</th><th>Organisation</th><th>Subject</th><th>Priority</th><th>Status</th><th>Assigned</th><th>Waiting</th></tr></thead>
          <tbody>{q.data.map(({ ticket: t, organisation }) => <tr key={t.id}>
            <td className="mono"><Link to={`/operator/tickets/${t.id}`}>{t.number}</Link></td>
            <td><Link to={`/operator/organisations/${t.tenantId}`}>{organisation}</Link></td>
            <td>{t.subject}<div className="small muted">{categoryLabel[t.category] ?? t.category} · {t.raisedByName}</div></td>
            <td><Badge status={priorityTone[t.priority]}>{t.priority}</Badge>{t.escalated && <div className="small muted">escalated</div>}</td>
            <td>{ticketStatus[t.status]}{!t.firstResponseAt && <div className="small muted">no reply yet</div>}</td>
            <td>{t.assignedToName ?? <span className="muted">nobody</span>}</td>
            <td className="small">{age(t.lastActivityAt)}</td>
          </tr>)}</tbody>
        </table></div>}
      </div>
    </>
  )
}

type Detail = { ticket: Ticket; organisation: { id: string; name: string; slug: string }; messages: { id: string; authorName: string; fromEcosys: boolean; internal: boolean; body: string; createdAt: string }[]; operators: { id: string; displayName: string }[] }

export function TicketPage() {
  const { id = '' } = useParams()
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['platform-ticket', id], queryFn: () => api.get<Detail>(`/api/platform/tickets/${id}`) })
  const refresh = () => { qc.invalidateQueries({ queryKey: ['platform-ticket', id] }); qc.invalidateQueries({ queryKey: ['platform-tickets'] }) }
  const [body, setBody] = useState('')
  const [internal, setInternal] = useState(false)
  const reply = useMutation({ mutationFn: () => api.post(`/api/platform/tickets/${id}/messages`, { body, internal }), onSuccess: () => { setBody(''); refresh() } })
  const update = useMutation({ mutationFn: (b: object) => api.put(`/api/platform/tickets/${id}`, b), onSuccess: refresh })
  if (!q.data) return <><PageHead title="Ticket" sub={<Link to="/operator/tickets">← All tickets</Link>} />{q.error ? <ErrorBox error={q.error} /> : <Loading />}</>
  const { ticket: t, organisation: o } = q.data
  return (
    <>
      <PageHead title={`${t.number}: ${t.subject}`} sub={<><Link to="/operator/tickets">← All tickets</Link> · <Link to={`/operator/organisations/${o.id}`}>{o.name}</Link> · raised by {t.raisedByName} {fmt.dateTime(t.createdAt)}</>} />
      <ErrorBox error={reply.error ?? update.error} />
      <div className="card">
        <div className="toolbar" style={{ flexWrap: 'wrap' }}>
          <select value={t.status} onChange={e => update.mutate({ status: e.target.value })} aria-label="Status">{Object.entries(ticketStatus).map(([v, l]) => <option key={v} value={v}>{l}</option>)}</select>
          <select value={t.priority} onChange={e => update.mutate({ priority: e.target.value })} aria-label="Priority">{['Low', 'Normal', 'High', 'Urgent'].map(p => <option key={p}>{p}</option>)}</select>
          <select value={t.category} onChange={e => update.mutate({ category: e.target.value })} aria-label="Category">{Object.entries(categoryLabel).map(([v, l]) => <option key={v} value={v}>{l}</option>)}</select>
          <select value={t.assignedToId ?? ''} onChange={e => update.mutate(e.target.value ? { assignedToId: e.target.value } : { unassign: true })} aria-label="Assigned to"><option value="">Unassigned</option>{q.data.operators.map(op => <option key={op.id} value={op.id}>{op.displayName}</option>)}</select>
          <label className="small"><input type="checkbox" checked={t.escalated} onChange={e => update.mutate({ escalated: e.target.checked })} /> Escalated</label>
        </div>
        <p className="small muted">First reply {t.firstResponseAt ? `after ${Math.round((new Date(t.firstResponseAt).getTime() - new Date(t.createdAt).getTime()) / 60000)} min` : 'not sent yet'}{t.resolvedAt && ` · resolved ${fmt.dateTime(t.resolvedAt)}`}. Need to look inside the account? Request support access from the <Link to={`/operator/organisations/${o.id}`}>organisation's page</Link>.</p>
      </div>
      {q.data.messages.map(m => <div key={m.id} className="card" style={{ marginBottom: 8, borderColor: m.internal ? 'var(--warn)' : undefined, background: m.internal ? 'var(--warn-soft)' : m.fromEcosys ? 'var(--surface-2)' : undefined }}>
        <div className="small muted">{m.authorName} · {fmt.dateTime(m.createdAt)}{m.internal && ' · internal note (the customer can’t see this)'}</div>
        <div style={{ whiteSpace: 'pre-wrap' }}>{m.body}</div>
      </div>)}
      <div className="card">
        <form onSubmit={e => { e.preventDefault(); reply.mutate() }}>
          <textarea value={body} onChange={e => setBody(e.target.value)} rows={4} style={{ width: '100%' }} placeholder={internal ? 'Internal note for other operators' : `Reply to ${t.raisedByName}`} required />
          <div className="toolbar">
            <label className="small"><input type="checkbox" checked={internal} onChange={e => setInternal(e.target.checked)} /> Internal note</label>
            <span style={{ flex: 1 }} />
            <button className={`btn ${internal ? '' : 'primary'}`} disabled={reply.isPending}>{internal ? 'Add note' : 'Send reply'}</button>
          </div>
        </form>
      </div>
    </>
  )
}
