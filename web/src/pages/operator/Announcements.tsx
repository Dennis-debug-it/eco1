import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { Badge, Empty, ErrorBox, Field, Loading, Modal, PageHead } from '../../components/ui'
import { usePlans, type TenantRow } from './shared'

type Announcement = {
  id: string; title: string; body: string; kind: string; audience: 'Everyone' | 'Plans' | 'Organisations'; planCodes: string[]; tenantIds: string[]; administratorsOnly: boolean
  startsAt: string; endsAt?: string; emailAdministrators: boolean; status: 'Draft' | 'Published' | 'Withdrawn'; publishedAt?: string; publishedBy?: string; emailsQueued: number
}
const blank = { title: '', body: '', kind: 'Info', audience: 'Everyone' as Announcement['audience'], planCodes: [] as string[], tenantIds: [] as string[], administratorsOnly: false, startsAt: '', endsAt: '', emailAdministrators: false }
const local = (iso?: string) => iso ? new Date(iso).toISOString().slice(0, 16) : ''

export default function AnnouncementsPage() {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['platform-announcements'], queryFn: () => api.get<Announcement[]>('/api/platform/announcements') })
  const refresh = () => qc.invalidateQueries({ queryKey: ['platform-announcements'] })
  const [edit, setEdit] = useState<Announcement | 'new' | null>(null)
  const act = useMutation({ mutationFn: ({ a, action }: { a: Announcement; action: 'publish' | 'withdraw' }) => api.post(`/api/platform/announcements/${a.id}/${action}`), onSuccess: refresh })
  const now = Date.now()
  const live = (a: Announcement) => a.status === 'Published' && new Date(a.startsAt).getTime() <= now && (!a.endsAt || new Date(a.endsAt).getTime() > now)
  return (
    <>
      <PageHead title="Announcements" sub="Messages to customers: maintenance notices, release notes and news. Shown as a banner in the app while they run.">
        <button className="btn primary" onClick={() => setEdit('new')}>New announcement</button>
      </PageHead>
      <div className="card">
        <ErrorBox error={q.error ?? act.error} />
        {q.isLoading ? <Loading /> : !q.data?.length ? <Empty>No announcements yet.</Empty> : <div className="table-wrap"><table>
          <thead><tr><th>Announcement</th><th>Kind</th><th>Audience</th><th>Runs</th><th>Status</th><th /></tr></thead>
          <tbody>{q.data.map(a => <tr key={a.id}>
            <td><b>{a.title}</b><div className="small muted" style={{ whiteSpace: 'normal', maxWidth: 420 }}>{a.body}</div></td>
            <td>{a.kind === 'Release' ? 'Release note' : a.kind}</td>
            <td className="small">{a.audience === 'Everyone' ? 'Every organisation' : a.audience === 'Plans' ? `Plans: ${a.planCodes.join(', ')}` : `${a.tenantIds.length} organisation(s)`}{a.administratorsOnly && <div className="muted">administrators only</div>}</td>
            <td className="small">{fmt.dateTime(a.startsAt)} – {a.endsAt ? fmt.dateTime(a.endsAt) : 'until withdrawn'}</td>
            <td>{a.status === 'Draft' ? <Badge status="Draft" /> : a.status === 'Withdrawn' ? <Badge status="Cancelled">Withdrawn</Badge> : live(a) ? <Badge status="Active">Showing</Badge> : <Badge status="neutral">Published</Badge>}
              {a.emailsQueued > 0 && <div className="small muted">{a.emailsQueued} emails</div>}</td>
            <td style={{ whiteSpace: 'nowrap' }}>
              {a.status === 'Draft' && <><button className="btn sm" onClick={() => setEdit(a)}>Edit</button> <button className="btn sm primary" disabled={act.isPending} onClick={() => { if (confirm(a.emailAdministrators ? 'Publish and email the administrators now?' : 'Publish now?')) act.mutate({ a, action: 'publish' }) }}>Publish</button> </>}
              {a.status !== 'Withdrawn' && <button className="btn sm" disabled={act.isPending} onClick={() => act.mutate({ a, action: 'withdraw' })}>{a.status === 'Draft' ? 'Delete' : 'Withdraw'}</button>}
            </td>
          </tr>)}</tbody>
        </table></div>}
      </div>
      {edit && <Editor a={edit === 'new' ? null : edit} onClose={() => { setEdit(null); refresh() }} />}
    </>
  )
}

