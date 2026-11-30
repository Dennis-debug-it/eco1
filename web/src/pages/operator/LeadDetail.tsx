import { useState } from 'react'
import { Link, useNavigate, useParams } from 'react-router-dom'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { PP, useAuth } from '../../lib/auth'
import { Badge, Empty, ErrorBox, Field, Loading, Modal, PageHead } from '../../components/ui'
import { usePlans, type TenantRow } from './shared'
import { LetterEditor, NewLetter, type Letter } from './Letters'
import { isDue, LeadEditor, QuotationEditor, quoteNo, sourceLabel, stageLabel, Stages, type Lead, type Quotation, type Stage } from './crm'

type Detail = {
  lead: Lead
  organisation?: { id: string; name: string; slug: string } | null
  activities: { id: string; kind: string; summary: string; details?: string; occurredAt: string; byName?: string }[]
  quotations: { id: string; number: string; revision: number; status: string; planCode?: string; interval: string; issuedOn: string; validUntil: string; sentAt?: string; total: number | null; currency: string }[]
}

const kindIcon: Record<string, string> = { Note: '📝', Call: '📞', Email: '✉️', Meeting: '🤝', StageChange: '➜', Quotation: '📄' }

export default function LeadDetailPage() {
  const { id = '' } = useParams()
  const { can } = useAuth()
  const money = can(PP.BillingRead)
  const quotes = can(PP.QuotesManage)
  const qc = useQueryClient()
  const navigate = useNavigate()
  const q = useQuery({ queryKey: ['crm-lead', id], queryFn: () => api.get<Detail>(`/api/platform/crm/leads/${id}`) })
  const refresh = () => { qc.invalidateQueries({ queryKey: ['crm-lead', id] }); qc.invalidateQueries({ queryKey: ['crm-leads'] }); qc.invalidateQueries({ queryKey: ['crm-summary'] }); qc.invalidateQueries({ queryKey: ['crm-quotations'] }) }
  const [editing, setEditing] = useState(false)
  const [moving, setMoving] = useState<Stage | null>(null)
  const [quoting, setQuoting] = useState(false)
  const [openQuote, setOpenQuote] = useState<string | null>(null)
  const [writing, setWriting] = useState(false)
  const [openLetter, setOpenLetter] = useState<string | null>(null)
  const letters = useQuery({ queryKey: ['letters', id], queryFn: () => api.get<Letter[]>(`/api/platform/documents/letters?leadId=${id}`) })
  const remove = useMutation({ mutationFn: () => api.del(`/api/platform/crm/leads/${id}`), onSuccess: () => { refresh(); navigate('/operator/crm/leads') } })
  if (q.isLoading) return <Loading />
  if (!q.data) return <ErrorBox error={q.error} />
  const { lead, organisation, activities, quotations } = q.data
  const open = lead.stage !== 'Won' && lead.stage !== 'Lost'
  return (
    <>
      <PageHead title={lead.company} sub={<><Link to="/operator/crm/leads">Leads</Link> · {sourceLabel(lead.source)} · added {fmt.date(lead.createdAt)}</>}>
        <button className="btn" onClick={() => setEditing(true)}>Edit</button>
        <button className="btn" onClick={() => setWriting(true)}>Write a letter</button>
        {quotes && open && <button className="btn primary" onClick={() => setQuoting(true)}>New quotation</button>}
      </PageHead>
      <ErrorBox error={remove.error} />

      <div className="card pipeline" role="group" aria-label="Move to stage">
        {Stages.map(st => (
          <button key={st} className={`stage${lead.stage === st ? ' active' : ''}`} aria-pressed={lead.stage === st} disabled={lead.stage === st} onClick={() => setMoving(st)}>
            <span className="l">{stageLabel(st)}</span>
          </button>
        ))}
      </div>
      {lead.stage === 'Lost' && lead.lostReason && <div className="alert">Lost: {lead.lostReason}</div>}
      {lead.stage === 'Won' && <div className="alert ok">Won{lead.closedAt && ` on ${fmt.date(lead.closedAt)}`}.{' '}
        {organisation ? <>Customer: <Link to={`/operator/organisations/${organisation.id}`}>{organisation.name}</Link></> : <>No organisation is linked yet.{can(PP.TenantsManage) && <> <button className="btn sm" onClick={() => setMoving('Won')}>Open their organisation</button></>}</>}
      </div>}

      <div className="grid c2" style={{ alignItems: 'start' }}>
        <div>
          <div className="card">
            <h3>Contact</h3>
            <dl className="kv">
              <dt>Person</dt><dd>{lead.contactName ?? '—'}{lead.contactTitle && <span className="muted"> · {lead.contactTitle}</span>}</dd>
              <dt>Email</dt><dd>{lead.email ? <a href={`mailto:${lead.email}`}>{lead.email}</a> : '—'}</dd>
              <dt>Phone</dt><dd>{lead.phone ? <a href={`tel:${lead.phone}`}>{lead.phone}</a> : '—'}</dd>
              <dt>Employees</dt><dd>{lead.employees ? fmt.int(lead.employees) : '—'}</dd>
              <dt>Industry</dt><dd>{lead.industry ?? '—'}</dd>
              <dt>Location</dt><dd>{lead.location ?? '—'}</dd>
              <dt>Plan</dt><dd>{lead.interestedPlanCode ?? '—'}</dd>
              {money && <><dt>Expected</dt><dd>{lead.estimatedMonthlyValue != null ? `${fmt.money(lead.estimatedMonthlyValue)} a month` : '—'}</dd></>}
              <dt>Owner</dt><dd>{lead.ownerName ?? <span className="muted">Unassigned</span>}</dd>
              <dt>Follow up</dt><dd>{lead.nextFollowUpOn ? <span className={isDue(lead.nextFollowUpOn) ? 'due' : undefined}>{fmt.date(lead.nextFollowUpOn)}</span> : '—'}</dd>
            </dl>
            {lead.notes && <p className="small" style={{ whiteSpace: 'pre-wrap' }}>{lead.notes}</p>}
            {lead.quotations === 0 && <button className="btn sm danger" disabled={remove.isPending} onClick={() => { if (confirm(`Delete the lead ${lead.company}?`)) remove.mutate() }}>Delete lead</button>}
          </div>

          <div className="card">
            <h3>Quotations</h3>
            {!quotations.length ? <Empty>No quotations yet.</Empty> : <div className="table-wrap"><table>
              <thead><tr><th>Number</th><th>Status</th><th>Valid until</th>{money && <th className="num">Total</th>}</tr></thead>
              <tbody>{quotations.map(x => <tr key={x.id} className={quotes ? 'clickable' : undefined} onClick={() => quotes && setOpenQuote(x.id)}>
                <td><b>{quoteNo(x)}</b><div className="small muted">{x.planCode ?? 'custom'} · {x.interval.toLowerCase()}</div></td>
                <td><Badge status={x.status}>{x.status === 'Withdrawn' ? 'Replaced' : undefined}</Badge>{x.sentAt && <div className="small muted">sent {fmt.date(x.sentAt)}</div>}</td>
                <td>{fmt.date(x.validUntil)}</td>
                {money && <td className="num">{x.total != null ? fmt.money(x.total, x.currency) : '—'}</td>}
              </tr>)}</tbody>
            </table></div>}
          </div>
        </div>

        <div>
          <LogActivity lead={lead} onDone={refresh} />
          {!!letters.data?.length && <div className="card">
            <h3>Letters</h3>
            <ul className="plain-list">{letters.data.map(l => <li key={l.id}><a href="#" onClick={e => { e.preventDefault(); setOpenLetter(l.id) }}>{l.title}</a> <span className="small muted">{l.number} · {l.status === 'Sent' ? `sent ${fmt.date(l.sentAt)}` : 'draft'}</span></li>)}</ul>
          </div>}
          <div className="card">
            <h3>Timeline</h3>
            {!activities.length ? <Empty>Nothing recorded yet.</Empty> : <ol className="timeline">
              {activities.map(a => <li key={a.id}>
                <span className="ico" aria-hidden>{kindIcon[a.kind] ?? '•'}</span>
                <div>
                  <div><b>{a.summary}</b></div>
                  {a.details && <div className="small" style={{ whiteSpace: 'pre-wrap' }}>{a.details}</div>}
                  <div className="small muted">{fmt.dateTime(a.occurredAt)}{a.byName && ` · ${a.byName}`}</div>
                </div>
              </li>)}
            </ol>}
          </div>
        </div>
      </div>

      {editing && <LeadEditor lead={lead} money={money} onClose={() => setEditing(false)} onSaved={() => { setEditing(false); refresh() }} />}
      {moving && <MoveStage lead={lead} to={moving} onClose={() => setMoving(null)} onDone={() => { setMoving(null); refresh() }} />}
      {quoting && <NewQuotation lead={lead} onClose={() => setQuoting(false)} onCreated={qid => { setQuoting(false); refresh(); setOpenQuote(qid) }} />}
      {writing && <NewLetter leadId={lead.id} onClose={() => setWriting(false)} onCreated={lid => { setWriting(false); letters.refetch(); setOpenLetter(lid) }} />}
      {openLetter && <LetterEditor id={openLetter} onClose={() => setOpenLetter(null)} onChanged={() => { letters.refetch(); refresh() }} />}
      {openQuote && <QuotationPanel id={openQuote} onClose={() => setOpenQuote(null)} onChanged={refresh} onOpen={setOpenQuote} />}
    </>
  )
}

