import { useSearchParams } from 'react-router-dom'
import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../lib/api'
import { P, useAuth } from '../lib/auth'
import { useEmployeeOptions, useLegalEntities } from '../lib/lookups'
import { Badge, Empty, ErrorBox, Field, Loading, Modal, PageHead, Tabs, PasswordInput } from '../components/ui'
import { CustomerSupportAccess } from '../components/SupportAccess'
import MfaEnrol, { useCountdown } from '../components/MfaEnrol'
import ChangePassword from '../components/ChangePassword'
import { SegregationReport } from '../components/SegregationReport'

type User = { id: string; email: string; displayName: string; roles: string[]; employeeId?: string; employee?: string | null; legalEntityIds: string[]; isActive: boolean; lastLoginAt?: string; mfaEnabled: boolean; mfaMethod?: 'Authenticator' | 'Email' | null; phone?: string; lockedUntil?: string; mustChangePassword: boolean; passwordChangedAt?: string; invitation?: 'Pending' | 'Expired' | null; invitationExpiresAt?: string | null }
type Notification = { id: string; channel: string; recipient: string; recipientName?: string; template: string; subject: string; status: string; attempts: number; sentAt?: string; lastError?: string; createdAt: string }
const human = (r: string) => r.replace(/([A-Z])/g, ' $1').trim()

export default function SettingsPage() {
  const { can } = useAuth()
  const admin = can(P.OrganisationManage)
  const [params] = useSearchParams()
  const support = can(P.SupportApprove)
  const [tab, setTab] = useState<'security' | 'users' | 'notifications' | 'support'>(params.get('tab') === 'support' && support ? 'support' : admin ? 'users' : 'security')
  return (
    <>
      <PageHead title="Settings & security" sub={admin ? 'Users, roles, two-step verification and outgoing notifications' : 'Your sign-in security'} />
      <Tabs value={tab} onChange={setTab} tabs={[...(admin ? [{ id: 'users' as const, label: 'Users & roles' }, { id: 'notifications' as const, label: 'Notifications' }] : []), ...(support ? [{ id: 'support' as const, label: 'Support access' }] : []), { id: 'security' as const, label: 'My security' }]} />
      {tab === 'users' && admin && <>{can(P.UsersManage) && <SegregationReport />}<Users /></>}
      {tab === 'notifications' && admin && <Notifications />}
      {tab === 'security' && <MySecurity />}
      {tab === 'support' && support && <CustomerSupportAccess />}
    </>
  )
}

function MySecurity() {
  const { logout } = useAuth()
  const revoke = useMutation({ mutationFn: () => api.post('/api/payroll/auth/sessions/revoke'), onSuccess: logout })
  return (
    <>
      <TwoStep />
      <ChangePassword />
      <div className="card">
        <h2>Sessions</h2>
        <p className="small">Signed in on a shared or lost device? Sign out everywhere, including this browser.</p>
        <ErrorBox error={revoke.error} />
        <button className="btn danger" disabled={revoke.isPending} onClick={() => { if (confirm('Sign out of Ecosys Payroll on every device?')) revoke.mutate() }}>Sign out everywhere</button>
      </div>
    </>
  )
}

function TwoStep() {
  const { user, logout } = useAuth()
  const [code, setCode] = useState('')
  const [password, setPassword] = useState('')
  const disable = useMutation({ mutationFn: () => api.post('/api/payroll/auth/mfa/disable', { code, password }), onSuccess: logout })
  const sendCode = useMutation({ mutationFn: () => api.post<{ sentTo: string; resendInSeconds: number }>('/api/payroll/auth/mfa/code'), onSuccess: r => resend.start(r.resendInSeconds) })
  const resend = useCountdown()
  if (!user) return null
  if (!user.mfaEnabled) return <MfaEnrol />
  const byEmail = user.mfaMethod === 'Email'
  return (
    <div className="card">
      <h2>Two-step verification <Badge status="Active">On</Badge></h2>
      <p className="small">{byEmail ? <>Sign-ins require a code we email to <b>{user.email}</b>.</> : 'Sign-ins require a code from your authenticator app.'}</p>
      {user.mfaRequired ? <p className="small muted">Your role requires two-step verification, so it stays on. If you lose access to your {byEmail ? 'email' : 'phone'}, ask an administrator to reset it and set it up again.</p> : <>
        <p className="small muted">To switch {byEmail ? 'to an authenticator app' : 'to codes by email'}, turn it off and set it up again. Turning it off signs you out everywhere.</p>
        <ErrorBox error={disable.error ?? sendCode.error} />
        {byEmail && <div className="toolbar">
          <button className="btn sm" disabled={sendCode.isPending || resend.left > 0} onClick={() => sendCode.mutate()}>{resend.left > 0 ? `Email sent: another in ${resend.left} s` : sendCode.isSuccess ? 'Email another code' : 'Email me a code'}</button>
          {sendCode.isSuccess && <span className="small muted">Sent to {sendCode.data.sentTo}.</span>}
        </div>}
        <div className="toolbar"><PasswordInput placeholder="Password" value={password} onChange={e => setPassword(e.target.value)} aria-label="Password" /><input inputMode="numeric" autoComplete="one-time-code" maxLength={6} placeholder={byEmail ? 'Code from the email' : 'Current code'} value={code} onChange={e => setCode(e.target.value.replace(/\D/g, ''))} aria-label="Current code" /><button className="btn danger" disabled={code.length !== 6 || !password || disable.isPending} onClick={() => disable.mutate()}>Turn off</button></div></>}
    </div>
  )
}

