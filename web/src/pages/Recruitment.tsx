import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt, isoDate } from '../lib/api'
import { P, useAuth } from '../lib/auth'
import { useBranches, useDepartments, useEmployeeOptions, useHrMe, useLegalEntities, usePayrollGroups } from '../lib/lookups'
import { Badge, Empty, ErrorBox, Field, FileLink, Loading, Modal, PageHead, ReasonDialog, Tabs } from '../components/ui'
import { OfferLetterPanel, OfferTemplateEditor } from '../components/OfferLetter'
import { CandidateEmailDialog, CandidateEmailTemplates, InterviewFeedback, InterviewList, ScheduleInterview, type EmailKind, type Interview } from '../components/Hiring'

type Req = { id: string; legalEntityId: string; reference: string; title: string; positionId?: string; departmentId?: string; branchId?: string; openings: number; salaryMin?: number; salaryMax?: number; employmentType: string; justification?: string; description?: string; status: string; closingDate?: string; requestedBy: string; isPublished: boolean; publishedAt?: string; hiringManagerEmployeeId?: string; audience?: Audience; publicFrom?: string; internalLegalEntityIds?: string[]; minimumMonthsInPost?: number }
type Audience = 'Public' | 'Internal' | 'InternalFirst'
type InternalApplicant = { employeeId: string; employeeNumber: string; jobTitle?: string; department?: string; company?: string; sameCompany: boolean; inPostSince: string }
type App = { id: string; firstName: string; lastName: string; email: string; phone?: string; source?: string; coverNote?: string; stage: string; cvFileId?: string; interviews: Interview[]; offerBasic?: number; offerStartDate?: string; offerJobTitle?: string; offerStatus?: string; rejectionReason?: string; hiredEmployeeId?: string; employeeId?: string; isInternal?: boolean; internalApplicant?: InternalApplicant }
const stages = ['Applied', 'Screening', 'Interview', 'Offer', 'Hired', 'Rejected']

/** Listed somewhere (the internal board at least): posted, open and not past its closing date. */
const isLive = (r: Req) => r.isPublished && r.status === 'Open' && (!r.closingDate || r.closingDate >= isoDate())
/** On the public careers page today. */
const onPublicPage = (r: Req) => isLive(r) && ((r.audience ?? 'Public') === 'Public' || (r.audience === 'InternalFirst' && !!r.publicFrom && r.publicFrom <= isoDate()))
const audienceLabel = (r: Req) => r.audience === 'Internal' ? 'Staff only' : r.audience === 'InternalFirst' ? `Staff first, public from ${fmt.date(r.publicFrom!)}` : 'Public and staff'

type AudienceValue = { audience: Audience; publicFrom: string; internalLegalEntityIds: string[]; minimumMonthsInPost: string }
const audienceOf = (r?: Req): AudienceValue => ({ audience: r?.audience ?? 'Public', publicFrom: r?.publicFrom ?? '', internalLegalEntityIds: r?.internalLegalEntityIds ?? [], minimumMonthsInPost: r?.minimumMonthsInPost ? String(r.minimumMonthsInPost) : '' })
const audienceBody = (v: AudienceValue) => ({ audience: v.audience, publicFrom: v.audience === 'InternalFirst' ? v.publicFrom || null : null, internalLegalEntityIds: v.internalLegalEntityIds, minimumMonthsInPost: v.minimumMonthsInPost ? Number(v.minimumMonthsInPost) : null })
const audienceReady = (v: AudienceValue) => v.audience !== 'InternalFirst' || !!v.publicFrom

/** Who sees a posted job, and which employees may apply for it internally. */
function AudienceFields({ value: v, onChange }: { value: AudienceValue; onChange: (v: AudienceValue) => void }) {
  const les = useLegalEntities()
  return (
    <div className="card" style={{ marginBottom: 12 }}>
      <h3 style={{ marginTop: 0 }}>Who sees it</h3>
      {([['Public', 'Public careers page and staff', 'Anyone can apply; employees also see it under Vacancies.'],
        ['Internal', 'Staff only', 'Only employees see it, under Vacancies. Not on the public careers page.'],
        ['InternalFirst', 'Staff first, then public', 'Employees see it now; it also goes on the public careers page from a date you choose.']] as const).map(([value, label, hint]) =>
        <label key={value} style={{ display: 'flex', gap: 8, alignItems: 'flex-start', marginBottom: 8, cursor: 'pointer' }}><input type="radio" name="audience" style={{ width: 'auto', marginTop: 3 }} checked={v.audience === value} onChange={() => onChange({ ...v, audience: value })} /><span><b>{label}</b><span className="small muted" style={{ display: 'block' }}>{hint}</span></span></label>)}
      <div className="form-grid">
        {v.audience === 'InternalFirst' && <Field label="On the public page from *"><input type="date" min={isoDate()} value={v.publicFrom} onChange={e => onChange({ ...v, publicFrom: e.target.value })} /></Field>}
        <Field label="Minimum months in current role (staff)"><input type="number" min={0} max={120} value={v.minimumMonthsInPost} onChange={e => onChange({ ...v, minimumMonthsInPost: e.target.value })} placeholder="No minimum" /></Field>
      </div>
      {les.data && les.data.length > 1 && <><div className="small" style={{ margin: '6px 0' }}>Staff of these companies may apply (none ticked: every company)</div>
        {les.data.map(l => <label key={l.id} className="field inline"><input type="checkbox" checked={v.internalLegalEntityIds.includes(l.id)} onChange={e => onChange({ ...v, internalLegalEntityIds: e.target.checked ? [...v.internalLegalEntityIds, l.id] : v.internalLegalEntityIds.filter(x => x !== l.id) })} /> {l.name}</label>)}</>}
    </div>
  )
}
const careersUrl = (slug: string, jobId?: string) => `${window.location.origin}/careers/${slug}${jobId ? `/jobs/${jobId}` : ''}`