function LogActivity({ lead, onDone }: { lead: Lead; onDone: () => void }) {
  const [kind, setKind] = useState<'Note' | 'Call' | 'Meeting' | 'Email'>('Call')
  const [send, setSend] = useState(false)
  const [f, setF] = useState({ summary: '', details: '', nextFollowUpOn: '' })
  const save = useMutation({
    mutationFn: () => api.post(`/api/platform/crm/leads/${lead.id}/activities`, { kind, summary: f.summary, details: f.details || null, send: kind === 'Email' && send, nextFollowUpOn: f.nextFollowUpOn || null }),
    onSuccess: () => { setF({ summary: '', details: '', nextFollowUpOn: '' }); setSend(false); onDone() },
  })
  const sending = kind === 'Email' && send
  return (
    <div className="card">
      <h3>Record</h3>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        <div className="seg" role="radiogroup" aria-label="What happened" style={{ marginBottom: 10 }}>
          {(['Call', 'Meeting', 'Email', 'Note'] as const).map(k => <button type="button" key={k} role="radio" aria-checked={kind === k} className={`btn sm${kind === k ? ' primary' : ''}`} onClick={() => setKind(k)}>{k}</button>)}
        </div>
        {kind === 'Email' && <label className="small" style={{ display: 'block', marginBottom: 8 }}>
          <input type="checkbox" checked={send} disabled={!lead.email} onChange={e => setSend(e.target.checked)} /> Send this email to {lead.email ?? 'the contact (add their email first)'} now
        </label>}
        <Field label={sending ? 'Subject' : 'Summary'}><input required maxLength={300} value={f.summary} onChange={e => setF({ ...f, summary: e.target.value })} placeholder={sending ? `Ecosys Payroll for ${lead.company}` : kind === 'Call' ? 'e.g. Discussed payroll for 120 staff; wants a demo' : ''} /></Field>
        <Field label={sending ? 'Message' : 'Details'}><textarea rows={sending ? 6 : 3} required={sending} value={f.details} onChange={e => setF({ ...f, details: e.target.value })} /></Field>
        {lead.stage !== 'Won' && lead.stage !== 'Lost' && <Field label="Next follow-up"><input type="date" value={f.nextFollowUpOn} onChange={e => setF({ ...f, nextFollowUpOn: e.target.value })} /></Field>}
        <button className="btn primary" disabled={save.isPending}>{sending ? 'Send email' : 'Save'}</button>
      </form>
    </div>
  )
}

