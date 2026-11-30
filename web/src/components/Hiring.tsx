import { useEffect, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../lib/api'
import { useLegalEntities } from '../lib/lookups'
import { Badge, ErrorBox, Field, Loading, Modal } from './ui'

export type Interview = { id: string; scheduledAt: string; durationMinutes: number; location?: string; meetingLink?: string; panel: string[]; panelEmployeeIds: string[]; invitedAt?: string; score?: number; recommendation?: string; notes?: string; feedbackBy?: string; sequence?: number; cancelledAt?: string; cancelledBy?: string; cancelReason?: string }
export type EmailKind = 'InterviewInvitation' | 'Progression' | 'Rejection' | 'InterviewChanged' | 'InterviewCancelled'
type Draft = { to: string; subject: string; body: string }
type Template = { kind: EmailKind; subject: string; body: string }
export type PanelOption = { id: string; employeeNumber: string; fullName: string; jobTitle?: string }

const kindLabel: Record<EmailKind, string> = { InterviewInvitation: 'Interview invitation', Progression: 'Next step', Rejection: 'Rejection', InterviewChanged: 'Interview changed', InterviewCancelled: 'Interview cancelled' }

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
        <p className="small muted">Placeholders: {q.data?.placeholders.map(p => <code key={p} style={{ marginRight: 6 }}>{`{${p}}`}</code>)}. Lines left empty by a blank placeholder are removed. {'{PersonalNote}'} is the note typed when an interview is changed or cancelled. Emails never state pay; offers go through the offer letter.</p>
        <div className="actions" style={{ justifyContent: 'flex-end' }}>{save.isSuccess && <span className="small muted">Saved.</span>}<button className="btn primary" disabled={save.isPending} onClick={() => save.mutate()}>Save {kindLabel[kind].toLowerCase()}</button></div>
      </>}
    </div>
  )
}

/** The date-time box's value for an instant, in Nairobi time (EAT, UTC+3, no daylight saving). */
const toEat = (iso: string) => new Date(new Date(iso).getTime() + 3 * 3600_000).toISOString().slice(0, 16)

/**
 * Schedule an interview, or change one: time, place or link, and a panel from the employee list (plus outside names).
 * Changing an interview that was invited sends everyone a calendar update that moves the existing entry.
 */
