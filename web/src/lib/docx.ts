/**
 * Reads a Word (.docx) file into a small, plain model the viewer draws with React elements: paragraphs, headings, lists,
 * tables, simple run formatting and embedded pictures. Nothing from the file is ever inserted as HTML, so an uploaded
 * document can't run anything in the app. Layout (fonts, page size, headers and footers) is left out: it's a preview
 * for reading, and Download still gives the original.
 *
 * The zip is read here with the browser's own DecompressionStream, so there's no extra dependency.
 */

export type Run =
  | { kind: 'text'; text: string; b?: boolean; i?: boolean; u?: boolean; s?: boolean; sup?: boolean; sub?: boolean; href?: string }
  | { kind: 'break' }
  | { kind: 'page' }
  | { kind: 'tab' }
  | { kind: 'image'; src: string; width?: number; height?: number }
export type Paragraph = { kind: 'p'; style: 'p' | 'title' | 'h1' | 'h2' | 'h3' | 'h4'; align?: 'left' | 'center' | 'right' | 'justify'; indent?: number; marker?: string; runs: Run[] }
export type Cell = { span: number; blocks: Block[]; merged?: boolean }
export type Table = { kind: 'table'; rows: Cell[][] }
export type Block = Paragraph | Table | { kind: 'pagebreak' }
export type DocxDocument = { blocks: Block[]; images: string[] }

const W = 'http://schemas.openxmlformats.org/wordprocessingml/2006/main'
const R = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships'
const A = 'http://schemas.openxmlformats.org/drawingml/2006/main'
const VML = 'urn:schemas-microsoft-com:vml'
const EMU_PER_PX = 9525

/** Upper bounds, so a hostile file (a zip bomb, thousands of pictures) can't hang the tab. */
const MAX_PART_BYTES = 30 * 1024 * 1024
const MAX_IMAGE_BYTES = 10 * 1024 * 1024
const MAX_IMAGES = 200
const MAX_BLOCKS = 20000

// ---------------------------------------------------------------- zip
type Entry = { name: string; method: number; compressedSize: number; size: number; offset: number }

function readEntries(buf: Uint8Array): Map<string, Entry> {
  const view = new DataView(buf.buffer, buf.byteOffset, buf.byteLength)
  // End of central directory: the last record with signature 0x06054b50, within the final 64 KB + 22 bytes.
  let eocd = -1
  for (let i = buf.length - 22; i >= Math.max(0, buf.length - 65557); i--) {
    if (view.getUint32(i, true) === 0x06054b50) { eocd = i; break }
  }
  if (eocd < 0) throw new Error('This file is not a readable Word document.')
  const count = view.getUint16(eocd + 10, true)
  let p = view.getUint32(eocd + 16, true)
  const entries = new Map<string, Entry>()
  const decoder = new TextDecoder()
  for (let n = 0; n < count && p + 46 <= buf.length; n++) {
    if (view.getUint32(p, true) !== 0x02014b50) break
    const method = view.getUint16(p + 10, true)
    const compressedSize = view.getUint32(p + 20, true)
    const size = view.getUint32(p + 24, true)
    const nameLen = view.getUint16(p + 28, true), extraLen = view.getUint16(p + 30, true), commentLen = view.getUint16(p + 32, true)
    const offset = view.getUint32(p + 42, true)
    const name = decoder.decode(buf.subarray(p + 46, p + 46 + nameLen))
    entries.set(name, { name, method, compressedSize, size, offset })
    p += 46 + nameLen + extraLen + commentLen
  }
  return entries
}

async function inflate(data: Uint8Array, limit: number): Promise<Uint8Array> {
  const stream = new Blob([data as BlobPart]).stream().pipeThrough(new DecompressionStream('deflate-raw'))
  const reader = stream.getReader()
  const chunks: Uint8Array[] = []
  let total = 0
  for (;;) {
    const { done, value } = await reader.read()
    if (done) break
    total += value.length
    if (total > limit) { await reader.cancel(); throw new Error('This document is too large to preview. Download it to open it on your device.') }
    chunks.push(value)
  }
  const out = new Uint8Array(total)
  let at = 0
  for (const c of chunks) { out.set(c, at); at += c.length }
  return out
}