function MoveStage({ lead, to, onClose, onDone }: { lead: Lead; to: Stage; onClose: () => void; onDone: () => void }) {
  const { can } = useAuth()
  const canOpen = can(PP.TenantsManage) && !lead.organisationId
  const [mode, setMode] = useState<'open' | 'link'>(to === 'Won' && canOpen ? 'open' : 'link')
  const [note, setNote] = useState('')
  const [lostReason, setLostReason] = useState('')
  const [organisationId, setOrganisationId] = useState(lead.organisationId ?? '')
  const plans = usePlans(to === 'Won')
  const slugOf = (n: string) => n.toLowerCase().replace(/\b(ltd|limited|plc|llc|inc)\b/g, '').replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '').slice(0, 40)
  const [o, setO] = useState({ organisationName: lead.company, slug: slugOf(lead.company), kraPin: '', adminName: lead.contactName ?? '', adminEmail: lead.email ?? '', planCode: lead.interestedPlanCode ?? '', trial: true })
  const tenants = useQuery({ queryKey: ['platform-tenants', '', ''], queryFn: () => api.get<TenantRow[]>('/api/platform/tenants?status=&q='), enabled: to === 'Won' && mode === 'link' })
  const save = useMutation({
    mutationFn: () => to === 'Won' && mode === 'open'
      ? api.post<{ adminEmail: string }>(`/api/platform/crm/leads/${lead.id}/convert`, { ...o, planCode: o.planCode || null, note: note || null })
      : api.post(`/api/platform/crm/leads/${lead.id}/stage`, { stage: to, note: note || null, lostReason: lostReason || null, organisationId: organisationId || null }),
    onSuccess: () => { if (!(to === 'Won' && mode === 'open')) onDone() },
  })
  const opened = to === 'Won' && mode === 'open' && save.isSuccess
  if (opened) return (
    <Modal title="Organisation opened" onClose={onDone}>
      <p>{o.organisationName} is ready with the organisation code <b className="mono">{o.slug}</b>. We emailed {o.adminEmail} a link to choose their password; it works once, for 3 days.</p>
      <button className="btn primary" onClick={onDone}>Done</button>
    </Modal>
  )
  const t = (k: keyof typeof o) => ({ value: String(o[k]), onChange: (e: { target: { value: string } }) => setO({ ...o, [k]: e.target.value }) })
  return (
    <Modal title={`Move to ${stageLabel(to)}`} onClose={onClose} width={to === 'Won' ? 680 : undefined}>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        {to === 'Lost' && <Field label="Why was it lost?">
          <input required list="lost-reasons" value={lostReason} onChange={e => setLostReason(e.target.value)} />
          <datalist id="lost-reasons">{['Price', 'Chose a competitor', 'Stayed with spreadsheets', 'No budget this year', 'No response', 'Missing feature'].map(r => <option key={r} value={r} />)}</datalist>
        </Field>}
        {to === 'Won' && canOpen && <div className="seg" role="radiogroup" aria-label="Their organisation" style={{ marginBottom: 12 }}>
          <button type="button" role="radio" aria-checked={mode === 'open'} className={`btn sm${mode === 'open' ? ' primary' : ''}`} onClick={() => setMode('open')}>Open their organisation now</button>
          <button type="button" role="radio" aria-checked={mode === 'link'} className={`btn sm${mode === 'link' ? ' primary' : ''}`} onClick={() => setMode('link')}>Link an existing one</button>
        </div>}
        {to === 'Won' && mode === 'open' && <>
          <div className="form-grid">
            <Field label="Organisation name"><input required {...t('organisationName')} /></Field>
            <Field label="Organisation code (for signing in)"><input required pattern="[a-z0-9][a-z0-9\-]{1,38}[a-z0-9]" value={o.slug} onChange={e => setO({ ...o, slug: e.target.value.toLowerCase() })} /></Field>
            <Field label="Employer KRA PIN"><input required placeholder="P051234567A" value={o.kraPin} onChange={e => setO({ ...o, kraPin: e.target.value.toUpperCase() })} /></Field>
            <Field label="Plan">
              <select {...t('planCode')}><option value="">None (operator-managed, not billed)</option>{plans.data?.filter(p => p.plan.isActive).map(p => <option key={p.plan.code} value={p.plan.code}>{p.plan.name}</option>)}</select>
            </Field>
            {o.planCode && <Field label="Start"><select value={o.trial ? 'trial' : 'now'} onChange={e => setO({ ...o, trial: e.target.value === 'trial' })}><option value="trial">With a free trial</option><option value="now">Billing from today</option></select></Field>}
            <Field label="Administrator"><input required {...t('adminName')} /></Field>
            <Field label="Administrator's email"><input required type="email" {...t('adminEmail')} /></Field>
          </div>
          <p className="small muted">They get an email with a single-use link to choose their password. You never see it.</p>
        </>}
        {to === 'Won' && mode === 'link' && <Field label="Their organisation on the platform (optional)">
          <select value={organisationId} onChange={e => setOrganisationId(e.target.value)}>
            <option value="">Not opened yet</option>
            {tenants.data?.map(x => <option key={x.id} value={x.id}>{x.name}</option>)}
          </select>
        </Field>}
        <Field label="Note (optional)"><input value={note} onChange={e => setNote(e.target.value)} /></Field>
        <div className="actions"><button className="btn primary" disabled={save.isPending}>{to === 'Won' && mode === 'open' ? 'Open organisation and mark won' : 'Move'}</button><button type="button" className="btn" onClick={onClose}>Cancel</button></div>
      </form>
    </Modal>
  )
}

