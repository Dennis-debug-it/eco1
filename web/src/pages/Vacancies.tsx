import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../lib/api'
import { Badge, Empty, ErrorBox, Field, Loading, Modal, PageHead } from '../components/ui'

type Vacancy = {
  id: string; title: string; company?: string; department?: string; location?: string; employmentType: string; description?: string; closingDate?: string
  openings: number; publishedAt?: string; internalOnly: boolean; minimumMonthsInPost?: number; salaryMin?: number; salaryMax?: number
  canApply: boolean; ineligibleReason?: string; application?: { id: string; createdAt: string; status: string } | null
}
type MyApplication = { id: string; jobRequisitionId: string; job?: string; createdAt: string; status: string; canWithdraw: boolean }

const tone = (status: string) => status === 'Successful' ? 'Active' : status === 'Not taken forward' ? 'Cancelled' : status === 'Withdrawn' ? 'Withdrawn' : status === 'Offer' ? 'Accepted' : 'Pending'

/** The internal vacancies board: jobs open to this employee, and their own applications. */
export default function VacanciesPage() {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['vacancies'], queryFn: () => api.get<{ vacancies: Vacancy[]; applications: MyApplication[] }>('/api/payroll/recruitment/vacancies') })
  const [open, setOpen] = useState<Vacancy | null>(null)
  const [done, setDone] = useState<string | null>(null)
  const withdraw = useMutation({ mutationFn: (id: string) => api.post(`/api/payroll/recruitment/vacancies/applications/${id}/withdraw`), onSuccess: () => qc.invalidateQueries({ queryKey: ['vacancies'] }) })
  const vacancies = q.data?.vacancies ?? []
  return (
    <>
      <PageHead title="Vacancies" sub="Jobs open to staff. Apply with your employee record: HR already has your details." />
      <ErrorBox error={q.error ?? withdraw.error} />
      {done && <div className="alert ok">{done}</div>}
      {q.isLoading ? <Loading /> : <div className="grid c2">
        <div className="card" style={{ gridColumn: '1 / -1' }}>
          <h2>Open jobs</h2>
          {!vacancies.length ? <Empty>No jobs are open to you right now. New internal vacancies appear here.</Empty> :
            <div className="table-wrap"><table><thead><tr><th>Job</th><th>Where</th><th>Closes</th><th /></tr></thead>
              <tbody>{vacancies.map(v => <tr key={v.id} className="clickable" onClick={() => setOpen(v)}>
                <td><b>{v.title}</b>{v.internalOnly && <> <Badge status="Open">Staff only</Badge></>}<div className="small muted">{[v.employmentType, v.openings > 1 ? `${v.openings} openings` : null].filter(Boolean).join(' · ')}</div></td>
                <td className="small">{[v.company, v.department, v.location].filter(Boolean).join(' · ') || '—'}</td>
                <td>{fmt.date(v.closingDate)}</td>
                <td>{v.application ? <Badge status={tone(v.application.status)}>{v.application.status}</Badge> : v.canApply ? <button className="btn sm primary" onClick={e => { e.stopPropagation(); setOpen(v) }}>View &amp; apply</button> : <span className="small muted">Not yet eligible</span>}</td>
              </tr>)}</tbody></table></div>}
        </div>
        <div className="card" style={{ gridColumn: '1 / -1' }}>
          <h2>My applications</h2>
          {!q.data?.applications.length ? <Empty>You haven't applied for anything yet.</Empty> :
            <table><thead><tr><th>Job</th><th>Applied</th><th>Status</th><th /></tr></thead>
              <tbody>{q.data.applications.map(a => <tr key={a.id}><td>{a.job ?? '—'}</td><td>{fmt.date(a.createdAt)}</td><td><Badge status={tone(a.status)}>{a.status}</Badge></td>
                <td>{a.canWithdraw && <button className="btn sm" disabled={withdraw.isPending} onClick={() => { if (confirm(`Withdraw your application for ${a.job}?`)) withdraw.mutate(a.id) }}>Withdraw</button>}</td></tr>)}</tbody></table>}
          <p className="small muted">HR contacts you about next steps. Your application stays between you and HR, unless your organisation has chosen to tell line managers; you'll see a note when you apply if it has.</p>
        </div>
      </div>}
      {open && <VacancyDialog v={open} onClose={() => setOpen(null)} onApplied={msg => { setOpen(null); setDone(msg); qc.invalidateQueries({ queryKey: ['vacancies'] }) }} />}
    </>
  )
}

function VacancyDialog({ v, onClose, onApplied }: { v: Vacancy; onClose: () => void; onApplied: (message: string) => void }) {
  const [note, setNote] = useState('')
  const apply = useMutation({
    mutationFn: () => api.post<{ managerNotified: boolean }>(`/api/payroll/recruitment/vacancies/${v.id}/apply`, { coverNote: note || null }),
    onSuccess: r => onApplied(`You've applied for ${v.title}. HR will be in touch.${r.managerNotified ? ' Your organisation tells line managers about internal applications, so your manager has been told.' : ''}`),
  })
  return (
    <Modal title={v.title} onClose={onClose} width={720}>
      <ErrorBox error={apply.error} />
      <p className="small muted">{[v.company, v.department, v.location, v.employmentType].filter(Boolean).join(' · ')}{v.closingDate && <> · Apply by <b>{fmt.date(v.closingDate)}</b></>}</p>
      {(v.salaryMin || v.salaryMax) && <p className="small">Salary range: {fmt.int(v.salaryMin)} – {fmt.int(v.salaryMax)}</p>}
      {v.description ? <div style={{ whiteSpace: 'pre-wrap', marginBottom: 12 }}>{v.description}</div> : <p className="muted">No description.</p>}
      {v.application ? <div className="alert info">You applied on {fmt.date(v.application.createdAt)}. Status: {v.application.status}.</div>
        : !v.canApply ? <div className="alert warn">{v.ineligibleReason ?? 'You can’t apply for this job.'}</div>
        : <>
          <Field label="A note for HR (optional)"><textarea rows={4} maxLength={3000} value={note} onChange={e => setNote(e.target.value)} placeholder="Why you're interested, or anything HR should know." /></Field>
          <p className="small muted">HR sees your employee record with your application, so there's no form to fill in. You can withdraw until you're offered the job.</p>
          <div className="actions" style={{ justifyContent: 'flex-end' }}><button className="btn" onClick={onClose}>Cancel</button><button className="btn primary" disabled={apply.isPending} onClick={() => apply.mutate()}>Apply</button></div>
        </>}
    </Modal>
  )
}
