import { useEffect, useRef, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api } from '../../lib/api'
import { Badge, ErrorBox, Field, Loading, PageHead, UploadButton } from '../../components/ui'

type BrandForm = { brandColour: string; tagline: string; website: string; phone: string; postalAddress: string; footerText: string; showTaxPin: boolean }
type Template = {
  key: string; kind: 'Quotation' | 'Invoice' | 'Receipt' | 'Letter'; name: string; title: string; opening?: string; closing?: string; signatoryName?: string; signatoryTitle?: string
  emailSubject?: string; emailBody?: string; isSystem: boolean; isActive: boolean; customised: boolean
}
type Design = { brand: Partial<BrandForm> & { hasLogo: boolean }; templates: Template[]; fields: { field: string; description: string }[] }
type TemplateForm = { name: string; title: string; opening: string; closing: string; signatoryName: string; signatoryTitle: string; emailSubject: string; emailBody: string; isActive: boolean }

const toBrand = (b: Design['brand']): BrandForm => ({
  brandColour: b.brandColour ?? '', tagline: b.tagline ?? '', website: b.website ?? '', phone: b.phone ?? '', postalAddress: b.postalAddress ?? '', footerText: b.footerText ?? '', showTaxPin: b.showTaxPin ?? true,
})
const toForm = (t: Template): TemplateForm => ({
  name: t.name, title: t.title, opening: t.opening ?? '', closing: t.closing ?? '', signatoryName: t.signatoryName ?? '', signatoryTitle: t.signatoryTitle ?? '',
  emailSubject: t.emailSubject ?? '', emailBody: t.emailBody ?? '', isActive: t.isActive,
})
const shippedKeys = ['quotation', 'invoice', 'receipt', 'letter-welcome', 'letter-proposal']
const kindLabel: Record<Template['kind'], string> = { Quotation: 'Quotation', Invoice: 'Invoice', Receipt: 'Receipt', Letter: 'Letter' }

