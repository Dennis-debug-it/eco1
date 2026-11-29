import { useState } from 'react'
import { Link } from 'react-router-dom'
import { useQuery } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { Badge, BarChart, Empty, ErrorBox, Loading, Stat } from '../../components/ui'

type Month = {
  month: string; provisional: boolean; paying: number; new: number; reactivated: number; churned: number; signUps: number; trialConversions: number; logoChurnPercent?: number | null
  mrr?: number | null; newMrr?: number | null; expansionMrr?: number | null; contractionMrr?: number | null; churnedMrr?: number | null; reactivatedMrr?: number | null; revenueChurnPercent?: number | null
}
type Trial = { month: string; signUps: number; converted: number; lapsed: number; stillInTrial: number; conversionPercent?: number | null }
type Cohort = { cohort: string; size: number; retained: number[]; startingMrr?: number | null; revenueRetained?: number[] | null }
type Customer = { tenantId: string; name: string; plan: string; status: string; mrr: number; invoiced12Months: number; lifetime: number; payingSince?: string; monthsPaying: number }
type Report = {
  months: number; money: boolean; currency: string; series: Month[]; trials: Trial[]; trialConversionPercent?: number | null
  cohorts: Cohort[]; customers?: Customer[] | null; arpa?: number | null; cancellationReasons: Record<string, number>
}

const monthLabel = (iso: string) => new Date(`${iso}T00:00:00`).toLocaleDateString('en-KE', { month: 'short', year: '2-digit' })
/** Bar labels: 125k, 1.2M. The exact figures are in the table below. */
const compact = (v: number) => v >= 1e6 ? `${(v / 1e6).toFixed(1)}M` : v >= 1e3 ? `${Math.round(v / 1e3)}k` : fmt.int(Math.round(v))
const pct = (v?: number | null) => v === null || v === undefined ? '—' : `${v.toFixed(1)}%`
const avg = (xs: (number | null | undefined)[]) => { const v = xs.filter((x): x is number => x != null); return v.length ? v.reduce((a, b) => a + b, 0) / v.length : null }