export default function RecruitmentPage() {
  const { can } = useAuth()
  const hr = can(P.HrRecruitment)
  const [tab, setTab] = useState<'pipeline' | 'mine' | 'onboarding' | 'template' | 'emails'>(hr ? 'pipeline' : 'mine')
  const me = useHrMe()
  if (!hr) return (
    <>
      <PageHead title="My hiring" sub="Candidates for the jobs you manage, and the interviews you sit on." />
      <MyHiring />
    </>
  )
  const mine = (me.data?.hiring ?? 0) > 0 || (me.data?.interviewsToScore ?? 0) > 0
  return (
    <>
      <PageHead title="Recruitment & onboarding" sub="Approved requisitions, applicant pipeline, offers and hire into the employee record with an onboarding checklist." />
      <Tabs value={tab} onChange={setTab} tabs={[{ id: 'pipeline', label: 'Requisitions & pipeline' }, ...(mine ? [{ id: 'mine' as const, label: 'My hiring' }] : []), { id: 'onboarding', label: 'Onboarding' }, { id: 'emails', label: 'Candidate emails' }, { id: 'template', label: 'Offer letter template' }]} />
      {tab === 'pipeline' && <Pipeline />}
      {tab === 'mine' && <MyHiring />}
      {tab === 'onboarding' && <Onboarding />}
      {tab === 'emails' && <CandidateEmailTemplates />}
      {tab === 'template' && <OfferTemplateEditor />}
    </>
  )
}

/** For hiring managers and interview panellists: their requisitions' pipelines, and interviews awaiting their feedback. */
function MyHiring() {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['my-hiring'], queryFn: () => api.get<{ requisitions: Req[]; interviews: { applicationId: string; candidate: string; jobTitle: string; reference: string; cvFileId?: string; interviews: Interview[] }[] }>('/api/payroll/recruitment/hiring') })
  const [sel, setSel] = useState<string | null>(null)
  const [feedback, setFeedback] = useState<{ applicationId: string; interview: Interview } | null>(null)
  if (q.isLoading) return <Loading />
  const reqs = q.data?.requisitions ?? []
  const current = reqs.find(r => r.id === sel) ?? reqs[0]
  return (
    <div className="grid c2">
      <ErrorBox error={q.error} />
      {(q.data?.interviews.length ?? 0) > 0 && <div className="card" style={{ gridColumn: '1 / -1' }}>
        <h2>Interviews you sit on</h2>
        <table><thead><tr><th>Candidate</th><th>Job</th><th>When</th><th>Your feedback</th><th /></tr></thead>
          <tbody>{q.data!.interviews.flatMap(x => x.interviews.map(i => <tr key={i.id}><td>{x.candidate}</td><td>{x.jobTitle} <span className="muted small mono">{x.reference}</span></td><td>{fmt.dateTime(i.scheduledAt)}<div className="small muted">{i.location || (i.meetingLink ? 'Online' : '')}</div></td>
            <td>{i.score ? `${i.score}/5 · ${i.recommendation ?? ''}` : <Badge status="Pending">To give</Badge>}</td>
            <td className="actions">{x.cvFileId && <FileLink id={x.cvFileId} label="CV" />}{i.meetingLink && <a className="btn sm" href={i.meetingLink} target="_blank" rel="noreferrer">Join</a>}<button className="btn sm" onClick={() => setFeedback({ applicationId: x.applicationId, interview: i })}>{i.score ? 'Edit feedback' : 'Give feedback'}</button></td></tr>))}</tbody></table>
      </div>}
      {reqs.length > 0 && <div className="card" style={{ gridColumn: '1 / -1' }}>
        <h2>Jobs you are hiring for</h2>
        <table><thead><tr><th>Reference</th><th>Title</th><th className="num">Openings</th><th>Status</th></tr></thead>
          <tbody>{reqs.map(r => <tr key={r.id} className="clickable" onClick={() => setSel(r.id)} style={r.id === current?.id ? { fontWeight: 600 } : undefined}><td className="mono">{r.reference}</td><td>{r.title}</td><td className="num">{r.openings}</td><td><Badge status={r.status === 'Open' ? 'Open' : 'neutral'}>{r.status}</Badge></td></tr>)}</tbody></table>
      </div>}
      {current && <Applicants req={current} />}
      {!reqs.length && !q.data?.interviews.length && <div className="card" style={{ gridColumn: '1 / -1' }}><Empty>Nothing to do here. HR names you as hiring manager on a requisition, or adds you to an interview panel.</Empty></div>}
      {feedback && <InterviewFeedback applicationId={feedback.applicationId} interview={feedback.interview} onSaved={() => qc.invalidateQueries({ queryKey: ['my-hiring'] })} onClose={() => setFeedback(null)} />}
    </div>
  )
}

