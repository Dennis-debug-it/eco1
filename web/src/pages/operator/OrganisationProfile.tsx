import { useState } from 'react'
import { Link, useParams } from 'react-router-dom'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt, isoDate } from '../../lib/api'
import { PP, useAuth } from '../../lib/auth'
import { intervalsOf, priceLine, type Interval, type PlanView } from '../../lib/billing'
import { Badge, Empty, ErrorBox, Field, Loading, Modal, PageHead, ReasonDialog } from '../../components/ui'
import { scopeLabel, type SupportGrant } from '../../components/SupportAccess'
import { usePlans, useRefreshTenants, type TenantDetail } from './shared'

export default function OrganisationProfilePage() {
  const { id = '' } = useParams()
  const { can } = useAuth()
  const q = useQuery({ queryKey: ['platform-tenant', id], queryFn: () => api.get<TenantDetail>(`/api/platform/tenants/${id}`) })
  const billing = can(PP.BillingManage)
  const plans = usePlans(billing)
  const refresh = useRefreshTenants()
  const [plan, setPlan] = useState('')
  const [billed, setBilled] = useState<Interval>('Monthly')
  const [until, setUntil] = useState(isoDate(14))
  const [dialog, setDialog] = useState<'suspend' | 'block' | 'archive' | 'edit' | 'admin' | 'cancel' | 'grace' | null>(null)
  const act = useMutation({ mutationFn: ({ path, body }: { path: string; body?: unknown }) => api.post(`/api/platform/tenants/${id}/${path}`, body ?? {}), onSuccess: () => refresh(id) })

  const back = <Link to="/operator/organisations">← All organisations</Link>
  if (!q.data) return <><PageHead title="Organisation" sub={back} />{q.error ? <ErrorBox error={q.error} /> : <Loading />}</>
  const d = q.data, s = d.subscription
  // Read-only during its free trial: reopening goes back to the trial, or needs a new end date once it has passed.
  const readOnlyInTrial = !!s?.inTrialStage && ['Suspended', 'Cancelled'].includes(s.status)
  const trialOver = readOnlyInTrial && !!s?.trialEndsOn && s.trialEndsOn < isoDate(0)
  const reopensTrial = readOnlyInTrial && !trialOver
  // Quick extensions count from the current trial end, or from today once it has passed.
  const trialBase = s?.trialEndsOn && s.trialEndsOn > isoDate(0) ? s.trialEndsOn : isoDate(0)
  const extendTo = (date: string) => { if (confirm(`Extend the free trial to ${fmt.date(date)}? The organisation's administrators are emailed the new date.`)) act.mutate({ path: 'extend-trial', body: { until: date } }) }
  const priced = d.plan && d.plan.monthlyBaseFee != null ? (d.plan as PlanView) : null
  return (
    <>
      <PageHead title={d.tenant.name} sub={<>{back} · <span className="mono">{d.tenant.slug}</span></>} />
      {d.tenant.archivedAt && <div className="alert warn">Archived on {fmt.date(d.tenant.archivedAt)} by {d.tenant.archivedBy}: {d.tenant.archiveReason}. Nobody can sign in. Every record is kept.</div>}
      <ErrorBox error={act.error} />
      <div className="grid c2" style={{ marginBottom: 16 }}>
        <div className="card">
          <h3>Account</h3>
          <dl className="kv">
            <dt>Sign-in code</dt><dd className="mono">{d.tenant.slug}</dd>
            <dt>Created</dt><dd>{fmt.date(d.tenant.createdAt)}</dd>
            <dt>Payroll country</dt><dd>{d.jurisdictions.find(j => j.code === d.tenant.defaultJurisdiction)?.name ?? d.tenant.defaultJurisdiction} · {d.tenant.defaultCurrency}</dd>
            <dt>Status</dt><dd>{s ? <Badge status={s.status} /> : <Badge status="Managed" />} {s?.suspensionReason && <span className="small muted">{s.suspensionReason}</span>}{!d.tenant.isActive && <> <Badge status="Error">Sign-in blocked</Badge></>}</dd>
            {d.migration && (d.migration.inMigration || d.migration.goLiveSignedAt) && <><dt>Migration</dt><dd>{d.migration.inMigration
              ? <><Badge status="Warning">Migrating</Badge> <span className="small muted">since {fmt.date(d.migration.migrationStartedAt!)}; nothing paid or filed until go-live</span></>
              : <span className="small">Live since {fmt.date(d.migration.goLiveSignedAt!)} ({d.migration.goLiveSignedBy}), paying from {fmt.date(d.migration.goLiveFrom!)}</span>}</dd></>}
            <dt>Plan</dt><dd>{d.plan ? (priced ? `${d.plan.name} (${priceLine(priced)})` : d.plan.name) : 'Operator-managed: not billed here'}</dd>
            {s?.trialEndsOn && <><dt>Trial ends</dt><dd>{fmt.date(s.trialEndsOn)}{s.activatedAt ? ' · billing details given' : ''}</dd></>}
            {s?.currentPeriodEnd && <><dt>Period</dt><dd>{fmt.date(s.currentPeriodStart)} – {fmt.date(s.currentPeriodEnd)}{s.cancelAtPeriodEnd && ' · cancels at end of paid term'}</dd></>}
            {s && <><dt>Billed</dt><dd>{s.interval ?? 'Monthly'}{s.interval !== 'Monthly' && s.termEnd && ` · base fee paid to ${fmt.date(s.termEnd)}`}{s.nextInterval && ` · then ${s.nextInterval.toLowerCase()}`}</dd></>}
            {s?.billingEmail && <><dt>Billing contact</dt><dd>{s.billingName} · {s.billingEmail}{s.billingTaxPin && <> · <span className="mono">{s.billingTaxPin}</span></>}</dd></>}
          </dl>
        </div>
        <div className="card">
          <h3>Usage</h3>
          <dl className="kv">
            <dt>Employees</dt><dd>{d.usage.employees}{d.plan?.maxEmployees ? ` / ${d.plan.maxEmployees}` : ''}</dd>
            <dt>Companies</dt><dd>{d.usage.legalEntities}{d.plan?.maxLegalEntities ? ` / ${d.plan.maxLegalEntities}` : ''}</dd>
            <dt>Active users</dt><dd>{d.usage.users}</dd>
            <dt>Payroll runs</dt><dd>{d.usage.payrollRuns}</dd>
            <dt>Administrators</dt><dd>{d.administrators.length === 0 ? <span className="muted">None active</span> : d.administrators.map(a => <div key={a.email}>{a.displayName} · {a.email}{!a.emailVerified && ' (email unconfirmed)'}{!a.mfaEnabled && ' (no 2-step)'}</div>)}</dd>
          </dl>
        </div>
      </div>

      <div className="card">
        <h3>Setting up</h3>
        <p className="small muted" style={{ marginTop: 0 }}>{d.onboarding.filter(s => s.done).length} of {d.onboarding.length} done</p>
        <ul style={{ listStyle: 'none', padding: 0, margin: 0 }}>{d.onboarding.map(s => <li key={s.key} style={{ marginBottom: 4 }}>
          <span aria-hidden style={{ display: 'inline-block', width: 20 }}>{s.done ? '✓' : '○'}</span><span className={s.done ? '' : 'muted'}>{s.label}</span><span className="sr-only">{s.done ? ' (done)' : ' (not yet)'}</span>
        </li>)}</ul>
      </div>

      {s && <Entitlements id={id} canEdit={billing} />}
      {can(PP.SupportRequest) && !d.tenant.archivedAt && <OperatorSupport id={id} />}

      {(billing || can(PP.TenantsManage)) && <div className="card">
        <h3>Actions</h3>
        <div className="toolbar" style={{ flexWrap: 'wrap' }}>
          {billing && <>
            <select value={plan} onChange={e => setPlan(e.target.value)} aria-label="Plan"><option value="">Choose plan…</option>{plans.data?.filter(p => p.plan.isActive).map(p => <option key={p.plan.code} value={p.plan.code}>{p.plan.name}{p.plan.isPublic ? '' : ' (private)'}</option>)}</select>
            {!s && (() => { const p = plans.data?.find(x => x.plan.code === plan)?.plan; return p && intervalsOf(p).length > 1 && <select value={billed} onChange={e => setBilled(e.target.value as Interval)} aria-label="Billed">{intervalsOf(p).map(i => <option key={i} value={i}>{i}</option>)}</select> })()}
            <button className="btn" disabled={!plan || act.isPending} onClick={() => act.mutate({ path: s ? 'plan' : 'subscription', body: { planCode: plan, interval: s ? undefined : billed } })}>{s ? 'Change plan' : 'Start subscription'}</button>
            {s && priced && intervalsOf(priced).length > 1 && <select value={s.nextInterval ?? s.interval ?? 'Monthly'} disabled={act.isPending} onChange={e => act.mutate({ path: 'interval', body: { interval: e.target.value } })} aria-label="Billing interval" title="Applies from the next renewal">
              {intervalsOf(priced).map(i => <option key={i} value={i}>Bill {i.toLowerCase()}</option>)}
            </select>}
            {s && s.inTrialStage && ['Trialing', 'Suspended', 'Cancelled'].includes(s.status) && <>
              {[7, 14, 30].map(n => <button key={n} className="btn" disabled={act.isPending} title={`Extend to ${fmt.date(addDays(trialBase, n))}`} onClick={() => extendTo(addDays(trialBase, n))}>Trial +{n} days</button>)}
              <input type="date" value={until} min={isoDate(1)} onChange={e => setUntil(e.target.value)} aria-label="Extend trial until" />
              <button className="btn" disabled={act.isPending || !until || until <= isoDate(0)} onClick={() => extendTo(until)}>Extend trial to date</button>
            </>}
            {s && !['Suspended', 'Cancelled'].includes(s.status) && <button className="btn" onClick={() => setDialog('suspend')}>Make read-only</button>}
            {s && ['Suspended', 'Cancelled', 'PastDue'].includes(s.status) && !trialOver && <button className="btn" disabled={act.isPending} onClick={() => act.mutate({ path: 'reactivate' })}>{reopensTrial ? 'Reopen trial' : 'Reactivate'}</button>}
            {s && !s.inTrialStage && <button className="btn" onClick={() => setDialog('grace')}>Payment terms</button>}
            {s && s.status !== 'Cancelled' && <button className="btn danger" onClick={() => setDialog('cancel')}>Cancel subscription</button>}
          </>}
          {can(PP.TenantsManage) && !d.tenant.archivedAt && <>
            <button className="btn" onClick={() => setDialog('edit')}>Edit details</button>
            <button className="btn" onClick={() => setDialog('admin')}>Add administrator</button>
            {d.tenant.isActive
              ? <button className="btn danger" onClick={() => setDialog('block')}>Block sign-in</button>
              : <button className="btn" disabled={act.isPending} onClick={() => act.mutate({ path: 'access', body: { enabled: true } })}>Allow sign-in</button>}
            <button className="btn danger" onClick={() => setDialog('archive')}>Archive</button>
          </>}
          {can(PP.TenantsManage) && d.tenant.archivedAt && <button className="btn" disabled={act.isPending} onClick={() => act.mutate({ path: 'restore' })}>Restore</button>}
        </div>
        {billing && reopensTrial && <p className="small muted">Reopening returns the account to its free trial, ending {fmt.date(s!.trialEndsOn!)}. Billing starts only if the customer adds billing details before then.</p>}
        {billing && trialOver && <p className="small muted">The free trial ended on {fmt.date(s!.trialEndsOn!)}. To reopen the account, extend the trial to a new date; the customer can also start paying from their Billing page.</p>}
      </div>}

      {can(PP.BillingRead) && <div className="card">
        <h3>Invoices</h3>
        {d.invoices.length === 0 ? <Empty>No invoices.</Empty> : <div className="table-wrap"><table><thead><tr><th>Number</th><th>Period</th><th>Due</th><th className="num">Total</th><th className="num">Paid</th><th>Status</th><th /></tr></thead>
          <tbody>{d.invoices.map(i => <tr key={i.id}><td className="mono">{i.number}</td><td>{fmt.date(i.periodStart)} – {fmt.date(i.periodEnd)}</td><td>{fmt.date(i.dueOn)}</td><td className="num">{fmt.money(i.total, i.currency)}</td><td className="num">{fmt.money(i.amountPaid, i.currency)}</td><td><Badge status={i.status} /></td>
            <td><button className="btn sm" onClick={() => api.preview(`/api/platform/invoices/${i.id}/pdf`)}>PDF</button></td></tr>)}</tbody></table></div>}
        {d.payments.length > 0 && <>
          <h3>Payments</h3>
          <div className="table-wrap"><table><thead><tr><th>Received</th><th>Method</th><th>Reference</th><th className="num">Amount</th><th /></tr></thead>
            <tbody>{d.payments.map(p => <tr key={p.id}><td>{fmt.date(p.receivedAt)}</td><td>{p.method}</td><td className="mono">{p.reference}</td><td className="num">{fmt.money(p.amount)}</td>
              <td><button className="btn sm" onClick={() => api.download(`/api/platform/payments/${p.id}/receipt`)}>Receipt</button></td></tr>)}</tbody></table></div>
        </>}
      </div>}

      <div className="card">
        <h3>Account history</h3>
        {d.history.length === 0 ? <Empty>Nothing yet.</Empty> : <div className="table-wrap"><table><tbody>{d.history.map((h, i) => <tr key={i}><td>{fmt.dateTime(h.occurredAt)}</td><td className="mono small">{h.action}</td><td>{h.actorName}</td><td className="small muted" style={{ whiteSpace: 'normal' }}>{h.details}</td></tr>)}</tbody></table></div>}
      </div>

      {dialog === 'suspend' && <ReasonDialog title="Make the account read-only" label="Reason (sent to the customer)" required danger confirmLabel="Make read-only" onClose={() => setDialog(null)}
        onConfirm={async reason => { await api.post(`/api/platform/tenants/${id}/suspend`, { reason }); refresh(id) }}>
        <p className="small">They can still sign in, view and export their records, and settle billing. Use this for non-payment handled outside the normal cycle.</p>
      </ReasonDialog>}
      {dialog === 'block' && <ReasonDialog title="Block all sign-ins" label="Reason (kept in the audit log)" required danger confirmLabel="Block sign-in" onClose={() => setDialog(null)}
        onConfirm={async reason => { await api.post(`/api/platform/tenants/${id}/access`, { enabled: false, reason }); refresh(id) }}>
        <p className="small">Everyone in this organisation is signed out now, and nobody, including employees on self-service, can sign in until you allow it again. For abuse or a legal hold; for non-payment, use read-only instead.</p>
      </ReasonDialog>}
      {dialog === 'archive' && <ReasonDialog title="Archive the organisation" label="Reason (kept in the audit log)" required danger confirmLabel="Archive" onClose={() => setDialog(null)}
        onConfirm={async reason => { await api.post(`/api/platform/tenants/${id}/archive`, { reason }); refresh(id) }}>
        <p className="small">For a customer that has left or never started. Everyone is signed out and nobody can sign in, and the organisation leaves your working lists. Nothing is deleted, and you can restore it. The subscription must be cancelled (or the trial lapsed) and nothing owed.</p>
      </ReasonDialog>}
      {dialog === 'edit' && <EditDetails d={d} onClose={() => { setDialog(null); refresh(id) }} />}
      {dialog === 'cancel' && <CancelDialog id={id} d={d} onClose={() => { setDialog(null); refresh(id) }} />}
      {dialog === 'grace' && <GraceDialog id={id} current={d.subscription?.graceDaysOverride ?? null} onClose={() => { setDialog(null); refresh(id) }} />}
      {dialog === 'admin' && <AddAdministrator d={d} onClose={() => { setDialog(null); refresh(id) }} />}
    </>
  )
}

