import { useEffect, useState } from 'react'
import { NavLink } from 'react-router-dom'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt, tokenStore } from '../lib/api'
import type { SupportSession } from '../lib/types'
import { Badge, Empty, ErrorBox, Loading, ReasonDialog } from './ui'

export type SupportGrant = {
  id: string; operatorUserId?: string; operatorName: string; reason: string; scope: 'ReadOnly' | 'ReadWrite'; includesPay: boolean; minutes: number; breakGlass: boolean; createdAt: string
  status: 'Requested' | 'Approved' | 'Denied' | 'Ended' | 'Expired' | 'Lapsed'; live: boolean; decidedByName?: string; decidedAt?: string; decisionNote?: string
  expiresAt?: string; endedAt?: string; endedByName?: string
}

export const scopeLabel = (g: { scope: string; includesPay: boolean }) =>
  `${g.scope === 'ReadOnly' ? 'Read-only' : 'Read and change'}, ${g.includesPay ? 'pay figures visible' : 'no pay figures'}`

/** Shown on every page of a support session, so nobody mistakes it for the customer's own account. */
export function SupportBanner({ support }: { support: SupportSession }) {
  const [left, setLeft] = useState(() => new Date(support.expiresAt).getTime() - Date.now())
  useEffect(() => { const t = window.setInterval(() => setLeft(new Date(support.expiresAt).getTime() - Date.now()), 30_000); return () => window.clearInterval(t) }, [support.expiresAt])
  const end = useMutation({
    mutationFn: () => api.post('/api/payroll/support-access/current/end'),
    onSettled: () => { tokenStore.clear(); window.close(); window.location.href = '/operator' },
  })
  return (
    <div className="alert danger" role="status" style={{ display: 'flex', gap: 12, alignItems: 'center', flexWrap: 'wrap' }}>
      <b>Ecosys support session</b>
      <span>{support.operatorName} · {scopeLabel(support)} · ends in {Math.max(0, Math.round(left / 60000))} min{support.breakGlass && ' · emergency access'}. Everything you do is recorded in this organisation's audit log.</span>
      <span style={{ flex: 1 }} />
      <button className="btn sm" disabled={end.isPending} onClick={() => end.mutate()}>End session</button>
    </div>
  )
}

/** For the organisation's administrators: someone at Ecosys is waiting for an answer. */
export function PendingSupportAlert() {
  const q = useQuery({ queryKey: ['support-access'], queryFn: () => api.get<{ grant: SupportGrant }[]>('/api/payroll/support-access'), staleTime: 60_000 })
  const pending = q.data?.filter(x => x.grant.status === 'Requested').length ?? 0
  const live = q.data?.filter(x => x.grant.live) ?? []
  if (!pending && !live.length) return null
  return (
    <div className="alert warn" role="status">
      {pending > 0 && <>Ecosys support is asking for access to your organisation. </>}
      {live.map(x => <span key={x.grant.id}>{x.grant.operatorName} from Ecosys support has {scopeLabel(x.grant).toLowerCase()} access until {fmt.dateTime(x.grant.expiresAt)}. </span>)}
      <NavLink to="/settings?tab=support">Review support access</NavLink>
    </div>
  )
}

/** Settings → Support access: approve, refuse and end; see what each session did. */
export function CustomerSupportAccess() {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['support-access'], queryFn: () => api.get<{ grant: SupportGrant; requests: number }[]>('/api/payroll/support-access') })
  const refresh = () => qc.invalidateQueries({ queryKey: ['support-access'] })
  const [decide, setDecide] = useState<{ g: SupportGrant; action: 'approve' | 'deny' } | null>(null)
  const end = useMutation({ mutationFn: (id: string) => api.post(`/api/payroll/support-access/${id}/end`), onSuccess: refresh })
  if (q.isLoading) return <Loading />
  return (
    <div className="card">
      <p className="small muted" style={{ marginTop: 0 }}>Ecosys support can only work inside your organisation for the time and the access you approve here. They never see passwords, billing or API keys, and can never approve, pay or finalise payroll. Every page they open and every change they make is recorded in your audit log. In an emergency a platform administrator can open access without waiting; you are emailed at once and can end it here.</p>
      <ErrorBox error={q.error ?? end.error} />
      {!q.data?.length ? <Empty>No support access has been requested.</Empty> : <div className="table-wrap"><table>
        <thead><tr><th>Requested</th><th>By</th><th>Reason</th><th>Access</th><th>Status</th><th className="num">Actions recorded</th><th /></tr></thead>
        <tbody>{q.data.map(({ grant: g, requests }) => <tr key={g.id}>
          <td className="small">{fmt.dateTime(g.createdAt)}</td><td>{g.operatorName}</td>
          <td className="small" style={{ whiteSpace: 'normal', maxWidth: 320 }}>{g.reason}</td>
          <td className="small">{scopeLabel(g)}, {g.minutes} min</td>
          <td>{g.live ? <Badge status="Warning">Active until {fmt.dateTime(g.expiresAt)}</Badge> : <Badge status={g.status === 'Requested' ? 'Pending' : g.status === 'Denied' ? 'Rejected' : 'neutral'}>{g.status}</Badge>}
            {g.breakGlass && <div className="small muted">Emergency access</div>}{g.decidedByName && !g.breakGlass && <div className="small muted">{g.status === 'Denied' ? 'Refused' : 'Approved'} by {g.decidedByName}</div>}</td>
          <td className="num">{requests}</td>
          <td style={{ whiteSpace: 'nowrap' }}>
            {g.status === 'Requested' && <><button className="btn sm primary" onClick={() => setDecide({ g, action: 'approve' })}>Approve</button> <button className="btn sm" onClick={() => setDecide({ g, action: 'deny' })}>Refuse</button></>}
            {g.live && <button className="btn sm danger" disabled={end.isPending} onClick={() => end.mutate(g.id)}>End now</button>}
          </td>
        </tr>)}</tbody>
      </table></div>}
      <p className="small muted">See exactly what was done under Reports &amp; audit (action <span className="mono">support.request</span>).</p>
      {decide && <ReasonDialog title={`${decide.action === 'approve' ? 'Approve' : 'Refuse'} support access`} label="Note (optional)" confirmLabel={decide.action === 'approve' ? `Approve for ${decide.g.minutes} minutes` : 'Refuse'} danger={decide.action === 'deny'}
        onClose={() => setDecide(null)} onConfirm={async note => { await api.post(`/api/payroll/support-access/${decide.g.id}/${decide.action}`, { note }); refresh() }}>
        <p className="small">{decide.g.operatorName}: {decide.g.reason}</p>
        <p className="small"><b>{scopeLabel(decide.g)}</b>, for {decide.g.minutes} minutes from approval.</p>
      </ReasonDialog>}
    </div>
  )
}
