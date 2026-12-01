import { useEffect, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link } from 'react-router-dom'
import { api, fmt } from '../lib/api'
import { Badge, ErrorBox, Field, Loading, PageHead, PasswordInput } from '../components/ui'
import { EmailTemplateEditor } from '../components/EmailTemplateEditor'

type Security = 'StartTls' | 'SslOnConnect' | 'None'
type View = {
  settings: {
    fromName?: string; replyTo?: string; useOwnServer: boolean; host?: string; port: number; security: Security; username?: string; passwordSet: boolean
    fromAddress?: string; verifiedAt?: string; verifiedBy?: string; lastTestError?: string; updatedAt: string
  } | null
  sending: { via: 'own' | 'platform'; fromName: string; fromAddress?: string; replyTo?: string }
  platformReady: boolean; allowedPorts: number[]; failedLastWeek: number
}

const presets: { name: string; host: string; port: number; security: Security }[] = [
  { name: 'Microsoft 365', host: 'smtp.office365.com', port: 587, security: 'StartTls' },
  { name: 'Google Workspace', host: 'smtp.gmail.com', port: 587, security: 'StartTls' },
  { name: 'Zoho Mail', host: 'smtp.zoho.com', port: 465, security: 'SslOnConnect' },
]

export default function EmailSettingsPage() {
  const q = useQuery({ queryKey: ['organisation-email'], queryFn: () => api.get<View>('/api/payroll/organisation/email') })
  return (
    <>
      <PageHead title="Email sender" sub="How emails to your people look: payslip notices, leave decisions, invitations and documents." />
      <ErrorBox error={q.error} />
      {q.isLoading ? <Loading /> : q.data && <>
        <Preview v={q.data} />
        <div className="grid c2" style={{ alignItems: 'start' }}>
          <SettingsForm v={q.data} />
          <div>
            <TestSend v={q.data} />
            <div className="card">
              <h3>Always sent by Ecosys</h3>
              <p className="small" style={{ margin: 0 }}>Sign-in codes, password resets, two-step verification and pay-account change alerts always come from Ecosys Payroll's own mail server,
                so nobody is locked out if your mail server has a problem, and a change to someone's bank details can't be hidden.</p>
            </div>
          </div>
        </div>
        <h2 style={{ margin: '24px 0 4px' }}>Wording of emails to your people</h2>
        <p className="small muted" style={{ marginTop: 0 }}>Reword payslip, leave, document, payroll approval and recruitment emails in your organisation's own tone. Until you do, they use Ecosys's wording.
          Pay figures are never offered as fields, and sign-in and security emails always use Ecosys's wording.</p>
        <EmailTemplateEditor baseUrl="/api/payroll/organisation/email/templates" mode="organisation" />
      </>}
    </>
  )
}

