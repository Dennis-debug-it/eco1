import { useEffect, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../../lib/api'
import { Badge, Empty, ErrorBox, Field, Loading, PageHead, PasswordInput } from '../../components/ui'

type Security = 'StartTls' | 'SslOnConnect' | 'None'
type Stored = {
  smtpEnabled?: boolean | null; host?: string | null; port?: number | null; security?: Security | null; username?: string | null
  passwordSet?: boolean; fromAddress?: string | null; fromName?: string | null; replyTo?: string | null
}
type EmailView = {
  stored: Stored | null
  defaults: { smtpEnabled: boolean; host?: string; port: number; security: Security; username?: string; passwordSet: boolean; fromAddress?: string; fromName: string; replyTo?: string }
  effective: { route: string; ready: boolean; smtp: boolean; fromAddress?: string; fromName: string }
  provider: string; sendingEnabled: boolean
  channels: { channel: string; sent24h: number; failed24h: number; pending: number }[]
  problems: { id: string; organisation?: string; recipient: string; template: string; status: string; attempts: number; lastError?: string; createdAt: string; nextAttemptAt?: string }[]
}

const securityLabel: Record<Security, string> = { StartTls: 'STARTTLS (587)', SslOnConnect: 'TLS (465)', None: 'None (internal relay)' }

/** Common providers' settings, to save looking them up. The password is the provider's app password or API key. */
const presets: { name: string; host: string; port: number; security: Security; username?: string }[] = [
  { name: 'Microsoft 365', host: 'smtp.office365.com', port: 587, security: 'StartTls' },
  { name: 'Google Workspace', host: 'smtp.gmail.com', port: 587, security: 'StartTls' },
  { name: 'SendGrid', host: 'smtp.sendgrid.net', port: 587, security: 'StartTls', username: 'apikey' },
  { name: 'Amazon SES (eu-west-1)', host: 'email-smtp.eu-west-1.amazonaws.com', port: 587, security: 'StartTls' },
  { name: 'Zoho Mail', host: 'smtp.zoho.com', port: 465, security: 'SslOnConnect' },
]

export default function EmailDeliveryPage() {
  const q = useQuery({ queryKey: ['platform-email'], queryFn: () => api.get<EmailView>('/api/platform/email') })
  return (
    <>
      <PageHead title="Email delivery" sub="The mail server that sends every sign-in link, verification code, invitation, payslip notice, invoice and quotation." />
      <ErrorBox error={q.error} />
      {q.isLoading ? <Loading /> : q.data && <>
        <Status v={q.data} />
        <div className="grid c2" style={{ alignItems: 'start' }}>
          <SmtpForm v={q.data} />
          <div>
            <TestSend v={q.data} />
            <Traffic v={q.data} />
          </div>
        </div>
        <Problems v={q.data} />
      </>}
    </>
  )
}

function Status({ v }: { v: EmailView }) {
  const tone = !v.sendingEnabled ? 'Warning' : v.effective.ready ? 'Active' : 'Error'
  return (
    <div className="card" style={{ marginBottom: 16, borderColor: v.effective.ready ? undefined : 'var(--danger, #b91c1c)' }}>
      <div style={{ display: 'flex', gap: 12, alignItems: 'center', flexWrap: 'wrap' }}>
        <Badge status={tone}>{!v.sendingEnabled ? 'Sending off' : v.effective.ready ? 'Delivering' : 'Not delivering'}</Badge>
        <b>{v.effective.route}</b>
        {v.effective.fromAddress && <span className="small muted">From: {v.effective.fromName} &lt;{v.effective.fromAddress}&gt;</span>}
      </div>
      {!v.effective.ready && <p className="small" style={{ marginBottom: 0 }}>
        Until a mail server is set up, people can't receive sign-in links, verification codes or password resets. Fill in the SMTP settings below, switch SMTP on and send a test.
      </p>}
      {!v.sendingEnabled && <p className="small muted" style={{ marginBottom: 0 }}>The server configuration has sending switched off (Notifications:Enabled), so messages stay queued.</p>}
    </div>
  )
}

function SmtpForm({ v }: { v: EmailView }) {
  const qc = useQueryClient()
  const [f, setF] = useState<Stored>(v.stored ?? {})
  const [password, setPassword] = useState('')
  const [clearPassword, setClearPassword] = useState(false)
  useEffect(() => { setF(v.stored ?? {}); setPassword(''); setClearPassword(false) }, [v.stored])
  const save = useMutation({
    mutationFn: () => api.put('/api/platform/email', { ...f, password: password || null, clearPassword }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['platform-email'] }),
  })
  const d = v.defaults
  const text = (k: 'host' | 'username' | 'fromAddress' | 'fromName' | 'replyTo') => ({ value: f[k] ?? '', onChange: (e: { target: { value: string } }) => setF({ ...f, [k]: e.target.value || null }) })
  const passwordStored = (f.passwordSet && !clearPassword) || (!f.passwordSet && d.passwordSet)
  return (
    <div className="card">
      <h3>SMTP server</h3>
      <form onSubmit={e => { e.preventDefault(); save.mutate() }}>
        <ErrorBox error={save.error} />
        {save.isSuccess && <div className="alert ok">Saved. Every server uses it within 15 seconds. Send a test to check.</div>}
        <Field label="Send email through this server">
          <select value={f.smtpEnabled == null ? '' : f.smtpEnabled ? 'yes' : 'no'} onChange={e => setF({ ...f, smtpEnabled: e.target.value === '' ? null : e.target.value === 'yes' })}>
            <option value="">Server default ({d.smtpEnabled ? 'on' : 'off'})</option><option value="yes">On</option><option value="no">Off</option>
          </select>
        </Field>
        <div className="small muted" style={{ margin: '-4px 0 10px' }}>
          Fill in from:{' '}
          {presets.map((p, i) => <span key={p.name}>{i > 0 && ' · '}<a href="#" onClick={e => { e.preventDefault(); setF({ ...f, host: p.host, port: p.port, security: p.security, username: p.username ?? f.username }) }}>{p.name}</a></span>)}
        </div>
        <div className="form-grid">
          <Field label="Mail server (host)"><input placeholder={d.host ?? 'smtp.example.com'} {...text('host')} /></Field>
          <Field label="Port"><input type="number" min="1" max="65535" placeholder={String(d.port)} value={f.port ?? ''} onChange={e => setF({ ...f, port: e.target.value === '' ? null : Number(e.target.value) })} /></Field>
          <Field label="Security">
            <select value={f.security ?? ''} onChange={e => setF({ ...f, security: (e.target.value || null) as Security | null })}>
              <option value="">Server default ({securityLabel[d.security]})</option>
              {(Object.keys(securityLabel) as Security[]).map(s => <option key={s} value={s}>{securityLabel[s]}</option>)}
            </select>
          </Field>
          <Field label="Username"><input autoComplete="off" placeholder={d.username ?? 'Often the full email address'} {...text('username')} /></Field>
          <Field label={passwordStored ? 'Password (saved — type to replace)' : 'Password or app password'}>
            <PasswordInput autoComplete="new-password" value={password} onChange={e => { setPassword(e.target.value); if (e.target.value) setClearPassword(false) }} placeholder={passwordStored ? '••••••••' : ''} />
          </Field>
        </div>
        {f.passwordSet && <label className="small" style={{ display: 'block', marginBottom: 10 }}>
          <input type="checkbox" checked={clearPassword} onChange={e => { setClearPassword(e.target.checked); if (e.target.checked) setPassword('') }} /> Remove the saved password
        </label>}
        <h4>Sender</h4>
        <div className="form-grid">
          <Field label="From address"><input type="email" placeholder={d.fromAddress ?? 'noreply@yourdomain.com'} {...text('fromAddress')} /></Field>
          <Field label="From name"><input placeholder={d.fromName} {...text('fromName')} /></Field>
          <Field label="Replies go to"><input type="email" placeholder={d.replyTo ?? 'support@yourdomain.com'} {...text('replyTo')} /></Field>
        </div>
        <p className="small muted">
          Emails that ask for a reply don't use these: a quotation, letter or CRM email goes back to the operator who sent it, a
          support answer or billing email to the support address (Platform configuration), so a no-reply from address is fine.
          The password is stored encrypted and is never shown again. Use an app password or API key rather than a person's own password.
          The from address must be one the mail server is allowed to send as (check SPF and DKIM for its domain), or mail lands in spam.
          Grey text is the server configuration, used while a field is empty.
        </p>
        <button className="btn primary" disabled={save.isPending}>Save email settings</button>
      </form>
    </div>
  )
}

