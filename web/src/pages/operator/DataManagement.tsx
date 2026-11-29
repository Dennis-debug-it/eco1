import { useState } from 'react'
import { Link } from 'react-router-dom'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { PP, useAuth } from '../../lib/auth'
import { Badge, Empty, ErrorBox, Field, Loading, Modal, PageHead, ReasonDialog } from '../../components/ui'

type Deletion = { id: string; organisationId: string; organisationName: string; organisationSlug: string; reason: string; status: 'Scheduled' | 'Completed' | 'Cancelled'; requestedById?: string; requestedByName?: string
  noticeSentAt?: string; earliestOn: string; approvedByName?: string; completedAt?: string; summary?: string; cancelledByName?: string; createdAt: string }
type Restore = { id: string; organisationId: string; organisationName: string; reason: string; restorePoint?: string; status: string; requestedByName?: string; handledByName?: string; notes?: string; createdAt: string; completedAt?: string }
type DataView = {
  retentionDays: number; noticeDays: number; kept: string[]
  archived: { id: string; name: string; slug: string; archivedAt?: string; leftOn?: string; eligibleOn?: string; eligible: boolean; scheduled: boolean }[]
  deletions: Deletion[]; restores: Restore[]
  backup: { configured: boolean; lastSuccessAt?: string; lastFailureAt?: string; sizeBytes?: number; encrypted?: boolean; overdue?: boolean; error?: string }
}

