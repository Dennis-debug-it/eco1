import { useState } from 'react'
import { Link } from 'react-router-dom'
import { useQuery } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { ErrorBox, Loading, PageHead, Stat } from '../../components/ui'

type Month = { month: number; revenue: number; cashReceived: number; expenses: number; profit: number; outputVat: number; inputVat: number }
type Pnl = {
  year: number; currency: string; months: Month[]
  totals: { revenue: number; cashReceived: number; expenses: number; profit: number; marginPercent: number | null; outputVat: number; inputVat: number; vatPayable: number }
  byCategory: { category: string; label: string; amount: number }[]
  awaitingApproval: { count: number; total: number }
}
const monthName = (m: number) => new Date(2000, m - 1, 1).toLocaleString('en-GB', { month: 'short' })

export default function ProfitLossPage() {
  const thisYear = new Date().getFullYear()
  const [year, setYear] = useState(thisYear)
  const q = useQuery({ queryKey: ['pnl', year], queryFn: () => api.get<Pnl>(`/api/platform/finance/pnl?year=${year}`) })
  const d = q.data
  const max = d ? Math.max(1, ...d.months.flatMap(m => [m.revenue, m.expenses])) : 1
  return (
    <>
      <PageHead title="Profit & loss" sub="Subscription revenue invoiced (before VAT) against approved expenses, by month.">
        <select value={year} onChange={e => setYear(Number(e.target.value))} aria-label="Year">{[0, 1, 2, 3].map(i => <option key={i} value={thisYear - i}>{thisYear - i}</option>)}</select>
      </PageHead>
      <ErrorBox error={q.error} />
      {q.isLoading ? <Loading /> : d && <>
        <div className="grid c4">
          <Stat label="Revenue (ex VAT)" value={fmt.money(d.totals.revenue)} hint={`${fmt.money(d.totals.cashReceived)} received`} />
          <Stat label="Expenses (ex VAT)" value={fmt.money(d.totals.expenses)} hint={d.awaitingApproval.count ? <Link to="/operator/finance/expenses">{d.awaitingApproval.count} awaiting approval ({fmt.money(d.awaitingApproval.total)})</Link> : 'none awaiting approval'} />
          <Stat label="Profit" value={<span style={{ color: d.totals.profit < 0 ? 'var(--danger)' : undefined }}>{fmt.money(d.totals.profit)}</span>} hint={d.totals.marginPercent == null ? '—' : `${d.totals.marginPercent}% margin`} />
          <Stat label="VAT to pay" value={fmt.money(d.totals.vatPayable)} hint={`${fmt.money(d.totals.outputVat)} charged − ${fmt.money(d.totals.inputVat)} claimable`} />
        </div>
        <div className="card" style={{ marginTop: 16 }}>
          <h3>By month</h3>
          <div className="pnl-chart" role="img" aria-label="Revenue and expenses by month">
            {d.months.map(m => <div key={m.month} className="col" title={`${monthName(m.month)}: revenue ${fmt.money(m.revenue)}, expenses ${fmt.money(m.expenses)}`}>
              <div className="bars"><span className="rev" style={{ height: `${(m.revenue / max) * 100}%` }} /><span className="exp" style={{ height: `${(m.expenses / max) * 100}%` }} /></div>
              <div className="small muted">{monthName(m.month)}</div>
            </div>)}
          </div>
          <div className="small muted" style={{ display: 'flex', gap: 16, margin: '6px 0 12px' }}><span><span className="key rev" /> Revenue</span><span><span className="key exp" /> Expenses</span></div>
          <div className="table-wrap"><table>
            <thead><tr><th>Month</th><th className="num">Revenue</th><th className="num">Cash received</th><th className="num">Expenses</th><th className="num">Profit</th><th className="num">VAT charged</th><th className="num">VAT claimable</th></tr></thead>
            <tbody>{d.months.map(m => <tr key={m.month}>
              <td>{monthName(m.month)} {d.year}</td><td className="num">{fmt.money(m.revenue)}</td><td className="num">{fmt.money(m.cashReceived)}</td><td className="num">{fmt.money(m.expenses)}</td>
              <td className="num" style={{ color: m.profit < 0 ? 'var(--danger)' : undefined }}>{fmt.money(m.profit)}</td><td className="num">{fmt.money(m.outputVat)}</td><td className="num">{fmt.money(m.inputVat)}</td>
            </tr>)}</tbody>
            <tfoot><tr><td><b>{d.year}</b></td><td className="num"><b>{fmt.money(d.totals.revenue)}</b></td><td className="num">{fmt.money(d.totals.cashReceived)}</td><td className="num"><b>{fmt.money(d.totals.expenses)}</b></td><td className="num"><b>{fmt.money(d.totals.profit)}</b></td><td className="num">{fmt.money(d.totals.outputVat)}</td><td className="num">{fmt.money(d.totals.inputVat)}</td></tr></tfoot>
          </table></div>
        </div>
        <div className="card">
          <h3>Where the money went</h3>
          {!d.byCategory.length ? <p className="small muted">No approved expenses this year.</p> : <div className="table-wrap"><table>
            <tbody>{d.byCategory.map(c => <tr key={c.category}>
              <td>{c.label}</td>
              <td style={{ width: '45%' }}><div className="share"><span style={{ width: `${(c.amount / d.totals.expenses) * 100}%` }} /></div></td>
              <td className="num">{fmt.money(c.amount)}</td><td className="num small muted">{((c.amount / d.totals.expenses) * 100).toFixed(1)}%</td>
            </tr>)}</tbody>
          </table></div>}
          <p className="small muted">Revenue is subscription invoices by issue date, not voided. Expenses count once approved, by their date. Both exclude VAT.</p>
        </div>
      </>}
    </>
  )
}
