import { Link } from 'react-router-dom'
import { useQuery } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { Badge, Empty, ErrorBox, Loading, PageHead, Stat } from '../../components/ui'
import { actionLabel, type Overview } from './shared'

export default function OperatorOverviewPage() {
  const q = useQuery({ queryKey: ['platform-overview'], queryFn: () => api.get<Overview>('/api/platform/overview') })
  return (
    <>
      <PageHead title="Platform overview" sub="The SaaS business at a glance. No payroll or employee records are shown in the operator console." />
      <ErrorBox error={q.error} />
      {q.isLoading ? <Loading /> : q.data && <Dashboard o={q.data} />}
    </>
  )
}

function Dashboard({ o }: { o: Overview }) {
  const statuses = Object.entries(o.byStatus).map(([k, v]) => `${v} ${k === 'Trialing' ? 'on trial' : k === 'PastDue' ? 'past due' : k.toLowerCase()}`)
  const subscribed = (o.byStatus.Active ?? 0) + (o.byStatus.PastDue ?? 0)
  const a = o.attention
  const attention = [
    { n: a.overdueInvoices ?? 0, text: 'overdue invoices', to: '/operator/subscriptions' },
    { n: a.pastDue, text: 'subscriptions past due', to: '/operator/organisations?status=PastDue' },
    { n: a.trialsEndingThisWeek, text: 'trials ending this week', to: '/operator/organisations?status=Trialing' },
    { n: a.signInBlocked, text: 'organisations with sign-in blocked', to: '/operator/organisations' },
    { n: a.openAlerts ?? 0, text: 'unusual-activity alerts to look at', to: '/operator/monitoring' },
  ].filter(x => x.n > 0)
  return (
    <>
      {!o.saas && <div className="alert info">SaaS mode is off on this server (Saas:Enabled=false): no sign-ups, billing or plan limits. You can still see organisations here.</div>}
      <div className="grid c4" style={{ marginBottom: 16 }}>
        <Stat label="Organisations" value={fmt.int(o.tenants)} hint={statuses.concat(o.managed ? [`${o.managed} managed`] : []).join(' · ') || 'None yet'} />
        <Stat label="Paying subscriptions" value={fmt.int(subscribed)} hint={`${o.byStatus.Trialing ?? 0} on trial · ${o.signupsLast30Days} sign-ups in 30 days`} />
        <Stat label="Registered users" value={fmt.int(o.users.total)} hint={`${fmt.int(o.users.activeLast30Days)} signed in within 30 days · ${fmt.int(o.employeesUnderManagement)} employees`} />
        <Stat label="Pending actions" value={fmt.int(o.pendingActions)} hint={attention.length ? 'See below' : 'Nothing needs you'} />
      </div>
      {o.mrrExVat != null && <div className="grid c4" style={{ marginBottom: 16 }}>
        <Stat label="Monthly recurring revenue" value={fmt.money(o.mrrExVat, o.currency)} hint="Excl. VAT, paying customers at today's headcount" />
        <Stat label="Outstanding" value={fmt.money(o.openBalance ?? 0, o.currency)} hint={o.overdueBalance ? `${fmt.money(o.overdueBalance, o.currency)} overdue` : 'Nothing overdue'} />
      </div>}

      <div className="grid c2">
        <div className="card">
          <h3>Needs attention</h3>
          {attention.length === 0 ? <Empty>Nothing needs attention.</Empty>
            : <ul style={{ listStyle: 'none', padding: 0, margin: 0 }}>{attention.map(x => <li key={x.text} style={{ marginBottom: 6 }}><b>{x.n}</b> <Link to={x.to}>{x.text}</Link></li>)}</ul>}
          {a.readOnly > 0 && <p className="small muted">{a.readOnly} paid accounts are read-only (suspended or cancelled).</p>}
        </div>
        {o.health && <div className="card">
          <h3>System health <Link to="/operator/monitoring" className="small" style={{ fontWeight: 'normal' }}>Details</Link></h3>
          <dl className="kv">
            <dt>Database</dt><dd><Badge status="Active">Answering</Badge></dd>
            <dt>Notifications waiting</dt><dd>{fmt.int(o.health.notificationsPending)}</dd>
            <dt>Notifications failed (24 h)</dt><dd>{o.health.notificationsFailed24h ? <Badge status="Error">{o.health.notificationsFailed24h}</Badge> : 0}</dd>
            <dt>Webhooks failed (24 h)</dt><dd>{o.health.webhooksFailed24h ? <Badge status="Error">{o.health.webhooksFailed24h}</Badge> : 0}</dd>
          </dl>
        </div>}
        {o.renewalsDue && <div className="card">
          <h3>Renewals in the next 14 days</h3>
          {o.renewalsDue.length === 0 ? <Empty>No billing periods end in the next 14 days.</Empty> : <div className="table-wrap"><table>
            <thead><tr><th>Organisation</th><th>Plan</th><th>Period ends</th></tr></thead>
            <tbody>{o.renewalsDue.map(r => <tr key={r.tenantId}>
              <td><Link to={`/operator/organisations/${r.tenantId}`}>{r.name}</Link></td><td>{r.plan}</td>
              <td>{fmt.date(r.periodEnd)}{r.cancelAtPeriodEnd && <div className="small muted">cancels then</div>}{r.status === 'PastDue' && <div className="small muted">past due</div>}</td>
            </tr>)}</tbody>
          </table></div>}
        </div>}
        <div className="card">
          <h3>New organisations</h3>
          {o.recentSignups.length === 0 ? <Empty>None yet.</Empty> : <div className="table-wrap"><table>
            <tbody>{o.recentSignups.map(t => <tr key={t.id}>
              <td><Link to={`/operator/organisations/${t.id}`}>{t.name}</Link><div className="mono small muted">{t.slug}</div></td>
              <td><Badge status={t.status} /></td><td>{fmt.date(t.createdAt)}</td>
            </tr>)}</tbody>
          </table></div>}
        </div>
        <div className="card">
          <h3>Recent operator activity</h3>
          {o.recentActivity.length === 0 ? <Empty>No operator actions yet.</Empty> : <div className="table-wrap"><table>
            <tbody>{o.recentActivity.map((r, i) => <tr key={i}>
              <td className="small">{fmt.dateTime(r.occurredAt)}</td><td>{actionLabel(r.action)}</td>
              <td>{r.tenantId ? <Link to={`/operator/organisations/${r.tenantId}`}>{r.tenant}</Link> : <span className="muted">Platform</span>}</td>
              <td className="small muted">{r.actorName}</td>
            </tr>)}</tbody>
          </table></div>}
        </div>
      </div>
    </>
  )
}
