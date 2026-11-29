import { useState } from 'react'
import { Link } from 'react-router-dom'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { PP, useAuth } from '../../lib/auth'
import { BarChart, Empty, ErrorBox, Loading, PageHead, Tabs } from '../../components/ui'
import { Analytics } from './Analytics'

type Point = { day: string; employees: number; staffUsers: number; selfServiceUsers: number; apiCalls: number; messages: number; payrollRuns: number; storageBytes: number; webhooks: number }
type Org = { tenantId: string; name: string; slug: string; employees: number; employeesChange: number; staffUsers: number; selfServiceUsers: number; activeUsers30d: number; storageBytes: number; apiCalls: number; emails: number; sms: number; whatsApp: number; payrollRuns: number; webhooks: number }
const size = (b: number) => b >= 1 << 30 ? `${(b / (1 << 30)).toFixed(1)} GB` : b >= 1 << 20 ? `${(b / (1 << 20)).toFixed(1)} MB` : `${Math.round(b / 1024)} KB`

export default function UsagePage() {
  const [tab, setTab] = useState<'usage' | 'analytics'>('usage')
  return (
    <>
      <PageHead title="Usage & analytics" sub={tab === 'usage' ? 'Daily usage per organisation, from snapshots taken every hour. Counts only.' : 'Paying organisations, churn, cohorts and trials, rebuilt from invoices.'} />
      <Tabs value={tab} onChange={setTab} tabs={[{ id: 'usage', label: 'Usage' }, { id: 'analytics', label: 'Revenue & retention' }]} />
      {tab === 'usage' ? <Usage /> : <Analytics />}
    </>
  )
}

function Usage() {
  const { can } = useAuth()
  const qc = useQueryClient()
  const [days, setDays] = useState(30)
  const q = useQuery({ queryKey: ['platform-usage', days], queryFn: () => api.get<{ series: Point[]; organisations: Org[] }>(`/api/platform/usage?days=${days}`) })
  const refresh = useMutation({ mutationFn: () => api.post('/api/platform/usage/refresh'), onSuccess: () => qc.invalidateQueries({ queryKey: ['platform-usage'] }) })
  const s = q.data?.series ?? []
  // Daily bars get crowded; past a month, show one bar a week (the week's total, or its last reading for stock figures).
  const bucket = (pick: (p: Point) => number, stock: boolean) => {
    if (s.length <= 31) return s.map(p => ({ label: p.day.slice(8), value: pick(p) }))
    const weeks: { label: string; value: number }[] = []
    for (let i = 0; i < s.length; i += 7) { const w = s.slice(i, i + 7); weeks.push({ label: w[0].day.slice(5), value: stock ? pick(w[w.length - 1]) : w.reduce((t, p) => t + pick(p), 0) }) }
    return weeks
  }
  return (
    <>
      <div className="toolbar">
        <select value={days} onChange={e => setDays(Number(e.target.value))} aria-label="Period"><option value={30}>30 days</option><option value={90}>90 days</option><option value={365}>12 months</option></select>
        {can(PP.MonitorRead) && <button className="btn" disabled={refresh.isPending} onClick={() => refresh.mutate()}>Refresh now</button>}
      </div>
      <ErrorBox error={q.error ?? refresh.error} />
      {q.isLoading ? <Loading /> : !s.length ? <Empty>No usage recorded yet. The first snapshot is taken within an hour of starting; use Refresh now to take one at once.</Empty> : <>
        <div className="grid c2">
          <div className="card"><h3>Employees under management</h3><BarChart data={bucket(p => p.employees, true)} /></div>
          <div className="card"><h3>Public API calls</h3><BarChart data={bucket(p => p.apiCalls, false)} /></div>
          <div className="card"><h3>Emails, SMS and WhatsApp sent</h3><BarChart data={bucket(p => p.messages, false)} /></div>
          <div className="card"><h3>Payrolls finalised</h3><BarChart data={bucket(p => p.payrollRuns, false)} /></div>
        </div>
        <div className="card" style={{ marginTop: 16 }}>
          <h3>By organisation</h3>
          <div className="table-wrap"><table>
            <thead><tr><th>Organisation</th><th className="num">Employees</th><th className="num">Change</th><th className="num">Staff / self-service</th><th className="num">Active 30 d</th><th className="num">Payrolls</th><th className="num">API calls</th><th className="num">Messages</th><th className="num">Storage</th></tr></thead>
            <tbody>{q.data!.organisations.map(o => <tr key={o.tenantId}>
              <td><Link to={`/operator/organisations/${o.tenantId}`}>{o.name}</Link><div className="mono small muted">{o.slug}</div></td>
              <td className="num">{fmt.int(o.employees)}</td><td className="num">{o.employeesChange > 0 ? `+${o.employeesChange}` : o.employeesChange || '—'}</td>
              <td className="num">{o.staffUsers} / {o.selfServiceUsers}</td><td className="num">{o.activeUsers30d}</td><td className="num">{o.payrollRuns}</td>
              <td className="num">{fmt.int(o.apiCalls)}</td><td className="num" title={`${o.emails} email · ${o.sms} SMS · ${o.whatsApp} WhatsApp`}>{fmt.int(o.emails + o.sms + o.whatsApp)}</td>
              <td className="num">{size(o.storageBytes)}</td>
            </tr>)}</tbody>
          </table></div>
          <p className="small muted">Totals for the period, except employees, accounts and storage, which are the latest reading.</p>
        </div>
      </>}
    </>
  )
}
