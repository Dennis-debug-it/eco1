import { Link } from 'react-router-dom'
import { useQuery } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { Badge, Empty, ErrorBox, Loading, PageHead, Stat } from '../../components/ui'

type Row = {
  id: string; name: string; slug: string; signInBlocked: boolean; managed: boolean; staffAccounts: number; staffLimit?: number | null
  selfServiceAccounts: number; deactivated: number; signedInLast30Days: number; dormantStaff: number; staffWithoutAuthenticator: number
  lockedNow: number; failedSignIns24h: number; lockouts7d: number
}
type UsersView = {
  totals: { staffAccounts: number; selfServiceAccounts: number; signedInLast30Days: number; staffWithoutAuthenticator: number; failedSignIns24h: number; lockedNow: number; atStaffLimit: number }
  organisations: Row[]
}

export default function UsersLicencesPage() {
  const q = useQuery({ queryKey: ['platform-users'], queryFn: () => api.get<UsersView>('/api/platform/users') })
  const t = q.data?.totals
  return (
    <>
      <PageHead title="Users & licences" sub="Seat use and account health in each organisation. Counts only: people's names and emails stay inside their organisation." />
      <ErrorBox error={q.error} />
      {q.isLoading ? <Loading /> : t && <>
        <div className="grid c4" style={{ marginBottom: 16 }}>
          <Stat label="Staff accounts" value={fmt.int(t.staffAccounts)} hint={`${fmt.int(t.selfServiceAccounts)} self-service ${t.selfServiceAccounts === 1 ? 'account' : 'accounts'} (free)`} />
          <Stat label="Signed in within 30 days" value={fmt.int(t.signedInLast30Days)} hint="Staff and self-service" />
          <Stat label="Staff without an authenticator" value={fmt.int(t.staffWithoutAuthenticator)} hint="Asked to set one up at their next sign-in" />
          <Stat label="Failed sign-ins (24 h)" value={fmt.int(t.failedSignIns24h)} hint={`${t.lockedNow} accounts locked now · ${t.atStaffLimit} organisations at their staff limit`} />
        </div>
        <div className="card">
          {!q.data!.organisations.length ? <Empty>No organisations yet.</Empty> : <div className="table-wrap"><table>
            <thead><tr>
              <th>Organisation</th><th className="num">Staff seats</th><th className="num">Self-service</th><th className="num" title="Signed in within 30 days">Active 30 d</th>
              <th className="num" title="Staff who haven't signed in for 90 days">Dormant</th><th className="num" title="Staff without an authenticator app">No 2-step</th>
              <th className="num" title="Failed sign-ins in the last 24 hours">Failed 24 h</th><th className="num">Locked</th><th className="num" title="Lockouts in the last 7 days">Lockouts 7 d</th>
            </tr></thead>
            <tbody>{q.data!.organisations.map(o => <tr key={o.id}>
              <td><Link to={`/operator/organisations/${o.id}`}>{o.name}</Link><div className="mono small muted">{o.slug}{o.signInBlocked && ' · sign-in blocked'}</div></td>
              <td className="num">{o.staffAccounts}{o.staffLimit != null && <> / {o.staffLimit}{o.staffAccounts >= o.staffLimit && <> <Badge status="Warning">Full</Badge></>}</>}</td>
              <td className="num">{o.selfServiceAccounts}</td>
              <td className="num">{o.signedInLast30Days}</td>
              <td className="num">{o.dormantStaff || '—'}</td>
              <td className="num">{o.staffWithoutAuthenticator || '—'}</td>
              <td className="num">{o.failedSignIns24h ? <Badge status={o.failedSignIns24h >= 10 ? 'Error' : 'Warning'}>{o.failedSignIns24h}</Badge> : '—'}</td>
              <td className="num">{o.lockedNow || '—'}</td>
              <td className="num">{o.lockouts7d || '—'}</td>
            </tr>)}</tbody>
          </table></div>}
          <p className="small muted">Staff seats are users with any role besides Employee; self-service accounts never count toward a plan's limit. Many failed sign-ins in one organisation can mean someone is guessing passwords: its administrators can see who in their own audit log.</p>
        </div>
      </>}
    </>
  )
}
