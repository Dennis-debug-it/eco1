import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { Badge, ErrorBox, Field, Loading, Modal, ReasonDialog } from '../../components/ui'
import type { TenantRow } from './shared'

type Org = { id: string; name: string }
type Flag = {
  key: string; name: string; description: string; defaultOn: boolean; state: 'Default' | 'RollingOut' | 'RolledBack'; percentage: number
  include: Org[]; exclude: Org[]; onFor: number; organisations: number
  rollbackReason?: string; rolledBackAt?: string; rolledBackByName?: string; changedByName?: string; changedAt?: string
}

/** Gradual rollouts: a share of organisations, pilots always in, some always out, and a rollback that switches it off for everyone. */
export function FeatureRollouts() {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['feature-flags'], queryFn: () => api.get<Flag[]>('/api/platform/feature-flags') })
  const [editing, setEditing] = useState<Flag | null>(null)
  const [rollingBack, setRollingBack] = useState<Flag | null>(null)
  const refresh = () => qc.invalidateQueries({ queryKey: ['feature-flags'] })
  const resume = useMutation({ mutationFn: (f: Flag) => api.post(`/api/platform/feature-flags/${f.key}/resume`), onSuccess: refresh })
  return (
    <div className="card" style={{ marginTop: 16 }}>
      <h3>Feature rollouts</h3>
      <p className="small muted" style={{ marginTop: 0 }}>New features declared in the code, switched on for a share of organisations at a time. Each organisation keeps its place, so raising the share only adds organisations. Changes reach every server within 15 seconds.</p>
      <ErrorBox error={q.error ?? resume.error} />
      {q.isLoading ? <Loading /> : <div className="table-wrap"><table>
        <thead><tr><th>Feature</th><th>Rollout</th><th className="num">On for</th><th>Last change</th><th /></tr></thead>
        <tbody>{q.data?.map(f => <tr key={f.key}>
          <td style={{ whiteSpace: 'normal', maxWidth: 380 }}><b>{f.name}</b> <span className="mono small muted">{f.key}</span><div className="small muted">{f.description}</div></td>
          <td style={{ whiteSpace: 'normal' }}>
            {f.state === 'RolledBack' ? <><Badge status="Error">Rolled back</Badge><div className="small">{f.rollbackReason}</div><div className="small muted">Kept to resume: {f.percentage}%</div></>
              : f.state === 'Default' ? <Badge status="Closed">{f.defaultOn ? 'On (default)' : 'Off (default)'}</Badge>
              : <Badge status={f.percentage === 100 ? 'Active' : 'Open'}>{f.percentage}% of organisations</Badge>}
            {f.include.length > 0 && <div className="small">Always on: {f.include.map(o => o.name).join(', ')}</div>}
            {f.exclude.length > 0 && <div className="small">Never on: {f.exclude.map(o => o.name).join(', ')}</div>}
          </td>
          <td className="num">{fmt.int(f.onFor)} of {fmt.int(f.organisations)}</td>
          <td className="small">{f.state === 'RolledBack' ? `${f.rolledBackByName}, ${fmt.dateTime(f.rolledBackAt)}` : f.changedAt ? `${f.changedByName}, ${fmt.dateTime(f.changedAt)}` : '—'}</td>
          <td style={{ whiteSpace: 'nowrap' }}>
            <button className="btn sm" onClick={() => setEditing(f)}>Change rollout</button>{' '}
            {f.state === 'RolledBack'
              ? <button className="btn sm primary" disabled={resume.isPending} onClick={() => resume.mutate(f)}>Resume</button>
              : <button className="btn sm danger" onClick={() => setRollingBack(f)}>Roll back</button>}
          </td>
        </tr>)}</tbody>
      </table></div>}
      {editing && <RolloutDialog flag={editing} onClose={() => { setEditing(null); refresh() }} />}
      {rollingBack && <ReasonDialog title={`Roll back ${rollingBack.name}`} label="Why? (kept with the flag and in the audit trail)" required danger confirmLabel="Roll back for everyone"
        onClose={() => setRollingBack(null)} onConfirm={async reason => { await api.post(`/api/platform/feature-flags/${rollingBack.key}/rollback`, { reason }); setRollingBack(null); refresh() }}>
        <p className="small">Switches it off for every organisation, pilots included, within 15 seconds. The rollout is kept: <i>Resume</i> brings it back as it was.</p>
      </ReasonDialog>}
    </div>
  )
}

function RolloutDialog({ flag, onClose }: { flag: Flag; onClose: () => void }) {
  const [pct, setPct] = useState(flag.percentage)
  const [include, setInclude] = useState<Org[]>(flag.include)
  const [exclude, setExclude] = useState<Org[]>(flag.exclude)
  const tenants = useQuery({ queryKey: ['platform-tenants', '', ''], queryFn: () => api.get<TenantRow[]>('/api/platform/tenants?status=&q=') })
  const save = useMutation({ mutationFn: () => api.put(`/api/platform/feature-flags/${flag.key}`, { percentage: pct, includeTenantIds: include.map(o => o.id), excludeTenantIds: exclude.map(o => o.id) }), onSuccess: onClose })
  const chosen = new Set([...include, ...exclude].map(o => o.id))
  const pick = (list: Org[], set: (v: Org[]) => void) => (
    <select value="" onChange={e => { const t = tenants.data?.find(x => x.id === e.target.value); if (t) set([...list, { id: t.id, name: t.name }]) }}>
      <option value="">Add an organisation…</option>
      {tenants.data?.filter(t => !chosen.has(t.id)).map(t => <option key={t.id} value={t.id}>{t.name}</option>)}
    </select>
  )
  const chips = (list: Org[], set: (v: Org[]) => void) => list.map(o =>
    <span key={o.id} className="badge neutral" style={{ marginRight: 6 }}>{o.name} <button type="button" className="btn sm" style={{ padding: '0 4px', marginLeft: 4 }} onClick={() => set(list.filter(x => x.id !== o.id))} aria-label={`Remove ${o.name}`}>×</button></span>)
  return (
    <Modal title={`Roll out ${flag.name}`} onClose={onClose}>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error ?? tenants.error} />
        {flag.state === 'RolledBack' && <div className="alert warn">It is rolled back: saving keeps it off until you resume.</div>}
        <Field label={`Share of organisations: ${pct}%`}>
          <input type="range" min="0" max="100" step="5" value={pct} onChange={e => setPct(Number(e.target.value))} />
        </Field>
        <p className="small muted">Start small (5–10%), watch System monitoring and support tickets, then raise it. Lowering it takes the feature away from the organisations above the new share.</p>
        <Field label="Always on (pilots)">{pick(include, setInclude)}</Field>
        {include.length > 0 && <div style={{ margin: '-4px 0 12px' }}>{chips(include, setInclude)}</div>}
        <Field label="Never on">{pick(exclude, setExclude)}</Field>
        {exclude.length > 0 && <div style={{ margin: '-4px 0 12px' }}>{chips(exclude, setExclude)}</div>}
        <button className="btn primary" disabled={save.isPending}>Save rollout</button>
      </form>
    </Modal>
  )
}
