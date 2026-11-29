import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt, isoDate } from '../../lib/api'
import { PP, useAuth } from '../../lib/auth'
import { StatutoryRules } from '../Statutory'
import { Badge, Empty, ErrorBox, Field, Loading, Modal, PageHead, Tabs } from '../../components/ui'

type Bank = { code: string; name: string; swiftCode?: string; branchCount: number }

export default function ReferenceDataPage() {
  const { can } = useAuth()
  const [tab, setTab] = useState<'banks' | 'vat' | 'statutory'>('banks')
  return (
    <>
      <PageHead title="Reference data" sub="Shared data every organisation uses. Changes apply to all of them." />
      <Tabs value={tab} onChange={setTab} tabs={[{ id: 'banks', label: 'Bank directory' }, { id: 'vat', label: 'VAT on invoices' }, ...(can(PP.StatutoryManage) ? [{ id: 'statutory' as const, label: 'Statutory rules' }] : [])]} />
      {tab === 'banks' && <Banks />}
      {tab === 'vat' && <Vat />}
      {tab === 'statutory' && <StatutoryRules platform canManage={can(PP.StatutoryManage)} canApprove={can(PP.StatutoryApprove)} />}
    </>
  )
}

function Banks() {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['platform-banks'], queryFn: () => api.get<{ active: Bank[]; retired: Bank[] }>('/api/platform/banks') })
  const [edit, setEdit] = useState<Bank | 'new' | null>(null)
  const [branches, setBranches] = useState<Bank | null>(null)
  const [importing, setImporting] = useState(false)
  const refresh = () => qc.invalidateQueries({ queryKey: ['platform-banks'] })
  const active = useMutation({ mutationFn: ({ code, on }: { code: string; on: boolean }) => api.post(`/api/platform/banks/${code}/active`, { active: on }), onSuccess: refresh })
  return (
    <div className="card">
      <div className="toolbar">
        <p className="small muted" style={{ margin: 0 }}>Clearing codes that payment files route on. Organisations can also add their own banks (a SACCO, say); those stay theirs.</p>
        <span style={{ flex: 1 }} />
        <button className="btn" onClick={() => setImporting(true)}>Import branches</button>
        <button className="btn primary" onClick={() => setEdit('new')}>Add bank</button>
      </div>
      <ErrorBox error={q.error ?? active.error} />
      {q.isLoading ? <Loading /> : !q.data?.active.length ? <Empty>No shared banks yet.</Empty> : <div className="table-wrap"><table>
        <thead><tr><th>Code</th><th>Bank</th><th>SWIFT</th><th className="num">Branches</th><th /></tr></thead>
        <tbody>{q.data.active.map(b => <tr key={b.code}>
          <td className="mono">{b.code}</td><td>{b.name}</td><td className="mono">{b.swiftCode ?? '—'}</td>
          <td className="num">{b.branchCount ? <button className="btn sm" onClick={() => setBranches(b)}>{b.branchCount}</button> : <span className="muted">none listed</span>}</td>
          <td style={{ whiteSpace: 'nowrap' }}><button className="btn sm" onClick={() => setEdit(b)}>Rename</button> <button className="btn sm" disabled={active.isPending} onClick={() => active.mutate({ code: b.code, on: false })}>Retire</button></td>
        </tr>)}</tbody>
      </table></div>}
      {!!q.data?.retired.length && <>
        <h4>Retired</h4>
        <div className="table-wrap"><table><tbody>{q.data.retired.map(b => <tr key={b.code}>
          <td className="mono">{b.code}</td><td>{b.name} <Badge status="neutral">Retired</Badge></td>
          <td><button className="btn sm" disabled={active.isPending} onClick={() => active.mutate({ code: b.code, on: true })}>Reinstate</button></td>
        </tr>)}</tbody></table></div>
      </>}
      <p className="small muted">Retiring a bank (merged or closed) stops new accounts choosing it; saved accounts keep their details. Once a bank has branches listed, branch codes are checked against them.</p>
      {edit && <BankDialog bank={edit === 'new' ? null : edit} onClose={() => { setEdit(null); refresh() }} />}
      {branches && <BranchesDialog bank={branches} onClose={() => setBranches(null)} />}
      {importing && <ImportDialog onClose={() => { setImporting(false); refresh() }} />}
    </div>
  )
}

function BankDialog({ bank, onClose }: { bank: Bank | null; onClose: () => void }) {
  const [f, setF] = useState({ code: bank?.code ?? '', name: bank?.name ?? '', swiftCode: bank?.swiftCode ?? '' })
  const save = useMutation({ mutationFn: () => api.post('/api/platform/banks', { ...f, swiftCode: f.swiftCode || null }), onSuccess: onClose })
  return (
    <Modal title={bank ? `Rename ${bank.name}` : 'Add a bank'} onClose={onClose}>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        <div className="form-grid">
          <Field label="Clearing code"><input value={f.code} onChange={e => setF({ ...f, code: e.target.value.trim() })} disabled={!!bank} required placeholder="e.g. 68" /></Field>
          <Field label="Name"><input value={f.name} onChange={e => setF({ ...f, name: e.target.value })} required /></Field>
          <Field label="SWIFT code"><input value={f.swiftCode} onChange={e => setF({ ...f, swiftCode: e.target.value.toUpperCase() })} /></Field>
        </div>
        <button className="btn primary" disabled={save.isPending}>Save</button>
      </form>
    </Modal>
  )
}