function Pipeline() {
  const { can, user } = useAuth()
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['requisitions'], queryFn: () => api.get<{ requisition: Req; pipeline: Record<string, number>; hiringManager?: string }[]>('/api/payroll/recruitment/requisitions') })
  const [sel, setSel] = useState<string | null>(null)
  const [show, setShow] = useState(false)
  const approve = useMutation({ mutationFn: (id: string) => api.post(`/api/payroll/recruitment/requisitions/${id}/approve`), onSuccess: () => qc.invalidateQueries({ queryKey: ['requisitions'] }) })
  const current = q.data?.find(r => r.requisition.id === sel)?.requisition ?? q.data?.[0]?.requisition
  return (
    <div className="grid c2">
      <div className="card" style={{ gridColumn: '1 / -1' }}>
        <div className="toolbar"><h2 style={{ margin: 0 }}>Requisitions</h2><span style={{ flex: 1 }} /><button className="btn primary" onClick={() => setShow(true)}>New requisition</button></div>
        <ErrorBox error={q.error ?? approve.error} />
        {q.isLoading ? <Loading /> : !q.data?.length ? <Empty>No requisitions.</Empty> : <table><thead><tr><th>Reference</th><th>Title</th><th>Hiring manager</th><th className="num">Openings</th><th>Salary range</th><th>Pipeline</th><th>Status</th><th /></tr></thead>
          <tbody>{q.data.map(({ requisition: r, pipeline, hiringManager }) => <tr key={r.id} className="clickable" onClick={() => setSel(r.id)} style={r.id === current?.id ? { fontWeight: 600 } : undefined}><td className="mono">{r.reference}</td><td>{r.title}{r.justification?.startsWith('[Over budget') && <div><Badge status="Warning">Over headcount budget</Badge></div>}</td><td>{hiringManager ?? <span className="muted">—</span>}</td><td className="num">{r.openings}</td><td>{r.salaryMin || r.salaryMax ? `${fmt.int(r.salaryMin)} – ${fmt.int(r.salaryMax)}` : '—'}</td>
            <td className="small">{stages.filter(s => pipeline[s]).map(s => `${s} ${pipeline[s]}`).join(' · ') || '—'}</td><td><Badge status={r.status === 'Open' ? 'Open' : r.status === 'Filled' ? 'Active' : r.status === 'PendingApproval' ? 'Pending' : 'neutral'}>{r.status}</Badge>{r.isPublished && <div className="small muted" style={{ marginTop: 2 }}>{isLive(r) ? audienceLabel(r) : r.status === 'PendingApproval' ? 'Posts when approved' : 'Posted, not showing'}</div>}</td>
            <td>{r.status === 'PendingApproval' && can(P.PayrollApprove) && r.requestedBy !== user?.id && <button className="btn sm primary" onClick={e => { e.stopPropagation(); approve.mutate(r.id) }}>Approve</button>}</td></tr>)}</tbody></table>}
      </div>
      {current && <Applicants req={current} />}
      {show && <NewRequisition onClose={() => { setShow(false); qc.invalidateQueries({ queryKey: ['requisitions'] }) }} />}
    </div>
  )
}

