import { useEffect, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../lib/api'
import { useLegalEntities } from '../lib/lookups'
import { Badge, ErrorBox, Field, Loading, Modal } from './ui'

export type Interview = { id: string; scheduledAt: string; durationMinutes: number; location?: string; meetingLink?: string; panel: string[]; panelEmployeeIds: string[]; invitedAt?: string; score?: number; recommendation?: string; notes?: string; feedbackBy?: string }
export type EmailKind = 'InterviewInvitation' | 'Progression' | 'Rejection'
type Draft = { to: string; subject: string; body: string }
type Template = { kind: EmailKind; subject: string; body: string }
export type PanelOption = { id: string; employeeNumber: string; fullName: string; jobTitle?: string }

const kindLabel: Record<EmailKind, string> = { InterviewInvitation: 'Interview invitation', Progression: 'Next step', Rejection: 'Rejection' }

export const usePanelOptions = () => useQuery({ queryKey: ['panel-options'], queryFn: () => api.get<PanelOption[]>('/api/payroll/recruitment/panel-options'), staleTime: 60_000 })

/**
 * The candidate email as the company's template words it, ready to edit. Nothing is sent until "Send"; closing skips it.
 */
export function CandidateEmailDialog({ applicationId, kind, interviewId, onClose }: { applicationId: string; kind: EmailKind; interviewId?: string; onClose: () => void }) {
  const draft = useQuery({ queryKey: ['candidate-email', applicationId, kind, interviewId], queryFn: () => api.post<Draft>(`/api/payroll/recruitment/applications/${applicationId}/email/draft`, { kind, interviewId }), gcTime: 0 })
  const [f, setF] = useState<{ subject: string; body: string } | null>(null)
  useEffect(() => { if (draft.data && !f) setF({ subject: draft.data.subject, body: draft.data.body }) }, [draft.data, f])
  const send = useMutation({ mutationFn: () => api.post(`/api/payroll/recruitment/applications/${applicationId}/email`, { kind, interviewId, ...f }), onSuccess: onClose })
  return (
    <Modal title={`Email the candidate: ${kindLabel[kind].toLowerCase()}`} onClose={onClose} width={720}>
      <ErrorBox error={draft.error ?? send.error} />
      {!f ? <Loading /> : <>
        <p className="small muted">To {draft.data?.to}. Edit anything before sending.{kind === 'InterviewInvitation' && ' A calendar invitation (.ics) is attached for Outlook and Google Calendar, and panel members on the employee list get it too.'}</p>
        <Field label="Subject"><input value={f.subject} onChange={e => setF({ ...f, subject: e.target.value })} /></Field>
        <Field label="Message"><textarea rows={14} value={f.body} onChange={e => setF({ ...f, body: e.target.value })} /></Field>
      </>}
      <div className="actions" style={{ justifyContent: 'flex-end' }}>
        <button className="btn" onClick={onClose}>Don't send</button>
        <button className="btn primary" disabled={!f?.subject.trim() || !f?.body.trim() || send.isPending} onClick={() => send.mutate()}>Send</button>
      </div>
    </Modal>
  )
}

/** Company wording for candidate emails, per legal entity. */
export function CandidateEmailTemplates() {
  const les = useLegalEntities()
  const [le, setLe] = useState('')
  const entity = le || les.data?.[0]?.id || ''
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['candidate-email-templates', entity], enabled: !!entity, queryFn: () => api.get<{ templates: Template[]; placeholders: string[] }>(`/api/payroll/recruitment/email-templates?legalEntityId=${entity}`) })
  const [kind, setKind] = useState<EmailKind>('InterviewInvitation')
  const current = q.data?.templates.find(t => t.kind === kind)
  const [edit, setEdit] = useState<Template | null>(null)
  useEffect(() => { setEdit(current ?? null) }, [current])
  const save = useMutation({ mutationFn: () => api.put(`/api/payroll/recruitment/email-templates/${kind}?legalEntityId=${entity}`, { subject: edit!.subject, body: edit!.body }), onSuccess: () => qc.invalidateQueries({ queryKey: ['candidate-email-templates'] }) })
  return (
    <div className="card">
      <div className="toolbar">
        {les.data && les.data.length > 1 && <select value={entity} onChange={e => setLe(e.target.value)} aria-label="Legal entity">{les.data.map(l => <option key={l.id} value={l.id}>{l.name}</option>)}</select>}
        {(Object.keys(kindLabel) as EmailKind[]).map(k => <button key={k} className={`btn sm${k === kind ? ' primary' : ''}`} onClick={() => setKind(k)}>{kindLabel[k]}</button>)}
      </div>
      <ErrorBox error={q.error ?? save.error} />
      {!edit ? <Loading /> : <>
        <Field label="Subject"><input value={edit.subject} onChange={e => setEdit({ ...edit, subject: e.target.value })} /></Field>
        <Field label="Message"><textarea rows={16} value={edit.body} onChange={e => setEdit({ ...edit, body: e.target.value })} /></Field>
        <p className="small muted">Placeholders: {q.data?.placeholders.map(p => <code key={p} style={{ marginRight: 6 }}>{`{${p}}`}</code>)}. Lines left empty by a blank placeholder are removed. Emails never state pay; offers go through the offer letter.</p>
        <div className="actions" style={{ justifyContent: 'flex-end' }}>{save.isSuccess && <span className="small muted">Saved.</span>}<button className="btn primary" disabled={save.isPending} onClick={() => save.mutate()}>Save {kindLabel[kind].toLowerCase()}</button></div>
      </>}
    </div>
  )
}