async function readPart(buf: Uint8Array, entries: Map<string, Entry>, name: string, limit = MAX_PART_BYTES): Promise<Uint8Array | null> {
  const e = entries.get(name)
  if (!e) return null
  const view = new DataView(buf.buffer, buf.byteOffset, buf.byteLength)
  if (e.offset + 30 > buf.length || view.getUint32(e.offset, true) !== 0x04034b50) return null
  const start = e.offset + 30 + view.getUint16(e.offset + 26, true) + view.getUint16(e.offset + 28, true)
  const data = buf.subarray(start, start + e.compressedSize)
  if (e.method === 0) return data.length > limit ? null : data
  if (e.method === 8) return inflate(data, limit)
  return null
}

async function readXml(buf: Uint8Array, entries: Map<string, Entry>, name: string): Promise<Document | null> {
  const bytes = await readPart(buf, entries, name)
  if (!bytes) return null
  const doc = new DOMParser().parseFromString(new TextDecoder().decode(bytes), 'application/xml')
  return doc.getElementsByTagName('parsererror').length ? null : doc
}

// ---------------------------------------------------------------- helpers
const kids = (el: Element) => Array.from(el.children)
const isW = (el: Element, local: string) => el.namespaceURI === W && el.localName === local
const child = (el: Element | null | undefined, local: string) => el ? kids(el).find(c => isW(c, local)) ?? null : null
const val = (el: Element | null) => el?.getAttributeNS(W, 'val') ?? el?.getAttribute('w:val') ?? null
/** A toggle property such as <w:b/> or <w:b w:val="false"/>. */
const on = (props: Element | null, local: string) => { const e = child(props, local); if (!e) return undefined; const v = val(e); return v === null || !['0', 'false', 'off', 'none'].includes(v) }

/** Only plain web and mail links become clickable. */
function safeHref(target: string | undefined): string | undefined {
  if (!target) return undefined
  try { const u = new URL(target); return ['http:', 'https:', 'mailto:'].includes(u.protocol) ? u.href : undefined } catch { return undefined }
}

/** Accepts picture bytes only when they really are PNG, JPEG, GIF or WebP (never SVG, which can carry script). */
function imageType(b: Uint8Array): string | null {
  const starts = (...x: number[]) => x.every((v, i) => b[i] === v)
  if (starts(0x89, 0x50, 0x4e, 0x47)) return 'image/png'
  if (starts(0xff, 0xd8, 0xff)) return 'image/jpeg'
  if (starts(0x47, 0x49, 0x46, 0x38)) return 'image/gif'
  if (starts(0x52, 0x49, 0x46, 0x46) && b[8] === 0x57 && b[9] === 0x45 && b[10] === 0x42 && b[11] === 0x50) return 'image/webp'
  return null
}

function resolvePath(base: string, target: string): string {
  if (target.startsWith('/')) return target.slice(1)
  const parts = base.split('/'); parts.pop()
  for (const seg of target.split('/')) { if (seg === '..') parts.pop(); else if (seg && seg !== '.') parts.push(seg) }
  return parts.join('/')
}

// ---------------------------------------------------------------- numbering (lists)
type Level = { fmt: string; text: string; start: number }
function readNumbering(doc: Document | null) {
  const abstract = new Map<string, Map<number, Level>>()
  const nums = new Map<string, { abstractId: string; overrides: Map<number, number> }>()
  if (!doc) return { abstract, nums }
  for (const a of Array.from(doc.getElementsByTagNameNS(W, 'abstractNum'))) {
    const levels = new Map<number, Level>()
    for (const l of kids(a).filter(c => isW(c, 'lvl'))) {
      const ilvl = Number(l.getAttributeNS(W, 'ilvl') ?? 0)
      levels.set(ilvl, { fmt: val(child(l, 'numFmt')) ?? 'bullet', text: val(child(l, 'lvlText')) ?? '', start: Number(val(child(l, 'start')) ?? 1) })
    }
    abstract.set(a.getAttributeNS(W, 'abstractNumId') ?? '', levels)
  }
  for (const n of Array.from(doc.getElementsByTagNameNS(W, 'num'))) {
    const overrides = new Map<number, number>()
    for (const o of kids(n).filter(c => isW(c, 'lvlOverride'))) {
      const s = val(child(o, 'startOverride'))
      if (s !== null) overrides.set(Number(o.getAttributeNS(W, 'ilvl') ?? 0), Number(s))
    }
    nums.set(n.getAttributeNS(W, 'numId') ?? '', { abstractId: val(child(n, 'abstractNumId')) ?? '', overrides })
  }
  return { abstract, nums }
}

