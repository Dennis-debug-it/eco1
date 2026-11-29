import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt, isoDate } from '../../lib/api'
import { PP, useAuth } from '../../lib/auth'
import { featureLabel, priceLine, termLine, usageLine, usageMeters, type PlanView, type UsagePrice } from '../../lib/billing'
import { Badge, Empty, ErrorBox, Field, Loading, Modal, PageHead, ReasonDialog, Tabs } from '../../components/ui'
import { Link } from 'react-router-dom'
import { usePlans, type InvoiceRow } from './shared'

export default function SubscriptionsPage() {
  const { can } = useAuth()
  const [tab, setTab] = useState<'subscriptions' | 'invoices' | 'mpesa' | 'plans'>('subscriptions')
  const qc = useQueryClient()
  const run = useMutation({ mutationFn: () => api.post<Record<string, number>>('/api/platform/billing/run'), onSuccess: () => qc.invalidateQueries() })
  return (
    <>
      <PageHead title="Plans & subscriptions" sub="Invoices, payments and the price list. Billing runs by itself every few hours.">
        {can(PP.BillingManage) && <button className="btn" onClick={() => run.mutate()} disabled={run.isPending}>{run.isPending ? 'Running…' : 'Run billing now'}</button>}
      </PageHead>
      <ErrorBox error={run.error} />
      {run.data && <div className="alert ok">Billing run: {Object.entries(run.data).map(([k, v]) => `${k.replace(/([A-Z])/g, ' $1').toLowerCase()} ${v}`).join(', ')}.</div>}
      <Tabs value={tab} onChange={setTab} tabs={[{ id: 'subscriptions', label: 'Subscriptions' }, { id: 'invoices', label: 'Invoices' }, { id: 'mpesa', label: 'M-Pesa' }, { id: 'plans', label: 'Plans & prices' }]} />
      {tab === 'subscriptions' && <SubscriptionList />}
      {tab === 'invoices' && <Invoices />}
      {tab === 'mpesa' && <Mpesa />}
      {tab === 'plans' && <Plans />}
    </>
  )
}

function Invoices() {
  const { can } = useAuth()
  const manage = can(PP.BillingManage)
  const qc = useQueryClient()
  const [status, setStatus] = useState('Open')
  const [pay, setPay] = useState<InvoiceRow | null>(null)
  const [voiding, setVoiding] = useState<InvoiceRow | null>(null)
  const q = useQuery({ queryKey: ['platform-invoices', status], queryFn: () => api.get<InvoiceRow[]>(`/api/platform/invoices?status=${status}`) })
  const refresh = () => { qc.invalidateQueries({ queryKey: ['platform-invoices'] }); qc.invalidateQueries({ queryKey: ['platform-overview'] }); qc.invalidateQueries({ queryKey: ['platform-tenants'] }) }
  return (
    <div className="card">
      <div className="toolbar"><select value={status} onChange={e => setStatus(e.target.value)} aria-label="Status"><option value="Open">Unpaid</option><option value="Paid">Paid</option><option value="Void">Void</option><option value="">All</option></select></div>
      <ErrorBox error={q.error} />
      {q.isLoading ? <Loading /> : !q.data?.length ? <Empty>No invoices.</Empty> : <div className="table-wrap"><table>
        <thead><tr><th>Number</th><th>Customer</th><th>Period</th><th>Due</th><th className="num">Total</th><th className="num">Balance</th><th>Status</th><th /></tr></thead>
        <tbody>{q.data.map(i => <tr key={i.id}>
          <td className="mono">{i.number}</td><td>{i.tenant}<div className="mono small muted">{i.slug}</div></td><td>{fmt.date(i.periodStart)} – {fmt.date(i.periodEnd)}</td><td>{fmt.date(i.dueOn)}</td>
          <td className="num">{fmt.money(i.total, i.currency)}</td><td className="num">{i.balance ? fmt.money(i.balance, i.currency) : '—'}</td>
          <td>{i.overdue ? <Badge status="Error">Overdue</Badge> : <Badge status={i.status} />}</td>
          <td style={{ whiteSpace: 'nowrap' }}>
            {manage && i.status === 'Open' && <button className="btn sm primary" onClick={() => setPay(i)}>Record payment</button>}{' '}
            {manage && i.status === 'Open' && i.amountPaid === 0 && <button className="btn sm" onClick={() => setVoiding(i)}>Void</button>}{' '}
            <button className="btn sm" onClick={() => api.download(`/api/platform/invoices/${i.id}/pdf`)}>PDF</button>
          </td>
        </tr>)}</tbody>
      </table></div>}
      {pay && <PaymentDialog inv={pay} onClose={() => { setPay(null); refresh() }} />}
      {voiding && <ReasonDialog title={`Void ${voiding.number}`} label="Reason" required danger confirmLabel="Void invoice" onClose={() => setVoiding(null)}
        onConfirm={async reason => { await api.post(`/api/platform/invoices/${voiding.id}/void`, { reason }); refresh() }} />}
    </div>
  )
}

