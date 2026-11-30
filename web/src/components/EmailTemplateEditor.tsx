import { useEffect, useMemo, useRef, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fmt } from '../lib/api'
import { Badge, Empty, ErrorBox, Field, Loading } from './ui'

type FieldDef = { name: string; description: string; sample: string }
export type TemplateRow = {
  key: string; group: string; name: string; description: string; subject: string; body: string; customised: boolean; fields: FieldDef[]; required: string[]
  // Ecosys's console
  organisationCanEdit?: boolean; security?: boolean; defaultSubject?: string; defaultBody?: string; organisationsCustomising?: number; updatedAt?: string
  // An organisation's settings
  ecosysSubject?: string; ecosysBody?: string
}
type Preview = { subject: string; text: string; html: string; problem?: string | null }

/**
 * Lists system messages and edits one: subject and body with merge fields, a live preview of the branded email,
 * a test send, and going back to the wording underneath (the shipped one for Ecosys, Ecosys's for an organisation).
 */
export function EmailTemplateEditor({ baseUrl, mode }: { baseUrl: string; mode: 'ecosys' | 'organisation' }) {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['email-templates', baseUrl], queryFn: () => api.get<TemplateRow[]>(baseUrl) })
  const [key, setKey] = useState<string | null>(null)
  const [search, setSearch] = useState('')
  const rows = q.data ?? []
  const current = rows.find(r => r.key === key) ?? rows[0]
  const groups = useMemo(() => {
    const s = search.trim().toLowerCase()
    const shown = rows.filter(r => !s || `${r.name} ${r.description} ${r.subject} ${r.key}`.toLowerCase().includes(s))
    return [...new Set(shown.map(r => r.group))].map(g => ({ group: g, rows: shown.filter(r => r.group === g) }))
  }, [rows, search])
  if (q.isLoading) return <Loading />
  if (q.error) return <ErrorBox error={q.error} />
  if (!rows.length) return <Empty>No messages.</Empty>
  return (
    <div className="tpl">
      <div className="card tpl-list">
        <input type="search" placeholder="Find a message" value={search} onChange={e => setSearch(e.target.value)} aria-label="Find a message" />
        {groups.map(g => <div key={g.group}>
          <div className="tpl-group">{g.group}</div>
          {g.rows.map(r => <button key={r.key} type="button" className={`tpl-item${r.key === current?.key ? ' active' : ''}`} onClick={() => setKey(r.key)}>
            <span>{r.name}</span>
            {r.customised && <span className="dot" title={mode === 'ecosys' ? 'Reworded' : 'Your wording'} />}
          </button>)}
        </div>)}
      </div>
      {current && <Editor key={current.key} row={current} baseUrl={baseUrl} mode={mode} onSaved={() => qc.invalidateQueries({ queryKey: ['email-templates', baseUrl] })} />}
    </div>
  )
}

