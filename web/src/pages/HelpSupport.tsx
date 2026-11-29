import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../lib/api'
import { Badge, Empty, ErrorBox, Field, Loading, Modal, PageHead } from '../components/ui'

type Row = { id: string; number: string; subject: string; category: string; priority: string; status: string; raisedByName: string; createdAt: string; lastActivityAt: string; assignedToName?: string }
type Message = { id: string; authorName: string; fromEcosys: boolean; body: string; createdAt: string }
export const ticketStatus: Record<string, string> = { Open: 'Open', InProgress: 'In progress', WaitingOnCustomer: 'Waiting for you', Resolved: 'Resolved', Closed: 'Closed' }
export const categoryLabel: Record<string, string> = { Payroll: 'Payroll', Statutory: 'Statutory returns', Billing: 'Billing', Access: 'Sign-in & access', Bug: 'Something is broken', FeatureRequest: 'Feature request', Other: 'Other' }

/** Help & support: the organisation's tickets with Ecosys. */
export default function HelpSupportPage() {
  const q = useQuery({ queryKey: ['tickets'], queryFn: () => api.get<Row[]>('/api/payroll/support/tickets') })
  const [open, setOpen] = useState<string | null>(null)
  const [raise, setRaise] = useState(false)
  return (
    <>
      <PageHead title="Help & support" sub="Ask Ecosys for help. Replies arrive here and by email.">
        <button className="btn primary" onClick={() => setRaise(true)}>New ticket</button>
      </PageHead>
      <div className="card">
        <ErrorBox error={q.error} />
        {q.isLoading ? <Loading /> : !q.data?.length ? <Empty>No tickets yet.</Empty> : <div className="table-wrap"><table>
          <thead><tr><th>Ticket</th><th>Subject</th><th>Raised by</th><th>Status</th><th>Last activity</th></tr></thead>
          <tbody>{q.data.map(t => <tr key={t.id}>
            <td className="mono"><button className="btn sm" onClick={() => setOpen(t.id)}>{t.number}</button></td>
            <td>{t.subject}<div className="small muted">{categoryLabel[t.category] ?? t.category} · {t.priority}</div></td>
            <td>{t.raisedByName}</td>
            <td><Badge status={t.status === 'WaitingOnCustomer' ? 'Warning' : t.status === 'Resolved' || t.status === 'Closed' ? 'Active' : 'Pending'}>{ticketStatus[t.status]}</Badge></td>
            <td className="small">{fmt.dateTime(t.lastActivityAt)}</td>
          </tr>)}</tbody>
        </table></div>}
      </div>
      {raise && <NewTicket onClose={id => { setRaise(false); if (id) setOpen(id) }} />}
      {open && <Ticket id={open} onClose={() => setOpen(null)} />}
    </>
  )
}

function NewTicket({ onClose }: { onClose: (id?: string) => void }) {
  const qc = useQueryClient()
  const [f, setF] = useState({ subject: '', category: 'Payroll', priority: 'Normal', body: '' })
  const save = useMutation({ mutationFn: () => api.post<{ id: string }>('/api/payroll/support/tickets', f), onSuccess: r => { qc.invalidateQueries({ queryKey: ['tickets'] }); onClose(r.id) } })
  return (
    <Modal title="New support ticket" onClose={() => onClose()}>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        <Field label="Subject"><input value={f.subject} onChange={e => setF({ ...f, subject: e.target.value })} maxLength={150} required /></Field>
        <div className="form-grid">
          <Field label="About"><select value={f.category} onChange={e => setF({ ...f, category: e.target.value })}>{Object.entries(categoryLabel).map(([v, l]) => <option key={v} value={v}>{l}</option>)}</select></Field>
          <Field label="How urgent"><select value={f.priority} onChange={e => setF({ ...f, priority: e.target.value })}><option value="Low">Low: when you can</option><option value="Normal">Normal</option><option value="High">High: affects this payroll</option><option value="Urgent">Urgent: we can't pay staff</option></select></Field>
        </div>
        <Field label="What happened, and what you expected"><textarea value={f.body} onChange={e => setF({ ...f, body: e.target.value })} rows={6} style={{ width: '100%' }} required /></Field>
        <p className="small muted">Mention employee numbers rather than names or pay where you can. Ecosys may ask for time-limited access to look; you approve that separately.</p>
        <button className="btn primary" disabled={save.isPending}>Send</button>
      </form>
    </Modal>
  )
}

function Ticket({ id, onClose }: { id: string; onClose: () => void }) {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['ticket', id], queryFn: () => api.get<{ ticket: Row; messages: Message[] }>(`/api/payroll/support/tickets/${id}`) })
  const [body, setBody] = useState('')
  const refresh = () => { qc.invalidateQueries({ queryKey: ['ticket', id] }); qc.invalidateQueries({ queryKey: ['tickets'] }) }
  const reply = useMutation({ mutationFn: () => api.post(`/api/payroll/support/tickets/${id}/messages`, { body }), onSuccess: () => { setBody(''); refresh() } })
  const close = useMutation({ mutationFn: () => api.post(`/api/payroll/support/tickets/${id}/close`), onSuccess: refresh })
  if (!q.data) return <Modal title="Ticket" onClose={onClose}>{q.error ? <ErrorBox error={q.error} /> : <Loading />}</Modal>
  const t = q.data.ticket
  return (
    <Modal title={`${t.number}: ${t.subject}`} onClose={onClose} width={760}>
      <p className="small muted">{ticketStatus[t.status]}{t.assignedToName && ` · handled by ${t.assignedToName}`}</p>
      <ErrorBox error={reply.error ?? close.error} />
      {q.data.messages.map(m => <div key={m.id} className="card" style={{ margin: '0 0 8px', background: m.fromEcosys ? 'var(--surface-2)' : undefined }}>
        <div className="small muted">{m.authorName} · {fmt.dateTime(m.createdAt)}</div><div style={{ whiteSpace: 'pre-wrap' }}>{m.body}</div>
      </div>)}
      {t.status !== 'Closed' && <form onSubmit={e => { e.preventDefault(); reply.mutate() }}>
        <textarea value={body} onChange={e => setBody(e.target.value)} rows={3} style={{ width: '100%' }} placeholder="Reply" required />
        <div className="toolbar"><button className="btn primary" disabled={reply.isPending}>Send reply</button><span style={{ flex: 1 }} /><button type="button" className="btn" disabled={close.isPending} onClick={() => close.mutate()}>Close ticket</button></div>
      </form>}
    </Modal>
  )
}