export function ScheduleInterview({ applicationId, interview, onScheduled, onCancel }: { applicationId: string; interview?: Interview; onScheduled: (interviewId: string) => void; onCancel?: () => void }) {
  const people = usePanelOptions()
  const invited = !!interview?.invitedAt
  const [f, setF] = useState({
    scheduledAt: interview ? toEat(interview.scheduledAt) : '', durationMinutes: interview?.durationMinutes ?? 60, location: interview?.location ?? '', meetingLink: interview?.meetingLink ?? '',
    panelEmployeeIds: interview?.panelEmployeeIds ?? [] as string[], others: '', notifyCandidate: true, note: '',
  })
  const [pick, setPick] = useState('')
  // Names on the panel that aren't colleagues on the list, once the list has loaded.
  useEffect(() => {
    if (!interview || !people.data) return
    const listed = new Set(people.data.filter(p => interview.panelEmployeeIds.includes(p.id)).map(p => p.fullName))
    setF(x => ({ ...x, others: interview.panel.filter(n => !listed.has(n)).join(', ') }))
  }, [interview, people.data])
  const m = useMutation({
    mutationFn: () => {
      const body = {
        // Entered as Nairobi time (EAT, no daylight saving), like every business time in the app, whatever the browser's zone.
        scheduledAt: new Date(`${f.scheduledAt}:00+03:00`).toISOString(), durationMinutes: f.durationMinutes, location: f.location || null, meetingLink: f.meetingLink || null,
        panelEmployeeIds: f.panelEmployeeIds, panel: f.others.split(',').map(x => x.trim()).filter(Boolean),
      }
      return interview
        ? api.put<{ interviews: Interview[] }>(`/api/payroll/recruitment/applications/${applicationId}/interviews/${interview.id}`, { ...body, notifyCandidate: f.notifyCandidate, note: f.note || null })
        : api.post<{ interviews: Interview[] }>(`/api/payroll/recruitment/applications/${applicationId}/interviews`, body)
    },
    onSuccess: a => onScheduled(interview?.id ?? a.interviews[a.interviews.length - 1].id),
  })
  const name = (id: string) => people.data?.find(p => p.id === id)?.fullName ?? id
  return (
    <div className="card" style={{ padding: 12 }}>
      <ErrorBox error={m.error ?? people.error} />
      <div className="form-grid">
        <Field label="Date and time (EAT) *"><input type="datetime-local" value={f.scheduledAt} onChange={e => setF({ ...f, scheduledAt: e.target.value })} /></Field>
        <Field label="Length"><select value={f.durationMinutes} onChange={e => setF({ ...f, durationMinutes: Number(e.target.value) })}>{[...new Set([30, 45, 60, 90, 120, f.durationMinutes])].sort((a, b) => a - b).map(n => <option key={n} value={n}>{n < 60 || n % 60 ? `${n} minutes` : `${n / 60} hour${n > 60 ? 's' : ''}`}</option>)}</select></Field>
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
      {invited && <div className="alert info small" style={{ marginTop: 4 }}>
        This interview was invited. Saving sends a calendar update that moves the entry in everyone's calendar; colleagues taken off the panel get a cancellation, ones added get the invitation.
        <label style={{ display: 'block', marginTop: 8 }}><input type="checkbox" checked={f.notifyCandidate} onChange={e => setF({ ...f, notifyCandidate: e.target.checked })} /> Email the candidate the new details (worded by your "Interview changed" template)</label>
        {!f.notifyCandidate && <div style={{ marginTop: 4 }}>The candidate's calendar will still show the old details.</div>}
        {f.notifyCandidate && <Field label="Note to the candidate (optional)"><textarea rows={2} value={f.note} onChange={e => setF({ ...f, note: e.target.value })} placeholder="e.g. Sorry for the change: the panel had a clash." /></Field>}
      </div>}
      <div className="actions" style={{ justifyContent: 'flex-end' }}>
        {onCancel && <button className="btn" onClick={onCancel}>Back</button>}
        <button className="btn primary" disabled={!f.scheduledAt || m.isPending} onClick={() => m.mutate()}>{interview ? (invited ? 'Save and send update' : 'Save') : 'Schedule'}</button>
      </div>
    </div>
  )
}

/** Cancels an interview. An invited one is removed from the candidate's and panel's calendars. */
function CancelInterview({ applicationId, interview, onDone, onClose }: { applicationId: string; interview: Interview; onDone: () => void; onClose: () => void }) {
  const invited = !!interview.invitedAt
  const [f, setF] = useState({ reason: '', notifyCandidate: true, note: '' })
  const m = useMutation({ mutationFn: () => api.post(`/api/payroll/recruitment/applications/${applicationId}/interviews/${interview.id}/cancel`, { ...f, note: f.note || null }), onSuccess: () => { onDone(); onClose() } })
  return (
    <Modal title={`Cancel the interview on ${fmt.dateTime(interview.scheduledAt)}`} onClose={onClose}>
      <ErrorBox error={m.error} />
      <Field label="Why (kept on record, not sent)"><input value={f.reason} maxLength={500} onChange={e => setF({ ...f, reason: e.target.value })} placeholder="e.g. Candidate withdrew; role on hold" autoFocus /></Field>
      {invited ? <>
        <p className="small muted">Everyone who had the invitation gets a calendar cancellation that removes it.</p>
        <label className="small" style={{ display: 'block', marginBottom: 8 }}><input type="checkbox" checked={f.notifyCandidate} onChange={e => setF({ ...f, notifyCandidate: e.target.checked })} /> Email the candidate (worded by your "Interview cancelled" template)</label>
        {!f.notifyCandidate && <p className="small">The candidate's calendar will keep the interview: only do this if they already know, e.g. they withdrew.</p>}
        {f.notifyCandidate && <Field label="Note to the candidate (optional)"><textarea rows={2} value={f.note} onChange={e => setF({ ...f, note: e.target.value })} placeholder="e.g. We will be in touch with a new date." /></Field>}
      </> : <p className="small muted">No invitation was sent, so nobody is emailed.</p>}
      <div className="actions" style={{ justifyContent: 'flex-end' }}>
        <button className="btn" onClick={onClose}>Keep the interview</button>
        <button className="btn danger" disabled={!f.reason.trim() || m.isPending} onClick={() => m.mutate()}>Cancel interview</button>
      </div>
    </Modal>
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

/** Interviews of one application, with invitation, change, cancel and feedback actions. */
export function InterviewList({ applicationId, interviews, canInvite, onChange, onInvite }: { applicationId: string; interviews: Interview[]; canInvite: boolean; onChange: () => void; onInvite: (interviewId: string) => void }) {
  const [feedback, setFeedback] = useState<Interview | null>(null)
  const [changing, setChanging] = useState<Interview | null>(null)
  const [cancelling, setCancelling] = useState<Interview | null>(null)
  if (interviews.length === 0) return <p className="small muted">None scheduled.</p>
  return (
    <>
      <table><tbody>{interviews.map(i => <tr key={i.id} className={i.cancelledAt ? 'muted' : undefined}>
        <td>{i.cancelledAt ? <s>{fmt.dateTime(i.scheduledAt)}</s> : fmt.dateTime(i.scheduledAt)}<div className="small muted">{i.durationMinutes ?? 60} min · {i.location || (i.meetingLink ? 'Online' : 'Place to be confirmed')}{!!i.sequence && !i.cancelledAt && ` · changed ${i.sequence}×`}</div></td>
        <td style={{ whiteSpace: 'normal' }}>{i.panel.join(', ') || '—'}</td>
        <td>{i.cancelledAt ? <span className="small">Cancelled {fmt.date(i.cancelledAt)} by {i.cancelledBy}<div className="muted">{i.cancelReason}</div></span>
          : i.score ? <><b>{i.score}/5</b><div className="small muted">{i.feedbackBy}</div></> : <span className="muted small">No feedback</span>}</td>
        <td style={{ whiteSpace: 'normal' }}>{i.recommendation}</td>
        <td className="actions">
          {i.cancelledAt ? <Badge status="Cancelled">Cancelled</Badge> : <>
            {i.invitedAt ? <Badge status="Active">Invited</Badge> : canInvite && <button className="btn sm" onClick={() => onInvite(i.id)}>Send invitation</button>}
            {canInvite && <button className="btn sm" onClick={() => setChanging(i)}>Change</button>}
            <button className="btn sm" onClick={() => setFeedback(i)}>{i.score ? 'Edit feedback' : 'Add feedback'}</button>
            <button className="btn sm danger" onClick={() => setCancelling(i)}>Cancel</button>
          </>}
        </td>
      </tr>)}</tbody></table>
      {feedback && <InterviewFeedback applicationId={applicationId} interview={feedback} onSaved={onChange} onClose={() => setFeedback(null)} />}
      {changing && <Modal title={`Change the interview on ${fmt.dateTime(changing.scheduledAt)}`} onClose={() => setChanging(null)} width={760}>
        <ScheduleInterview applicationId={applicationId} interview={changing} onScheduled={() => { setChanging(null); onChange() }} onCancel={() => setChanging(null)} />
      </Modal>}
      {cancelling && <CancelInterview applicationId={applicationId} interview={cancelling} onDone={onChange} onClose={() => setCancelling(null)} />}
    </>
  )
}
