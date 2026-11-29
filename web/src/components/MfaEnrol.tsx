import { useEffect, useState } from 'react'
import { useMutation } from '@tanstack/react-query'
import { api } from '../lib/api'
import { OperatorRoles, useAuth } from '../lib/auth'
import type { Me } from '../lib/types'
import { ErrorBox, Field } from './ui'
import { QrCode } from './QrCode'

type Setup = { method: 'Authenticator' | 'Email'; secret?: string; provisioningUri?: string; sentTo?: string; resendInSeconds?: number }

/** Seconds until something may be done again, e.g. sending another code. */
export function useCountdown() {
  const [until, setUntil] = useState(0)
  const [now, setNow] = useState(() => Date.now())
  useEffect(() => {
    if (until <= now) return
    const t = window.setInterval(() => setNow(Date.now()), 1000)
    return () => window.clearInterval(t)
  }, [until, now])
  return { left: Math.max(0, Math.ceil((until - now) / 1000)), start: (seconds: number) => { setNow(Date.now()); setUntil(Date.now() + seconds * 1000) } }
}

/** Two-step verification: an authenticator app, or a code by email. Used as a gate for privileged roles and from Settings. */
export default function MfaEnrol({ gate }: { gate?: boolean }) {
  const { adopt, logout, user } = useAuth()
  // Operator accounts reach every customer, so they keep the authenticator app.
  const emailAllowed = !user?.roles.some(r => OperatorRoles.includes(r))
  const [method, setMethod] = useState<'Authenticator' | 'Email'>('Authenticator')
  const [setup, setSetup] = useState<Setup | null>(null)
  const [code, setCode] = useState('')
  const resend = useCountdown()
  const start = useMutation({
    mutationFn: () => api.post<Setup>('/api/payroll/auth/mfa/setup', { method }),
    onSuccess: s => { setSetup(s); if (s.resendInSeconds) resend.start(s.resendInSeconds) },
  })
  const enable = useMutation({ mutationFn: () => api.post<{ token: string; user: Me }>('/api/payroll/auth/mfa/enable', { code }), onSuccess: r => adopt(r.token, r.user) })
  const grouped = setup?.secret?.match(/.{1,4}/g)?.join(' ')
  const codeField = <>
    <Field label="Code"><input inputMode="numeric" autoComplete="one-time-code" maxLength={6} value={code} onChange={e => setCode(e.target.value.replace(/\D/g, ''))} autoFocus /></Field>
    <button className="btn primary" disabled={code.length !== 6 || enable.isPending} onClick={() => enable.mutate()}>Verify and turn on</button>
  </>
  const body = (
    <>
      <h2>Set up two-step verification</h2>
      {gate && <p className="small">Your role ({user?.roles.join(', ')}) can view or approve payroll, so two-step verification is required before you continue.</p>}
      <ErrorBox error={start.error ?? enable.error} />
      {!setup ? <>
        <p className="small">After your password, you'll also enter a 6-digit code each time you sign in. Choose where the code comes from:</p>
        <div role="radiogroup" aria-label="Where codes come from" style={{ display: 'grid', gap: 8, marginBottom: 12 }}>
          <label className="card" style={{ margin: 0, padding: 12, cursor: 'pointer', borderColor: method === 'Authenticator' ? 'var(--primary)' : undefined }}>
            <input type="radio" name="mfa-method" checked={method === 'Authenticator'} onChange={() => setMethod('Authenticator')} /> <b>Authenticator app</b> <span className="small muted">(recommended)</span>
            <div className="small muted">Google Authenticator, Microsoft Authenticator, Authy or 1Password on your phone. Works without signal, and nobody with your email can use it.</div>
          </label>
          <label className="card" style={{ margin: 0, padding: 12, cursor: emailAllowed ? 'pointer' : 'not-allowed', opacity: emailAllowed ? 1 : .6, borderColor: method === 'Email' ? 'var(--primary)' : undefined }}>
            <input type="radio" name="mfa-method" checked={method === 'Email'} disabled={!emailAllowed} onChange={() => setMethod('Email')} /> <b>Code by email</b>
            <div className="small muted">{emailAllowed ? <>We email a code to <b>{user?.email}</b> each time you sign in. Keep your email account secure: anyone in it can get your codes.</> : 'Operator accounts use an authenticator app.'}</div>
          </label>
          <div className="small muted">SMS and phone call codes are coming.</div>
        </div>
        <button className="btn primary" onClick={() => start.mutate()} disabled={start.isPending}>{method === 'Email' ? 'Email me a code' : 'Continue'}</button>
      </> : setup.method === 'Email' ? <>
        <p className="small">We emailed a 6-digit code to <b>{setup.sentTo}</b>. It expires in 10 minutes. Enter it to turn on two-step verification.</p>
        {codeField}
        <div className="small" style={{ marginTop: 10 }}>
          No email? Check spam, or{' '}
          <button className="btn sm" disabled={start.isPending || resend.left > 0} onClick={() => start.mutate()}>{resend.left > 0 ? `send a new code in ${resend.left} s` : 'send a new code'}</button>{' '}
          <button className="btn sm" onClick={() => { setSetup(null); setCode('') }}>Choose another way</button>
        </div>
      </> : <>
        <ol className="small" style={{ paddingLeft: 18 }}>
          <li>Open Google Authenticator, Microsoft Authenticator, Authy or 1Password on your phone.</li>
          <li>Add an account and scan this QR code:
            <div style={{ margin: '10px 0' }}><QrCode value={setup.provisioningUri!} label={`QR code to add Ecosys Payroll (${user?.email ?? 'your account'}) to an authenticator app`} /></div>
            <details>
              <summary style={{ cursor: 'pointer' }}>Can't scan it?</summary>
              Choose "enter a setup key" in the app and type this key (time-based):
              <div className="mono" style={{ fontSize: 15, margin: '6px 0', letterSpacing: '.05em', wordBreak: 'break-all' }}>{grouped}</div>
              On the phone that has the app, you can instead open <a href={setup.provisioningUri}>this link</a>.
            </details>
          </li>
          <li>Enter the 6-digit code the app shows.</li>
        </ol>
        {codeField}
        <button className="btn" style={{ marginLeft: 8 }} onClick={() => { setSetup(null); setCode('') }}>Choose another way</button>
      </>}
      {gate && <button className="btn" style={{ marginLeft: 8 }} onClick={logout}>Sign out</button>}
    </>
  )
  return gate ? <div className="login"><div className="card" style={{ width: 'min(480px, 100%)' }}>{body}</div></div> : <div className="card">{body}</div>
}