function NewRequisition({ onClose }: { onClose: () => void }) {
  const les = useLegalEntities(); const depts = useDepartments(); const branches = useBranches(); const emps = useEmployeeOptions()
  const positions = useQuery({ queryKey: ['positions'], queryFn: () => api.get<{ id: string; code: string; title: string; vacancies: number }[]>('/api/payroll/positions') })
  const [f, setF] = useState({ title: '', positionId: '', departmentId: '', branchId: '', openings: 1, salaryMin: '', salaryMax: '', employmentType: 'Permanent', justification: '', description: '', closingDate: '', isPublished: false, hiringManagerEmployeeId: '' })
  const [aud, setAud] = useState(audienceOf())
  const m = useMutation({ mutationFn: () => api.post('/api/payroll/recruitment/requisitions', { ...f, ...audienceBody(aud), legalEntityId: les.data?.[0]?.id, hiringManagerEmployeeId: f.hiringManagerEmployeeId || null, positionId: f.positionId || null, departmentId: f.departmentId || null, branchId: f.branchId || null, closingDate: f.closingDate || null, salaryMin: f.salaryMin ? Number(f.salaryMin) : null, salaryMax: f.salaryMax ? Number(f.salaryMax) : null }), onSuccess: onClose })
  return (
    <Modal title="New requisition" onClose={onClose}>
      <ErrorBox error={m.error} />
      <div className="form-grid">
        <Field label="Job title *"><input value={f.title} onChange={e => setF({ ...f, title: e.target.value })} /></Field>
        <Field label="Position"><select value={f.positionId} onChange={e => { const p = positions.data?.find(x => x.id === e.target.value); setF({ ...f, positionId: e.target.value, title: f.title || p?.title || '' }) }}><option value="">—</option>{positions.data?.map(p => <option key={p.id} value={p.id}>{p.code} {p.title} ({p.vacancies} vacant)</option>)}</select></Field>
        <Field label="Department"><select value={f.departmentId} onChange={e => setF({ ...f, departmentId: e.target.value })}><option value="">—</option>{depts.data?.map(d => <option key={d.id} value={d.id}>{d.name}</option>)}</select></Field>
        <Field label="Hiring manager"><select value={f.hiringManagerEmployeeId} onChange={e => setF({ ...f, hiringManagerEmployeeId: e.target.value })}><option value="">{f.departmentId ? "The department's manager" : '—'}</option>{emps.data?.map(e => <option key={e.id} value={e.id}>{e.fullName}{e.jobTitle ? ` — ${e.jobTitle}` : ''}</option>)}</select></Field>
        <Field label="Openings"><input type="number" min={1} value={f.openings} onChange={e => setF({ ...f, openings: Number(e.target.value) })} /></Field>
        <Field label="Salary min"><input type="number" value={f.salaryMin} onChange={e => setF({ ...f, salaryMin: e.target.value })} /></Field>
        <Field label="Salary max"><input type="number" value={f.salaryMax} onChange={e => setF({ ...f, salaryMax: e.target.value })} /></Field>
        <Field label="Employment type"><select value={f.employmentType} onChange={e => setF({ ...f, employmentType: e.target.value })}>{['Permanent', 'Contract', 'Casual', 'Intern'].map(t => <option key={t}>{t}</option>)}</select></Field>
        <Field label="Location (branch)"><select value={f.branchId} onChange={e => setF({ ...f, branchId: e.target.value })}><option value="">—</option>{branches.data?.map(b => <option key={b.id} value={b.id}>{b.name}</option>)}</select></Field>
        <Field label="Closing date"><input type="date" min={isoDate()} value={f.closingDate} onChange={e => setF({ ...f, closingDate: e.target.value })} /></Field>
      </div>
      <Field label="Justification (internal)"><textarea rows={2} value={f.justification} onChange={e => setF({ ...f, justification: e.target.value })} /></Field>
      <Field label={f.isPublished ? 'Job description * (shown with the job)' : 'Job description (shown with the job if posted)'}><textarea rows={6} value={f.description} onChange={e => setF({ ...f, description: e.target.value })} /></Field>
      <label className="field inline"><input type="checkbox" checked={f.isPublished} onChange={e => setF({ ...f, isPublished: e.target.checked })} /> Post the job once approved</label>
      {f.isPublished && <AudienceFields value={aud} onChange={setAud} />}
      <p className="small muted">The justification is never shown. The salary range is never shown publicly, and to staff only if they can see salaries.</p>
      <p className="small muted">The requisition needs approval from a budget holder (payroll approver) other than you.</p>
      <div className="actions" style={{ justifyContent: 'flex-end' }}><button className="btn" onClick={onClose}>Cancel</button><button className="btn primary" disabled={!f.title || (f.isPublished && (!f.description.trim() || !audienceReady(aud))) || m.isPending} onClick={() => m.mutate()}>Submit for approval</button></div>
    </Modal>
  )
}

function Applicants({ req }: { req: Req }) {
  const { can } = useAuth()
  const hr = can(P.HrRecruitment)
  const qc = useQueryClient()
  const [manager, setManager] = useState(false)
  const q = useQuery({ queryKey: ['applications', req.id], queryFn: () => api.get<App[]>(`/api/payroll/recruitment/requisitions/${req.id}/applications`) })
  const [open, setOpen] = useState<App | null>(null)
  const [add, setAdd] = useState(false)
  const [posting, setPosting] = useState(false)
  const refresh = () => { qc.invalidateQueries({ queryKey: ['applications', req.id] }); qc.invalidateQueries({ queryKey: ['requisitions'] }); qc.invalidateQueries({ queryKey: ['my-hiring'] }) }
  return (
    <div className="card" style={{ gridColumn: '1 / -1' }}>
      <div className="toolbar"><h2 style={{ margin: 0 }}>Applicants — {req.title} <span className="muted small mono">{req.reference}</span></h2><span style={{ flex: 1 }} />{hr && <button className="btn" onClick={() => setManager(true)}>Hiring manager</button>}{hr && !['Cancelled', 'Filled'].includes(req.status) && <button className="btn" onClick={() => setPosting(true)}>{req.isPublished ? 'Job posting' : 'Post the job'}</button>}{hr && req.status === 'Open' && <button className="btn" onClick={() => setAdd(true)}>Add applicant</button>}</div>
      {q.isLoading ? <Loading /> : !q.data?.length ? <Empty>No applicants yet.</Empty> : (
        <div style={{ display: 'grid', gridTemplateColumns: `repeat(${stages.length}, minmax(140px, 1fr))`, gap: 8, overflowX: 'auto' }}>
          {stages.map(s => <div key={s}><h3>{s} ({q.data!.filter(a => a.stage === s).length})</h3>
            {q.data!.filter(a => a.stage === s).map(a => <div key={a.id} className="card" style={{ padding: 10, marginBottom: 6, cursor: 'pointer' }} onClick={() => setOpen(a)}><b>{a.firstName} {a.lastName}</b>{a.isInternal && <> <Badge status="Open">Internal</Badge></>}<div className="muted small">{a.internalApplicant ? `${a.internalApplicant.jobTitle ?? 'Employee'}${a.internalApplicant.sameCompany ? '' : ` · ${a.internalApplicant.company}`}` : a.source ?? '—'}{a.interviews.length > 0 && ` · ${a.interviews.length} interview(s)`}</div>{a.offerStatus && <Badge status={a.offerStatus === 'Accepted' ? 'Active' : a.offerStatus === 'Declined' ? 'Error' : 'Pending'}>Offer {a.offerStatus}</Badge>}</div>)}
          </div>)}
        </div>)}
      {open && <ApplicantDialog a={open} req={req} onClose={() => { setOpen(null); refresh() }} />}
      {add && <AddApplicant req={req} onClose={() => { setAdd(false); refresh() }} />}
      {posting && <PostingDialog req={req} onClose={() => { setPosting(false); refresh() }} />}
      {manager && <HiringManagerDialog req={req} onClose={() => { setManager(false); refresh() }} />}
    </div>
  )
}

