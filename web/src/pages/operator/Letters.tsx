import { useState } from 'react'
import { Link } from 'react-router-dom'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { Badge, Empty, ErrorBox, Field, Loading, Modal, PageHead } from '../../components/ui'
import type { TenantRow } from './shared'
import type { Lead } from './crm'

export type Letter = {
  id: string; number: string; templateKey: string; leadId?: string; organisationId?: string; recipientCompany: string; recipientName?: string; recipientEmail?: string
  title: string; body: string; closing?: string; signatoryName?: string; signatoryTitle?: string; emailSubject?: string; emailBody?: string
  status: 'Draft' | 'Sent'; letterDate: string; sentAt?: string; sentBy?: string; createdAt: string
}

export default function LettersPage() {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['letters'], queryFn: () => api.get<Letter[]>('/api/platform/documents/letters') })
  const [writing, setWriting] = useState(false)
  const [open, setOpen] = useState<string | null>(null)
  return (
    <>
      <PageHead title="Letters" sub={<>Letters to leads and customers on Ecosys letterhead, from the templates in the <Link to="/operator/documents">document designer</Link>, sent by email as PDFs.</>}>
        <button className="btn primary" onClick={() => setWriting(true)}>Write a letter</button>
      </PageHead>
      <div className="card">
        <ErrorBox error={q.error} />
        {q.isLoading ? <Loading /> : !q.data?.length ? <Empty>No letters yet.</Empty> : <div className="table-wrap"><table>
          <thead><tr><th>Letter</th><th>To</th><th>Date</th><th>Status</th></tr></thead>
          <tbody>{q.data.map(l => <tr key={l.id} className="clickable" onClick={() => setOpen(l.id)}>
            <td><b>{l.title}</b><div className="small muted mono">{l.number}</div></td>
            <td>{l.leadId ? <Link to={`/operator/crm/leads/${l.leadId}`} onClick={e => e.stopPropagation()}>{l.recipientCompany}</Link> : l.recipientCompany}<div className="small muted">{l.recipientName}</div></td>
            <td>{fmt.date(l.letterDate)}</td>
            <td><Badge status={l.status} />{l.sentAt && <div className="small muted">{fmt.dateTime(l.sentAt)} by {l.sentBy}</div>}</td>
          </tr>)}</tbody>
        </table></div>}
      </div>
      {writing && <NewLetter onClose={() => setWriting(false)} onCreated={id => { setWriting(false); qc.invalidateQueries({ queryKey: ['letters'] }); setOpen(id) }} />}
      {open && <LetterEditor id={open} onClose={() => setOpen(null)} onChanged={() => qc.invalidateQueries({ queryKey: ['letters'] })} />}
    </>
  )
}