function Preview({ v }: { v: View }) {
  const own = v.sending.via === 'own'
  return (
    <div className="card" style={{ marginBottom: 16 }}>
      <div style={{ display: 'flex', gap: 12, alignItems: 'center', flexWrap: 'wrap' }}>
        <Badge status={own ? 'Active' : 'neutral'}>{own ? 'Your mail server' : 'Ecosys mail server'}</Badge>
        <span>Your people see: <b>{v.sending.fromName}</b> {v.sending.fromAddress && <span className="muted">&lt;{v.sending.fromAddress}&gt;</span>}
          {v.sending.replyTo && <span className="muted"> · replies go to {v.sending.replyTo}</span>}</span>
      </div>
      {v.settings?.useOwnServer && !own && <p className="small" style={{ marginBottom: 0 }}>Your own mail server is set but not in use yet: send a test below. Until it succeeds, emails go out through Ecosys.</p>}
      {!v.platformReady && !own && <p className="small" style={{ marginBottom: 0 }}>Ecosys's mail server isn't set up on this installation yet, so emails may not arrive. Contact support, or use your own mail server.</p>}
      {v.failedLastWeek > 0 && <p className="small" style={{ marginBottom: 0 }}><Badge status="Error">{v.failedLastWeek}</Badge> email(s) didn't go out in the last week. See <Link to="/settings">Settings › Notifications</Link>.</p>}
    </div>
  )
}

function SettingsForm({ v }: { v: View }) {
  const qc = useQueryClient()
  const s = v.settings
  const initial = () => ({
    fromName: s?.fromName ?? '', replyTo: s?.replyTo ?? '', useOwnServer: s?.useOwnServer ?? false, host: s?.host ?? '', port: s?.port ?? 587,
    security: s?.security ?? 'StartTls' as Security, username: s?.username ?? '', fromAddress: s?.fromAddress ?? '',
  })
  const [f, setF] = useState(initial)
  const [password, setPassword] = useState('')
  useEffect(() => { setF(initial()); setPassword('') }, [v.settings]) // eslint-disable-line react-hooks/exhaustive-deps
  const save = useMutation({
    mutationFn: () => api.put('/api/payroll/organisation/email', { ...f, password: password || null }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['organisation-email'] }),
  })
  const t = (k: 'fromName' | 'replyTo' | 'host' | 'username' | 'fromAddress') => ({ value: f[k], onChange: (e: { target: { value: string } }) => setF({ ...f, [k]: e.target.value }) })
  return (
    <div className="card">
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        {save.isSuccess && <div className="alert ok">Saved.{f.useOwnServer && ' Send a test to start using your mail server.'}</div>}
        <h3>Sender</h3>
        <div className="form-grid">
          <Field label="Sender name"><input maxLength={80} placeholder="e.g. Acme HR" {...t('fromName')} /></Field>
          <Field label="Replies go to"><input type="email" placeholder="hr@yourcompany.com" {...t('replyTo')} /></Field>
        </div>
        <p className="small muted">Candidates are asked to reply to interview invitations and offers: their replies go to this address, or, without one, to the person in HR who sent the email.</p>
        <label style={{ display: 'block', margin: '8px 0 12px' }}>
          <input type="checkbox" checked={f.useOwnServer} onChange={e => setF({ ...f, useOwnServer: e.target.checked })} /> Send from our own email address, through our mail server
        </label>
        {f.useOwnServer && <>
          <div className="small muted" style={{ marginBottom: 10 }}>
            Fill in from: {presets.map((p, i) => <span key={p.name}>{i > 0 && ' · '}<a href="#" onClick={e => { e.preventDefault(); setF({ ...f, host: p.host, port: p.port, security: p.security }) }}>{p.name}</a></span>)}
          </div>
          <div className="form-grid">
            <Field label="Mail server (host)"><input required placeholder="smtp.yourcompany.com" {...t('host')} /></Field>
            <Field label="Port">
              <select value={f.port} onChange={e => setF({ ...f, port: Number(e.target.value) })}>{v.allowedPorts.map(p => <option key={p} value={p}>{p}</option>)}</select>
            </Field>
            <Field label="Security">
              <select value={f.security} onChange={e => setF({ ...f, security: e.target.value as Security })}>
                <option value="StartTls">STARTTLS (usually port 587)</option><option value="SslOnConnect">TLS (usually port 465)</option>
              </select>
            </Field>
            <Field label="From address"><input required type="email" placeholder="payroll@yourcompany.com" {...t('fromAddress')} /></Field>
            <Field label="Username"><input autoComplete="off" placeholder="Often the from address" {...t('username')} /></Field>
            <Field label={s?.passwordSet ? 'Password (saved — type to replace)' : 'Password or app password'}>
              <PasswordInput autoComplete="new-password" value={password} onChange={e => setPassword(e.target.value)} placeholder={s?.passwordSet ? '••••••••' : ''} />
            </Field>
          </div>
          <p className="small muted">The password is stored encrypted and never shown again; use an app password where your provider offers one.
            Your IT team may need to allow this mail server to send for your domain (SPF and DKIM), or emails land in spam.</p>
          {s?.verifiedAt && <p className="small">Verified {fmt.dateTime(s.verifiedAt)} by {s.verifiedBy}.</p>}
          {s?.lastTestError && !s.verifiedAt && <div className="alert danger small">Last test failed: {s.lastTestError}</div>}
        </>}
        <button className="btn primary" disabled={save.isPending}>Save</button>
      </form>
    </div>
  )
}

function TestSend({ v }: { v: View }) {
  const qc = useQueryClient()
  const [to, setTo] = useState('')
  const send = useMutation({
    mutationFn: () => api.post<{ sent: boolean; ownServer: boolean }>('/api/payroll/organisation/email/test', { to }),
    onSettled: () => qc.invalidateQueries({ queryKey: ['organisation-email'] }),
  })
  const own = v.settings?.useOwnServer
  return (
    <div className="card">
      <h3>Send a test</h3>
      <p className="small muted" style={{ marginTop: 0 }}>{own ? 'Sends through your mail server with the saved settings. When it works, your emails start going out through it.' : 'Sends one email as your people would receive it.'} Save changes first.</p>
      <form onSubmit={e => { e.preventDefault(); send.mutate() }} style={{ display: 'flex', gap: 8, flexWrap: 'wrap', alignItems: 'flex-end' }}>
        <div style={{ flex: '1 1 220px' }}><Field label="Send to"><input type="email" required value={to} onChange={e => setTo(e.target.value)} placeholder="you@yourcompany.com" /></Field></div>
        <button className="btn" disabled={send.isPending} style={{ marginBottom: 12 }}>{send.isPending ? 'Sending…' : 'Send test email'}</button>
      </form>
      <ErrorBox error={send.error} />
      {send.isSuccess && <div className="alert ok">Sent{send.data.ownServer ? ' through your mail server, which is now in use' : ''}. Check the inbox (and spam folder).</div>}
    </div>
  )
}