function TestSend({ v }: { v: EmailView }) {
  const qc = useQueryClient()
  const [to, setTo] = useState('')
  const send = useMutation({
    mutationFn: () => api.post<{ sent: boolean; route: string }>('/api/platform/email/test', { to }),
    onSettled: () => qc.invalidateQueries({ queryKey: ['platform-email'] }),
  })
  return (
    <div className="card">
      <h3>Send a test</h3>
      <p className="small muted" style={{ marginTop: 0 }}>{v.effective.smtp ? 'Sends one email straight away with the saved SMTP settings and shows the mail server\'s answer. Save changes first.' : 'Switch SMTP on and save first: without it the test only reaches the delivery route shown above.'}</p>
      <form onSubmit={e => { e.preventDefault(); send.mutate() }} style={{ display: 'flex', gap: 8, flexWrap: 'wrap', alignItems: 'flex-end' }}>
        <div style={{ flex: '1 1 220px' }}><Field label="Send to"><input type="email" required value={to} onChange={e => setTo(e.target.value)} placeholder="you@yourdomain.com" /></Field></div>
        <button className="btn" disabled={send.isPending} style={{ marginBottom: 12 }}>{send.isPending ? 'Sending…' : 'Send test email'}</button>
      </form>
      <ErrorBox error={send.error} />
      {send.isSuccess && <div className="alert ok">Accepted by {send.data.route}. Check the inbox (and the spam folder).</div>}
    </div>
  )
}