function HiringManagerDialog({ req, onClose }: { req: Req; onClose: () => void }) {
  const emps = useEmployeeOptions()
  const [id, setId] = useState(req.hiringManagerEmployeeId ?? '')
  const m = useMutation({ mutationFn: () => api.post(`/api/payroll/recruitment/requisitions/${req.id}/hiring-manager`, { employeeId: id || null }), onSuccess: onClose })
  return (
    <Modal title={`Hiring manager — ${req.title}`} onClose={onClose}>
      <ErrorBox error={m.error} />
      <p className="small muted">The hiring manager follows this job's candidates, schedules interviews, records feedback and moves candidates on. They never see the salary range or offers. They are emailed when named.</p>
      <Field label="Hiring manager"><select value={id} onChange={e => setId(e.target.value)}><option value="">— None —</option>{emps.data?.map(e => <option key={e.id} value={e.id}>{e.fullName}{e.jobTitle ? ` — ${e.jobTitle}` : ''}</option>)}</select></Field>
      <div className="actions" style={{ justifyContent: 'flex-end' }}><button className="btn" onClick={onClose}>Cancel</button><button className="btn primary" disabled={m.isPending} onClick={() => m.mutate()}>Save</button></div>
    </Modal>
  )
}

function PostingDialog({ req, onClose }: { req: Req; onClose: () => void }) {
  const { user } = useAuth()
  const branches = useBranches(req.legalEntityId)
  const [f, setF] = useState({ published: req.isPublished || !req.publishedAt, description: req.description ?? '', closingDate: req.closingDate ?? '', branchId: req.branchId ?? '' })
  const [aud, setAud] = useState(audienceOf(req))
  const [copied, setCopied] = useState('')
  const [saved, setSaved] = useState<Req | null>(null)
  const m = useMutation({ mutationFn: () => api.post<Req>(`/api/payroll/recruitment/requisitions/${req.id}/posting`, { ...f, ...audienceBody(aud), closingDate: f.closingDate || null, branchId: f.branchId || null }),
    onSuccess: r => { if (onPublicPage(r)) setSaved(r); else onClose() } }) // stay open to share a job that just went live
  const current = saved ?? req
  const slug = user?.tenantSlug
  const copy = async (url: string) => { try { await navigator.clipboard.writeText(url); setCopied(url) } catch { setCopied('') } }
  return (
    <Modal title={`Job posting — ${req.title}`} onClose={onClose} width={680}>
      <ErrorBox error={m.error} />
      {saved && <div className="alert ok">Posted. Candidates can apply now — share the link below.</div>}
      <label className="field inline"><input type="checkbox" checked={f.published} onChange={e => setF({ ...f, published: e.target.checked })} /> Post this job</label>
      <p className="small muted">{req.status === 'Open' ? 'It appears while the requisition is open and until the closing date.' : req.status === 'PendingApproval' ? 'It appears once the requisition is approved.' : `It appears only while the requisition is open (now ${req.status}).`} Applications arrive here at “Applied”, and employees' applications carry an Internal badge. The justification is never shown, and the salary range only to staff who can see salaries.</p>
      {f.published && <AudienceFields value={aud} onChange={setAud} />}
      <div className="form-grid">
        <Field label="Location (branch)"><select value={f.branchId} onChange={e => setF({ ...f, branchId: e.target.value })}><option value="">—</option>{branches.data?.map(b => <option key={b.id} value={b.id}>{b.name}</option>)}</select></Field>
        <Field label="Closing date"><input type="date" min={isoDate()} value={f.closingDate} onChange={e => setF({ ...f, closingDate: e.target.value })} /></Field>
      </div>
      <Field label="Job description *"><textarea rows={10} value={f.description} onChange={e => setF({ ...f, description: e.target.value })} placeholder={'What the job involves, and what the candidate needs.\n\nPlain text; blank lines start new paragraphs.'} /></Field>
      {slug && onPublicPage(current) && <div className="card" style={{ marginBottom: 12 }}>
        <h3>Share</h3>
        {[['This job', careersUrl(slug, req.id)], ['All open jobs', careersUrl(slug)]].map(([label, url]) => <div key={url} className="toolbar" style={{ marginBottom: 6 }}>
          <span className="small" style={{ width: 90 }}>{label}</span><input readOnly value={url} onFocus={e => e.target.select()} aria-label={`${label} link`} style={{ flex: 1, minWidth: 0 }} />
          <button className="btn sm" onClick={() => copy(url)}>{copied === url ? 'Copied' : 'Copy'}</button><a className="btn sm" href={url} target="_blank" rel="noreferrer">Open</a></div>)}
      </div>}
      <div className="actions" style={{ justifyContent: 'flex-end' }}><button className="btn" onClick={onClose}>{saved ? 'Done' : 'Cancel'}</button><button className="btn primary" disabled={m.isPending || (f.published && (!f.description.trim() || !audienceReady(aud)))} onClick={() => m.mutate()}>{f.published ? (current.isPublished ? 'Save changes' : 'Save and post') : current.isPublished ? 'Take down' : 'Save'}</button></div>
    </Modal>
  )
}

