import { useQuery } from '@tanstack/react-query'
import { api } from '../lib/api'
import { Badge, ErrorBox, Loading } from './ui'

type Report = { people: { id: string; displayName: string; email: string; roles: string[]; mfaEnabled: boolean; conflicts: string[] }[]; entities: { id: string; name: string; onePersonPayroll: boolean; reviewRequired: boolean; minimumApprovals: number }[] }

/** People who hold both sides of a payroll control, and entities where one person may run payroll alone. */
export function SegregationReport() {
  const q = useQuery({ queryKey: ['segregation-of-duties'], queryFn: () => api.get<Report>('/api/payroll/reports/segregation-of-duties') })
  if (q.isLoading) return <Loading />
  const solo = q.data?.entities.filter(e => e.onePersonPayroll) ?? []
  return (
    <div className="card" style={{ marginBottom: 12 }}>
      <h2>Segregation of duties</h2>
      <ErrorBox error={q.error} />
      {solo.length > 0 && <div className="alert warn">One person may prepare and approve payroll in: {solo.map(e => e.name).join(', ')}.</div>}
      {!q.data?.people.length ? <p className="small muted">Nobody holds both sides of a payroll control.</p> : <>
        <p className="small muted">These people hold permissions that let one person complete a control alone. Tenant administrators always appear: keep their number small, and have someone else review their payroll actions.</p>
        <div className="table-wrap"><table><thead><tr><th>Person</th><th>Roles</th><th>Can</th><th>2-step</th></tr></thead>
          <tbody>{q.data.people.map(p => <tr key={p.id}><td>{p.displayName}<div className="small muted mono">{p.email}</div></td><td className="small">{p.roles.join(', ')}</td>
            <td style={{ whiteSpace: 'normal' }}>{p.conflicts.map(c => <Badge key={c} status="Warning">{c}</Badge>)}</td><td>{p.mfaEnabled ? <Badge status="Active">On</Badge> : <Badge status="Error">Off</Badge>}</td></tr>)}</tbody></table></div></>}
    </div>
  )
}