function Traffic({ v }: { v: EmailView }) {
  return (
    <div className="card">
      <h3>Messages</h3>
      <p className="small muted" style={{ marginTop: 0 }}>SMS and WhatsApp go through the {v.provider === 'Ecosys' ? 'Ecosys Notifications service' : 'provider in the server configuration'}.</p>
      <div className="table-wrap"><table>
        <thead><tr><th>Channel</th><th className="num">Sent (24 h)</th><th className="num">Waiting</th><th className="num">Failed (24 h)</th></tr></thead>
        <tbody>{v.channels.map(c => <tr key={c.channel}>
          <td>{c.channel === 'Sms' ? 'SMS' : c.channel}</td><td className="num">{fmt.int(c.sent24h)}</td><td className="num">{fmt.int(c.pending)}</td>
          <td className="num">{c.failed24h ? <Badge status="Error">{c.failed24h}</Badge> : 0}</td>
        </tr>)}</tbody>
      </table></div>
    </div>
  )
}

function Problems({ v }: { v: EmailView }) {
  const qc = useQueryClient()
  const retry = useMutation({
    mutationFn: () => api.post<{ requeued: number }>('/api/platform/email/retry'),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['platform-email'] }),
  })
  return (
    <div className="card">
      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
        <h3 style={{ margin: 0 }}>Emails that didn't go (last 7 days)</h3>
        {v.problems.length > 0 && <button className="btn sm" disabled={retry.isPending} onClick={() => retry.mutate()}>Send them again now</button>}
      </div>
      <ErrorBox error={retry.error} />
      {retry.isSuccess && <div className="alert ok">{retry.data.requeued} email(s) queued again.</div>}
      {!v.problems.length ? <Empty>Nothing failed.</Empty> : <div className="table-wrap"><table>
        <thead><tr><th>When</th><th>Organisation</th><th>To</th><th>Message</th><th>Status</th><th>Mail server's answer</th></tr></thead>
        <tbody>{v.problems.map(p => <tr key={p.id}>
          <td className="small">{fmt.dateTime(p.createdAt)}</td><td>{p.organisation ?? '—'}</td><td className="mono small">{p.recipient}</td><td className="small">{p.template}</td>
          <td>{p.status === 'Failed' ? <Badge status="Failed">Gave up</Badge> : <Badge status="Pending">Retrying</Badge>}<div className="small muted">{p.attempts} attempt(s)</div></td>
          <td className="small" style={{ whiteSpace: 'normal', maxWidth: 360 }}>{p.lastError ?? '—'}</td>
        </tr>)}</tbody>
      </table></div>}
    </div>
  )
}