function EditDetails({ d, onClose }: { d: TenantDetail; onClose: () => void }) {
  const [f, setF] = useState({ name: d.tenant.name, defaultJurisdiction: d.tenant.defaultJurisdiction })
  const currency = d.jurisdictions.find(j => j.code === f.defaultJurisdiction)?.currency ?? d.tenant.defaultCurrency
  const save = useMutation({ mutationFn: () => api.put(`/api/platform/tenants/${d.tenant.id}`, { ...f, defaultCurrency: currency }), onSuccess: onClose })
  return (
    <Modal title="Organisation details" onClose={onClose}>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        <div className="form-grid">
          <Field label="Name"><input value={f.name} onChange={e => setF({ ...f, name: e.target.value })} required /></Field>
          <Field label="Payroll country"><select value={f.defaultJurisdiction} onChange={e => setF({ ...f, defaultJurisdiction: e.target.value })}>{d.jurisdictions.map(j => <option key={j.code} value={j.code}>{j.name}</option>)}</select></Field>
          <Field label="Currency"><input value={currency} disabled /></Field>
          <Field label="Sign-in code"><input value={d.tenant.slug} disabled /></Field>
        </div>
        <p className="small muted">The sign-in code can't change: everyone in the organisation uses it to sign in. Each company's own legal details are kept by the customer under Organisation.</p>
        <button className="btn primary" disabled={save.isPending}>Save</button>
      </form>
    </Modal>
  )
}

