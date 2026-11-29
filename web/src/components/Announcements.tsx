import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../lib/api'
import { Empty, Loading, PageHead } from './ui'

type Banner = { id: string; title: string; body: string; kind: 'Info' | 'Maintenance' | 'Release' | 'Warning'; startsAt: string; endsAt?: string }
const tone: Record<Banner['kind'], string> = { Info: 'info', Release: 'ok', Maintenance: 'warn', Warning: 'danger' }

/** Messages from Ecosys for this organisation, each closable by the person reading it. */
export function AnnouncementBanners() {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['announcements'], queryFn: () => api.get<Banner[]>('/api/payroll/announcements'), staleTime: 5 * 60_000 })
  const dismiss = useMutation({ mutationFn: (id: string) => api.post(`/api/payroll/announcements/${id}/dismiss`), onSuccess: () => qc.invalidateQueries({ queryKey: ['announcements'] }) })
  if (!q.data?.length) return null
  return <>{q.data.map(a => (
    <div key={a.id} className={`alert ${tone[a.kind]}`} role="status" style={{ display: 'flex', gap: 12, alignItems: 'flex-start' }}>
      <div style={{ flex: 1 }}><b>{a.title}</b> {a.body}{a.kind === 'Maintenance' && a.endsAt && <> (until {fmt.dateTime(a.endsAt)})</>}</div>
      <button className="btn sm" aria-label={`Dismiss ${a.title}`} disabled={dismiss.isPending} onClick={() => dismiss.mutate(a.id)}>Dismiss</button>
    </div>
  ))}</>
}

/** Release notes from Ecosys, newest first. */
export function WhatsNewPage() {
  const q = useQuery({ queryKey: ['whats-new'], queryFn: () => api.get<{ id: string; title: string; body: string; startsAt: string }[]>('/api/payroll/whats-new') })
  return (
    <>
      <PageHead title="What's new" sub="Recent improvements to Ecosys Payroll." />
      {q.isLoading ? <Loading /> : !q.data?.length ? <Empty>Nothing announced yet.</Empty> : q.data.map(n => (
        <div key={n.id} className="card"><div className="small muted">{fmt.date(n.startsAt)}</div><h3 style={{ marginTop: 4 }}>{n.title}</h3><p style={{ whiteSpace: 'pre-wrap', marginBottom: 0 }}>{n.body}</p></div>
      ))}
    </>
  )
}