/** Starts a letter from a template, to a lead, a customer organisation or anyone. */
export function NewLetter({ leadId, onClose, onCreated }: { leadId?: string; onClose: () => void; onCreated: (id: string) => void }) {
  const templates = useQuery({ queryKey: ['letter-templates'], queryFn: () => api.get<{ key: string; name: string }[]>('/api/platform/documents/letter-templates') })
  const [to, setTo] = useState<'lead' | 'organisation' | 'other'>(leadId ? 'lead' : 'lead')
  const [f, setF] = useState({ templateKey: '', leadId: leadId ?? '', organisationId: '', recipientCompany: '', recipientName: '', recipientEmail: '' })
  const leads = useQuery({ queryKey: ['crm-leads', 'all-for-letters'], queryFn: () => api.get<Lead[]>('/api/platform/crm/leads'), enabled: !leadId && to === 'lead' })
  const orgs = useQuery({ queryKey: ['platform-tenants', '', ''], queryFn: () => api.get<TenantRow[]>('/api/platform/tenants?status=&q='), enabled: to === 'organisation', retry: false })
  const save = useMutation({
    mutationFn: () => api.post<Letter>('/api/platform/documents/letters', {
      templateKey: f.templateKey, leadId: to === 'lead' ? f.leadId || null : null, organisationId: to === 'organisation' ? f.organisationId || null : null,
      recipientCompany: to === 'other' ? f.recipientCompany : null, recipientName: to === 'other' ? f.recipientName || null : null, recipientEmail: to === 'other' ? f.recipientEmail || null : null,
    }),
    onSuccess: l => onCreated(l.id),
  })
  const set = (k: keyof typeof f) => ({ value: f[k], onChange: (e: { target: { value: string } }) => setF({ ...f, [k]: e.target.value }) })
  return (
    <Modal title="Write a letter" onClose={onClose}>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        <Field label="Template"><select required {...set('templateKey')}><option value="">Choose…</option>{templates.data?.map(t => <option key={t.key} value={t.key}>{t.name}</option>)}</select></Field>
        {!leadId && <div className="seg" role="radiogroup" aria-label="To" style={{ marginBottom: 10 }}>
          {([['lead', 'A lead'], ['organisation', 'A customer'], ['other', 'Someone else']] as const).map(([v, l]) =>
            <button key={v} type="button" role="radio" aria-checked={to === v} className={`btn sm${to === v ? ' primary' : ''}`} onClick={() => setTo(v)}>{l}</button>)}
        </div>}
        {to === 'lead' && !leadId && <Field label="Lead"><select required {...set('leadId')}><option value="">Choose…</option>{leads.data?.map(l => <option key={l.id} value={l.id}>{l.company}</option>)}</select></Field>}
        {to === 'organisation' && <Field label="Customer organisation">
          <select required {...set('organisationId')}><option value="">Choose…</option>{orgs.data?.map(o => <option key={o.id} value={o.id}>{o.name}</option>)}</select>
          {orgs.isError && <span className="small muted">You can't list organisations; write to someone else instead.</span>}
        </Field>}
        {to === 'other' && <div className="form-grid">
          <Field label="Company"><input required {...set('recipientCompany')} /></Field>
          <Field label="Person"><input {...set('recipientName')} /></Field>
          <Field label="Email"><input type="email" {...set('recipientEmail')} /></Field>
        </div>}
        <p className="small muted">The template's text is filled in with their details. You can edit everything before sending.</p>
        <div className="actions"><button className="btn primary" disabled={save.isPending}>Start letter</button><button type="button" className="btn" onClick={onClose}>Cancel</button></div>
      </form>
    </Modal>
  )
}

/** Edits a draft letter; a sent letter is shown as sent. */
export function LetterEditor({ id, onClose, onChanged }: { id: string; onClose: () => void; onChanged: () => void }) {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['letter', id], queryFn: () => api.get<Letter>(`/api/platform/documents/letters/${id}`) })
  const l = q.data
  const [f, setF] = useState<Letter | null>(null)
  if (l && (!f || f.id !== l.id || f.status !== l.status)) setF(l)
  const done = () => { qc.invalidateQueries({ queryKey: ['letter', id] }); onChanged() }
  const save = useMutation({ mutationFn: () => api.put<Letter>(`/api/platform/documents/letters/${id}`, f), onSuccess: done })
  const send = useMutation({ mutationFn: async () => { await api.put(`/api/platform/documents/letters/${id}`, f); return api.post(`/api/platform/documents/letters/${id}/send`) }, onSuccess: done })
  const remove = useMutation({ mutationFn: () => api.del(`/api/platform/documents/letters/${id}`), onSuccess: () => { onChanged(); onClose() } })
  if (!l || !f) return <Modal title="Letter" onClose={onClose}><ErrorBox error={q.error} /><Loading /></Modal>
  const draft = l.status === 'Draft'
  const t = (k: 'recipientCompany' | 'recipientName' | 'recipientEmail' | 'title' | 'body' | 'closing' | 'signatoryName' | 'signatoryTitle' | 'emailSubject' | 'emailBody' | 'letterDate') =>
    ({ value: (f[k] as string | undefined) ?? '', disabled: !draft, onChange: (e: { target: { value: string } }) => setF({ ...f, [k]: e.target.value }) })
  return (
    <Modal title={`Letter ${l.number}`} onClose={onClose} width={760}>
      <ErrorBox error={save.error ?? send.error ?? remove.error} />
      {!draft && <div className="alert ok">Sent {fmt.dateTime(l.sentAt)} by {l.sentBy} to {l.recipientEmail}. A sent letter can't change.</div>}
      <div className="form-grid">
        <Field label="Company"><input {...t('recipientCompany')} /></Field>
        <Field label="Person"><input {...t('recipientName')} /></Field>
        <Field label="Email"><input type="email" {...t('recipientEmail')} /></Field>
        <Field label="Date"><input type="date" {...t('letterDate')} /></Field>
      </div>
      <Field label="Title"><input {...t('title')} /></Field>
      <Field label="Letter"><textarea rows={10} {...t('body')} /></Field>
      <div className="form-grid">
        <Field label="Sign-off"><input {...t('closing')} /></Field>
        <Field label="Signed by"><input {...t('signatoryName')} /></Field>
        <Field label="Their title"><input {...t('signatoryTitle')} /></Field>
      </div>
      <Field label="Email subject"><input {...t('emailSubject')} /></Field>
      <Field label="Email message (the letter is attached as a PDF)"><textarea rows={3} {...t('emailBody')} /></Field>
      <div className="actions" style={{ marginTop: 12 }}>
        {draft && <button className="btn" disabled={save.isPending} onClick={() => save.mutate()}>Save draft</button>}
        <button className="btn" onClick={async () => { if (draft) await save.mutateAsync(); api.preview(`/api/platform/documents/letters/${id}/pdf`) }}>View PDF</button>
        {draft && <button className="btn primary" disabled={send.isPending || !f.recipientEmail} title={f.recipientEmail ? undefined : 'Add an email address'} onClick={() => { if (confirm(`Send this letter to ${f.recipientEmail}?`)) send.mutate() }}>Send by email</button>}
        {draft && <button className="btn danger" disabled={remove.isPending} onClick={() => { if (confirm('Delete this draft?')) remove.mutate() }}>Delete draft</button>}
      </div>
    </Modal>
  )
}