type MpesaRow = {
  id: string; kind: 'Paybill' | 'PhonePrompt'; status: 'Pending' | 'Matched' | 'Unmatched' | 'Failed'; receipt?: string; amount: number; excess?: number; accountReference?: string
  phoneMasked?: string; payerName?: string; paidAt?: string; createdAt: string; resultDescription?: string; matchedByName?: string; organisation?: string
}
type MpesaView = { enabled: boolean; paybill?: string; environment: string; transactions: MpesaRow[] }

/** Payments Safaricom reported: matched to invoices by number, or waiting for someone to place them. */
function Mpesa() {
  const { can } = useAuth()
  const qc = useQueryClient()
  const [status, setStatus] = useState('Unmatched')
  const [matching, setMatching] = useState<MpesaRow | null>(null)
  const q = useQuery({ queryKey: ['platform-mpesa', status], queryFn: () => api.get<MpesaView>(`/api/platform/mpesa?status=${status}`) })
  const register = useMutation({ mutationFn: () => api.post('/api/platform/mpesa/register-urls') })
  const v = q.data
  return (
    <div className="card">
      <ErrorBox error={q.error ?? register.error} />
      {v && !v.enabled && <div className="alert info">M-Pesa isn't set up on this server. Fill in the <span className="mono">MPESA_*</span> settings in the server's <span className="mono">.env</span> (short code, Daraja keys, callback secret, public address) and restart; docs/operations.md has the steps.</div>}
      {v?.enabled && <p className="small muted" style={{ marginTop: 0 }}>
        Paybill <b className="mono">{v.paybill}</b> ({v.environment}). Payments quoting an invoice number are recorded by themselves; the rest wait here.{' '}
        {can(PP.ConfigManage) && <button className="btn sm" disabled={register.isPending} onClick={() => { if (confirm('Tell Safaricom where to report payments to this Paybill? Needed once, and again if the server address changes.')) register.mutate() }}>Register callback addresses</button>}
        {register.isSuccess && <> <Badge status="Active">Registered</Badge></>}
      </p>}
      <div className="toolbar"><select value={status} onChange={e => setStatus(e.target.value)} aria-label="Status">
        <option value="Unmatched">Waiting to be matched</option><option value="Matched">Matched</option><option value="Pending">Prompts in progress</option><option value="Failed">Failed prompts</option><option value="">All</option>
      </select></div>
      {q.isLoading ? <Loading /> : !v?.transactions.length ? <Empty>{status === 'Unmatched' ? 'Nothing waiting: every payment found its invoice.' : 'No M-Pesa payments.'}</Empty> : <div className="table-wrap"><table>
        <thead><tr><th>When</th><th>Receipt</th><th>Paid by</th><th>Reference given</th><th className="num">Amount</th><th>Organisation</th><th>Status</th><th /></tr></thead>
        <tbody>{v.transactions.map(t => <tr key={t.id}>
          <td>{fmt.dateTime(t.paidAt ?? t.createdAt)}<div className="small muted">{t.kind === 'Paybill' ? 'Paybill' : 'Phone prompt'}</div></td>
          <td className="mono">{t.receipt ?? '—'}</td><td>{t.payerName ?? ''}<div className="mono small muted">{t.phoneMasked}</div></td>
          <td className="mono">{t.accountReference ?? '—'}</td>
          <td className="num">{fmt.money(t.amount)}{t.excess ? <div className="small"><Badge status="Warning">{fmt.money(t.excess)} extra</Badge></div> : null}</td>
          <td>{t.organisation ?? '—'}</td>
          <td><Badge status={t.status === 'Matched' ? 'Paid' : t.status === 'Unmatched' ? 'Warning' : t.status === 'Failed' ? 'Error' : 'Pending'}>{t.status}</Badge>
            {t.resultDescription && <div className="small muted">{t.resultDescription}</div>}{t.matchedByName && <div className="small muted">Matched by {t.matchedByName}</div>}</td>
          <td>{t.status === 'Unmatched' && can(PP.BillingManage) && <button className="btn sm primary" onClick={() => setMatching(t)}>Match to invoice</button>}</td>
        </tr>)}</tbody>
      </table></div>}
      {matching && <MatchDialog tx={matching} onClose={() => { setMatching(null); qc.invalidateQueries({ queryKey: ['platform-mpesa'] }); qc.invalidateQueries({ queryKey: ['platform-invoices'] }) }} />}
    </div>
  )
}