function formatNumber(n: number, fmt: string): string {
  const roman = (x: number) => { const t: [number, string][] = [[1000, 'm'], [900, 'cm'], [500, 'd'], [400, 'cd'], [100, 'c'], [90, 'xc'], [50, 'l'], [40, 'xl'], [10, 'x'], [9, 'ix'], [5, 'v'], [4, 'iv'], [1, 'i']]; let s = ''; for (const [v, r] of t) while (x >= v) { s += r; x -= v } return s }
  const letter = (x: number) => { let s = ''; while (x > 0) { x--; s = String.fromCharCode(97 + (x % 26)) + s; x = Math.floor(x / 26) } return s }
  switch (fmt) {
    case 'lowerLetter': return letter(n)
    case 'upperLetter': return letter(n).toUpperCase()
    case 'lowerRoman': return roman(n)
    case 'upperRoman': return roman(n).toUpperCase()
    default: return String(n)
  }
}

// ---------------------------------------------------------------- reader
export async function readDocx(blob: Blob): Promise<DocxDocument> {
  const buf = new Uint8Array(await blob.arrayBuffer())
  const entries = readEntries(buf)
  const main = await readXml(buf, entries, 'word/document.xml')
  const body = main?.getElementsByTagNameNS(W, 'body')[0]
  if (!body) throw new Error('This file is not a readable Word document.')

  const rels = new Map<string, { target: string; external: boolean }>()
  const relsDoc = await readXml(buf, entries, 'word/_rels/document.xml.rels')
  for (const r of Array.from(relsDoc?.getElementsByTagName('Relationship') ?? []))
    rels.set(r.getAttribute('Id') ?? '', { target: r.getAttribute('Target') ?? '', external: r.getAttribute('TargetMode') === 'External' })

  const styleNames = new Map<string, string>()
  const styleDefs = new Map<string, Element>()
  const stylesDoc = await readXml(buf, entries, 'word/styles.xml')
  for (const s of Array.from(stylesDoc?.getElementsByTagNameNS(W, 'style') ?? [])) {
    const id = s.getAttributeNS(W, 'styleId') ?? ''
    styleNames.set(id, (val(child(s, 'name')) ?? '').toLowerCase())
    styleDefs.set(id, s)
  }
  /** List numbering often comes from the paragraph style (List Bullet, List Number), following its basedOn chain. */
  function styleNumbering(styleId: string | null): { numId: string; ilvl: number } | null {
    for (let id = styleId, hops = 0; id && hops < 10; hops++) {
      const s = styleDefs.get(id)
      const numPr = child(child(s, 'pPr'), 'numPr')
      const numId = val(child(numPr, 'numId'))
      if (numId) return { numId, ilvl: Number(val(child(numPr, 'ilvl')) ?? 0) }
      id = val(child(s, 'basedOn'))
    }
    return null
  }

  const numbering = readNumbering(await readXml(buf, entries, 'word/numbering.xml'))
  const counters = new Map<string, number[]>()
  const images: string[] = []
  const imageCache = new Map<string, string | null>()
  let blocks = 0

  async function picture(relId: string | null): Promise<string | null> {
    if (!relId) return null
    if (imageCache.has(relId)) return imageCache.get(relId)!
    const rel = rels.get(relId)
    let src: string | null = null
    if (rel && !rel.external && images.length < MAX_IMAGES) {
      const bytes = await readPart(buf, entries, resolvePath('word/document.xml', rel.target), MAX_IMAGE_BYTES).catch(() => null)
      const type = bytes && imageType(bytes)
      if (bytes && type) { src = URL.createObjectURL(new Blob([bytes as BlobPart], { type })); images.push(src) }
    }
    imageCache.set(relId, src)
    return src
  }

  function headingOf(pPr: Element | null): Paragraph['style'] {
    const id = val(child(pPr, 'pStyle'))
    const name = id ? styleNames.get(id) ?? id.toLowerCase() : ''
    if (name === 'title') return 'title'
    const m = /^heading ?(\d)$/.exec(name)
    if (m) return (`h${Math.min(4, Math.max(1, Number(m[1])))}`) as Paragraph['style']
    const outline = val(child(pPr, 'outlineLvl'))
    if (outline !== null && Number(outline) < 4) return (`h${Number(outline) + 1}`) as Paragraph['style']
    return 'p'
  }

  function marker(pPr: Element | null): { marker?: string; level: number } {
    const numPr = child(pPr, 'numPr')
    const fromStyle = styleNumbering(val(child(pPr, 'pStyle')))
    const numId = val(child(numPr, 'numId')) ?? fromStyle?.numId
    if (!numId || numId === '0') return { level: 0 }
    const ilvl = val(child(numPr, 'ilvl'))
    const level = ilvl !== null ? Number(ilvl) : fromStyle?.ilvl ?? 0
    const num = numbering.nums.get(numId)
    const levels = num ? numbering.abstract.get(num.abstractId) : undefined
    const def = levels?.get(level)
    if (!def || def.fmt === 'bullet') return { marker: level % 3 === 1 ? '◦' : level % 3 === 2 ? '▪' : '•', level }
    if (def.fmt === 'none') return { level }
    const key = num!.abstractId
    const c = counters.get(key) ?? []
    for (let l = 0; l <= level; l++) if (c[l] === undefined) c[l] = (num!.overrides.get(l) ?? levels!.get(l)?.start ?? 1) - 1
    c[level]++
    c.length = level + 1 // a deeper list restarts after a shallower item
    counters.set(key, c)
    const text = def.text.replace(/%(\d)/g, (_, d) => { const l = Number(d) - 1; return formatNumber(c[l] ?? 1, levels!.get(l)?.fmt ?? 'decimal') })
    return { marker: text || formatNumber(c[level], def.fmt), level }
  }

  async function runs(container: Element, href?: string): Promise<Run[]> {
    const out: Run[] = []
    for (const el of kids(container)) {
      if (isW(el, 'r')) {
        const rPr = child(el, 'rPr')
        const vert = val(child(rPr, 'vertAlign'))
        const u = child(rPr, 'u')
        const fmt = { b: on(rPr, 'b'), i: on(rPr, 'i'), u: !!href || (!!u && val(u) !== 'none'), s: on(rPr, 'strike') || on(rPr, 'dstrike'), sup: vert === 'superscript', sub: vert === 'subscript', href }
        if (on(rPr, 'vanish')) continue
        for (const c of kids(el)) {
          if (isW(c, 't')) out.push({ kind: 'text', text: c.textContent ?? '', ...fmt })
          else if (isW(c, 'tab')) out.push({ kind: 'tab' })
          else if (isW(c, 'br') && c.getAttributeNS(W, 'type') === 'page') out.push({ kind: 'page' })
          else if (isW(c, 'br') || isW(c, 'cr')) out.push({ kind: 'break' })
          else if (isW(c, 'noBreakHyphen')) out.push({ kind: 'text', text: '‑', ...fmt })
          else if (isW(c, 'sym')) { const ch = parseInt(c.getAttributeNS(W, 'char') ?? '', 16); if (ch) out.push({ kind: 'text', text: String.fromCharCode(ch >= 0xf000 ? ch - 0xf000 : ch), ...fmt }) }
          else if (isW(c, 'drawing')) {
            const blip = c.getElementsByTagNameNS(A, 'blip')[0]
            const src = await picture(blip?.getAttributeNS(R, 'embed') ?? null)
            const ext = c.getElementsByTagNameNS('http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing', 'extent')[0]
            if (src) out.push({ kind: 'image', src, width: ext ? Math.round(Number(ext.getAttribute('cx')) / EMU_PER_PX) : undefined, height: ext ? Math.round(Number(ext.getAttribute('cy')) / EMU_PER_PX) : undefined })
          } else if (isW(c, 'pict')) {
            const img = c.getElementsByTagNameNS(VML, 'imagedata')[0]
            const src = await picture(img?.getAttributeNS(R, 'id') ?? null)
            if (src) out.push({ kind: 'image', src })
          }
        }
      } else if (isW(el, 'hyperlink')) {
        const rel = rels.get(el.getAttributeNS(R, 'id') ?? '')
        out.push(...await runs(el, safeHref(rel?.external ? rel.target : undefined)))
      } else if (isW(el, 'ins') || isW(el, 'smartTag') || isW(el, 'fldSimple') || isW(el, 'customXml') || isW(el, 'sdt')) {
        out.push(...await runs(isW(el, 'sdt') ? child(el, 'sdtContent') ?? el : el, href))
      }
      // w:del (tracked deletions), bookmarks, comments and field codes are left out.
    }
    return out
  }

  async function paragraph(p: Element): Promise<Block[]> {
    const pPr = child(p, 'pPr')
    const jc = val(child(pPr, 'jc'))
    const align = jc === 'center' ? 'center' : jc === 'right' || jc === 'end' ? 'right' : jc === 'both' || jc === 'distribute' ? 'justify' : undefined
    const list = marker(pPr)
    const ind = child(pPr, 'ind')
    const left = Number(ind?.getAttributeNS(W, 'left') ?? ind?.getAttributeNS(W, 'start') ?? 0)
    const indent = list.marker ? list.level + 1 : left > 0 ? Math.min(6, Math.round(left / 720)) : 0
    const style = headingOf(pPr)
    const out: Block[] = []
    if (on(pPr, 'pageBreakBefore')) out.push({ kind: 'pagebreak' })
    // A page break inside a paragraph splits it, so the reader sees where the page turns; only the first part keeps the list marker.
    let current: Run[] = []
    let first = true
    const flush = () => { out.push({ kind: 'p', style, align, indent: indent || undefined, marker: first ? list.marker : undefined, runs: current }); current = []; first = false }
    for (const r of await runs(p)) {
      if (r.kind === 'page') { if (current.length) flush(); out.push({ kind: 'pagebreak' }) }
      else current.push(r)
    }
    if (current.length || first) flush()
    return out
  }

  async function table(t: Element): Promise<Table> {
    const rows: Cell[][] = []
    for (const tr of kids(t).filter(c => isW(c, 'tr'))) {
      const cells: Cell[] = []
      for (const tc of kids(tr).filter(c => isW(c, 'tc') || isW(c, 'sdt'))) {
        const cell = isW(tc, 'sdt') ? child(child(tc, 'sdtContent'), 'tc') : tc
        if (!cell) continue
        const tcPr = child(cell, 'tcPr')
        const vMerge = child(tcPr, 'vMerge')
        cells.push({ span: Math.max(1, Number(val(child(tcPr, 'gridSpan')) ?? 1)), blocks: await blocksOf(cell), merged: !!vMerge && val(vMerge) !== 'restart' })
      }
      rows.push(cells)
    }
    return { kind: 'table', rows }
  }

  async function blocksOf(container: Element): Promise<Block[]> {
    const out: Block[] = []
    for (const el of kids(container)) {
      if (++blocks > MAX_BLOCKS) break
      if (isW(el, 'p')) out.push(...await paragraph(el))
      else if (isW(el, 'tbl')) out.push(await table(el))
      else if (isW(el, 'sdt')) { const c = child(el, 'sdtContent'); if (c) out.push(...await blocksOf(c)) }
      else if (isW(el, 'customXml') || isW(el, 'ins')) out.push(...await blocksOf(el))
    }
    return out
  }

  return { blocks: await blocksOf(body), images }
}

/** True when the bytes are a zip package holding a Word document (a .docx), not some other Office file or archive. */
export async function isDocx(blob: Blob): Promise<boolean> {
  const head = new Uint8Array(await blob.slice(0, 4).arrayBuffer())
  if (!(head[0] === 0x50 && head[1] === 0x4b && head[2] === 0x03 && head[3] === 0x04)) return false
  try { return readEntries(new Uint8Array(await blob.arrayBuffer())).has('word/document.xml') } catch { return false }
}