function AddAdministrator({ d, onClose }: { d: TenantDetail; onClose: () => void }) {
  const [f, setF] = useState({ email: '', name: '', reason: '' })
  const save = useMutation({ mutationFn: () => api.post<{ email: string; invited: boolean }>(`/api/platform/tenants/${d.tenant.id}/administrators`, f) })
  if (save.data) return (
    <Modal title="Administrator added" onClose={onClose}>
      <p>{save.data.invited
        ? <>An email to <b>{save.data.email}</b> lets them choose a password (the link works once, for 3 days). You never see it.</>
        : <><b>{save.data.email}</b> already had an account here and is now an administrator. They've been told by email.</>}</p>
      <p className="small muted">The organisation's other administrators were told who was added and why.</p>
      <button className="btn primary" onClick={onClose}>Done</button>
    </Modal>
  )
  return (
    <Modal title={`Add an administrator to ${d.tenant.name}`} onClose={onClose}>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        <div className="alert warn">An administrator can see everyone's pay. Only do this when the organisation can't do it itself (for example, its only administrator has left), and confirm who is asking first.</div>
        <div className="form-grid">
          <Field label="Name"><input value={f.name} onChange={e => setF({ ...f, name: e.target.value })} required /></Field>
          <Field label="Email"><input type="email" value={f.email} onChange={e => setF({ ...f, email: e.target.value })} required /></Field>
        </div>
        <Field label="Why, and how you confirmed it (sent to the existing administrators)"><input value={f.reason} onChange={e => setF({ ...f, reason: e.target.value })} required /></Field>
        <button className="btn primary" disabled={save.isPending}>Add administrator</button>
      </form>
    </Modal>
  )
}

type EntitlementView = {
  managed: boolean; plan?: { code: string; name: string }; limitsReason?: string
  features: { feature: string; label: string; inPlan: boolean; effective: boolean; override?: { enabled: boolean; reason: string; expiresOn?: string; setByName?: string; expired: boolean } | null }[]
  limits: { key: string; label: string; plan?: number | null; override?: number | null; effective?: number | null; used: number }[]
}

function Entitlements({ id, canEdit }: { id: string; canEdit: boolean }) {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['platform-entitlements', id], queryFn: () => api.get<EntitlementView>(`/api/platform/tenants/${id}/entitlements`) })
  const [change, setChange] = useState<{ feature: string; label: string; enabled: boolean } | null>(null)
  const [limits, setLimits] = useState(false)
  const refresh = () => qc.invalidateQueries({ queryKey: ['platform-entitlements', id] })
  const reset = useMutation({ mutationFn: (feature: string) => api.put(`/api/platform/tenants/${id}/features/${feature}`, { enabled: null }), onSuccess: refresh })
  if (!q.data) return <div className="card"><h3>Entitlements</h3>{q.error ? <ErrorBox error={q.error} /> : <Loading />}</div>
  const e = q.data
  return (
    <div className="card">
      <h3>Entitlements</h3>
      <p className="small muted" style={{ marginTop: 0 }}>What the {e.plan?.name} plan gives, adjusted for this organisation. Payroll, statutory returns, employees, leave and self-service are in every plan.</p>
      <ErrorBox error={reset.error} />
      <div className="grid c2">
        <div className="table-wrap"><table>
          <thead><tr><th>Feature</th><th>Plan</th><th>Now</th><th /></tr></thead>
          <tbody>{e.features.map(f => <tr key={f.feature}>
            <td>{f.label}{f.override && !f.override.expired && <div className="small muted">{f.override.enabled ? 'Switched on' : 'Switched off'}{f.override.expiresOn ? ` until ${fmt.date(f.override.expiresOn)}` : ''}: {f.override.reason}</div>}</td>
            <td>{f.inPlan ? 'Yes' : 'No'}</td>
            <td>{f.effective ? <Badge status="Active">On</Badge> : <Badge status="neutral">Off</Badge>}</td>
            <td style={{ whiteSpace: 'nowrap' }}>{canEdit && <>
              <button className="btn sm" onClick={() => setChange({ feature: f.feature, label: f.label, enabled: !f.effective })}>{f.effective ? 'Switch off' : 'Switch on'}</button>
              {f.override && <> <button className="btn sm" disabled={reset.isPending} onClick={() => reset.mutate(f.feature)}>Use plan</button></>}
            </>}</td>
          </tr>)}</tbody>
        </table></div>
        <div>
          <div className="table-wrap"><table>
            <thead><tr><th>Limit</th><th className="num">Used</th><th className="num">Plan</th><th className="num">Agreed</th></tr></thead>
            <tbody>{e.limits.map(l => <tr key={l.key}>
              <td>{l.label}</td><td className="num">{l.used}{l.effective != null && l.used >= l.effective && <span className="muted"> (full)</span>}</td>
              <td className="num">{l.plan ?? '∞'}</td><td className="num">{l.override ?? '—'}</td>
            </tr>)}</tbody>
          </table></div>
          {e.limitsReason && <p className="small muted">Agreed limits: {e.limitsReason}</p>}
          <p className="small muted">Staff accounts are users with any role besides Employee; self-service accounts are free.</p>
          {canEdit && <button className="btn sm" onClick={() => setLimits(true)}>Change limits</button>}
        </div>
      </div>
      {change && <FeatureDialog id={id} change={change} onClose={() => { setChange(null); refresh() }} />}
      {limits && <LimitsDialog id={id} e={e} onClose={() => { setLimits(false); refresh() }} />}
    </div>
  )
}

