import { useEffect, useState, type InputHTMLAttributes, type ReactNode } from 'react'
import { api, ApiError, fmt, saveBlob, type PreviewRequest } from '../lib/api'
import { isDocx, readDocx, type DocxDocument } from '../lib/docx'
import { DocxView } from './DocxView'

export function PageHead({ title, sub, children }: { title: string; sub?: ReactNode; children?: ReactNode }) {
  return (
    <div className="page-head">
      <div><h1>{title}</h1>{sub && <div className="sub">{sub}</div>}</div>
      {children && <div className="actions">{children}</div>}
    </div>
  )
}

export function Stat({ label, value, hint }: { label: string; value: ReactNode; hint?: ReactNode }) {
  return <div className="card stat"><div className="label">{label}</div><div className="value">{value}</div>{hint && <div className="hint">{hint}</div>}</div>
}

const statusTone: Record<string, string> = {
  Draft: 'neutral', Prepared: 'neutral', Calculated: 'info', UnderReview: 'warn', Approved: 'ok', PaymentProcessing: 'info', Paid: 'ok', Finalised: 'ok', Reversed: 'danger', Rejected: 'danger',
  Pending: 'warn', PendingApproval: 'warn', Active: 'ok', Open: 'info', Closed: 'neutral', Confirmed: 'ok', Failed: 'danger', FileGenerated: 'info', Sent: 'info', Cancelled: 'neutral',
  Error: 'danger', Warning: 'warn', Posted: 'ok', Settled: 'neutral', Terminated: 'danger', Resigned: 'neutral', OnLeave: 'info', Suspended: 'warn', Probation: 'info',
  Trialing: 'info', PastDue: 'warn', Void: 'neutral', Managed: 'neutral', Applied: 'ok', Undone: 'neutral',
  New: 'info', Contacted: 'info', Qualified: 'info', Proposal: 'warn', Negotiation: 'warn', Won: 'ok', Lost: 'neutral', Accepted: 'ok', Declined: 'danger', Withdrawn: 'neutral', Expired: 'warn',
}
const statusLabel: Record<string, string> = { Trialing: 'Free trial', PastDue: 'Past due', UnderReview: 'Under review', PaymentProcessing: 'Payment processing', PendingApproval: 'Pending approval', FileGenerated: 'File generated', OnLeave: 'On leave', Proposal: 'Proposal sent' }

export function Badge({ status, children }: { status: string; children?: ReactNode }) {
  return <span className={`badge ${statusTone[status] ?? 'neutral'}`}>{children ?? statusLabel[status] ?? status}</span>
}

export function ErrorBox({ error }: { error: unknown }) {
  if (!error) return null
  const msg = error instanceof ApiError ? `${error.problem.title ?? 'Error'}: ${error.problem.detail ?? ''}` : error instanceof Error ? error.message : String(error)
  return <div className="alert danger" role="alert">{msg}</div>
}

export function Loading({ what = 'Loading' }: { what?: string }) {
  return <div className="empty" aria-live="polite">{what}…</div>
}

export function Empty({ children }: { children: ReactNode }) { return <div className="empty">{children}</div> }

export function Money({ v, currency }: { v: number | null | undefined; currency?: string }) {
  return <span className="mono">{currency ? fmt.money(v, currency) : fmt.num(v)}</span>
}

export function Modal({ title, onClose, children, width }: { title: string; onClose: () => void; children: ReactNode; width?: number }) {
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') onClose() }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [onClose])
  return (
    <div className="modal-backdrop" onMouseDown={e => { if (e.target === e.currentTarget) onClose() }}>
      <div className="modal" role="dialog" aria-modal="true" aria-label={title} style={width ? { width: `min(${width}px, 100%)` } : undefined}>
        <h2>{title}</h2>
        {children}
      </div>
    </div>
  )
}

/** Confirm-with-reason dialog used for approvals, rejections and reversals. */
export function ReasonDialog({ title, label = 'Comment', required, confirmLabel = 'Confirm', danger, onConfirm, onClose, children }:
  { title: string; label?: string; required?: boolean; confirmLabel?: string; danger?: boolean; onConfirm: (text: string) => Promise<unknown>; onClose: () => void; children?: ReactNode }) {
  const [text, setText] = useState('')
  const [busy, setBusy] = useState(false)
  const [err, setErr] = useState<unknown>(null)
  const submit = async () => {
    setBusy(true); setErr(null)
    try { await onConfirm(text); onClose() } catch (e) { setErr(e) } finally { setBusy(false) }
  }
  return (
    <Modal title={title} onClose={onClose}>
      {children}
      <ErrorBox error={err} />
      <label className="field">{label}{required && ' *'}<textarea rows={3} value={text} onChange={e => setText(e.target.value)} /></label>
      <div className="actions" style={{ justifyContent: 'flex-end' }}>
        <button className="btn" onClick={onClose} disabled={busy}>Cancel</button>
        <button className={`btn ${danger ? 'danger' : 'primary'}`} onClick={submit} disabled={busy || (required && !text.trim())}>{busy ? 'Working…' : confirmLabel}</button>
      </div>
    </Modal>
  )
}