function MatchDialog({ tx, onClose }: { tx: MpesaRow; onClose: () => void }) {
  const [invoiceId, setInvoiceId] = useState('')
  const open = useQuery({ queryKey: ['platform-invoices', 'Open'], queryFn: () => api.get<InvoiceRow[]>('/api/platform/invoices?status=Open') })
  const match = useMutation({ mutationFn: () => api.post(`/api/platform/mpesa/${tx.id}/match`, { invoiceId }), onSuccess: onClose })
  const chosen = open.data?.find(i => i.id === invoiceId)
  return (
    <Modal title={`Match ${tx.receipt}`} onClose={onClose}>
      <p className="small">{fmt.money(tx.amount)} from {tx.payerName ?? 'the payer'} ({tx.phoneMasked}), reference "{tx.accountReference ?? ''}". Check with the customer if unsure; a match records the payment on their invoice.</p>
      <form onSubmit={e => { e.preventDefault(); match.mutate() }}>
        <ErrorBox error={open.error ?? match.error} />
        <Field label="Unpaid invoice"><select value={invoiceId} onChange={e => setInvoiceId(e.target.value)} required>
          <option value="">Choose…</option>
          {open.data?.map(i => <option key={i.id} value={i.id}>{i.number}, {i.tenant}: {fmt.money(i.balance, i.currency)} due</option>)}
        </select></Field>
        {chosen && tx.amount > chosen.balance && <div className="alert warn">That is {fmt.money(tx.amount - chosen.balance, chosen.currency)} more than the balance. The rest is noted for a refund or credit by hand.</div>}
        <button className="btn primary" disabled={match.isPending || !invoiceId}>Record against this invoice</button>
      </form>
    </Modal>
  )
}

function PaymentDialog({ inv, onClose }: { inv: InvoiceRow; onClose: () => void }) {
  const [f, setF] = useState({ amount: String(inv.balance), method: 'MPesa', reference: '', receivedAt: isoDate(), notes: '' })
  const save = useMutation({ mutationFn: () => api.post(`/api/platform/invoices/${inv.id}/payments`, { amount: Number(f.amount), method: f.method, reference: f.reference, receivedAt: `${f.receivedAt}T12:00:00+03:00`, notes: f.notes || undefined }), onSuccess: onClose })
  return (
    <Modal title={`Payment for ${inv.number}`} onClose={onClose}>
      <p className="small">{inv.tenant}: {fmt.money(inv.balance, inv.currency)} outstanding of {fmt.money(inv.total, inv.currency)}.</p>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        <div className="form-grid">
          <Field label="Amount"><input type="number" step="0.01" min="0.01" max={inv.balance} value={f.amount} onChange={e => setF({ ...f, amount: e.target.value })} required /></Field>
          <Field label="Method"><select value={f.method} onChange={e => setF({ ...f, method: e.target.value })}>{[['MPesa', 'M-Pesa'], ['BankTransfer', 'Bank transfer'], ['Card', 'Card'], ['Cheque', 'Cheque'], ['Other', 'Other']].map(([v, l]) => <option key={v} value={v}>{l}</option>)}</select></Field>
          <Field label="Reference"><input value={f.reference} onChange={e => setF({ ...f, reference: e.target.value.toUpperCase() })} placeholder="M-Pesa code or bank reference" required /></Field>
          <Field label="Received on"><input type="date" value={f.receivedAt} onChange={e => setF({ ...f, receivedAt: e.target.value })} required /></Field>
        </div>
        <Field label="Notes"><input value={f.notes} onChange={e => setF({ ...f, notes: e.target.value })} /></Field>
        <button className="btn primary" disabled={save.isPending}>Record payment</button>
      </form>
    </Modal>
  )
}