/** Schedule an interview: time, place or link, and a panel from the employee list (plus outside names). */
export function ScheduleInterview({ applicationId, onScheduled }: { applicationId: string; onScheduled: (interviewId: string) => void }) {
  const people = usePanelOptions()
  const [f, setF] = useState({ scheduledAt: '', durationMinutes: 60, location: '', meetingLink: '', panelEmployeeIds: [] as string[], others: '' })
  const [pick, setPick] = useState('')
  const m = useMutation({
    mutationFn: () => api.post<{ interviews: Interview[] }>(`/api/payroll/recruitment/applications/${applicationId}/interviews`, {
      // Entered as Nairobi time (EAT, no daylight saving), like every business time in the app, whatever the browser's zone.
      scheduledAt: new Date(`${f.scheduledAt}:00+03:00`).toISOString(), durationMinutes: f.durationMinutes, location: f.location || null, meetingLink: f.meetingLink || null,
      panelEmployeeIds: f.panelEmployeeIds, panel: f.others.split(',').map(x => x.trim()).filter(Boolean),
    }),
    onSuccess: a => onScheduled(a.interviews[a.interviews.length - 1].id),
  })
  const name = (id: string) => people.data?.find(p => p.id === id)?.fullName ?? id
  return (
    <div className="card" style={{ padding: 12 }}>
      <ErrorBox error={m.error ?? people.error} />
      <div className="form-grid">
        <Field label="Date and time (EAT) *"><input type="datetime-local" value={f.scheduledAt} onChange={e => setF({ ...f, scheduledAt: e.target.value })} /></Field>
        <Field label="Length"><select value={f.durationMinutes} onChange={e => setF({ ...f, durationMinutes: Number(e.target.value) })}>{[30, 45, 60, 90, 120].map(n => <option key={n} value={n}>{n < 60 ? `${n} minutes` : `${n / 60} hour${n > 60 ? 's' : ''}`}</option>)}</select></Field>
        <Field label="Where"><input value={f.location} onChange={e => setF({ ...f, location: e.target.value })} placeholder="Head office, 3rd floor" /></Field>
        <Field label="Online meeting link"><input value={f.meetingLink} onChange={e => setF({ ...f, meetingLink: e.target.value })} placeholder="https://teams.microsoft.com/… or https://meet.google.com/…" /></Field>
      </div>
      <Field label="Panel">
        <div className="toolbar">
          <select value={pick} onChange={e => { const v = e.target.value; if (v && !f.panelEmployeeIds.includes(v)) setF({ ...f, panelEmployeeIds: [...f.panelEmployeeIds, v] }); setPick('') }} aria-label="Add panel member">
            <option value="">Add a colleague…</option>{people.data?.filter(p => !f.panelEmployeeIds.includes(p.id)).map(p => <option key={p.id} value={p.id}>{p.fullName}{p.jobTitle ? ` — ${p.jobTitle}` : ''}</option>)}
          </select>
          {f.panelEmployeeIds.map(id => <span key={id} className="badge neutral">{name(id)} <button className="btn sm" aria-label={`Remove ${name(id)}`} onClick={() => setF({ ...f, panelEmployeeIds: f.panelEmployeeIds.filter(x => x !== id) })}>×</button></span>)}
        </div>
      </Field>
      <Field label="Others on the panel (not on the employee list; comma separated)"><input value={f.others} onChange={e => setF({ ...f, others: e.target.value })} /></Field>
      <div className="actions" style={{ justifyContent: 'flex-end' }}><button className="btn primary" disabled={!f.scheduledAt || m.isPending} onClick={() => m.mutate()}>Schedule</button></div>
    </div>
  )
}