export default function DataManagementPage() {
  const { can, user } = useAuth()
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['platform-data'], queryFn: () => api.get<DataView>('/api/platform/data') })
  const refresh = () => qc.invalidateQueries({ queryKey: ['platform-data'] })
  const [schedule, setSchedule] = useState<{ id: string; name: string } | null>(null)
  const [restore, setRestore] = useState(false)
  const act = useMutation({ mutationFn: ({ d, action }: { d: Deletion; action: 'approve' | 'cancel' }) => api.post(`/api/platform/data/deletions/${d.id}/${action}`), onSuccess: refresh })
  const status = useMutation({ mutationFn: ({ r, s, notes }: { r: Restore; s: string; notes?: string }) => api.put(`/api/platform/data/restores/${r.id}`, { status: s, notes }), onSuccess: refresh })
  if (!q.data) return <><PageHead title="Backup & data" />{q.error ? <ErrorBox error={q.error} /> : <Loading />}</>
  const v = q.data, b = v.backup, today = new Date().toISOString().slice(0, 10)
  return (
    <>
      <PageHead title="Backup & data" sub={`Records are kept ${v.retentionDays} days after an organisation leaves, then deleted on request with ${v.noticeDays} days' notice. Subscription invoices and payments are always kept for tax records.`} />
      <ErrorBox error={act.error ?? status.error} />
      <div className="card">
        <h3>Backups</h3>
        {!b.configured ? <p className="small muted">The app can't see the backup service's status on this server (Backup:StatusDirectory). Check the backup logs.</p>
          : <p>Last successful backup: <b>{b.lastSuccessAt ? fmt.dateTime(b.lastSuccessAt) : 'none yet'}</b>{b.overdue && <> <Badge status="Error">Overdue</Badge></>}{b.lastFailureAt && <> · last failure {fmt.dateTime(b.lastFailureAt)}</>}{b.encrypted === false && <> · <Badge status="Warning">Not encrypted</Badge></>}</p>}
        <p className="small muted">Restoring one organisation from a whole-database backup is done by hand (docs/operations.md, section 5). Track each request below.</p>
      </div>

      <div className="card">
        <h3>Organisations that have left</h3>
        {!v.archived.length ? <Empty>No archived organisations.</Empty> : <div className="table-wrap"><table>
          <thead><tr><th>Organisation</th><th>Left</th><th>Can be deleted from</th><th /></tr></thead>
          <tbody>{v.archived.map(o => <tr key={o.id}>
            <td><Link to={`/operator/organisations/${o.id}`}>{o.name}</Link><div className="mono small muted">{o.slug}</div></td>
            <td>{o.leftOn ? fmt.date(o.leftOn) : <span className="muted">Subscription not cancelled</span>}</td>
            <td>{o.eligibleOn ? fmt.date(o.eligibleOn) : '—'}</td>
            <td>{o.scheduled ? <Badge status="Warning">Deletion scheduled</Badge> : o.eligible && can(PP.DataManage) && <button className="btn sm danger" onClick={() => setSchedule({ id: o.id, name: o.name })}>Schedule deletion</button>}</td>
          </tr>)}</tbody>
        </table></div>}
      </div>

      <div className="card">
        <h3>Deletions</h3>
        {!v.deletions.length ? <Empty>None yet.</Empty> : <div className="table-wrap"><table>
          <thead><tr><th>Organisation</th><th>Scheduled</th><th>Status</th><th>Outcome</th><th /></tr></thead>
          <tbody>{v.deletions.map(d => {
            const summary = d.summary ? JSON.parse(d.summary) as { deleted: Record<string, number>; kept: { invoices: number; payments: number } } : null
            return <tr key={d.id}>
              <td>{d.organisationName}<div className="mono small muted">{d.organisationSlug}</div></td>
              <td className="small">{d.requestedByName}, {fmt.date(d.createdAt)}<div className="muted">{d.reason}</div></td>
              <td>{d.status === 'Scheduled' ? <><Badge status="Warning">Notice until {fmt.date(d.earliestOn)}</Badge></> : d.status === 'Completed' ? <Badge status="Cancelled">Deleted {fmt.date(d.completedAt)}</Badge> : <Badge status="neutral">Cancelled</Badge>}</td>
              <td className="small">{summary ? <>{Object.values(summary.deleted).reduce((a, n) => a + n, 0).toLocaleString()} records in {Object.keys(summary.deleted).length} tables deleted by {d.approvedByName}; kept {summary.kept.invoices} invoices, {summary.kept.payments} payments</> : d.cancelledByName ? `Cancelled by ${d.cancelledByName}` : '—'}</td>
              <td style={{ whiteSpace: 'nowrap' }}>{d.status === 'Scheduled' && <>
                {can(PP.DataDelete) && d.requestedById !== user?.id && d.earliestOn <= today && <button className="btn sm danger" disabled={act.isPending} onClick={() => { if (confirm(`Permanently delete every record of ${d.organisationName}? This can't be undone.`)) act.mutate({ d, action: 'approve' }) }}>Delete now</button>}{' '}
                {can(PP.DataManage) && <button className="btn sm" disabled={act.isPending} onClick={() => act.mutate({ d, action: 'cancel' })}>Cancel</button>}
              </>}</td>
            </tr>
          })}</tbody>
        </table></div>}
        <p className="small muted">A deletion is carried out by a platform administrator other than the one who scheduled it, after the notice period. It can't be undone.</p>
      </div>

      <div className="card">
        <div className="toolbar"><h3 style={{ margin: 0 }}>Restore requests</h3><span style={{ flex: 1 }} />{can(PP.DataManage) && <button className="btn" onClick={() => setRestore(true)}>Record a request</button>}</div>
        {!v.restores.length ? <Empty>None yet.</Empty> : <div className="table-wrap"><table>
          <thead><tr><th>Organisation</th><th>Restore to</th><th>Reason</th><th>Status</th><th /></tr></thead>
          <tbody>{v.restores.map(r => <tr key={r.id}>
            <td><Link to={`/operator/organisations/${r.organisationId}`}>{r.organisationName}</Link><div className="small muted">{r.requestedByName}, {fmt.date(r.createdAt)}</div></td>
            <td>{r.restorePoint ? fmt.dateTime(r.restorePoint) : '—'}</td>
            <td className="small" style={{ whiteSpace: 'normal', maxWidth: 320 }}>{r.reason}{r.notes && <div className="muted">{r.notes}</div>}</td>
            <td><Badge status={r.status === 'Completed' ? 'Active' : r.status === 'Rejected' ? 'Rejected' : 'Pending'}>{r.status}</Badge>{r.handledByName && <div className="small muted">{r.handledByName}</div>}</td>
            <td>{can(PP.DataManage) && !['Completed', 'Rejected'].includes(r.status) && <select value="" onChange={e => { const s = e.target.value; if (s) status.mutate({ r, s, notes: prompt('Note (optional)') ?? undefined }) }} aria-label="Update">
              <option value="">Update…</option><option value="InProgress">In progress</option><option value="Completed">Completed</option><option value="Rejected">Rejected</option></select>}</td>
          </tr>)}</tbody>
        </table></div>}
      </div>

      {schedule && <ReasonDialog title={`Schedule deletion of ${schedule.name}`} label="Reason (kept with the deletion record)" required danger confirmLabel="Schedule and notify" onClose={() => setSchedule(null)}
        onConfirm={async reason => { await api.post('/api/platform/data/deletions', { tenantId: schedule.id, reason }); refresh() }}>
        <p className="small">The organisation's administrators are emailed now and can ask for an export. After {v.noticeDays} days a different platform administrator can delete everything except {v.kept.join(', ')}.</p>
      </ReasonDialog>}
      {restore && <RestoreDialog onClose={() => { setRestore(false); refresh() }} />}
    </>
  )
}

function RestoreDialog({ onClose }: { onClose: () => void }) {
  const tenants = useQuery({ queryKey: ['platform-tenants', '', ''], queryFn: () => api.get<{ id: string; name: string }[]>('/api/platform/tenants?status=&q=') })
  const [f, setF] = useState({ tenantId: '', reason: '', restorePoint: '' })
  const save = useMutation({ mutationFn: () => api.post('/api/platform/data/restores', { ...f, restorePoint: f.restorePoint ? new Date(f.restorePoint).toISOString() : null }), onSuccess: onClose })
  return (
    <Modal title="Record a restore request" onClose={onClose}>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        <Field label="Organisation"><select value={f.tenantId} onChange={e => setF({ ...f, tenantId: e.target.value })} required><option value="">Choose…</option>{tenants.data?.map(t => <option key={t.id} value={t.id}>{t.name}</option>)}</select></Field>
        <Field label="Restore to (date and time)"><input type="datetime-local" value={f.restorePoint} onChange={e => setF({ ...f, restorePoint: e.target.value })} /></Field>
        <Field label="What needs restoring, and who asked"><input value={f.reason} onChange={e => setF({ ...f, reason: e.target.value })} required /></Field>
        <button className="btn primary" disabled={save.isPending}>Record</button>
      </form>
    </Modal>
  )
}
