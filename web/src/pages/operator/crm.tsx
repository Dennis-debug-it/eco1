import { useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { ErrorBox, Field, Modal } from '../../components/ui'
import { usePlans } from './shared'

export const Stages = ['New', 'Contacted', 'Qualified', 'Proposal', 'Negotiation', 'Won', 'Lost'] as const
export type Stage = typeof Stages[number]
export const stageLabel = (s: string) => s === 'Proposal' ? 'Proposal sent' : s
export const Sources = ['Website', 'Referral', 'Event', 'Outbound', 'Partner', 'Signup', 'Other'] as const
export const sourceLabel = (s: string) => s === 'Signup' ? 'Self sign-up' : s

export type Lead = {
  id: string; company: string; contactName?: string; contactTitle?: string; email?: string; phone?: string; industry?: string; location?: string; employees?: number
  source: string; stage: Stage; interestedPlanCode?: string; estimatedMonthlyValue: number | null; ownerId?: string; ownerName?: string; nextFollowUpOn?: string
  notes?: string; lostReason?: string; closedAt?: string; organisationId?: string; createdAt: string; lastActivityAt: string; quotations: number
}
export type QuotationLine = { description: string; quantity: number; unitPrice: number; amount?: number }
export type Quotation = {
  id: string; number: string; revision: number; revisesId?: string; leadId: string; company?: string; status: string; currency: string; planCode?: string; interval: string
  lines: QuotationLine[]; subtotal: number; vatRate: number; vat: number; total: number; issuedOn: string; validUntil: string; notes?: string
  customerName?: string; customerEmail?: string; sentAt?: string; sentBy?: string; decidedAt?: string; decisionNote?: string
}

export const quoteNo = (q: { number: string; revision: number }) => q.revision > 0 ? `${q.number} rev. ${q.revision}` : q.number
export const today = () => new Date().toISOString().slice(0, 10)
export const isDue = (d?: string) => !!d && d <= today()

export const useOwners = () => useQuery({ queryKey: ['crm-owners'], queryFn: () => api.get<{ id: string; name: string }[]>('/api/platform/crm/owners'), staleTime: 60_000 })

/** Adds or edits a lead. The expected value is shown (and saved) only for operators with billing rights. */
export function LeadEditor({ lead, money, onClose, onSaved }: { lead: Lead | null; money: boolean; onClose: () => void; onSaved: (id: string) => void }) {
  const owners = useOwners()
  const plans = usePlans()
  const [f, setF] = useState({
    company: lead?.company ?? '', contactName: lead?.contactName ?? '', contactTitle: lead?.contactTitle ?? '', email: lead?.email ?? '', phone: lead?.phone ?? '',
    industry: lead?.industry ?? '', location: lead?.location ?? '', employees: lead?.employees?.toString() ?? '', source: lead?.source ?? 'Website',
    interestedPlanCode: lead?.interestedPlanCode ?? '', estimatedMonthlyValue: lead?.estimatedMonthlyValue?.toString() ?? '', ownerId: lead?.ownerId ?? '',
    nextFollowUpOn: lead?.nextFollowUpOn ?? '', notes: lead?.notes ?? '',
  })
  const save = useMutation({
    mutationFn: () => {
      const body = {
        ...f, employees: f.employees ? Number(f.employees) : null, estimatedMonthlyValue: f.estimatedMonthlyValue ? Number(f.estimatedMonthlyValue) : null,
        ownerId: f.ownerId || null, nextFollowUpOn: f.nextFollowUpOn || null, interestedPlanCode: f.interestedPlanCode || null,
      }
      return lead ? api.put(`/api/platform/crm/leads/${lead.id}`, body).then(() => lead.id) : api.post<{ id: string }>('/api/platform/crm/leads', body).then(r => r.id)
    },
    onSuccess: onSaved,
  })
  const t = (k: keyof typeof f) => ({ value: f[k], onChange: (e: { target: { value: string } }) => setF({ ...f, [k]: e.target.value }) })
  return (
    <Modal title={lead ? `Edit ${lead.company}` : 'New lead'} onClose={onClose} width={720}>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        <div className="form-grid">
          <Field label="Company"><input required {...t('company')} autoFocus /></Field>
          <Field label="Employees (about)"><input type="number" min="1" {...t('employees')} /></Field>
          <Field label="Contact person"><input {...t('contactName')} /></Field>
          <Field label="Their role"><input placeholder="e.g. HR manager" {...t('contactTitle')} /></Field>
          <Field label="Email"><input type="email" {...t('email')} /></Field>
          <Field label="Phone"><input type="tel" placeholder="+254…" {...t('phone')} /></Field>
          <Field label="Industry"><input {...t('industry')} /></Field>
          <Field label="Location"><input placeholder="e.g. Nairobi" {...t('location')} /></Field>
          <Field label="Source"><select {...t('source')}>{Sources.map(s => <option key={s} value={s}>{sourceLabel(s)}</option>)}</select></Field>
          <Field label="Interested in plan">
            <select {...t('interestedPlanCode')}><option value="">Not yet known</option>{plans.data?.filter(p => p.plan.isActive).map(p => <option key={p.plan.code} value={p.plan.code}>{p.plan.name}</option>)}</select>
          </Field>
          <Field label="Owner">
            <select {...t('ownerId')}><option value="">Unassigned</option>{owners.data?.map(o => <option key={o.id} value={o.id}>{o.name}</option>)}</select>
          </Field>
          <Field label="Next follow-up"><input type="date" {...t('nextFollowUpOn')} /></Field>
          {money && <Field label="Expected monthly value (KES, ex VAT)"><input type="number" min="0" step="any" {...t('estimatedMonthlyValue')} /></Field>}
        </div>
        <Field label="Notes"><textarea rows={3} {...t('notes')} /></Field>
        <div className="actions"><button className="btn primary" disabled={save.isPending}>{lead ? 'Save' : 'Add lead'}</button><button type="button" className="btn" onClick={onClose}>Cancel</button></div>
      </form>
    </Modal>
  )
}

/** Edits a draft quotation's lines, validity and notes. Totals are worked out by the server. */
export function QuotationEditor({ q, onClose, onSaved }: { q: Quotation; onClose: () => void; onSaved: () => void }) {
  const [lines, setLines] = useState<QuotationLine[]>(q.lines.map(l => ({ description: l.description, quantity: l.quantity, unitPrice: l.unitPrice })))
  const [f, setF] = useState({ validUntil: q.validUntil, notes: q.notes ?? '', customerName: q.customerName ?? '', customerEmail: q.customerEmail ?? '' })
  const save = useMutation({ mutationFn: () => api.put<Quotation>(`/api/platform/crm/quotations/${q.id}`, { ...f, lines }), onSuccess: onSaved })
  const set = (i: number, patch: Partial<QuotationLine>) => setLines(lines.map((l, j) => j === i ? { ...l, ...patch } : l))
  const subtotal = lines.reduce((s, l) => s + Math.round((Number(l.quantity) || 0) * (Number(l.unitPrice) || 0) * 100) / 100, 0)
  const vat = Math.round(subtotal * q.vatRate * 100) / 100
  return (
    <Modal title={`Quotation ${quoteNo(q)}`} onClose={onClose} width={820}>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        <div className="table-wrap"><table>
          <thead><tr><th>Description</th><th className="num" style={{ width: 90 }}>Qty</th><th className="num" style={{ width: 130 }}>Unit price</th><th className="num">Amount</th><th /></tr></thead>
          <tbody>
            {lines.map((l, i) => <tr key={i}>
              <td><input required value={l.description} onChange={e => set(i, { description: e.target.value })} style={{ width: '100%' }} /></td>
              <td><input type="number" step="any" min="0.01" required value={l.quantity} onChange={e => set(i, { quantity: Number(e.target.value) })} style={{ width: 80, textAlign: 'right' }} /></td>
              <td><input type="number" step="any" required value={l.unitPrice} onChange={e => set(i, { unitPrice: Number(e.target.value) })} style={{ width: 120, textAlign: 'right' }} /></td>
              <td className="num">{fmt.money((Number(l.quantity) || 0) * (Number(l.unitPrice) || 0), q.currency)}</td>
              <td><button type="button" className="btn sm" aria-label="Remove line" onClick={() => setLines(lines.filter((_, j) => j !== i))}>✕</button></td>
            </tr>)}
            <tr><td colSpan={5}>
              <button type="button" className="btn sm" onClick={() => setLines([...lines, { description: '', quantity: 1, unitPrice: 0 }])}>Add line</button>{' '}
              <button type="button" className="btn sm" onClick={() => setLines([...lines, { description: 'Onboarding, data migration and training', quantity: 1, unitPrice: 0 }])}>Add onboarding fee</button>{' '}
              <button type="button" className="btn sm" onClick={() => setLines([...lines, { description: 'Discount', quantity: 1, unitPrice: -0 }])}>Add discount</button>
            </td></tr>
          </tbody>
          <tfoot>
            <tr><td colSpan={3} className="num">Subtotal</td><td className="num">{fmt.money(subtotal, q.currency)}</td><td /></tr>
            <tr><td colSpan={3} className="num">VAT {(q.vatRate * 100).toFixed(0)}%</td><td className="num">{fmt.money(vat, q.currency)}</td><td /></tr>
            <tr><td colSpan={3} className="num"><b>Total</b></td><td className="num"><b>{fmt.money(subtotal + vat, q.currency)}</b></td><td /></tr>
          </tfoot>
        </table></div>
        <p className="small muted">A discount is a line with a negative unit price. VAT is the rate in force on the day the quotation is sent.</p>
        <div className="form-grid">
          <Field label="Valid until"><input type="date" required min={today()} value={f.validUntil} onChange={e => setF({ ...f, validUntil: e.target.value })} /></Field>
          <Field label="Addressed to"><input value={f.customerName} onChange={e => setF({ ...f, customerName: e.target.value })} /></Field>
          <Field label="Send to (email)"><input type="email" value={f.customerEmail} onChange={e => setF({ ...f, customerEmail: e.target.value })} /></Field>
        </div>
        <Field label="Notes on the quotation"><textarea rows={3} value={f.notes} onChange={e => setF({ ...f, notes: e.target.value })} placeholder="e.g. Includes two on-site training sessions in Nairobi." /></Field>
        <div className="actions"><button className="btn primary" disabled={save.isPending || lines.length === 0}>Save draft</button><button type="button" className="btn" onClick={onClose}>Cancel</button></div>
      </form>
    </Modal>
  )
}