function NewQuotation({ lead, onClose, onCreated }: { lead: Lead; onClose: () => void; onCreated: (id: string) => void }) {
  const plans = usePlans()
  const [f, setF] = useState({ planCode: lead.interestedPlanCode ?? '', interval: 'Monthly', employees: lead.employees?.toString() ?? '' })
  const plan = plans.data?.find(p => p.plan.code === f.planCode)?.plan
  const save = useMutation({
    mutationFn: () => api.post<Quotation>(`/api/platform/crm/leads/${lead.id}/quotations`, { planCode: f.planCode || null, interval: f.interval, employees: f.employees ? Number(f.employees) : null }),
    onSuccess: q => onCreated(q.id),
  })
  return (
    <Modal title={`Quotation for ${lead.company}`} onClose={onClose}>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        <p className="small muted" style={{ marginTop: 0 }}>Starts from the price list. You can then change lines, add an onboarding fee or a discount before sending.</p>
        <div className="form-grid">
          <Field label="Plan">
            <select value={f.planCode} onChange={e => setF({ ...f, planCode: e.target.value })}>
              <option value="">Blank quotation</option>
              {plans.data?.filter(p => p.plan.isActive).map(p => <option key={p.plan.code} value={p.plan.code}>{p.plan.name}</option>)}
            </select>
          </Field>
          {f.planCode && <Field label="Billed">
            <select value={f.interval} onChange={e => setF({ ...f, interval: e.target.value })}>
              <option value="Monthly">Monthly</option>
              {plan?.quarterlyDiscountPercent != null && <option value="Quarterly">Quarterly ({plan.quarterlyDiscountPercent}% off)</option>}
              {plan?.annualDiscountPercent != null && <option value="Annual">Annually ({plan.annualDiscountPercent}% off)</option>}
            </select>
          </Field>}
          {f.planCode && <Field label="Employees"><input type="number" min="1" value={f.employees} onChange={e => setF({ ...f, employees: e.target.value })} placeholder={plan ? String(plan.includedEmployees) : ''} /></Field>}
        </div>
        <div className="actions"><button className="btn primary" disabled={save.isPending}>Create draft</button><button type="button" className="btn" onClick={onClose}>Cancel</button></div>
      </form>
    </Modal>
  )
}