export function Field({ label, children }: { label: string; children: ReactNode }) {
  return <label className="field">{label}{children}</label>
}

function EyeIcon({ crossed }: { crossed: boolean }) {
  return (
    <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden focusable="false">
      <path d="M2 12s3.6-7 10-7 10 7 10 7-3.6 7-10 7S2 12 2 12Z" />
      <circle cx="12" cy="12" r="3" />
      {crossed && <path d="M3 3l18 18" />}
    </svg>
  )
}

/** A password box with an eye button, so people can check what they typed. Starts hidden: crossed-out eye while hidden, open eye while shown. */
export function PasswordInput(props: Omit<InputHTMLAttributes<HTMLInputElement>, 'type'>) {
  const [shown, setShown] = useState(false)
  return (
    <span className="password-input">
      <input {...props} type={shown ? 'text' : 'password'} autoCapitalize="off" autoCorrect="off" spellCheck={false} />
      <button type="button" className="password-toggle" aria-pressed={shown} aria-label={shown ? 'Hide password' : 'Show password'}
        title={shown ? 'Hide password' : 'Show password'} onClick={() => setShown(v => !v)}><EyeIcon crossed={!shown} /></button>
    </span>
  )
}

export function Tabs<T extends string>({ tabs, value, onChange }: { tabs: { id: T; label: string }[]; value: T; onChange: (t: T) => void }) {
  return <div className="tabs" role="tablist">{tabs.map(t => <button key={t.id} role="tab" aria-selected={t.id === value} className={t.id === value ? 'active' : ''} onClick={() => onChange(t.id)}>{t.label}</button>)}</div>
}

/** Minimal inline bar chart (SVG) — no library, readable in both themes, values labelled so colour isn't the only cue. */
export function BarChart({ data, format = fmt.int, height = 160 }: { data: { label: string; value: number }[]; format?: (v: number) => string; height?: number }) {
  if (data.length === 0) return <Empty>No data</Empty>
  const max = Math.max(...data.map(d => d.value), 1)
  const w = 600, pad = 28, bw = (w - pad * 2) / data.length
  return (
    <svg className="chart" viewBox={`0 0 ${w} ${height}`} role="img" aria-label="Bar chart">
      {data.map((d, i) => {
        const h = Math.max(2, (d.value / max) * (height - 50))
        const x = pad + i * bw + bw * 0.15
        return (
          <g key={d.label}>
            <rect x={x} y={height - 30 - h} width={bw * 0.7} height={h} rx={3} fill="var(--primary)" opacity={0.85} />
            <text x={x + bw * 0.35} y={height - 34 - h} textAnchor="middle">{format(d.value)}</text>
            <text x={x + bw * 0.35} y={height - 12} textAnchor="middle">{d.label}</text>
          </g>
        )
      })}
    </svg>
  )
}

/** Picks a file and uploads it as multipart field `file` (plus optional extra fields). */
export function UploadButton({ label = 'Upload', url, extra, onDone, accept = '.pdf,.png,.jpg,.jpeg,.docx,.xlsx,.csv' }: { label?: string; url: string; extra?: Record<string, string>; onDone?: () => void; accept?: string }) {
  const [busy, setBusy] = useState(false)
  const [err, setErr] = useState<unknown>(null)
  return (
    <span>
      <label className="btn sm">{busy ? 'Uploading…' : label}<input type="file" className="sr-only" accept={accept} disabled={busy} onChange={async e => {
        const f = e.target.files?.[0]; e.target.value = ''
        if (!f) return
        const form = new FormData(); form.append('file', f)
        for (const [k, v] of Object.entries(extra ?? {})) form.append(k, v)
        setBusy(true); setErr(null)
        try { await api.upload(url, form); onDone?.() } catch (ex) { setErr(ex) } finally { setBusy(false) }
      }} /></label>
      {!!err && <span className="small" style={{ color: 'var(--danger)', marginLeft: 6 }}>{err instanceof ApiError ? err.problem.detail ?? err.message : 'Upload failed'}</span>}
    </span>
  )
}

/** Opens a stored file in the viewer; the viewer's Download button saves it. */
export function FileLink({ id, label = 'View' }: { id?: string | null; label?: string }) {
  if (!id) return null
  return <button className="btn sm" onClick={() => api.preview(`/api/payroll/files/${id}?view=true`, `/api/payroll/files/${id}`)}>{label}</button>
}

type Preview = { name: string; kind: 'pdf' | 'image' | 'docx' | 'other'; src?: string; docx?: DocxDocument; blob: Blob; downloadUrl?: string }

