import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { PP, useAuth } from '../../lib/auth'
import { Badge, Empty, ErrorBox, Field, Loading, Modal, PageHead, ReasonDialog, UploadButton } from '../../components/ui'

type Expense = {
  id: string; number: string; date: string; category: string; categoryLabel: string; vendor: string; description: string; currency: string
  amount: number; vat: number; total: number; paymentMethod: string; reference?: string; supplierInvoiceNumber?: string; supplierTaxPin?: string; notes?: string
  status: 'Pending' | 'Approved' | 'Rejected' | 'Void'; recordedByName?: string; recordedBy?: string; decidedByName?: string; decidedAt?: string; decisionNote?: string
  hasReceipt: boolean; receiptName?: string
}
type Category = { code: string; label: string }
const methods = [['Bank', 'Bank transfer'], ['Mpesa', 'M-Pesa'], ['Card', 'Card'], ['Cash', 'Cash'], ['Other', 'Other']]
const statusBadge: Record<Expense['status'], string> = { Pending: 'Pending', Approved: 'Approved', Rejected: 'Rejected', Void: 'Cancelled' }

export default function ExpensesPage() {
  const { can, user } = useAuth()
  const manage = can(PP.BillingManage)
  const qc = useQueryClient()
  const [status, setStatus] = useState('')
  const [category, setCategory] = useState('')
  const [editing, setEditing] = useState<Expense | 'new' | null>(null)
  const [voiding, setVoiding] = useState<Expense | null>(null)
  const [rejecting, setRejecting] = useState<Expense | null>(null)
  const cats = useQuery({ queryKey: ['expense-categories'], queryFn: () => api.get<Category[]>('/api/platform/finance/categories'), staleTime: Infinity })
  const q = useQuery({ queryKey: ['expenses', status, category], queryFn: () => api.get<Expense[]>(`/api/platform/finance/expenses?${new URLSearchParams(Object.entries({ status, category }).filter(([, v]) => v))}`) })
  const refresh = () => { qc.invalidateQueries({ queryKey: ['expenses'] }); qc.invalidateQueries({ queryKey: ['pnl'] }) }
  const decide = useMutation({ mutationFn: ({ e, d, note }: { e: Expense; d: 'approve' | 'reject'; note?: string }) => api.post(`/api/platform/finance/expenses/${e.id}/${d}`, { note }), onSuccess: refresh })
  const pending = q.data?.filter(e => e.status === 'Pending') ?? []
  const counted = q.data?.filter(e => e.status === 'Approved') ?? []
  return (
    <>
      <PageHead title="Expenses" sub="What Ecosys spends: recorded with the receipt, approved by someone else, then counted in profit and loss.">
        {manage && <button className="btn primary" onClick={() => setEditing('new')}>Record expense</button>}
      </PageHead>
      <ErrorBox error={q.error ?? decide.error} />
      <div className="card">
        <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap', alignItems: 'center', marginBottom: 12 }}>
          <select value={status} onChange={e => setStatus(e.target.value)} aria-label="Status">
            <option value="">Every status</option><option value="Pending">Awaiting approval</option><option value="Approved">Approved</option><option value="Rejected">Rejected</option><option value="Void">Voided</option>
          </select>
          <select value={category} onChange={e => setCategory(e.target.value)} aria-label="Category"><option value="">Every category</option>{cats.data?.map(c => <option key={c.code} value={c.code}>{c.label}</option>)}</select>
          {q.data && <span className="small muted">{pending.length} awaiting approval ({fmt.money(pending.reduce((s, e) => s + e.total, 0))}) · approved {fmt.money(counted.reduce((s, e) => s + e.total, 0))}</span>}
        </div>
        {q.isLoading ? <Loading /> : !q.data?.length ? <Empty>No expenses recorded.</Empty> : <div className="table-wrap"><table>
          <thead><tr><th>Date</th><th>Expense</th><th>Category</th><th className="num">Amount</th><th className="num">VAT</th><th className="num">Total</th><th>Status</th><th /></tr></thead>
          <tbody>{q.data.map(e => {
            const mine = e.recordedBy === user?.id
            return <tr key={e.id}>
              <td>{fmt.date(e.date)}<div className="small muted mono">{e.number}</div></td>
              <td style={{ whiteSpace: 'normal', maxWidth: 300 }}><b>{e.vendor}</b><div className="small">{e.description}</div>
                <div className="small muted">{methods.find(m => m[0] === e.paymentMethod)?.[1]}{e.reference && ` · ${e.reference}`}{e.supplierInvoiceNumber && ` · inv. ${e.supplierInvoiceNumber}`}</div></td>
              <td className="small">{e.categoryLabel}</td>
              <td className="num">{fmt.money(e.amount, e.currency)}</td><td className="num">{fmt.money(e.vat, e.currency)}</td><td className="num"><b>{fmt.money(e.total, e.currency)}</b></td>
              <td><Badge status={statusBadge[e.status]}>{e.status === 'Pending' ? 'Awaiting approval' : e.status === 'Void' ? 'Voided' : undefined}</Badge>
                <div className="small muted">{e.status === 'Pending' ? `by ${e.recordedByName}` : e.decidedByName && `${e.decidedByName}, ${fmt.date(e.decidedAt)}`}</div>
                {e.decisionNote && <div className="small muted">{e.decisionNote}</div>}</td>
              <td style={{ whiteSpace: 'nowrap' }}>
                {e.hasReceipt ? <button className="btn sm" onClick={() => api.preview(`/api/platform/finance/expenses/${e.id}/receipt`)}>Receipt</button>
                  : e.status === 'Pending' && manage ? <UploadButton label="Add receipt" accept=".pdf,.png,.jpg,.jpeg" url={`/api/platform/finance/expenses/${e.id}/receipt`} onDone={refresh} /> : <span className="small muted">No receipt</span>}
                {manage && e.status === 'Pending' && <>
                  {' '}<button className="btn sm" onClick={() => setEditing(e)}>Edit</button>
                  {!mine && <>{' '}<button className="btn sm primary" disabled={decide.isPending} onClick={() => decide.mutate({ e, d: 'approve' })}>Approve</button>
                    {' '}<button className="btn sm" onClick={() => setRejecting(e)}>Reject</button></>}
                </>}
                {manage && (e.status === 'Pending' || e.status === 'Approved') && <>{' '}<button className="btn sm danger" onClick={() => setVoiding(e)}>Void</button></>}
              </td>
            </tr>
          })}</tbody>
        </table></div>}
        <p className="small muted">You can't approve an expense you recorded. A mistake in an approved expense is fixed by voiding it and recording it again.</p>
      </div>
      {editing && <ExpenseEditor e={editing === 'new' ? null : editing} cats={cats.data ?? []} onClose={() => setEditing(null)} onSaved={() => { setEditing(null); refresh() }} />}
      {voiding && <ReasonDialog title={`Void ${voiding.number}`} label="Why?" required danger confirmLabel="Void expense" onClose={() => setVoiding(null)}
        onConfirm={async reason => { await api.post(`/api/platform/finance/expenses/${voiding.id}/void`, { reason }); setVoiding(null); refresh() }} />}
      {rejecting && <ReasonDialog title={`Reject ${rejecting.number}`} label="Why?" required confirmLabel="Reject" onClose={() => setRejecting(null)}
        onConfirm={async note => { await api.post(`/api/platform/finance/expenses/${rejecting.id}/reject`, { note }); setRejecting(null); refresh() }} />}
    </>
  )
}