function AddApplicant({ req, onClose }: { req: Req; onClose: () => void }) {
  const [f, setF] = useState({ firstName: '', lastName: '', email: '', phone: '', source: '', consent: false })
  const [cv, setCv] = useState<File | null>(null)
  const m = useMutation({ mutationFn: () => { const form = new FormData(); Object.entries(f).forEach(([k, v]) => form.append(k, String(v))); if (cv) form.append('cv', cv); return api.upload(`/api/payroll/recruitment/requisitions/${req.id}/applications`, form) }, onSuccess: onClose })
  return (
    <Modal title="Add applicant" onClose={onClose}>
      <ErrorBox error={m.error} />
      <div className="form-grid">{(['firstName', 'lastName', 'email', 'phone', 'source'] as const).map(k => <Field key={k} label={({ firstName: 'First name *', lastName: 'Last name *', email: 'Email *', phone: 'Phone', source: 'Source' })[k]}><input value={f[k]} onChange={e => setF({ ...f, [k]: e.target.value })} /></Field>)}</div>
      <Field label="CV (PDF/Word)"><input type="file" accept=".pdf,.docx" onChange={e => setCv(e.target.files?.[0] ?? null)} /></Field>
      <label className="field inline"><input type="checkbox" checked={f.consent} onChange={e => setF({ ...f, consent: e.target.checked })} /> Applicant consents to us keeping their data for future vacancies (Data Protection Act 2019)</label>
      <div className="actions" style={{ justifyContent: 'flex-end' }}><button className="btn" onClick={onClose}>Cancel</button><button className="btn primary" disabled={!f.firstName || !f.lastName || !f.email || m.isPending} onClick={() => m.mutate()}>Add</button></div>
    </Modal>
  )
}