export default function DocumentDesignerPage() {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['document-design'], queryFn: () => api.get<Design>('/api/platform/documents/design') })
  const [key, setKey] = useState('quotation')
  const [brand, setBrand] = useState<BrandForm | null>(null)
  const [form, setForm] = useState<TemplateForm | null>(null)
  const [logoVersion, setLogoVersion] = useState(0)
  const template = q.data?.templates.find(t => t.key === key)
  useEffect(() => { if (q.data && !brand) setBrand(toBrand(q.data.brand)) }, [q.data]) // eslint-disable-line react-hooks/exhaustive-deps
  useEffect(() => { if (template) setForm(toForm(template)) }, [key, q.dataUpdatedAt]) // eslint-disable-line react-hooks/exhaustive-deps
  const refresh = () => qc.invalidateQueries({ queryKey: ['document-design'] })

  const saveBrand = useMutation({ mutationFn: () => api.put('/api/platform/documents/brand', brand), onSuccess: refresh })
  const saveTemplate = useMutation({ mutationFn: () => api.put(`/api/platform/documents/templates/${key}`, form), onSuccess: refresh })
  const reset = useMutation({ mutationFn: () => api.del(`/api/platform/documents/templates/${key}`), onSuccess: () => { refresh(); if (!shippedKeys.includes(key)) setKey('quotation') } })
  const add = useMutation({ mutationFn: (name: string) => api.post<Template>('/api/platform/documents/templates', { name }), onSuccess: t => { refresh(); setKey(t.key) } })
  const removeLogo = useMutation({ mutationFn: () => api.del('/api/platform/documents/brand/logo'), onSuccess: () => { refresh(); setLogoVersion(v => v + 1) } })

  if (q.isLoading || !brand || !form || !template) return <><PageHead title="Document designer" /><ErrorBox error={q.error} />{q.isLoading && <Loading />}</>
  const shipped = shippedKeys.includes(key)
  const b = (k: Exclude<keyof BrandForm, 'showTaxPin'>) => ({ value: brand[k], onChange: (e: { target: { value: string } }) => setBrand({ ...brand, [k]: e.target.value }) })
  const t = (k: Exclude<keyof TemplateForm, 'isActive'>) => ({ value: form[k], onChange: (e: { target: { value: string } }) => setForm({ ...form, [k]: e.target.value }) })
  return (
    <>
      <PageHead title="Document designer" sub="How Ecosys's quotations, invoices, receipts and letters look and read. The preview updates as you type; save to use it." />
      <div className="designer">
        <div>
          <div className="card">
            <h3>Letterhead</h3>
            <ErrorBox error={saveBrand.error ?? removeLogo.error} />
            <div style={{ display: 'flex', gap: 12, alignItems: 'center', marginBottom: 10, flexWrap: 'wrap' }}>
              {q.data!.brand.hasLogo
                ? <AuthImage src={`/api/platform/documents/brand/logo?v=${logoVersion}`} alt="Logo" />
                : <span className="small muted">No logo yet.</span>}
              <UploadButton label={q.data!.brand.hasLogo ? 'Replace logo' : 'Upload logo'} accept=".png,.jpg,.jpeg" url="/api/platform/documents/brand/logo" onDone={() => { refresh(); setLogoVersion(v => v + 1) }} />
              {q.data!.brand.hasLogo && <button className="btn sm" onClick={() => removeLogo.mutate()}>Remove</button>}
            </div>
            <div className="form-grid">
              <Field label="Brand colour">
                <div style={{ display: 'flex', gap: 6 }}>
                  <input type="color" aria-label="Pick colour" value={/^#[0-9a-f]{6}$/i.test(brand.brandColour) ? brand.brandColour : '#0b5d4f'} onChange={e => setBrand({ ...brand, brandColour: e.target.value })} style={{ width: 44, padding: 2 }} />
                  <input placeholder="#0B5D4F" {...b('brandColour')} style={{ flex: 1 }} />
                </div>
              </Field>
              <Field label="Tagline"><input {...b('tagline')} placeholder="e.g. Payroll and HR for Kenya" /></Field>
              <Field label="Website"><input {...b('website')} placeholder="ecosys.co.ke" /></Field>
              <Field label="Phone"><input {...b('phone')} /></Field>
              <Field label="Postal address"><input {...b('postalAddress')} placeholder="P.O. Box…" /></Field>
              <Field label="Footer"><input maxLength={200} {...b('footerText')} placeholder="Company registration, bank details…" /></Field>
            </div>
            <label className="small" style={{ display: 'block', margin: '4px 0 10px' }}><input type="checkbox" checked={brand.showTaxPin} onChange={e => setBrand({ ...brand, showTaxPin: e.target.checked })} /> Show the KRA PIN in the letterhead</label>
            <p className="small muted" style={{ marginTop: 0 }}>The company name, address, PIN and email come from Platform configuration (seller details).</p>
            <button className="btn primary" disabled={saveBrand.isPending} onClick={() => saveBrand.mutate()}>Save letterhead</button>
            {saveBrand.isSuccess && <span className="small" style={{ marginLeft: 8 }}>Saved.</span>}
          </div>

          <div className="card">
            <h3>Templates</h3>
            <div className="seg" style={{ marginBottom: 12 }}>
              {q.data!.templates.map(x => <button key={x.key} type="button" className={`btn sm${x.key === key ? ' primary' : ''}`} onClick={() => setKey(x.key)}>
                {x.name}{!x.isActive && ' (off)'}
              </button>)}
              <button type="button" className="btn sm" onClick={() => { const n = prompt('Name of the new letter template, e.g. "Contract renewal notice"'); if (n?.trim()) add.mutate(n.trim()) }}>+ New letter</button>
            </div>
            <ErrorBox error={saveTemplate.error ?? reset.error ?? add.error} />
            <div style={{ display: 'flex', gap: 8, alignItems: 'center', marginBottom: 8 }}>
              <Badge status="neutral">{kindLabel[template.kind]}</Badge>{template.customised ? <Badge status="Active">Customised</Badge> : <span className="small muted">As shipped</span>}
            </div>
            <div className="form-grid">
              <Field label="Template name"><input {...t('name')} /></Field>
              <Field label="Heading on the document"><input {...t('title')} /></Field>
            </div>
            <Field label={template.kind === 'Letter' ? 'Letter' : 'Opening text (above the figures)'}><textarea rows={template.kind === 'Letter' ? 9 : 3} {...t('opening')} /></Field>
            <Field label={template.kind === 'Letter' ? 'Sign-off' : 'Terms and closing text'}><textarea rows={3} {...t('closing')} /></Field>
            <div className="form-grid">
              <Field label="Signed by"><input placeholder="Name (letters default to the sender)" {...t('signatoryName')} /></Field>
              <Field label="Their title"><input placeholder="e.g. Head of Sales" {...t('signatoryTitle')} /></Field>
            </div>
            {(template.kind === 'Quotation' || template.kind === 'Letter') && <>
              <Field label="Email subject"><input {...t('emailSubject')} /></Field>
              <Field label="Email message (the PDF is attached)"><textarea rows={4} {...t('emailBody')} /></Field>
            </>}
            {template.kind === 'Letter' && <label className="small" style={{ display: 'block', marginBottom: 10 }}><input type="checkbox" checked={form.isActive} onChange={e => setForm({ ...form, isActive: e.target.checked })} /> Offer this template when writing letters</label>}
            <details className="small" style={{ marginBottom: 10 }}>
              <summary>Merge fields</summary>
              <div className="merge-fields">{q.data!.fields.map(f => <code key={f.field} title={f.description}>{f.field}</code>)}</div>
              <p className="muted">Each is replaced when the document is made, e.g. {'{company}'} with the customer's company name.</p>
            </details>
            <div className="actions">
              <button className="btn primary" disabled={saveTemplate.isPending} onClick={() => saveTemplate.mutate()}>Save template</button>
              {template.customised && <button className="btn" disabled={reset.isPending} onClick={() => { if (confirm(shipped ? 'Go back to the wording as shipped?' : 'Delete this template? Letters already written keep their text.')) reset.mutate() }}>{shipped ? 'Reset to shipped wording' : 'Delete template'}</button>}
              {saveTemplate.isSuccess && <span className="small">Saved.</span>}
            </div>
          </div>
        </div>
        <Preview templateKey={key} template={form} brand={brand} />
      </div>
    </>
  )
}