function Editor({ a, onClose }: { a: Announcement | null; onClose: () => void }) {
  const [f, setF] = useState(a ? { ...blank, ...a, startsAt: local(a.startsAt), endsAt: local(a.endsAt) } : blank)
  const plans = usePlans()
  const tenants = useQuery({ queryKey: ['platform-tenants', '', ''], queryFn: () => api.get<TenantRow[]>('/api/platform/tenants?status=&q=') })
  const save = useMutation({
    mutationFn: () => {
      const body = { ...f, startsAt: f.startsAt ? new Date(f.startsAt).toISOString() : null, endsAt: f.endsAt ? new Date(f.endsAt).toISOString() : null }
      return a ? api.put(`/api/platform/announcements/${a.id}`, body) : api.post('/api/platform/announcements', body)
    }, onSuccess: onClose,
  })
  const toggle = (k: 'planCodes' | 'tenantIds', v: string) => setF({ ...f, [k]: f[k].includes(v) ? f[k].filter(x => x !== v) : [...f[k], v] })
  return (
    <Modal title={a ? 'Edit announcement' : 'New announcement'} onClose={onClose} width={720}>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        <Field label="Title"><input value={f.title} onChange={e => setF({ ...f, title: e.target.value })} maxLength={120} required /></Field>
        <Field label="Message"><textarea value={f.body} onChange={e => setF({ ...f, body: e.target.value })} rows={4} style={{ width: '100%' }} required /></Field>
        <div className="form-grid">
          <Field label="Kind"><select value={f.kind} onChange={e => setF({ ...f, kind: e.target.value })}><option value="Info">News</option><option value="Release">Release note (also on "What's new")</option><option value="Maintenance">Planned maintenance</option><option value="Warning">Warning</option></select></Field>
          <Field label="Audience"><select value={f.audience} onChange={e => setF({ ...f, audience: e.target.value as Announcement['audience'] })}><option value="Everyone">Every organisation</option><option value="Plans">Organisations on chosen plans</option><option value="Organisations">Chosen organisations</option></select></Field>
          <Field label="Show from (empty = when published)"><input type="datetime-local" value={f.startsAt} onChange={e => setF({ ...f, startsAt: e.target.value })} /></Field>
          <Field label="Until (empty = until withdrawn)"><input type="datetime-local" value={f.endsAt} onChange={e => setF({ ...f, endsAt: e.target.value })} /></Field>
        </div>
        {f.audience === 'Plans' && <div className="toolbar" style={{ flexWrap: 'wrap' }}>{plans.data?.map(p => <label key={p.plan.code} className="small" style={{ marginRight: 12 }}><input type="checkbox" checked={f.planCodes.includes(p.plan.code)} onChange={() => toggle('planCodes', p.plan.code)} /> {p.plan.name}</label>)}</div>}
        {f.audience === 'Organisations' && <div style={{ maxHeight: 180, overflow: 'auto', border: '1px solid var(--border)', borderRadius: 6, padding: 8, marginBottom: 8 }}>{tenants.data?.map(t => <label key={t.id} className="small" style={{ display: 'block' }}><input type="checkbox" checked={f.tenantIds.includes(t.id)} onChange={() => toggle('tenantIds', t.id)} /> {t.name} <span className="mono muted">{t.slug}</span></label>)}</div>}
        <label className="field inline" style={{ display: 'block', margin: '6px 0' }}><input type="checkbox" checked={f.administratorsOnly} onChange={e => setF({ ...f, administratorsOnly: e.target.checked })} /> Show only to each organisation's administrators</label>
        <label className="field inline" style={{ display: 'block', margin: '6px 0' }}><input type="checkbox" checked={f.emailAdministrators} onChange={e => setF({ ...f, emailAdministrators: e.target.checked })} /> Also email the administrators when published</label>
        <p className="small muted">Saved as a draft. Nothing is shown or sent until you publish it, and a published announcement can't be edited (withdraw it and publish a corrected one).</p>
        <button className="btn primary" disabled={save.isPending}>Save draft</button>
      </form>
    </Modal>
  )
}