const blankPlan = { code: '', name: '', description: '', monthlyBaseFee: 0, includedEmployees: 0, pricePerAdditionalEmployee: 0, maxEmployees: null as number | null, maxLegalEntities: null as number | null, maxUsers: null as number | null, quarterlyDiscountPercent: null as number | null, annualDiscountPercent: null as number | null, features: [] as string[], usagePrices: [] as UsagePrice[], isPublic: true, isActive: true, sortOrder: 10, currency: 'KES' }

function Plans() {
  const { can } = useAuth()
  const edits = can(PP.PlansManage)
  const qc = useQueryClient()
  const q = usePlans()
  const [edit, setEdit] = useState<PlanView | 'new' | null>(null)
  return (
    <div className="card">
      <div className="toolbar"><p className="small muted" style={{ margin: 0 }}>Prices exclude VAT. A change applies to each subscriber's next invoice; issued invoices keep their prices.</p><span style={{ flex: 1 }} />{edits && <button className="btn primary" onClick={() => setEdit('new')}>New plan</button>}</div>
      <ErrorBox error={q.error} />
      {q.isLoading ? <Loading /> : <div className="table-wrap"><table>
        <thead><tr><th>Plan</th><th>Price</th><th>Limits</th><th>Features</th><th>Visibility</th><th className="num">Subscribers</th><th /></tr></thead>
        <tbody>{q.data?.map(({ plan: p, subscribers }) => <tr key={p.id}>
          <td><b>{p.name}</b><div className="mono small muted">{p.code}</div></td><td className="small" style={{ whiteSpace: 'normal', minWidth: 240 }}>{priceLine(p)}{termLine(p) && <div className="muted">{termLine(p)}</div>}{usageLine(p) && <div className="muted">{usageLine(p)}</div>}</td>
          <td className="small">{p.maxEmployees ?? '∞'} employees · {p.maxLegalEntities ?? '∞'} companies · {p.maxUsers ?? '∞'} staff accounts</td>
          <td className="small" style={{ whiteSpace: 'normal', minWidth: 220 }}>{p.features.map(f => featureLabel[f] ?? f).join(', ') || '—'}</td>
          <td>{!p.isActive ? <Badge status="Cancelled">Retired</Badge> : p.isPublic ? <Badge status="Active">Public</Badge> : <Badge status="neutral">Private</Badge>}</td>
          <td className="num">{subscribers}</td><td>{edits && <button className="btn sm" onClick={() => setEdit(p)}>Edit</button>}</td>
        </tr>)}</tbody>
      </table></div>}
      {edit && <PlanDialog plan={edit === 'new' ? null : edit} onClose={() => { setEdit(null); qc.invalidateQueries({ queryKey: ['platform-plans'] }) }} />}
    </div>
  )
}

