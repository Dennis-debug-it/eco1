import { useState } from 'react'
import { Link, useNavigate } from 'react-router-dom'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { PP, useAuth } from '../../lib/auth'
import { Badge, Empty, ErrorBox, Loading, PageHead, Stat } from '../../components/ui'
import { isDue, LeadEditor, sourceLabel, stageLabel, Stages, useOwners, type Lead } from './crm'

type Summary = {
  byStage: Record<string, number>; open: number; mine: number; followUpsDue: number; overdue: number; wonThisMonth: number; winRate90Days: number | null
  openQuotations: number; pipelineMonthlyValue: number | null; openQuotationValue: number | null
}

export default function LeadsPage() {
  const { can } = useAuth()
  const money = can(PP.BillingRead)
  const qc = useQueryClient()
  const navigate = useNavigate()
  const [stage, setStage] = useState('open')
  const [owner, setOwner] = useState('')
  const [due, setDue] = useState(false)
  const [search, setSearch] = useState('')
  const [adding, setAdding] = useState(false)
  const owners = useOwners()
  const summary = useQuery({ queryKey: ['crm-summary'], queryFn: () => api.get<Summary>('/api/platform/crm/summary') })
  const params = new URLSearchParams(Object.entries({ stage, owner, due: due ? 'true' : '', q: search.trim() }).filter(([, v]) => v !== ''))
  const leads = useQuery({ queryKey: ['crm-leads', stage, owner, due, search], queryFn: () => api.get<Lead[]>(`/api/platform/crm/leads?${params}`) })
  const s = summary.data
  return (
    <>
      <PageHead title="Leads & pipeline" sub="Companies you are talking to: who owns them, what was said, when to follow up, and what they were quoted.">
        <button className="btn primary" onClick={() => setAdding(true)}>New lead</button>
      </PageHead>
      <ErrorBox error={summary.error ?? leads.error} />
      {s && <div className="grid c4">
        <Stat label="Open leads" value={fmt.int(s.open)} hint={`${s.mine} yours`} />
        <Stat label="Follow-ups due" value={fmt.int(s.followUpsDue)} hint={s.overdue ? `${s.overdue} overdue` : 'none overdue'} />
        <Stat label="Won this month" value={fmt.int(s.wonThisMonth)} hint={s.winRate90Days == null ? 'no closed leads in 90 days' : `${s.winRate90Days}% win rate (90 days)`} />
        <Stat label="Open quotations" value={fmt.int(s.openQuotations)} hint={money && s.openQuotationValue != null ? fmt.money(s.openQuotationValue) : undefined} />
      </div>}

      {s && <div className="card pipeline" role="group" aria-label="Pipeline stages">
        {Stages.map(st => (
          <button key={st} className={`stage${stage === st ? ' active' : ''}`} onClick={() => setStage(stage === st ? 'open' : st)} aria-pressed={stage === st}>
            <span className="n">{s.byStage[st] ?? 0}</span><span className="l">{stageLabel(st)}</span>
          </button>
        ))}
        {money && s.pipelineMonthlyValue != null && <div className="small muted" style={{ alignSelf: 'center', marginLeft: 'auto' }}>Expected: {fmt.money(s.pipelineMonthlyValue)} a month</div>}
      </div>}

      <div className="card">
        <div className="toolbar" style={{ display: 'flex', gap: 8, flexWrap: 'wrap', marginBottom: 12 }}>
          <input type="search" placeholder="Search company or contact" value={search} onChange={e => setSearch(e.target.value)} style={{ flex: '1 1 220px' }} />
          <select value={stage} onChange={e => setStage(e.target.value)} aria-label="Stage">
            <option value="open">Open leads</option><option value="">All leads</option>
            {Stages.map(st => <option key={st} value={st}>{stageLabel(st)}</option>)}
          </select>
          <select value={owner} onChange={e => setOwner(e.target.value)} aria-label="Owner">
            <option value="">Everyone's</option><option value="me">Mine</option>
            {owners.data?.map(o => <option key={o.id} value={o.id}>{o.name}</option>)}
          </select>
          <label className="small" style={{ alignSelf: 'center' }}><input type="checkbox" checked={due} onChange={e => setDue(e.target.checked)} /> Follow-up due</label>
        </div>
        {leads.isLoading ? <Loading /> : !leads.data?.length ? <Empty>{stage === 'open' && !search ? 'No open leads. Add the companies you are talking to.' : 'No leads match.'}</Empty> : <div className="table-wrap"><table>
          <thead><tr><th>Company</th><th>Contact</th><th className="num">Employees</th><th>Stage</th><th>Owner</th><th>Follow up</th>{money && <th className="num">Expected / month</th>}<th>Last activity</th></tr></thead>
          <tbody>{leads.data.map(l => <tr key={l.id} className="clickable" onClick={() => navigate(`/operator/crm/leads/${l.id}`)}>
            <td><Link to={`/operator/crm/leads/${l.id}`} onClick={e => e.stopPropagation()}><b>{l.company}</b></Link><div className="small muted">{sourceLabel(l.source)}{l.location && ` · ${l.location}`}</div></td>
            <td>{l.contactName ?? '—'}{l.contactTitle && <div className="small muted">{l.contactTitle}</div>}</td>
            <td className="num">{l.employees ? fmt.int(l.employees) : '—'}</td>
            <td><Badge status={l.stage}>{stageLabel(l.stage)}</Badge>{l.quotations > 0 && <div className="small muted">{l.quotations} quotation(s)</div>}</td>
            <td>{l.ownerName ?? <span className="muted">Unassigned</span>}</td>
            <td>{l.nextFollowUpOn ? <span className={isDue(l.nextFollowUpOn) ? 'due' : undefined}>{fmt.date(l.nextFollowUpOn)}</span> : '—'}</td>
            {money && <td className="num">{l.estimatedMonthlyValue != null ? fmt.money(l.estimatedMonthlyValue) : '—'}</td>}
            <td className="small">{fmt.dateTime(l.lastActivityAt)}</td>
          </tr>)}</tbody>
        </table></div>}
      </div>
      {adding && <LeadEditor lead={null} money={money} onClose={() => setAdding(false)} onSaved={id => {
        setAdding(false); qc.invalidateQueries({ queryKey: ['crm-leads'] }); qc.invalidateQueries({ queryKey: ['crm-summary'] }); navigate(`/operator/crm/leads/${id}`)
      }} />}
    </>
  )
}