function ApplicantDialog({ a: initial, req, onClose }: { a: App; req: Req; onClose: () => void }) {
  const { can } = useAuth()
  const hr = can(P.HrRecruitment)
  const qc = useQueryClient()
  const live = useQuery({ queryKey: ['application', initial.id], queryFn: async () => (await api.get<App[]>(`/api/payroll/recruitment/requisitions/${req.id}/applications`)).find(x => x.id === initial.id) ?? initial, initialData: initial })
  const a = live.data
  const reload = () => { qc.invalidateQueries({ queryKey: ['application', a.id] }); qc.invalidateQueries({ queryKey: ['applications', req.id] }) }
  const les = useLegalEntities()
  const groups = usePayrollGroups(les.data?.[0]?.id)
  const emps = useEmployeeOptions(hr)
  const [email, setEmail] = useState<{ kind: EmailKind; interviewId?: string } | null>(null)
  const stage = useMutation({ mutationFn: (s: string) => api.post(`/api/payroll/recruitment/applications/${a.id}/stage`, { stage: s }), onSuccess: () => { reload(); setEmail({ kind: 'Progression' }) } })
  const [scheduling, setScheduling] = useState(false)
  const [offer, setOffer] = useState({ basic: a.offerBasic ?? req.salaryMin ?? 0, startDate: a.offerStartDate ?? '', jobTitle: a.offerJobTitle ?? req.title, status: a.offerStatus ?? 'Sent' })
  const saveOffer = useMutation({ mutationFn: () => api.post(`/api/payroll/recruitment/applications/${a.id}/offer`, offer), onSuccess: onClose })
  const [hire, setHire] = useState({ employeeNumber: '', payrollGroupId: '', reportingManagerId: '', probationMonths: 6 })
  // An employee taking a job in their own company moves into it: their record is updated, nobody new is created.
  const moving = !!a.internalApplicant?.sameCompany
  const doHire = useMutation({ mutationFn: () => api.post<{ employeeNumber: string }>(`/api/payroll/recruitment/applications/${a.id}/hire`, { ...hire, employeeNumber: moving ? a.internalApplicant!.employeeNumber : hire.employeeNumber, payrollGroupId: hire.payrollGroupId || groups.data?.[0]?.id, reportingManagerId: hire.reportingManagerId || null }), onSuccess: onClose })
  const [reject, setReject] = useState(false)
  const closed = a.stage === 'Hired' || a.stage === 'Rejected'
  return (
    <Modal title={`${a.firstName} ${a.lastName}`} onClose={onClose} width={820}>
      <dl className="kv"><dt>Contact</dt><dd>{a.email} · {a.phone ?? '—'}</dd><dt>Source</dt><dd>{a.source ?? '—'}</dd>{a.internalApplicant && <><dt>Employee</dt><dd><span className="mono">{a.internalApplicant.employeeNumber}</span> · {a.internalApplicant.jobTitle ?? '—'}{a.internalApplicant.department ? `, ${a.internalApplicant.department}` : ''}{!a.internalApplicant.sameCompany && ` · ${a.internalApplicant.company}`} <span className="muted small">(in role since {fmt.date(a.internalApplicant.inPostSince)})</span></dd></>}<dt>Stage</dt><dd><Badge status="neutral">{a.stage}</Badge> {a.rejectionReason && <span className="muted small">({a.rejectionReason})</span>}</dd><dt>CV</dt><dd>{a.cvFileId ? <FileLink id={a.cvFileId} label="View CV" /> : '—'}</dd>{a.coverNote && <><dt>Cover note</dt><dd style={{ whiteSpace: 'pre-wrap' }}>{a.coverNote}</dd></>}</dl>
      <ErrorBox error={stage.error ?? saveOffer.error ?? doHire.error} />
      {!closed && <div className="toolbar" style={{ marginTop: 10 }}><span className="small muted">Move to</span>{['Screening', 'Interview'].filter(s => s !== a.stage).map(s => <button key={s} className="btn sm" onClick={() => stage.mutate(s)}>{s}</button>)}<button className="btn sm danger" onClick={() => setReject(true)}>Reject</button></div>}
      {a.stage === 'Rejected' && <div className="toolbar" style={{ marginTop: 10 }}><button className="btn sm" onClick={() => setEmail({ kind: 'Rejection' })}>Email the candidate</button></div>}
      <div className="toolbar" style={{ marginTop: 12 }}><h3 style={{ margin: 0 }}>Interviews</h3><span style={{ flex: 1 }} />{!closed && !scheduling && <button className="btn sm" onClick={() => setScheduling(true)}>Schedule interview</button>}</div>
      <InterviewList applicationId={a.id} interviews={a.interviews} canInvite={!closed} onChange={reload} onInvite={id => setEmail({ kind: 'InterviewInvitation', interviewId: id })} />
      {scheduling && <ScheduleInterview applicationId={a.id} onScheduled={id => { setScheduling(false); reload(); setEmail({ kind: 'InterviewInvitation', interviewId: id }) }} />}
      {hr && !closed && <><h3 style={{ marginTop: 12 }}>Offer</h3>
        <div className="toolbar"><input type="number" value={offer.basic} onChange={e => setOffer({ ...offer, basic: Number(e.target.value) })} aria-label="Basic salary" style={{ width: 120 }} /><input type="date" value={offer.startDate} onChange={e => setOffer({ ...offer, startDate: e.target.value })} aria-label="Start date" /><input value={offer.jobTitle} onChange={e => setOffer({ ...offer, jobTitle: e.target.value })} aria-label="Job title" /><select value={offer.status} onChange={e => setOffer({ ...offer, status: e.target.value })} aria-label="Offer status">{['Draft', 'Sent', 'Accepted', 'Declined'].map(s => <option key={s}>{s}</option>)}</select><button className="btn sm" disabled={!offer.startDate} onClick={() => saveOffer.mutate()}>Save offer</button></div>
        {req.salaryMax && <p className="small muted">Approved range {fmt.int(req.salaryMin)} – {fmt.int(req.salaryMax)}.</p>}</>}
      {hr && (a.stage === 'Offer' || a.offerBasic) && a.stage !== 'Rejected' && <OfferLetterPanel applicationId={a.id} offerReady={!!a.offerBasic && !!a.offerStartDate} candidate={`${a.firstName} ${a.lastName}`} />}
      {hr && a.stage === 'Offer' && a.offerStatus === 'Accepted' && moving && <div className="card" style={{ marginTop: 12 }}><h3>Move into the job</h3>
        <p className="small">{a.firstName}'s employee record changes to {a.offerJobTitle ?? req.title} {a.offerStartDate! > isoDate() ? `on ${fmt.date(a.offerStartDate!)} (automatically; until then they keep their current job)` : `from ${fmt.date(a.offerStartDate!)}`}, with the offered basic salary from that date. Their current allowances carry over: review them on the employee record.</p>
        <Field label="Reports to (leave blank to keep their current manager)"><select value={hire.reportingManagerId} onChange={e => setHire({ ...hire, reportingManagerId: e.target.value })}><option value="">—</option>{emps.data?.filter(e => e.id !== a.employeeId).map(e => <option key={e.id} value={e.id}>{e.employeeNumber} {e.fullName}</option>)}</select></Field>
        <button className="btn primary" disabled={doHire.isPending} onClick={() => doHire.mutate()}>{a.offerStartDate! > isoDate() ? 'Schedule the move' : 'Move into this job'}</button></div>}
      {hr && a.stage === 'Offer' && a.offerStatus === 'Accepted' && !moving && <div className="card" style={{ marginTop: 12 }}><h3>Hire</h3>
        {a.internalApplicant && <p className="small">{a.firstName} works for {a.internalApplicant.company}. Hiring opens a new employment here; end their employment there with an exit (Exits &amp; final dues).</p>}
        <div className="form-grid"><Field label="Employee number *"><input value={hire.employeeNumber} onChange={e => setHire({ ...hire, employeeNumber: e.target.value })} /></Field>
          <Field label="Payroll group"><select value={hire.payrollGroupId || groups.data?.[0]?.id} onChange={e => setHire({ ...hire, payrollGroupId: e.target.value })}>{groups.data?.map(g => <option key={g.id} value={g.id}>{g.name}</option>)}</select></Field>
          <Field label="Reports to"><select value={hire.reportingManagerId} onChange={e => setHire({ ...hire, reportingManagerId: e.target.value })}><option value="">—</option>{emps.data?.map(e => <option key={e.id} value={e.id}>{e.employeeNumber} {e.fullName}</option>)}</select></Field>
          <Field label="Probation (months, max 12 incl. extension — s.42)"><input type="number" min={0} max={12} value={hire.probationMonths} onChange={e => setHire({ ...hire, probationMonths: Number(e.target.value) })} /></Field></div>
        <button className="btn primary" disabled={!hire.employeeNumber || doHire.isPending} onClick={() => doHire.mutate()}>Create employee &amp; onboarding</button></div>}
      {a.hiredEmployeeId && !a.isInternal && <div className="alert ok">Hired. Complete the onboarding checklist and statutory details on the employee record.</div>}
      {hr && a.isInternal && <MoveStatus applicationId={a.id} name={a.firstName} onChange={() => { reload(); qc.invalidateQueries({ queryKey: ['requisitions'] }) }} />}
      {reject && <ReasonDialog title="Reject applicant" label="Reason (internal, never sent to the candidate)" required danger confirmLabel="Reject" onClose={() => setReject(false)} onConfirm={t => api.post(`/api/payroll/recruitment/applications/${a.id}/stage`, { stage: 'Rejected', reason: t }).then(() => { setReject(false); reload(); setEmail({ kind: 'Rejection' }) })} />}
      {email && <CandidateEmailDialog applicationId={a.id} kind={email.kind} interviewId={email.interviewId} onClose={() => { setEmail(null); reload() }} />}
    </Modal>
  )
}

