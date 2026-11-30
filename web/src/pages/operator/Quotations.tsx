import { useState } from 'react'
import { Link } from 'react-router-dom'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { Badge, Empty, ErrorBox, Loading, PageHead } from '../../components/ui'
import { quoteNo, type Quotation } from './crm'
import { QuotationPanel } from './LeadDetail'

const filters = [
  { id: 'open', label: 'Open (sent, still valid)' }, { id: 'Draft', label: 'Drafts' }, { id: 'expired', label: 'Expired' },
  { id: 'Accepted', label: 'Accepted' }, { id: 'Declined', label: 'Declined' }, { id: 'Withdrawn', label: 'Replaced or withdrawn' }, { id: '', label: 'All' },
]

export default function QuotationsPage() {
  const qc = useQueryClient()
  const [status, setStatus] = useState('open')
  const [open, setOpen] = useState<string | null>(null)
  const q = useQuery({ queryKey: ['crm-quotations', status], queryFn: () => api.get<Quotation[]>(`/api/platform/crm/quotations?status=${status}`) })
  const total = q.data?.reduce((s, x) => s + x.total, 0) ?? 0
  return (
    <>
      <PageHead title="Quotations" sub="Price offers sent to leads, as PDF attachments from the configured email. A sent quotation is frozen: revise it to change it." />
      <div className="card">
        <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap', alignItems: 'center', marginBottom: 12 }}>
          <select value={status} onChange={e => setStatus(e.target.value)} aria-label="Show">{filters.map(f => <option key={f.id} value={f.id}>{f.label}</option>)}</select>
          {!!q.data?.length && <span className="small muted">{q.data.length} quotation(s){new Set(q.data.map(x => x.currency)).size === 1 && `, ${fmt.money(total, q.data[0].currency)} in total`}</span>}
          <span className="small muted" style={{ marginLeft: 'auto' }}>New quotations start from a lead under <Link to="/operator/crm/leads">Leads & pipeline</Link>.</span>
        </div>
        <ErrorBox error={q.error} />
        {q.isLoading ? <Loading /> : !q.data?.length ? <Empty>No quotations here.</Empty> : <div className="table-wrap"><table>
          <thead><tr><th>Number</th><th>Company</th><th>Status</th><th>Issued</th><th>Valid until</th><th className="num">Total</th></tr></thead>
          <tbody>{q.data.map(x => <tr key={x.id} className="clickable" onClick={() => setOpen(x.id)}>
            <td><b>{quoteNo(x)}</b><div className="small muted">{x.planCode ?? 'custom'} · {x.interval.toLowerCase()}</div></td>
            <td><Link to={`/operator/crm/leads/${x.leadId}`} onClick={e => e.stopPropagation()}>{x.company ?? '—'}</Link></td>
            <td><Badge status={x.status}>{x.status === 'Withdrawn' ? 'Replaced' : undefined}</Badge></td>
            <td>{fmt.date(x.issuedOn)}</td><td>{fmt.date(x.validUntil)}</td>
            <td className="num">{fmt.money(x.total, x.currency)}</td>
          </tr>)}</tbody>
        </table></div>}
      </div>
      {open && <QuotationPanel id={open} onClose={() => setOpen(null)} onOpen={setOpen} onChanged={() => qc.invalidateQueries({ queryKey: ['crm-quotations'] })} />}
    </>
  )
}