/** One quotation: its lines and totals, and what can be done with it at its stage. */
export function QuotationPanel({ id, onClose, onChanged, onOpen }: { id: string; onClose: () => void; onChanged: () => void; onOpen: (id: string) => void }) {
  const q = useQuery({ queryKey: ['crm-quotation', id], queryFn: () => api.get<Quotation>(`/api/platform/crm/quotations/${id}`) })
  const qc = useQueryClient()
  const [editing, setEditing] = useState(false)
  const [message, setMessage] = useState('')
  const [confirmSend, setConfirmSend] = useState(false)
  const done = () => { qc.invalidateQueries({ queryKey: ['crm-quotation', id] }); onChanged() }
  const act = useMutation({
    mutationFn: ({ action, body }: { action: string; body?: unknown }) =>
      action === 'delete' ? api.del(`/api/platform/crm/quotations/${id}`) : api.post<Quotation>(`/api/platform/crm/quotations/${id}/${action}`, body ?? {}),
    onSuccess: (r, v) => {
      done(); setConfirmSend(false)
      if (v.action === 'revise' && r && typeof r === 'object' && 'id' in r) onOpen((r as Quotation).id)
      if (v.action === 'delete') onClose()
    },
  })
  const x = q.data
  return (
    <Modal title={x ? `Quotation ${quoteNo(x)}` : 'Quotation'} onClose={onClose} width={760}>
      <ErrorBox error={q.error ?? act.error} />
      {!x ? <Loading /> : <>
        <div style={{ display: 'flex', gap: 10, alignItems: 'center', flexWrap: 'wrap', marginBottom: 8 }}>
          <Badge status={x.status}>{x.status === 'Withdrawn' ? 'Replaced' : undefined}</Badge><span className="small muted">{x.company} · issued {fmt.date(x.issuedOn)} · valid until {fmt.date(x.validUntil)}</span>
        </div>
        {x.sentAt && <p className="small muted" style={{ marginTop: 0 }}>Sent {fmt.dateTime(x.sentAt)} by {x.sentBy} to {x.customerEmail}.{x.decisionNote && ` Note: ${x.decisionNote}`}</p>}
        <div className="table-wrap"><table>
          <thead><tr><th>Description</th><th className="num">Qty</th><th className="num">Unit price</th><th className="num">Amount</th></tr></thead>
          <tbody>{x.lines.map((l, i) => <tr key={i}><td style={{ whiteSpace: 'normal' }}>{l.description}</td><td className="num">{l.quantity}</td><td className="num">{fmt.money(l.unitPrice, x.currency)}</td><td className="num">{fmt.money(l.amount, x.currency)}</td></tr>)}</tbody>
          <tfoot>
            <tr><td colSpan={3} className="num">Subtotal</td><td className="num">{fmt.money(x.subtotal, x.currency)}</td></tr>
            <tr><td colSpan={3} className="num">VAT {(x.vatRate * 100).toFixed(0)}%</td><td className="num">{fmt.money(x.vat, x.currency)}</td></tr>
            <tr><td colSpan={3} className="num"><b>Total</b></td><td className="num"><b>{fmt.money(x.total, x.currency)}</b></td></tr>
          </tfoot>
        </table></div>
        {x.notes && <p className="small" style={{ whiteSpace: 'pre-wrap' }}>{x.notes}</p>}
        {confirmSend && <div className="card" style={{ background: 'var(--surface-2)' }}>
          <Field label={`Message to ${x.customerEmail ?? 'the contact'} (optional)`}><textarea rows={3} value={message} onChange={e => setMessage(e.target.value)} placeholder="Thank you for your time today. As discussed, please find our quotation attached." /></Field>
          <div className="actions">
            <button className="btn primary" disabled={act.isPending} onClick={() => act.mutate({ action: 'send', body: { message: message || null } })}>Send with PDF attached</button>
            <button className="btn" onClick={() => setConfirmSend(false)}>Cancel</button>
          </div>
        </div>}
        {!confirmSend && <div className="actions" style={{ marginTop: 12 }}>
          <button className="btn" onClick={() => api.preview(`/api/platform/crm/quotations/${x.id}/pdf`)}>View PDF</button>
          {x.status === 'Draft' && <>
            <button className="btn" onClick={() => setEditing(true)}>Edit</button>
            <button className="btn primary" disabled={!x.customerEmail} title={x.customerEmail ? undefined : 'Add an email address first'} onClick={() => setConfirmSend(true)}>Send…</button>
            <button className="btn danger" disabled={act.isPending} onClick={() => { if (confirm('Delete this draft?')) act.mutate({ action: 'delete' }) }}>Delete draft</button>
          </>}
          {(x.status === 'Sent' || x.status === 'Expired') && <>
            <button className="btn primary" disabled={act.isPending} onClick={() => act.mutate({ action: 'outcome', body: { accepted: true } })}>Accepted</button>
            <button className="btn" disabled={act.isPending} onClick={() => { const note = prompt('Why did they decline? (optional)'); if (note !== null) act.mutate({ action: 'outcome', body: { accepted: false, note } }) }}>Declined</button>
          </>}
          {(x.status === 'Sent' || x.status === 'Expired' || x.status === 'Declined') && <button className="btn" disabled={act.isPending} onClick={() => act.mutate({ action: 'revise' })}>Revise</button>}
        </div>}
        {editing && <QuotationEditor q={x} onClose={() => setEditing(false)} onSaved={() => { setEditing(false); done() }} />}
      </>}
    </Modal>
  )
}