function Users() {
  const qc = useQueryClient()
  const { user: me, can } = useAuth()
  // Tenant administrators manage every account; HR administrators manage employee-only (self-service) accounts.
  const admin = can(P.UsersManage)
  const employeeOnly = (rs: string[]) => rs.every(r => r === 'Employee')
  const canManage = (u: User) => admin || employeeOnly(u.roles)
  const users = useQuery({ queryKey: ['users'], queryFn: () => api.get<User[]>('/api/payroll/auth/users') })
  const roles = useQuery({ queryKey: ['roles'], queryFn: () => api.get<{ role: string; permissions: string[] }[]>('/api/payroll/auth/roles') })
  const les = useLegalEntities()
  const [show, setShow] = useState(false)
  const blank = { email: '', displayName: '', password: '', phone: '', roles: [] as string[], employeeId: '', legalEntityIds: [] as string[] }
  const [f, setF] = useState(blank)
  // Staff accounts are always invited by email, so only their owner knows the password. An employee-only account can
  // instead get a password to hand over in person (people without a work mailbox).
  const [handOver, setHandOver] = useState(false)
  // Self-service shows a linked person's payslips, so someone who can't see pay never sets that account's password
  // (the server refuses it too).
  const seesPay = can(P.SalaryRead)
  const canHandOver = (linked: boolean) => seesPay || !linked
  const withPassword = handOver && f.roles.length > 0 && employeeOnly(f.roles) && canHandOver(!!f.employeeId)
  const [notice, setNotice] = useState<string | null>(null)
  const m = useMutation({
    mutationFn: () => api.post<{ invited: boolean; email: string }>('/api/payroll/auth/users', { ...f, password: withPassword ? f.password : null, employeeId: f.employeeId || null, phone: f.phone || null }),
    onSuccess: r => {
      qc.invalidateQueries({ queryKey: ['users'] }); setShow(false); setF(blank); setHandOver(false)
      setNotice(r.invited ? `An invitation was emailed to ${r.email}. They choose their own password from the link, which works for 3 days.` : `The account for ${r.email} is ready. Give them the password in person; they choose their own at first sign-in.`)
    },
  })
  const invite = useMutation({ mutationFn: (u: User) => api.post<{ emailedTo: string }>(`/api/payroll/auth/users/${u.id}/invite`), onSuccess: r => { setNotice(`A new invitation was emailed to ${r.emailedTo}. The earlier link no longer works; the new one lasts 3 days.`); refresh() } })
  const reset = useMutation({ mutationFn: (id: string) => api.post(`/api/payroll/auth/users/${id}/mfa/reset`), onSuccess: () => qc.invalidateQueries({ queryKey: ['users'] }) })
  const toggle = (r: string) => setF({ ...f, roles: f.roles.includes(r) ? f.roles.filter(x => x !== r) : [...f.roles, r] })
  const refresh = () => qc.invalidateQueries({ queryKey: ['users'] })
  const unlock = useMutation({ mutationFn: (id: string) => api.post(`/api/payroll/auth/users/${id}/unlock`), onSuccess: refresh })
  const resetPwd = useMutation({ mutationFn: ({ u, temporary }: { u: User; temporary: boolean }) => api.post<{ temporaryPassword?: string; emailedTo?: string }>(`/api/payroll/auth/users/${u.id}/password`, { temporary }).then(r => ({ ...r, user: u })), onSuccess: refresh })
  const assignable = (roles.data?.map(r => r.role) ?? []).filter(r => r !== 'PlatformAdministrator' && (admin || r === 'Employee'))
  const [edit, setEdit] = useState<User | null>(null)
  const locked = (u: User) => !!u.lockedUntil && new Date(u.lockedUntil) > new Date()
  return (
    <>
      <div className="actions" style={{ marginBottom: 12 }}><button className="btn primary" onClick={() => setShow(true)}>New user</button><span className="muted small">Salary visibility is a separate permission — HR administrators do not see remuneration by default.</span></div>
      <div className="grid c2">
        <div className="card"><h2>Users</h2><ErrorBox error={reset.error ?? unlock.error ?? resetPwd.error ?? invite.error} />
          {notice && <div className="alert info">{notice}</div>}
          {resetPwd.data?.temporaryPassword && <div className="alert info">One-time password for {resetPwd.data.user.displayName}: <b className="mono">{resetPwd.data.temporaryPassword}</b>. Give it to them in person. It works once; they choose their own at sign-in. It won't be shown again.</div>}
          {resetPwd.data?.emailedTo && <div className="alert info">A reset link was emailed to {resetPwd.data.emailedTo}. It works for one hour. Their sessions have ended.</div>}
          {!admin && <p className="small muted">You can manage self-service (employee) accounts. A tenant administrator manages accounts with payroll, HR or administrator access.</p>}{users.isLoading ? <Loading /> : !users.data?.length ? <Empty>No users.</Empty> : <div className="table-wrap"><table><thead><tr><th>Name</th><th>Email</th><th>Roles</th><th>Employee record</th><th>2-step</th><th>Status</th><th>Last sign-in</th><th /></tr></thead>
          <tbody>{users.data.map(u => <tr key={u.id}><td>{u.displayName}</td><td className="mono small">{u.email}</td><td style={{ whiteSpace: 'normal' }}>{u.roles.map(r => <Badge key={r} status="neutral">{human(r)}</Badge>)}</td><td className="small">{u.employee ?? <span className="muted">Not linked</span>}</td><td>{u.mfaEnabled ? <Badge status="Active">{u.mfaMethod === 'Email' ? 'Email' : 'App'}</Badge> : <span className="muted small">Off</span>}</td><td>{!u.isActive ? <Badge status="Cancelled">Inactive</Badge> : locked(u) ? <Badge status="Error">Locked</Badge> : u.invitation === 'Pending' ? <span title={`Link works until ${fmt.dateTime(u.invitationExpiresAt ?? undefined)}`}><Badge status="Pending">Invited</Badge></span> : u.invitation === 'Expired' ? <Badge status="Error">Invitation expired</Badge> : u.mustChangePassword ? <Badge status="Pending">Password to set</Badge> : <Badge status="Active">Active</Badge>}</td><td>{fmt.dateTime(u.lastLoginAt)}</td>
            <td className="actions">{u.id !== me?.id && canManage(u) && <>
              <button className="btn sm" onClick={() => setEdit(u)}>Edit</button>
              {locked(u) && <button className="btn sm" onClick={() => unlock.mutate(u.id)}>Unlock</button>}
              {u.isActive && (u.invitation
                ? <button className="btn sm" disabled={invite.isPending} onClick={() => { if (confirm(`Email ${u.displayName} a new invitation link? The earlier one stops working.`)) invite.mutate(u) }}>Resend invitation</button>
                : <button className="btn sm" onClick={() => { if (confirm(`Email ${u.displayName} a link to choose a new password? Their current sessions end.`)) resetPwd.mutate({ u, temporary: false }) }}>Send reset link</button>)}
              {u.isActive && employeeOnly(u.roles) && canHandOver(!!u.employeeId) && <button className="btn sm" onClick={() => { if (confirm(`Issue a one-time password for ${u.displayName} to hand over in person? Their current sessions end.`)) resetPwd.mutate({ u, temporary: true }) }}>One-time password</button>}
              {u.mfaEnabled && <button className="btn sm" onClick={() => { if (confirm(`Reset two-step verification for ${u.displayName}? They will need to enrol again.`)) reset.mutate(u.id) }}>Reset 2-step</button>}</>}</td></tr>)}</tbody></table></div>}</div>
        <div className="card"><h2>Roles and permissions</h2>{roles.isLoading ? <Loading /> : <table><thead><tr><th>Role</th><th>Permissions</th></tr></thead><tbody>{roles.data?.map(r => <tr key={r.role}><td><b>{human(r.role)}</b></td><td style={{ whiteSpace: 'normal' }} className="small mono">{r.permissions.join(' · ')}</td></tr>)}</tbody></table>}</div>
      </div>
      {show && <Modal title="New user" onClose={() => setShow(false)}>
        <ErrorBox error={m.error} />
        <div className="form-grid">
          <Field label="Email *"><input type="email" value={f.email} onChange={e => setF({ ...f, email: e.target.value })} /></Field>
          <Field label="Display name *"><input value={f.displayName} onChange={e => setF({ ...f, displayName: e.target.value })} /></Field>
          <Field label="Mobile (WhatsApp alerts)"><input value={f.phone} onChange={e => setF({ ...f, phone: e.target.value })} placeholder="+2547…" /></Field>
          <Field label="Employee record (self-service)"><EmployeePicker value={f.employeeId} taken={linkedIds(users.data)} onChange={v => setF({ ...f, employeeId: v })} /></Field>
        </div>
        <h3>Roles</h3>{assignable.map(r => <label key={r} className="field inline"><input type="checkbox" checked={f.roles.includes(r)} onChange={() => toggle(r)} /> {human(r)}</label>)}
        {les.data && les.data.length > 1 && <><h3>Restrict to legal entities (none = all)</h3>{les.data.map(l => <label key={l.id} className="field inline"><input type="checkbox" checked={f.legalEntityIds.includes(l.id)} onChange={() => setF({ ...f, legalEntityIds: f.legalEntityIds.includes(l.id) ? f.legalEntityIds.filter(x => x !== l.id) : [...f.legalEntityIds, l.id] })} /> {l.name}</label>)}</>}
        <h3>Password</h3>
        {!seesPay && f.employeeId && <p className="small muted">Use the email address on their employee record: self-service shows their payslips, so the invitation must reach them.</p>}
        {f.roles.length > 0 && employeeOnly(f.roles) && canHandOver(!!f.employeeId) && <label className="field inline"><input type="checkbox" checked={handOver} onChange={e => setHandOver(e.target.checked)} /> Set a password to hand over in person instead (for someone without a work mailbox)</label>}
        {withPassword
          ? <Field label="Temporary password * (10+ chars; they change it at first sign-in)"><PasswordInput value={f.password} onChange={e => setF({ ...f, password: e.target.value })} /></Field>
          : <p className="small muted">We'll email {f.email || 'them'} an invitation to choose their own password. The link works for 3 days; you can resend it from this list if it expires.</p>}
        <div className="actions" style={{ justifyContent: 'flex-end' }}><button className="btn" onClick={() => setShow(false)}>Cancel</button><button className="btn primary" disabled={m.isPending || !f.email || !f.displayName || (withPassword && f.password.length < 10) || f.roles.length === 0} onClick={() => m.mutate()}>{withPassword ? 'Create' : 'Create and invite'}</button></div>
      </Modal>}
      {edit && <EditUser user={edit} others={users.data?.filter(u => u.id !== edit.id)} roles={assignable} onClose={() => { setEdit(null); refresh() }} />}
    </>
  )
}

function EditUser({ user, others, roles, onClose }: { user: User; others?: User[]; roles: string[]; onClose: () => void }) {
  const les = useLegalEntities()
  const [f, setF] = useState({ displayName: user.displayName, roles: user.roles, isActive: user.isActive, phone: user.phone ?? '', employeeId: user.employeeId ?? '', legalEntityIds: user.legalEntityIds })
  const m = useMutation({ mutationFn: () => api.put(`/api/payroll/auth/users/${user.id}`, { ...f, phone: f.phone || null, employeeId: f.employeeId || null }), onSuccess: onClose })
  return (
    <Modal title={`Edit ${user.displayName}`} onClose={onClose}>
      <ErrorBox error={m.error} />
      <div className="form-grid">
        <Field label="Display name"><input value={f.displayName} onChange={e => setF({ ...f, displayName: e.target.value })} /></Field>
        <Field label="Mobile (WhatsApp alerts)"><input value={f.phone} onChange={e => setF({ ...f, phone: e.target.value })} placeholder="+2547…" /></Field>
        <Field label="Employee record (self-service)"><EmployeePicker value={f.employeeId} taken={linkedIds(others)} onChange={v => setF({ ...f, employeeId: v })} /></Field>
      </div>
      <h3>Roles</h3>{roles.map(r => <label key={r} className="field inline"><input type="checkbox" checked={f.roles.includes(r)} onChange={() => setF({ ...f, roles: f.roles.includes(r) ? f.roles.filter(x => x !== r) : [...f.roles, r] })} /> {human(r)}</label>)}
      {les.data && les.data.length > 1 && <><h3>Restrict to legal entities (none = all)</h3>{les.data.map(l => <label key={l.id} className="field inline"><input type="checkbox" checked={f.legalEntityIds.includes(l.id)} onChange={() => setF({ ...f, legalEntityIds: f.legalEntityIds.includes(l.id) ? f.legalEntityIds.filter(x => x !== l.id) : [...f.legalEntityIds, l.id] })} /> {l.name}</label>)}</>}
      <label className="field inline" style={{ marginTop: 10 }}><input type="checkbox" checked={f.isActive} onChange={e => setF({ ...f, isActive: e.target.checked })} /> Active (untick when someone leaves; their sessions end immediately)</label>
      <p className="small muted">Changing roles, entities or status signs the user out so the change applies at once.</p>
      <div className="actions" style={{ justifyContent: 'flex-end' }}><button className="btn" onClick={onClose}>Cancel</button><button className="btn primary" disabled={m.isPending || !f.displayName || f.roles.length === 0} onClick={() => m.mutate()}>Save</button></div>
    </Modal>
  )
}

const linkedIds = (users?: User[]) => new Set((users ?? []).map(u => u.employeeId).filter((x): x is string => !!x))

/** Choose the employee record an account uses for self-service. Records already linked to another account are left out. */
function EmployeePicker({ value, taken, onChange }: { value: string; taken: Set<string>; onChange: (id: string) => void }) {
  const emps = useEmployeeOptions()
  return (
    <select value={value} onChange={e => onChange(e.target.value)} disabled={emps.isLoading}>
      <option value="">Not linked</option>
      {emps.data?.filter(e => e.id === value || !taken.has(e.id)).map(e => <option key={e.id} value={e.id}>{e.fullName} ({e.employeeNumber})</option>)}
    </select>
  )
}

function Notifications() {
  const [status, setStatus] = useState('')
  const q = useQuery({ queryKey: ['notifications', status], queryFn: () => api.get<{ items: Notification[]; total: number }>(`/api/payroll/reports/notifications?limit=200${status ? `&status=${status}` : ''}`), refetchInterval: 15_000 })
  return (
    <div className="card">
      <div className="toolbar"><h2 style={{ margin: 0 }}>Outgoing notifications</h2><span style={{ flex: 1 }} /><select value={status} onChange={e => setStatus(e.target.value)} aria-label="Status"><option value="">All</option>{['Pending', 'Sent', 'Failed'].map(s => <option key={s}>{s}</option>)}</select></div>
      <p className="muted small">Email and WhatsApp messages are queued with each payroll or leave action and delivered through Ecosys Notifications. Messages never include salary figures.</p>
      <ErrorBox error={q.error} />
      {q.isLoading ? <Loading /> : !q.data?.items.length ? <Empty>No notifications.</Empty> : <div className="table-wrap"><table><thead><tr><th>Queued</th><th>Channel</th><th>To</th><th>Subject</th><th>Status</th><th className="num">Attempts</th><th>Sent</th><th>Error</th></tr></thead>
        <tbody>{q.data.items.map(n => <tr key={n.id}><td>{fmt.dateTime(n.createdAt)}</td><td>{n.channel}</td><td>{n.recipientName} <span className="mono small muted">{n.recipient}</span></td><td style={{ whiteSpace: 'normal' }}>{n.subject}</td><td><Badge status={n.status === 'Sent' ? 'Confirmed' : n.status} >{n.status}</Badge></td><td className="num">{n.attempts}</td><td>{fmt.dateTime(n.sentAt)}</td><td className="small muted" style={{ whiteSpace: 'normal' }}>{n.lastError}</td></tr>)}</tbody></table></div>}
    </div>
  )
}