/**
 * PDFs, raster images and Word (.docx) documents are shown inline, recognised by their first bytes and structure rather than
 * by name or declared type, so an uploaded HTML or SVG file can never run inside the app. A Word document is read into
 * React elements (lib/docx), never inserted as HTML. Everything else (Excel, CSV, old .doc) is offered as a download.
 */
async function sniff(blob: Blob): Promise<{ kind: Preview['kind']; type?: string }> {
  const b = new Uint8Array(await blob.slice(0, 12).arrayBuffer())
  const starts = (...bytes: number[]) => bytes.every((x, i) => b[i] === x)
  if (starts(0x25, 0x50, 0x44, 0x46)) return { kind: 'pdf', type: 'application/pdf' }
  if (starts(0x89, 0x50, 0x4e, 0x47)) return { kind: 'image', type: 'image/png' }
  if (starts(0xff, 0xd8, 0xff)) return { kind: 'image', type: 'image/jpeg' }
  if (starts(0x47, 0x49, 0x46, 0x38)) return { kind: 'image', type: 'image/gif' }
  if (starts(0x52, 0x49, 0x46, 0x46) && b[8] === 0x57 && b[9] === 0x45 && b[10] === 0x42 && b[11] === 0x50) return { kind: 'image', type: 'image/webp' }
  if (await isDocx(blob)) return { kind: 'docx', type: 'application/vnd.openxmlformats-officedocument.wordprocessingml.document' }
  return { kind: 'other' }
}

/** Frees the object URLs a preview made (the file itself, and a Word document's pictures). */
function release(d: Preview | null) {
  if (d?.src) URL.revokeObjectURL(d.src)
  d?.docx?.images.forEach(u => URL.revokeObjectURL(u))
}

/** Mounted once in the app shell; shows documents requested with api.preview. */
export function FilePreviewHost() {
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<unknown>(null)
  const [doc, setDoc] = useState<Preview | null>(null)
  useEffect(() => {
    const open = async (e: Event) => {
      const { url, downloadUrl } = (e as CustomEvent<PreviewRequest>).detail
      setError(null); setBusy(true)
      try {
        const { blob, name } = await api.fetchFile(url)
        const { kind, type } = await sniff(blob)
        const typed = type ? new Blob([blob], { type }) : blob
        // A Word file that can't be read (damaged, encrypted, too large) still offers the download.
        const docx = kind === 'docx' ? await readDocx(typed).catch(() => undefined) : undefined
        const shown = kind === 'docx' && !docx ? 'other' : kind
        setDoc(d => { release(d); return { name, kind: shown, blob: typed, downloadUrl, docx, src: shown === 'pdf' || shown === 'image' ? URL.createObjectURL(typed) : undefined } })
      } catch (err) { setError(err) } finally { setBusy(false) }
    }
    window.addEventListener('ecosys:preview', open)
    return () => window.removeEventListener('ecosys:preview', open)
  }, [])
  const close = () => { setDoc(d => { release(d); return null }); setError(null) }
  const save = async () => {
    if (!doc) return
    try { if (doc.downloadUrl) await api.download(doc.downloadUrl); else saveBlob(doc.blob, doc.name) } catch (err) { setError(err) }
  }
  if (busy && !doc) return <div className="modal-backdrop"><div className="modal" role="status"><Loading /></div></div>
  if (!doc && !error) return null
  return (
    <Modal title={doc?.name ?? 'Document'} onClose={close} width={doc?.kind === 'other' ? 520 : 1000}>
      <ErrorBox error={error} />
      {doc?.kind === 'pdf' && <iframe className="doc-preview" src={doc.src} title={doc.name} />}
      {doc?.kind === 'image' && <div className="doc-preview image"><img src={doc.src} alt={doc.name} /></div>}
      {doc?.kind === 'docx' && doc.docx && <>
        <DocxView doc={doc.docx} title={doc.name} />
        <p className="small muted" style={{ margin: '6px 0 0' }}>A reading view of the Word document: page layout, headers and footers may differ. Download it for the original.</p>
      </>}
      {doc?.kind === 'other' && <p className="muted">This file type can't be shown here. Download it to open it on your device.</p>}
      <div className="actions" style={{ justifyContent: 'flex-end', marginTop: 12 }}>
        <button className="btn" onClick={close}>Close</button>
        {doc && <button className="btn primary" onClick={save}>Download</button>}
      </div>
    </Modal>
  )
}

export const Stars = ({ value }: { value?: number | null }) => value == null ? <span className="muted">—</span> : <span aria-label={`${value} of 5`}>{'★'.repeat(Math.round(value))}<span className="muted">{'★'.repeat(5 - Math.round(value))}</span> <span className="small">{Number(value).toFixed(value % 1 ? 2 : 0)}</span></span>