function BranchesDialog({ bank, onClose }: { bank: Bank; onClose: () => void }) {
  const q = useQuery({ queryKey: ['platform-branches', bank.code], queryFn: () => api.get<{ code: string; name: string }[]>(`/api/platform/banks/${bank.code}/branches`) })
  return (
    <Modal title={`${bank.name} branches`} onClose={onClose}>
      {q.isLoading ? <Loading /> : <div className="table-wrap" style={{ maxHeight: 420 }}><table><tbody>{q.data?.map(b => <tr key={b.code}><td className="mono">{b.code}</td><td>{b.name}</td></tr>)}</tbody></table></div>}
    </Modal>
  )
}

function ImportDialog({ onClose }: { onClose: () => void }) {
  const [csv, setCsv] = useState('')
  const save = useMutation({ mutationFn: () => api.post<{ added: number; updated: number; errors: string[] }>('/api/platform/banks/import-branches', { csv }) })
  return (
    <Modal title="Import branches" onClose={onClose}>
      <ErrorBox error={save.error} />
      {save.data ? <>
        <p>{save.data.added} added, {save.data.updated} renamed.</p>
        {save.data.errors.length > 0 && <div className="alert warn">{save.data.errors.length} lines skipped:<ul>{save.data.errors.slice(0, 10).map((e, i) => <li key={i}>{e}</li>)}</ul></div>}
        <button className="btn primary" onClick={onClose}>Done</button>
      </> : <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <p className="small">Paste lines of <span className="mono">bank code, branch code, branch name</span>, as in the bankers' association list. A header line is skipped. Existing branches are renamed; nothing is deleted.</p>
        <textarea value={csv} onChange={e => setCsv(e.target.value)} rows={10} style={{ width: '100%', fontFamily: 'monospace' }} required />
        <button className="btn primary" disabled={save.isPending}>Import</button>
      </form>}
    </Modal>
  )
}

type VatView = { configured: number; current: number; versions: { id: string; rate: number; effectiveFrom: string; reason: string; setByName?: string; createdAt: string; upcoming: boolean }[] }
const pct = (r: number) => `${(r * 100).toFixed(r * 100 % 1 ? 2 : 0)}%`

function Vat() {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['platform-vat'], queryFn: () => api.get<VatView>('/api/platform/vat') })
  const [f, setF] = useState({ percent: '', effectiveFrom: isoDate(1), reason: '' })
  const refresh = () => qc.invalidateQueries({ queryKey: ['platform-vat'] })
  const add = useMutation({ mutationFn: () => api.post('/api/platform/vat', { rate: Number(f.percent) / 100, effectiveFrom: f.effectiveFrom, reason: f.reason }), onSuccess: () => { setF({ percent: '', effectiveFrom: isoDate(1), reason: '' }); refresh() } })
  const withdraw = useMutation({ mutationFn: (id: string) => api.del(`/api/platform/vat/${id}`), onSuccess: refresh })
  if (!q.data) return q.error ? <ErrorBox error={q.error} /> : <Loading />
  const v = q.data
  return (
    <div className="grid c2">
      <div className="card">
        <h3>Rate in force: {pct(v.current)}</h3>
        <p className="small muted" style={{ marginTop: 0 }}>Each invoice uses the rate in force on its issue date and keeps it. Before any change below, the server's configured rate ({pct(v.configured)}) applies.</p>
        <ErrorBox error={withdraw.error} />
        {!v.versions.length ? <Empty>No changes recorded.</Empty> : <div className="table-wrap"><table>
          <thead><tr><th>From</th><th className="num">Rate</th><th>Reason</th><th /></tr></thead>
          <tbody>{v.versions.map(x => <tr key={x.id}>
            <td>{fmt.date(x.effectiveFrom)}{x.upcoming && <> <Badge status="Info">Upcoming</Badge></>}</td><td className="num">{pct(x.rate)}</td>
            <td className="small">{x.reason}<div className="muted">{x.setByName}, {fmt.date(x.createdAt)}</div></td>
            <td>{x.upcoming && <button className="btn sm" disabled={withdraw.isPending} onClick={() => withdraw.mutate(x.id)}>Withdraw</button>}</td>
          </tr>)}</tbody>
        </table></div>}
      </div>
      <div className="card">
        <h3>Schedule a change</h3>
        <form onSubmit={e => { e.preventDefault(); add.mutate() }}>
          <ErrorBox error={add.error} />
          <div className="form-grid">
            <Field label="New rate (%)"><input type="number" min="0" max="50" step="0.01" value={f.percent} onChange={e => setF({ ...f, percent: e.target.value })} required /></Field>
            <Field label="From"><input type="date" min={isoDate(1)} value={f.effectiveFrom} onChange={e => setF({ ...f, effectiveFrom: e.target.value })} required /></Field>
          </div>
          <Field label="Reason (e.g. the Finance Act)"><input value={f.reason} onChange={e => setF({ ...f, reason: e.target.value })} required /></Field>
          <p className="small muted">From tomorrow at the earliest. A rate already in force never changes; you can withdraw a change until it starts.</p>
          <button className="btn primary" disabled={add.isPending}>Schedule</button>
        </form>
      </div>
    </div>
  )
}