function PlanDialog({ plan, onClose }: { plan: PlanView | null; onClose: () => void }) {
  const [f, setF] = useState(plan ? { ...blankPlan, ...plan, description: plan.description ?? '', usagePrices: plan.usagePrices ?? [] } : blankPlan)
  const setUsage = (i: number, patch: Partial<UsagePrice>) => setF({ ...f, usagePrices: f.usagePrices.map((u, j) => j === i ? { ...u, ...patch } : u) })
  const unpriced = Object.keys(usageMeters).filter(m => !f.usagePrices.some(u => u.meter === m))
  const save = useMutation({ mutationFn: () => plan ? api.put(`/api/platform/plans/${plan.id}`, f) : api.post('/api/platform/plans', f), onSuccess: onClose })
  const num = (k: 'monthlyBaseFee' | 'includedEmployees' | 'pricePerAdditionalEmployee' | 'sortOrder') => (e: { target: { value: string } }) => setF({ ...f, [k]: Number(e.target.value) })
  const opt = (k: 'maxEmployees' | 'maxLegalEntities' | 'maxUsers' | 'quarterlyDiscountPercent' | 'annualDiscountPercent') => (e: { target: { value: string } }) => setF({ ...f, [k]: e.target.value === '' ? null : Number(e.target.value) })
  return (
    <Modal title={plan ? `Edit ${plan.name}` : 'New plan'} onClose={onClose}>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        {plan && <div className="alert warn">Existing subscribers move to the new prices on their next invoice.</div>}
        <div className="form-grid">
          <Field label="Code"><input value={f.code} onChange={e => setF({ ...f, code: e.target.value.toLowerCase() })} disabled={!!plan} required /></Field>
          <Field label="Name"><input value={f.name} onChange={e => setF({ ...f, name: e.target.value })} required /></Field>
          <Field label={`Monthly base fee (${f.currency})`}><input type="number" min="0" step="0.01" value={f.monthlyBaseFee} onChange={num('monthlyBaseFee')} /></Field>
          <Field label="Employees included"><input type="number" min="0" value={f.includedEmployees} onChange={num('includedEmployees')} /></Field>
          <Field label={`Price per extra employee (${f.currency})`}><input type="number" min="0" step="0.01" value={f.pricePerAdditionalEmployee} onChange={num('pricePerAdditionalEmployee')} /></Field>
          <Field label="Employee limit (empty = none)"><input type="number" min="1" value={f.maxEmployees ?? ''} onChange={opt('maxEmployees')} /></Field>
          <Field label="Company limit (empty = none)"><input type="number" min="1" value={f.maxLegalEntities ?? ''} onChange={opt('maxLegalEntities')} /></Field>
          <Field label="Staff account limit (empty = none)"><input type="number" min="1" value={f.maxUsers ?? ''} onChange={opt('maxUsers')} title="Users with any role besides Employee. Self-service accounts are free." /></Field>
          <Field label="Quarterly discount % (empty = not offered)"><input type="number" min="0" max="50" step="0.5" value={f.quarterlyDiscountPercent ?? ''} onChange={opt('quarterlyDiscountPercent')} title="Off the base fee when a quarter is paid up front. 0 offers quarterly billing with no discount." /></Field>
          <Field label="Annual discount % (empty = not offered)"><input type="number" min="0" max="50" step="0.5" value={f.annualDiscountPercent ?? ''} onChange={opt('annualDiscountPercent')} title="Off the base fee when a year is paid up front." /></Field>
          <Field label="Sort order"><input type="number" value={f.sortOrder} onChange={num('sortOrder')} /></Field>
        </div>
        <Field label="Description"><input value={f.description} onChange={e => setF({ ...f, description: e.target.value })} /></Field>
        <h4>Usage charges</h4>
        <p className="small muted" style={{ marginTop: 0 }}>Optional. Usage above the monthly allowance is invoiced each month in arrears, in whole units, with the extra employees.</p>
        {f.usagePrices.length > 0 && <div className="table-wrap"><table>
          <thead><tr><th>Usage</th><th>Included a month</th><th>Charged per</th><th>Price ({f.currency})</th><th /></tr></thead>
          <tbody>{f.usagePrices.map((u, i) => <tr key={u.meter}>
            <td>{usageMeters[u.meter] ?? u.meter}</td>
            <td><input type="number" min="0" value={u.included} onChange={e => setUsage(i, { included: Number(e.target.value) })} aria-label="Included a month" style={{ width: 110 }} /></td>
            <td><input type="number" min="1" value={u.unitSize} onChange={e => setUsage(i, { unitSize: Number(e.target.value) })} aria-label="Charged per" style={{ width: 110 }} /></td>
            <td><input type="number" min="0" step="0.01" value={u.pricePerUnit} onChange={e => setUsage(i, { pricePerUnit: Number(e.target.value) })} aria-label="Price" style={{ width: 110 }} /></td>
            <td><button type="button" className="btn sm" onClick={() => setF({ ...f, usagePrices: f.usagePrices.filter((_, j) => j !== i) })}>Remove</button></td>
          </tr>)}</tbody>
        </table></div>}
        {unpriced.length > 0 && <div className="toolbar">
          <select value="" onChange={e => e.target.value && setF({ ...f, usagePrices: [...f.usagePrices, { meter: e.target.value, included: 0, unitSize: e.target.value === 'api_calls' ? 1000 : 1, pricePerUnit: 0 }] })} aria-label="Add a usage charge">
            <option value="">Add a usage charge…</option>{unpriced.map(m => <option key={m} value={m}>{usageMeters[m]}</option>)}
          </select>
        </div>}
        <div className="toolbar">
          {Object.entries(featureLabel).map(([code, label]) => (
            <label key={code} className="small" style={{ marginRight: 12 }}><input type="checkbox" checked={f.features.includes(code)} onChange={e => setF({ ...f, features: e.target.checked ? [...f.features, code] : f.features.filter(x => x !== code) })} /> {label}</label>
          ))}
          <label className="small"><input type="checkbox" checked={f.isPublic} onChange={e => setF({ ...f, isPublic: e.target.checked })} /> Offered on sign-up</label>
          <label className="small"><input type="checkbox" checked={f.isActive} onChange={e => setF({ ...f, isActive: e.target.checked })} /> Available</label>
        </div>
        <button className="btn primary" disabled={save.isPending}>Save plan</button>
      </form>
    </Modal>
  )
}