/** Score, recommendation and notes for one interview: HR, the hiring manager or a panel member. */
export function InterviewFeedback({ applicationId, interview, onSaved, onClose }: { applicationId: string; interview: Interview; onSaved: () => void; onClose: () => void }) {
  const [f, setF] = useState({ score: interview.score ?? 0, recommendation: interview.recommendation ?? '', notes: interview.notes ?? '' })
  const m = useMutation({ mutationFn: () => api.post(`/api/payroll/recruitment/applications/${applicationId}/interviews/${interview.id}/feedback`, { score: f.score || null, recommendation: f.recommendation || null, notes: f.notes || null }), onSuccess: () => { onSaved(); onClose() } })
  return (
    <Modal title={`Feedback — interview on ${fmt.dateTime(interview.scheduledAt)}`} onClose={onClose}>
      <ErrorBox error={m.error} />
      <Field label="Score">
        <div className="toolbar">{[1, 2, 3, 4, 5].map(n => <button key={n} className={`btn sm${f.score === n ? ' primary' : ''}`} onClick={() => setF({ ...f, score: n })} aria-pressed={f.score === n}>{n}</button>)}<span className="small muted">1 = poor, 5 = outstanding</span></div>
      </Field>
      <Field label="Recommendation"><input value={f.recommendation} onChange={e => setF({ ...f, recommendation: e.target.value })} placeholder="e.g. Proceed to offer, second interview, do not proceed" /></Field>
      <Field label="Notes"><textarea rows={6} value={f.notes} onChange={e => setF({ ...f, notes: e.target.value })} /></Field>
      <div className="actions" style={{ justifyContent: 'flex-end' }}><button className="btn" onClick={onClose}>Cancel</button><button className="btn primary" disabled={!f.score || m.isPending} onClick={() => m.mutate()}>Save feedback</button></div>
    </Modal>
  )
}

/** Interviews of one application, with invitation and feedback actions. */
export function InterviewList({ applicationId, interviews, canInvite, onChange, onInvite }: { applicationId: string; interviews: Interview[]; canInvite: boolean; onChange: () => void; onInvite: (interviewId: string) => void }) {
  const [feedback, setFeedback] = useState<Interview | null>(null)
  if (interviews.length === 0) return <p className="small muted">None scheduled.</p>
  return (
    <>
      <table><tbody>{interviews.map(i => <tr key={i.id}>
        <td>{fmt.dateTime(i.scheduledAt)}<div className="small muted">{i.durationMinutes ?? 60} min · {i.location || (i.meetingLink ? 'Online' : 'Place to be confirmed')}</div></td>
        <td style={{ whiteSpace: 'normal' }}>{i.panel.join(', ') || '—'}</td>
        <td>{i.score ? <><b>{i.score}/5</b><div className="small muted">{i.feedbackBy}</div></> : <span className="muted small">No feedback</span>}</td>
        <td style={{ whiteSpace: 'normal' }}>{i.recommendation}</td>
        <td className="actions">{i.invitedAt ? <Badge status="Active">Invited</Badge> : canInvite && <button className="btn sm" onClick={() => onInvite(i.id)}>Send invitation</button>}<button className="btn sm" onClick={() => setFeedback(i)}>{i.score ? 'Edit feedback' : 'Add feedback'}</button></td>
      </tr>)}</tbody></table>
      {feedback && <InterviewFeedback applicationId={applicationId} interview={feedback} onSaved={onChange} onClose={() => setFeedback(null)} />}
    </>
  )
}