function ExpenseEditor({ e, cats, onClose, onSaved }: { e: Expense | null; cats: Category[]; onClose: () => void; onSaved: () => void }) {
  const today = new Date().toISOString().slice(0, 10)
  const [f, setF] = useState({
    date: e?.date ?? today, category: e?.category ?? '', vendor: e?.vendor ?? '', description: e?.description ?? '', amount: e?.amount?.toString() ?? '', vat: e?.vat?.toString() ?? '0',
    paymentMethod: e?.paymentMethod ?? 'Bank', reference: e?.reference ?? '', supplierInvoiceNumber: e?.supplierInvoiceNumber ?? '', supplierTaxPin: e?.supplierTaxPin ?? '', notes: e?.notes ?? '',
  })
  const [receipt, setReceipt] = useState<File | null>(null)
  const save = useMutation({
    mutationFn: async () => {
      const body = { ...f, amount: Number(f.amount), vat: Number(f.vat || 0) }
      const id = e ? (await api.put(`/api/platform/finance/expenses/${e.id}`, body), e.id) : (await api.post<{ id: string }>('/api/platform/finance/expenses', body)).id
      if (receipt) { const form = new FormData(); form.append('file', receipt); await api.upload(`/api/platform/finance/expenses/${id}/receipt`, form) }
    },
    onSuccess: onSaved,
  })
  const t = (k: keyof typeof f) => ({ value: f[k], onChange: (x: { target: { value: string } }) => setF({ ...f, [k]: x.target.value }) })
  const total = (Number(f.amount) || 0) + (Number(f.vat) || 0)
  return (
    <Modal title={e ? `Edit ${e.number}` : 'Record expense'} onClose={onClose} width={680}>
      <form onSubmit={x => { x.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        <div className="form-grid">
          <Field label="Date"><input type="date" required max={today} {...t('date')} /></Field>
          <Field label="Category"><select required {...t('category')}><option value="">Choose…</option>{cats.map(c => <option key={c.code} value={c.code}>{c.label}</option>)}</select></Field>
          <Field label="Paid to"><input required placeholder="e.g. Safaricom PLC" {...t('vendor')} /></Field>
          <Field label="What for"><input required placeholder="e.g. Bulk SMS, March" {...t('description')} /></Field>
          <Field label="Amount before VAT (KES)"><input type="number" required min="0.01" step="0.01" {...t('amount')} /></Field>
          <Field label="VAT (KES)">
            <div style={{ display: 'flex', gap: 6 }}><input type="number" min="0" step="0.01" {...t('vat')} style={{ flex: 1 }} />
              <button type="button" className="btn sm" onClick={() => setF({ ...f, vat: (Math.round((Number(f.amount) || 0) * 16) / 100).toFixed(2) })}>16%</button></div>
          </Field>
          <Field label="Paid by"><select {...t('paymentMethod')}>{methods.map(([v, l]) => <option key={v} value={v}>{l}</option>)}</select></Field>
          <Field label="Payment reference"><input placeholder="M-Pesa code, bank ref…" {...t('reference')} /></Field>
          <Field label="Supplier's invoice number"><input {...t('supplierInvoiceNumber')} /></Field>
          <Field label="Supplier's KRA PIN"><input placeholder="Needed to claim the VAT" {...t('supplierTaxPin')} /></Field>
        </div>
        <Field label="Notes"><input {...t('notes')} /></Field>
        <Field label={e?.hasReceipt ? 'Replace receipt (PDF, PNG or JPEG)' : 'Receipt (PDF, PNG or JPEG)'}><input type="file" accept=".pdf,.png,.jpg,.jpeg" onChange={x => setReceipt(x.target.files?.[0] ?? null)} /></Field>
        <p className="small">Total <b>{fmt.money(total)}</b>. It counts once another finance operator or an administrator approves it.</p>
        <div className="actions"><button className="btn primary" disabled={save.isPending}>{e ? 'Save' : 'Record expense'}</button><button type="button" className="btn" onClick={onClose}>Cancel</button></div>
      </form>
    </Modal>
  )
}