function FeatureDialog({ id, change, onClose }: { id: string; change: { feature: string; label: string; enabled: boolean }; onClose: () => void }) {
  const [f, setF] = useState({ reason: '', expiresOn: '' })
  const save = useMutation({ mutationFn: () => api.put(`/api/platform/tenants/${id}/features/${change.feature}`, { enabled: change.enabled, reason: f.reason, expiresOn: f.expiresOn || null }), onSuccess: onClose })
  return (
    <Modal title={`${change.enabled ? 'Switch on' : 'Switch off'} ${change.label}`} onClose={onClose}>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        <Field label="Reason (kept in the organisation's audit log)"><input value={f.reason} onChange={e => setF({ ...f, reason: e.target.value })} placeholder="e.g. three-month pilot agreed with the director" required /></Field>
        <Field label="Until (empty = until changed)"><input type="date" value={f.expiresOn} min={isoDate(0)} onChange={e => setF({ ...f, expiresOn: e.target.value })} /></Field>
        <p className="small muted">Applies within a minute. {change.enabled ? 'When it ends, the plan decides again.' : 'Their records in this module are kept and come back when it is switched on.'}</p>
        <button className="btn primary" disabled={save.isPending}>{change.enabled ? 'Switch on' : 'Switch off'}</button>
      </form>
    </Modal>
  )
}