function Preview({ templateKey, template, brand }: { templateKey: string; template: TemplateForm; brand: BrandForm }) {
  const [url, setUrl] = useState<string | null>(null)
  const [err, setErr] = useState<unknown>(null)
  const last = useRef<string | null>(null)
  const body = JSON.stringify({ key: templateKey, template, brand })
  useEffect(() => {
    const timer = window.setTimeout(async () => {
      try {
        const { blob } = await api.fetchFile('/api/platform/documents/preview', JSON.parse(body))
        const next = URL.createObjectURL(blob)
        if (last.current) URL.revokeObjectURL(last.current)
        last.current = next; setUrl(next); setErr(null)
      } catch (e) { setErr(e) }
    }, 500)
    return () => window.clearTimeout(timer)
  }, [body])
  useEffect(() => () => { if (last.current) URL.revokeObjectURL(last.current) }, [])
  return (
    <div className="card designer-preview">
      <h3>Preview <span className="small muted" style={{ textTransform: 'none', letterSpacing: 0 }}>with sample data</span></h3>
      <ErrorBox error={err} />
      {url ? <iframe title="Document preview" src={`${url}#toolbar=0&view=FitH`} /> : <Loading />}
      {url && <p className="small" style={{ margin: '6px 0 0' }}><a href={url} target="_blank" rel="noreferrer">Open the preview full size</a></p>}
    </div>
  )
}

/** An image the API serves behind sign-in. */
function AuthImage({ src, alt }: { src: string; alt: string }) {
  const [url, setUrl] = useState<string>()
  useEffect(() => {
    let gone = false, made: string | undefined
    api.fetchFile(src).then(({ blob }) => { if (!gone) { made = URL.createObjectURL(blob); setUrl(made) } }).catch(() => undefined)
    return () => { gone = true; if (made) URL.revokeObjectURL(made) }
  }, [src])
  return url ? <img src={url} alt={alt} style={{ maxHeight: 48, maxWidth: 180 }} /> : null
}