function Editor({ row, baseUrl, mode, onSaved }: { row: TemplateRow; baseUrl: string; mode: 'ecosys' | 'organisation'; onSaved: () => void }) {
  const [subject, setSubject] = useState(row.subject)
  const [body, setBody] = useState(row.body)
  const [to, setTo] = useState('')
  const [preview, setPreview] = useState<Preview | null>(null)
  const [previewErr, setPreviewErr] = useState<unknown>(null)
  const lastFocus = useRef<'subject' | 'body'>('body')
  const subjectRef = useRef<HTMLInputElement>(null)
  const bodyRef = useRef<HTMLTextAreaElement>(null)
  const url = `${baseUrl}/${encodeURIComponent(row.key)}`
  const dirty = subject !== row.subject || body !== row.body
  // After a save or reset, show what is now in force.
  useEffect(() => { setSubject(row.subject); setBody(row.body) }, [row.subject, row.body])

  useEffect(() => {
    const t = window.setTimeout(() => {
      api.post<Preview>(`${url}/preview`, { subject, body }).then(p => { setPreview(p); setPreviewErr(null) }).catch(setPreviewErr)
    }, 350)
    return () => window.clearTimeout(t)
  }, [url, subject, body])

  const save = useMutation({ mutationFn: () => api.put(url, { subject, body }), onSuccess: onSaved })
  const reset = useMutation({ mutationFn: () => api.del(url), onSuccess: onSaved })
  const test = useMutation({ mutationFn: () => api.post(`${url}/test`, { subject, body, to }) })

  const insert = (field: string) => {
    const token = `{${field}}`
    if (lastFocus.current === 'subject' && subjectRef.current) {
      const el = subjectRef.current, at = el.selectionStart ?? subject.length
      setSubject(subject.slice(0, at) + token + subject.slice(el.selectionEnd ?? at))
    } else {
      const el = bodyRef.current, at = el?.selectionStart ?? body.length
      setBody(body.slice(0, at) + token + body.slice(el?.selectionEnd ?? at))
    }
  }
  const used = new Set([...`${subject}\n${body}`.matchAll(/\{([a-z_]+)\}/g)].map(m => m[1]))
  const underneath = mode === 'ecosys' ? 'the shipped wording' : "Ecosys's wording"
  return (
    <div className="tpl-editor">
      <div className="card">
        <div style={{ display: 'flex', gap: 8, alignItems: 'center', flexWrap: 'wrap' }}>
          <h2 style={{ margin: 0 }}>{row.name}</h2>
          {row.security && <Badge status="Warning">Security message</Badge>}
          {mode === 'ecosys' && (row.organisationCanEdit ? <Badge status="Open">Organisations may reword</Badge> : <Badge status="neutral">Always Ecosys's wording</Badge>)}
          {row.customised ? <Badge status="Active">{mode === 'ecosys' ? 'Reworded' : 'Your wording'}</Badge> : <span className="small muted">Using {underneath}</span>}
        </div>
        <p className="small muted">{row.description}{mode === 'ecosys' && !!row.organisationsCustomising && ` ${row.organisationsCustomising} organisation(s) use their own wording for this message.`}</p>
        <ErrorBox error={save.error ?? reset.error} />
        {save.isSuccess && !dirty && <div className="alert ok">Saved. New messages use it straight away.</div>}
        <Field label="Subject"><input ref={subjectRef} value={subject} maxLength={200} onFocus={() => (lastFocus.current = 'subject')} onChange={e => setSubject(e.target.value)} /></Field>
        <Field label="Message"><textarea ref={bodyRef} rows={9} value={body} onFocus={() => (lastFocus.current = 'body')} onChange={e => setBody(e.target.value)} /></Field>
        <div className="small" style={{ marginBottom: 6 }}>Insert a field (click to add it where the cursor is):</div>
        <div className="merge-fields">
          {row.fields.map(f => <button key={f.name} type="button" className={`chip${row.required.includes(f.name) ? ' required' : ''}${used.has(f.name) ? ' used' : ''}`}
            title={`${f.description} — e.g. ${f.sample}`} onClick={() => insert(f.name)}>{`{${f.name}}`}{row.required.includes(f.name) && ' *'}</button>)}
        </div>
        {row.required.length > 0 && <p className="small muted">* Must stay in the message{row.security ? ': without it the email is useless or unsafe' : ''}.</p>}
        {preview?.problem && <div className="alert danger small">{preview.problem}</div>}
        <div className="actions" style={{ marginTop: 10 }}>
          <button className="btn primary" disabled={save.isPending || !dirty || !!preview?.problem} onClick={() => save.mutate()}>Save wording</button>
          {dirty && <button className="btn" onClick={() => { setSubject(row.subject); setBody(row.body) }}>Undo changes</button>}
          {row.customised && <button className="btn" disabled={reset.isPending} onClick={() => { if (confirm(`Go back to ${underneath}?`)) reset.mutate() }}>Use {underneath}</button>}
          {!row.customised && !dirty && mode === 'organisation' && <span className="small muted">Edit the text to give this message your own wording.</span>}
        </div>
        {row.updatedAt && <p className="small muted">Last changed {fmt.dateTime(row.updatedAt)}.</p>}
      </div>
      <div className="card">
        <h3>Preview <span className="small muted" style={{ textTransform: 'none', letterSpacing: 0 }}>with sample details</span></h3>
        <ErrorBox error={previewErr} />
        {preview ? <>
          <div className="tpl-subject"><span className="muted small">Subject</span> {preview.subject}</div>
          {/* Sandboxed: the message is shown, never run. */}
          <iframe title="Email preview" className="tpl-frame" sandbox="" srcDoc={preview.html} />
          <details className="small"><summary>Plain-text version</summary><pre className="tpl-text">{preview.text}</pre></details>
        </> : <Loading />}
        <form onSubmit={e => { e.preventDefault(); test.mutate() }} style={{ display: 'flex', gap: 8, alignItems: 'flex-end', flexWrap: 'wrap', marginTop: 12 }}>
          <div style={{ flex: '1 1 220px' }}><Field label="Send a test to"><input type="email" required value={to} onChange={e => setTo(e.target.value)} placeholder="you@example.com" /></Field></div>
          <button className="btn" disabled={test.isPending || !!preview?.problem} style={{ marginBottom: 12 }}>{test.isPending ? 'Sending…' : 'Send test'}</button>
        </form>
        <ErrorBox error={test.error} />
        {test.isSuccess && <div className="alert ok small">Sent with sample details{dirty ? ' (your unsaved wording)' : ''}. Check the inbox.</div>}
      </div>
    </div>
  )
}