function Onboarding() {
  const qc = useQueryClient()
  const [openOnly, setOpenOnly] = useState(true)
  const q = useQuery({ queryKey: ['onboarding', openOnly], queryFn: () => api.get<{ id: string; employee: string; employeeNumber: string; title: string; owner: string; dueDate: string; done: boolean; doneBy?: string }[]>(`/api/payroll/recruitment/onboarding?openOnly=${openOnly}`) })
  const toggle = useMutation({ mutationFn: (id: string) => api.post(`/api/payroll/recruitment/onboarding/${id}/done`), onSuccess: () => qc.invalidateQueries({ queryKey: ['onboarding'] }) })
  const today = isoDate()
  return (
    <div className="card">
      <label className="field inline"><input type="checkbox" checked={openOnly} onChange={e => setOpenOnly(e.target.checked)} /> Open tasks only</label>
      {q.isLoading ? <Loading /> : !q.data?.length ? <Empty>No onboarding tasks.</Empty> : <table><thead><tr><th /><th>Employee</th><th>Task</th><th>Owner</th><th>Due</th></tr></thead>
        <tbody>{q.data.map(t => <tr key={t.id}><td><input type="checkbox" checked={t.done} onChange={() => toggle.mutate(t.id)} aria-label={t.title} /></td><td>{t.employeeNumber} {t.employee}</td><td>{t.title}{t.doneBy && <span className="muted small"> · {t.doneBy}</span>}</td><td>{t.owner}</td><td>{!t.done && t.dueDate < today ? <Badge status="Error">{fmt.date(t.dueDate)}</Badge> : fmt.date(t.dueDate)}</td></tr>)}</tbody></table>}
    </div>
  )
}

type Move = { id: string; jobTitle: string; effectiveFrom: string; status: 'Scheduled' | 'Applied' | 'Cancelled'; appliedAt?: string; cancelledAt?: string; cancelledBy?: string; cancellationReason?: string }

/** An internal applicant's move: waiting for its start date (and can be called off), done, or cancelled. */
function MoveStatus({ applicationId, name, onChange }: { applicationId: string; name: string; onChange: () => void }) {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['moves', applicationId], queryFn: () => api.get<Move[]>(`/api/payroll/recruitment/moves?applicationId=${applicationId}`) })
  const [cancel, setCancel] = useState<Move | null>(null)
  const latest = q.data?.[0]
  if (!latest) return null
  return (
    <>
      {latest.status === 'Scheduled' && <div className="alert info" style={{ marginTop: 12 }}>
        {name} moves to {latest.jobTitle} on {fmt.date(latest.effectiveFrom)}. Their record changes that day; the new salary already applies to pay from then.{' '}
        <button className="btn sm" onClick={() => setCancel(latest)}>Cancel the move</button></div>}
      {latest.status === 'Applied' && <div className="alert ok" style={{ marginTop: 12 }}>{name} moved to {latest.jobTitle} from {fmt.date(latest.effectiveFrom)}. Review their allowances on the employee record.</div>}
      {latest.status === 'Cancelled' && <div className="alert warn" style={{ marginTop: 12 }}>The move to {latest.jobTitle} was cancelled{latest.cancelledBy ? ` by ${latest.cancelledBy}` : ''}: {latest.cancellationReason}</div>}
      {cancel && <ReasonDialog title={`Cancel ${name}'s move`} label="Reason (kept in the audit log)" required danger confirmLabel="Cancel the move" onClose={() => setCancel(null)}
        onConfirm={async r => { await api.post(`/api/payroll/recruitment/moves/${cancel.id}/cancel`, { reason: r }); setCancel(null); qc.invalidateQueries({ queryKey: ['moves', applicationId] }); onChange() }}>
        <p className="small">{name} keeps their current job and salary; the new salary from {fmt.date(cancel.effectiveFrom)} is removed. The application goes back to Offer, so you can reject it or agree a new date.</p>
      </ReasonDialog>}
    </>
  )
}