/** Churn, cohorts, trial conversion and revenue per customer, rebuilt from invoice history. */
export function Analytics() {
  const [months, setMonths] = useState(12)
  const q = useQuery({ queryKey: ['platform-analytics', months], queryFn: () => api.get<Report>(`/api/platform/analytics?months=${months}`) })
  const r = q.data
  if (q.isLoading) return <Loading />
  if (!r) return <ErrorBox error={q.error} />
  const now = r.series[r.series.length - 1]
  const settled = r.series.filter(m => !m.provisional)
  const money = (v?: number | null) => fmt.money(v, r.currency)
  return (
    <>
      <div className="toolbar">
        <select value={months} onChange={e => setMonths(Number(e.target.value))} aria-label="Period"><option value={6}>6 months</option><option value={12}>12 months</option><option value={24}>24 months</option></select>
        <span className="small muted">From invoices, ex VAT. Months not invoiced yet (billing is in arrears) use today's prices and are marked <i>so far</i>.{!r.money && ' Revenue figures need billing access.'}</span>
      </div>
      <ErrorBox error={q.error} />
      <div className="grid c4">
        <Stat label="Paying organisations" value={fmt.int(now.paying)} hint={`${now.new} new, ${now.churned} left this month`} />
        {r.money && <Stat label="Monthly recurring revenue" value={money(now.mrr)} hint={`Average ${money(r.arpa)} per organisation`} />}
        <Stat label="Monthly churn (organisations)" value={pct(avg(settled.map(m => m.logoChurnPercent)))} hint={`Average over ${settled.length} invoiced months`} />
        {r.money && <Stat label="Monthly revenue churn" value={pct(avg(settled.map(m => m.revenueChurnPercent)))} hint="Lost and reduced revenue, before growth" />}
        <Stat label="Trial conversion" value={pct(r.trialConversionPercent)} hint="Of trials that have ended" />
      </div>

      <div className="grid c2" style={{ marginTop: 16 }}>
        {r.money
          ? <div className="card"><h3>Monthly recurring revenue</h3><BarChart data={r.series.map(m => ({ label: monthLabel(m.month) + (m.provisional ? '*' : ''), value: m.mrr ?? 0 }))} format={compact} /></div>
          : <div className="card"><h3>Paying organisations</h3><BarChart data={r.series.map(m => ({ label: monthLabel(m.month) + (m.provisional ? '*' : ''), value: m.paying }))} /></div>}
        <div className="card"><h3>Sign-ups</h3><BarChart data={r.series.map(m => ({ label: monthLabel(m.month), value: m.signUps }))} /></div>
      </div>

      <div className="card" style={{ marginTop: 16 }}>
        <h3>Month by month</h3>
        <div className="table-wrap"><table>
          <thead><tr><th>Month</th><th className="num">Paying</th><th className="num">New</th><th className="num">Back</th><th className="num">Left</th><th className="num">Churn</th>
            {r.money && <><th className="num">MRR</th><th className="num">New</th><th className="num">Growth</th><th className="num">Reduced</th><th className="num">Lost</th><th className="num">Revenue churn</th></>}</tr></thead>
          <tbody>{[...r.series].reverse().map(m => <tr key={m.month}>
            <td>{monthLabel(m.month)} {m.provisional && <span className="small muted">so far</span>}</td>
            <td className="num">{m.paying}</td><td className="num">{m.new || '—'}</td><td className="num">{m.reactivated || '—'}</td><td className="num">{m.churned || '—'}</td><td className="num">{pct(m.logoChurnPercent)}</td>
            {r.money && <><td className="num">{money(m.mrr)}</td><td className="num">{m.newMrr ? money(m.newMrr) : '—'}</td><td className="num">{m.expansionMrr ? money(m.expansionMrr) : '—'}</td>
              <td className="num">{m.contractionMrr ? money(m.contractionMrr) : '—'}</td><td className="num">{m.churnedMrr ? money(m.churnedMrr) : '—'}</td><td className="num">{pct(m.revenueChurnPercent)}</td></>}
          </tr>)}</tbody>
        </table></div>
        <p className="small muted">Back: paid before, stopped, and paying again. Churn is the share of organisations paying at the start of the month who stopped{r.money && '; revenue churn also counts organisations paying less'}.</p>
      </div>

      <div className="card" style={{ marginTop: 16 }}>
        <h3>Retention by cohort</h3>
        <p className="small muted" style={{ marginTop: 0 }}>Organisations grouped by their first paid month: the share still paying each month after{r.money && ' (and, below it, the share of their starting revenue)'}.</p>
        {!r.cohorts.length ? <Empty>No organisation has started paying in this period.</Empty> : <div className="table-wrap"><table className="cohorts">
          <thead><tr><th>First paid</th><th className="num">Organisations</th>{r.cohorts[0].retained.map((_, i) => <th key={i} className="num">{i === 0 ? 'Start' : `+${i}`}</th>)}</tr></thead>
          <tbody>{r.cohorts.map(c => <tr key={c.cohort}>
            <td>{monthLabel(c.cohort)}</td><td className="num">{c.size}{c.startingMrr != null && <div className="small muted">{money(c.startingMrr)}</div>}</td>
            {c.retained.map((v, i) => <td key={i} className="num" style={{ background: `color-mix(in srgb, var(--ok) ${Math.round(v * 0.35)}%, transparent)` }}>
              {v.toFixed(0)}%{c.revenueRetained && <div className="small muted">{c.revenueRetained[i].toFixed(0)}%</div>}
            </td>)}
          </tr>)}</tbody>
        </table></div>}
      </div>

      <div className="grid c2" style={{ marginTop: 16 }}>
        <div className="card">
          <h3>Trials by sign-up month</h3>
          <div className="table-wrap"><table>
            <thead><tr><th>Signed up</th><th className="num">Trials</th><th className="num">Paying</th><th className="num">Lapsed</th><th className="num">Still in trial</th><th className="num">Conversion</th></tr></thead>
            <tbody>{[...r.trials].reverse().filter(t => t.signUps).map(t => <tr key={t.month}>
              <td>{monthLabel(t.month)}</td><td className="num">{t.signUps}</td><td className="num">{t.converted}</td><td className="num">{t.lapsed}</td><td className="num">{t.stillInTrial || '—'}</td><td className="num">{pct(t.conversionPercent)}</td>
            </tr>)}</tbody>
          </table></div>
        </div>
        <div className="card">
          <h3>Why organisations left</h3>
          {!Object.keys(r.cancellationReasons).length ? <Empty>No cancellations in this period.</Empty> : <div className="table-wrap"><table>
            <thead><tr><th>Reason given</th><th className="num">Organisations</th></tr></thead>
            <tbody>{Object.entries(r.cancellationReasons).map(([why, n]) => <tr key={why}><td>{why}</td><td className="num">{n}</td></tr>)}</tbody>
          </table></div>}
        </div>
      </div>

      {r.customers && <div className="card" style={{ marginTop: 16 }}>
        <h3>Revenue per organisation</h3>
        {!r.customers.length ? <Empty>No invoices yet.</Empty> : <div className="table-wrap"><table>
          <thead><tr><th>Organisation</th><th>Plan</th><th>Status</th><th className="num">MRR now</th><th className="num">Invoiced, 12 months</th><th className="num">Invoiced, all time</th><th>Paying since</th><th className="num">Months paid</th></tr></thead>
          <tbody>{r.customers.map(c => <tr key={c.tenantId}>
            <td><Link to={`/operator/organisations/${c.tenantId}`}>{c.name}</Link></td><td>{c.plan}</td><td><Badge status={c.status} /></td>
            <td className="num">{c.mrr ? money(c.mrr) : '—'}</td><td className="num">{money(c.invoiced12Months)}</td><td className="num">{money(c.lifetime)}</td>
            <td>{c.payingSince ? monthLabel(c.payingSince) : '—'}</td><td className="num">{c.monthsPaying}</td>
          </tr>)}</tbody>
        </table></div>}
        <p className="small muted">The 50 largest by monthly value now, then by what they have been invoiced.</p>
      </div>}
    </>
  )
}
