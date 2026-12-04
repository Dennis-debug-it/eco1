import { Fragment, type ReactNode } from 'react'
import type { Block, DocxDocument, Paragraph, Run } from '../lib/docx'

/** Draws a Word document read by readDocx as plain React elements (no HTML from the file is ever injected). */
export function DocxView({ doc, title }: { doc: DocxDocument; title: string }) {
  return (
    <div className="doc-preview docx" role="document" aria-label={title}>
      <div className="docx-page">{doc.blocks.length === 0 ? <p className="muted">This document is empty.</p> : <Blocks blocks={doc.blocks} />}</div>
    </div>
  )
}

function Blocks({ blocks }: { blocks: Block[] }) {
  return <>{blocks.map((b, i) => <BlockView key={i} block={b} />)}</>
}

function BlockView({ block }: { block: Block }) {
  if (block.kind === 'pagebreak') return <hr className="docx-pagebreak" aria-label="Page break" />
  if (block.kind === 'table') return (
    <div className="table-wrap"><table className="docx-table"><tbody>
      {block.rows.map((row, r) => <tr key={r}>{row.map((c, i) => <td key={i} colSpan={c.span > 1 ? c.span : undefined} className={c.merged ? 'merged' : undefined}>{c.merged ? null : <Blocks blocks={c.blocks} />}</td>)}</tr>)}
    </tbody></table></div>
  )
  return <ParagraphView p={block} />
}

function ParagraphView({ p }: { p: Paragraph }) {
  const style = { textAlign: p.align, marginLeft: p.indent ? `${p.indent * 1.5}em` : undefined }
  const content: ReactNode = <>{p.marker && <span className="docx-marker">{p.marker}</span>}{p.runs.length ? p.runs.map((r, i) => <RunView key={i} r={r} />) : ' '}</>
  switch (p.style) {
    case 'title': return <h1 className="docx-title" style={style}>{content}</h1>
    case 'h1': return <h2 style={style}>{content}</h2>
    case 'h2': return <h3 style={style}>{content}</h3>
    case 'h3': case 'h4': return <h4 style={style}>{content}</h4>
    default: return <p style={style}>{content}</p>
  }
}

function RunView({ r }: { r: Run }) {
  if (r.kind === 'break') return <br />
  if (r.kind === 'tab') return <span className="docx-tab">{'\t'}</span>
  if (r.kind === 'page') return null
  if (r.kind === 'image') return <img src={r.src} alt="" style={{ width: r.width ? `min(${r.width}px, 100%)` : undefined, height: 'auto' }} />
  let node: ReactNode = r.text
  if (r.sup) node = <sup>{node}</sup>
  if (r.sub) node = <sub>{node}</sub>
  if (r.s) node = <s>{node}</s>
  if (r.u && !r.href) node = <u>{node}</u>
  if (r.i) node = <em>{node}</em>
  if (r.b) node = <strong>{node}</strong>
  if (r.href) node = <a href={r.href} target="_blank" rel="noopener noreferrer">{node}</a>
  return <Fragment>{node}</Fragment>
}