type SubscriptionRow = {
  tenantId: string; name: string; slug: string; plan: string; status: string; trialEndsOn?: string; currentPeriodStart?: string; currentPeriodEnd?: string
  cancelAtPeriodEnd: boolean; suspensionReason?: string; graceDays: number; customGrace: boolean; nextDate?: string; interval: string; nextInterval?: string | null; termEnd?: string
}

/** Every customer's commercial position, soonest decision first. */
function SubscriptionList() {
  const [status, setStatus] = useState('')
  const q = useQuery({ queryKey: ['platform-subscriptions', status], queryFn: () => api.get<SubscriptionRow[]>(`/api/platform/subscriptions?status=${status}`) })
  return (
    <div className="card">
      <div className="toolbar"><select value={status} onChange={e => setStatus(e.target.value)} aria-label="Status">
        <option value="">All statuses</option>{['Trialing', 'Active', 'PastDue', 'Suspended', 'Cancelled'].map(s => <option key={s} value={s}>{s === 'PastDue' ? 'Past due' : s}</option>)}
      </select></div>
      <ErrorBox error={q.error} />
      {q.isLoading ? <Loading /> : !q.data?.length ? <Empty>No subscriptions.</Empty> : <div className="table-wrap"><table>
        <thead><tr><th>Organisation</th><th>Plan</th><th>Billed</th><th>Status</th><th>Next</th><th>Payment terms</th></tr></thead>
        <tbody>{q.data.map(s => <tr key={s.tenantId}>
          <td><Link to={`/operator/organisations/${s.tenantId}`}>{s.name}</Link><div className="mono small muted">{s.slug}</div></td>
          <td>{s.plan}</td>
          <td>{s.interval}{s.nextInterval && <div className="small muted">then {s.nextInterval.toLowerCase()}</div>}</td>
          <td><Badge status={s.status} />{s.suspensionReason && <div className="small muted">{s.suspensionReason}</div>}</td>
          <td>{!s.nextDate ? '—' : s.status === 'Trialing' ? <>Trial ends {fmt.date(s.nextDate)}</> : <>{s.cancelAtPeriodEnd ? 'Ends' : 'Renews'} {fmt.date(s.nextDate)}</>}</td>
          <td>{s.graceDays} days' grace{s.customGrace && <span className="small muted"> (agreed)</span>}</td>
        </tr>)}</tbody>
      </table></div>}
    </div>
  )
}