function LimitsDialog({ id, e, onClose }: { id: string; e: EntitlementView; onClose: () => void }) {
  const get = (k: string) => e.limits.find(l => l.key === k)?.override ?? null
  const [f, setF] = useState({ maxEmployees: get('employees'), maxLegalEntities: get('legalEntities'), maxUsers: get('users'), reason: e.limitsReason ?? '' })
  const save = useMutation({ mutationFn: () => api.put(`/api/platform/tenants/${id}/limits`, f), onSuccess: onClose })
  const num = (k: 'maxEmployees' | 'maxLegalEntities' | 'maxUsers') => (ev: { target: { value: string } }) => setF({ ...f, [k]: ev.target.value === '' ? null : Number(ev.target.value) })
  return (
    <Modal title="Limits for this organisation" onClose={onClose}>
      <form onSubmit={ev => { ev.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        <p className="small muted">Leave a box empty to use the plan's limit. A limit below current use stops new additions but never removes anything.</p>
        <div className="form-grid">
          <Field label="Employees"><input type="number" min="1" value={f.maxEmployees ?? ''} onChange={num('maxEmployees')} /></Field>
          <Field label="Companies"><input type="number" min="1" value={f.maxLegalEntities ?? ''} onChange={num('maxLegalEntities')} /></Field>
          <Field label="Staff accounts"><input type="number" min="1" value={f.maxUsers ?? ''} onChange={num('maxUsers')} /></Field>
        </div>
        <Field label="Reason (e.g. the agreement these come from)"><input value={f.reason} onChange={ev => setF({ ...f, reason: ev.target.value })} /></Field>
        <button className="btn primary" disabled={save.isPending}>Save limits</button>
      </form>
    </Modal>
  )
}

function CancelDialog({ id, d, onClose }: { id: string; d: TenantDetail; onClose: () => void }) {
  const s = d.subscription!
  const trial = !!s.inTrialStage
  const [f, setF] = useState({ reason: '', immediately: false })
  const save = useMutation({ mutationFn: () => api.post(`/api/platform/tenants/${id}/cancel`, f), onSuccess: onClose })
  return (
    <Modal title="Cancel the subscription" onClose={onClose}>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        <Field label="Reason (sent to the customer)"><input value={f.reason} onChange={e => setF({ ...f, reason: e.target.value })} required /></Field>
        {trial
          ? <p className="small">The trial ends now and the account becomes read-only. Nothing is billed.</p>
          : <label className="field inline" style={{ display: 'block', margin: '8px 0' }}><input type="checkbox" checked={f.immediately} onChange={e => setF({ ...f, immediately: e.target.checked })} /> End it now instead of on {fmt.date(s.currentPeriodEnd)}</label>}
        <p className="small muted">Records are kept and can be exported. Unpaid invoices stay payable.{!trial && !f.immediately && ' The current period is billed as usual.'}</p>
        <button className="btn danger" disabled={save.isPending}>Cancel subscription</button>
      </form>
    </Modal>
  )
}

function GraceDialog({ id, current, onClose }: { id: string; current: number | null; onClose: () => void }) {
  const [f, setF] = useState({ days: current == null ? '' : String(current), reason: '' })
  const save = useMutation({ mutationFn: () => api.put(`/api/platform/tenants/${id}/grace`, { days: f.days === '' ? null : Number(f.days), reason: f.reason || null }), onSuccess: onClose })
  return (
    <Modal title="Payment terms" onClose={onClose}>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        <p className="small">How many days after an invoice falls due the account may stay fully usable before it turns read-only. Leave empty for the platform default.</p>
        <div className="form-grid">
          <Field label="Days of grace"><input type="number" min="0" max="90" value={f.days} onChange={e => setF({ ...f, days: e.target.value })} /></Field>
          <Field label="Reason"><input value={f.reason} onChange={e => setF({ ...f, reason: e.target.value })} placeholder="e.g. 30-day terms in the contract" /></Field>
        </div>
        <button className="btn primary" disabled={save.isPending}>Save</button>
      </form>
    </Modal>
  )
}

/** Ask for time-limited access to help this organisation, and open it once approved (in a tab of its own). */
function OperatorSupport({ id }: { id: string }) {
  const { can, user } = useAuth()
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['platform-support', id], queryFn: () => api.get<SupportGrant[]>(`/api/platform/tenants/${id}/support-access`), refetchInterval: 30_000 })
  const refresh = () => qc.invalidateQueries({ queryKey: ['platform-support', id] })
  const [f, setF] = useState({ reason: '', scope: 'ReadOnly', includesPay: false, minutes: 60, breakGlass: false })
  const [asking, setAsking] = useState(false)
  const ask = useMutation({ mutationFn: () => api.post(`/api/platform/tenants/${id}/support-access`, f), onSuccess: () => { setAsking(false); setF({ ...f, reason: '', breakGlass: false }); refresh() } })
  const open = useMutation({
    mutationFn: (g: SupportGrant) => api.post<{ token: string }>(`/api/platform/support-access/${g.id}/session`),
    onSuccess: r => { window.open(`/support-session#token=${encodeURIComponent(r.token)}`, '_blank', 'noopener') },
  })
  const end = useMutation({ mutationFn: (g: SupportGrant) => api.post(`/api/platform/support-access/${g.id}/end`), onSuccess: refresh })
  return (
    <div className="card">
      <div className="toolbar"><h3 style={{ margin: 0 }}>Support access</h3><span style={{ flex: 1 }} /><button className="btn" onClick={() => setAsking(true)}>Request access</button></div>
      <p className="small muted">To see the organisation as its staff do, ask for time-limited access. Its administrators approve it; every page you open is recorded in their audit log. You never see passwords, billing or API keys, and can't approve or pay payroll.</p>
      <ErrorBox error={q.error ?? open.error ?? end.error} />
      {q.isLoading ? <Loading /> : !q.data?.length ? <Empty>No requests yet.</Empty> : <div className="table-wrap"><table>
        <thead><tr><th>Requested</th><th>By</th><th>Reason</th><th>Access</th><th>Status</th><th /></tr></thead>
        <tbody>{q.data.map(g => <tr key={g.id}>
          <td className="small">{fmt.dateTime(g.createdAt)}</td><td>{g.operatorName}</td><td className="small" style={{ whiteSpace: 'normal', maxWidth: 300 }}>{g.reason}</td>
          <td className="small">{scopeLabel(g)}, {g.minutes} min</td>
          <td>{g.live ? <Badge status="Active">Open until {fmt.dateTime(g.expiresAt)}</Badge> : <Badge status={g.status === 'Requested' ? 'Pending' : 'neutral'}>{g.status === 'Requested' ? 'Waiting for approval' : g.status}</Badge>}{g.breakGlass && <div className="small muted">Emergency</div>}</td>
          <td style={{ whiteSpace: 'nowrap' }}>{g.live && g.operatorUserId === user?.id && <><button className="btn sm primary" disabled={open.isPending} onClick={() => open.mutate(g)}>Open session</button> </>}
            {(g.live || g.status === 'Requested') && <button className="btn sm" disabled={end.isPending} onClick={() => end.mutate(g)}>{g.live ? 'End' : 'Withdraw'}</button>}</td>
        </tr>)}</tbody>
      </table></div>}
      {asking && <Modal title="Request support access" onClose={() => setAsking(false)}>
        <form onSubmit={e => { e.preventDefault(); ask.mutate() }}>
          <ErrorBox error={ask.error} />
          <Field label="What you need to do, and why (the administrators read this)"><input value={f.reason} onChange={e => setF({ ...f, reason: e.target.value })} required minLength={10} /></Field>
          <div className="form-grid">
            <Field label="Access"><select value={f.scope} onChange={e => setF({ ...f, scope: e.target.value })}><option value="ReadOnly">Read-only</option><option value="ReadWrite">Read and change</option></select></Field>
            <Field label="For"><select value={f.minutes} onChange={e => setF({ ...f, minutes: Number(e.target.value) })}>{[30, 60, 120, 240].map(m => <option key={m} value={m}>{m < 60 ? `${m} minutes` : `${m / 60} hour${m > 60 ? 's' : ''}`}</option>)}</select></Field>
          </div>
          <label className="field inline" style={{ display: 'block', margin: '8px 0' }}><input type="checkbox" checked={f.includesPay} onChange={e => setF({ ...f, includesPay: e.target.checked })} /> I need to see pay figures</label>
          {can(PP.SupportBreakGlass) && <label className="field inline" style={{ display: 'block', margin: '8px 0' }}><input type="checkbox" checked={f.breakGlass} onChange={e => setF({ ...f, breakGlass: e.target.checked })} /> Emergency: open now without waiting for approval (administrators are emailed at once)</label>}
          <button className={`btn ${f.breakGlass ? 'danger' : 'primary'}`} disabled={ask.isPending}>{f.breakGlass ? 'Open emergency access' : 'Send request'}</button>
        </form>
      </Modal>}
    </div>
  )
}

/** A YYYY-MM-DD date moved by whole days, without time-zone drift. */
function addDays(ymd: string, days: number) {
  const [y, m, d] = ymd.split('-').map(Number)
  return new Date(Date.UTC(y, m - 1, d + days)).toISOString().slice(0, 10)
}
