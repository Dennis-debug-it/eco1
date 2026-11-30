import { useEffect, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { Badge, ErrorBox, Field, Loading, PageHead } from '../../components/ui'
import { Link } from 'react-router-dom'

type Editable = {
  signupEnabled?: boolean | null; requireEmailVerification?: boolean | null; trialDays?: number | null; graceDays?: number | null; invoiceDueDays?: number | null
  defaultPlan?: string | null; dataRetentionDays?: number | null; paymentReminderDays?: number | null; finalNoticeDays?: number | null; sellerName?: string | null; sellerTaxPin?: string | null; sellerAddress?: string | null; paymentInstructions?: string | null; supportEmail?: string | null
}
type SettingsView = {
  saasEnabled: boolean; stored: (Editable & { updatedAt?: string }) | null; defaults: Required<Editable>
  maintenance: { on: boolean; message?: string; since?: string }
  fixedSettings: { vatRate: number; authMode: string; notificationsEnabled: boolean; notificationProvider: string; webhooksEnabled: boolean; portalUrl?: string; signupBotCheck?: string | null }
  jurisdictions: { code: string; name: string; currency: string }[]
  channels: { channel: string; sent24h: number; failed24h: number; pending: number }[]
}

const empty: Editable = {}

export default function ConfigurationPage() {
  const q = useQuery({ queryKey: ['platform-settings'], queryFn: () => api.get<SettingsView>('/api/platform/settings') })
  return (
    <>
      <PageHead title="Platform configuration" sub="Settings for every organisation on the platform. Empty fields use the server's configuration." />
      <ErrorBox error={q.error} />
      {q.isLoading ? <Loading /> : q.data && <>
        <Maintenance s={q.data} />
        <SettingsForm s={q.data} />
        <div className="grid c2" style={{ marginTop: 16 }}>
          <div className="card">
            <h3>Set on the server</h3>
            <p className="small muted" style={{ marginTop: 0 }}>Changed in the server configuration by whoever runs the deployment, not here.</p>
            <dl className="kv">
              <dt>SaaS mode</dt><dd>{q.data.saasEnabled ? 'On: sign-ups, plans and billing' : 'Off: licensed single-customer install'}</dd>
              <dt>VAT on invoices</dt><dd>{(q.data.fixedSettings.vatRate * 100).toFixed(0)}% by default; dated changes under Reference data</dd>
              <dt>Sign-in</dt><dd>{q.data.fixedSettings.authMode === 'Ecosys' ? 'Shared Ecosys identity service' : 'Built-in passwords and authenticator apps'}</dd>
              <dt>Customer portal</dt><dd className="mono small">{q.data.fixedSettings.portalUrl ?? '—'}</dd>
              <dt>Bot check on sign-up</dt><dd>{q.data.fixedSettings.signupBotCheck ? `On (Cloudflare ${q.data.fixedSettings.signupBotCheck})` : <span style={{ color: 'var(--danger)' }}>None: set Captcha:Provider, SiteKey and SecretKey before advertising sign-up</span>}</dd>
              <dt>Webhooks</dt><dd>{q.data.fixedSettings.webhooksEnabled ? 'Sending' : 'Switched off'}</dd>
              <dt>Payroll countries</dt><dd>{q.data.jurisdictions.map(j => `${j.name} (${j.currency})`).join(', ')}</dd>
            </dl>
          </div>
          <div className="card">
            <h3>Elsewhere in Settings</h3>
            <dl className="kv">
              <dt>Email delivery</dt><dd><Link to="/operator/email">The mail server for sign-in links, codes and notices</Link></dd>
              <dt>Feature rollouts</dt><dd><Link to="/operator/rollouts">Gradual switch-on and rollback</Link></dd>
              <dt>Reference data</dt><dd><Link to="/operator/reference">Statutory rules, banks and VAT rates</Link></dd>
              <dt>SMS and WhatsApp</dt><dd>{q.data.fixedSettings.notificationProvider === 'Ecosys' ? 'Ecosys Notifications service' : 'Not delivered (development log)'}; set in the server configuration</dd>
            </dl>
          </div>
        </div>
      </>}
    </>
  )
}

function Maintenance({ s }: { s: SettingsView }) {
  const qc = useQueryClient()
  const [message, setMessage] = useState('')
  const save = useMutation({
    mutationFn: (on: boolean) => api.post('/api/platform/maintenance', { on, message }),
    onSuccess: () => { qc.invalidateQueries({ queryKey: ['platform-settings'] }); qc.invalidateQueries({ queryKey: ['billing-status'] }) },
  })
  const m = s.maintenance
  return (
    <div className="card" style={m.on ? { borderColor: 'var(--warn, #b45309)' } : undefined}>
      <h3>Maintenance mode</h3>
      <ErrorBox error={save.error} />
      {m.on
        ? <>
          <p><Badge status="Warning">On</Badge> since {fmt.dateTime(m.since)}. Customers see: <i>{m.message}</i></p>
          <p className="small muted">They can sign in, view and export, but every change is refused until you switch it off. The operator console is unaffected.</p>
          <button className="btn primary" disabled={save.isPending} onClick={() => save.mutate(false)}>Switch off maintenance mode</button>
        </>
        : <form onSubmit={e => { e.preventDefault(); save.mutate(true) }}>
          <p className="small muted" style={{ marginTop: 0 }}>Pauses every change in every organisation, for upgrades or an incident. Customers keep reading and exporting, and see your message.</p>
          <Field label="Message to customers"><input value={message} onChange={e => setMessage(e.target.value)} placeholder="e.g. Database upgrade until 22:00 EAT." required /></Field>
          <button className="btn danger" disabled={save.isPending}>Switch on maintenance mode</button>
        </form>}
    </div>
  )
}

function SettingsForm({ s }: { s: SettingsView }) {
  const qc = useQueryClient()
  const [f, setF] = useState<Editable>(s.stored ?? empty)
  useEffect(() => setF(s.stored ?? empty), [s.stored])
  const save = useMutation({ mutationFn: () => api.put('/api/platform/settings', f), onSuccess: () => qc.invalidateQueries({ queryKey: ['platform-settings'] }) })
  const d = s.defaults
  const text = (k: keyof Editable) => ({ value: (f[k] as string | null | undefined) ?? '', onChange: (e: { target: { value: string } }) => setF({ ...f, [k]: e.target.value || null }) })
  const num = (k: keyof Editable) => ({ value: (f[k] as number | null | undefined) ?? '', onChange: (e: { target: { value: string } }) => setF({ ...f, [k]: e.target.value === '' ? null : Number(e.target.value) }) })
  const yesNo = (k: 'signupEnabled' | 'requireEmailVerification') => (
    <select value={f[k] == null ? '' : f[k] ? 'yes' : 'no'} onChange={e => setF({ ...f, [k]: e.target.value === '' ? null : e.target.value === 'yes' })}>
      <option value="">Server default ({d[k] ? 'yes' : 'no'})</option><option value="yes">Yes</option><option value="no">No</option>
    </select>
  )
  return (
    <div className="card">
      <h3>Sign-up, trials and billing</h3>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        {save.isSuccess && <div className="alert ok">Saved. Every server applies it within 15 seconds.</div>}
        <div className="form-grid">
          <Field label="Organisations can sign up themselves">{yesNo('signupEnabled')}</Field>
          <Field label="Sign-ups confirm their email">{yesNo('requireEmailVerification')}</Field>
          <Field label="Free trial (days)"><input type="number" min="1" max="90" placeholder={String(d.trialDays)} {...num('trialDays')} /></Field>
          <Field label="Default plan on sign-up"><input placeholder={d.defaultPlan ?? ''} {...text('defaultPlan')} /></Field>
          <Field label="Invoice due after (days)"><input type="number" min="1" max="90" placeholder={String(d.invoiceDueDays)} {...num('invoiceDueDays')} /></Field>
          <Field label="Grace before read-only (days)"><input type="number" min="0" max="90" placeholder={String(d.graceDays)} {...num('graceDays')} /></Field>
          <Field label="Payment reminder (days before due)"><input type="number" min="0" max="30" placeholder={String(d.paymentReminderDays)} {...num('paymentReminderDays')} title="0: no reminder" /></Field>
          <Field label="Final notice (days before read-only)"><input type="number" min="0" max="30" placeholder={String(d.finalNoticeDays)} {...num('finalNoticeDays')} title="0: no final notice" /></Field>
          <Field label="Keep records after leaving (days)"><input type="number" min="30" max="3650" placeholder={String(d.dataRetentionDays)} {...num('dataRetentionDays')} title="Before a deletion can be scheduled under Backup & data" /></Field>
        </div>
        <h4>On invoices and receipts</h4>
        <div className="form-grid">
          <Field label="Seller name"><input placeholder={d.sellerName ?? ''} {...text('sellerName')} /></Field>
          <Field label="Seller KRA PIN"><input placeholder={d.sellerTaxPin ?? ''} {...text('sellerTaxPin')} /></Field>
          <Field label="Seller address"><input placeholder={d.sellerAddress ?? ''} {...text('sellerAddress')} /></Field>
          <Field label="Support email"><input type="email" placeholder={d.supportEmail ?? ''} {...text('supportEmail')} /></Field>
        </div>
        <Field label="How customers pay"><input placeholder={d.paymentInstructions ?? ''} {...text('paymentInstructions')} /></Field>
        <p className="small muted">Grey text is the server default, used while a field is empty. A change applies to invoices issued after it; issued invoices keep what they say.</p>
        <button className="btn primary" disabled={save.isPending}>Save settings</button>
      </form>
    </div>
  )
}
