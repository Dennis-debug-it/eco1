import { forwardRef, useEffect, useImperativeHandle, useRef, useState } from 'react'

type TurnstileApi = {
  render: (el: HTMLElement, opts: Record<string, unknown>) => string
  reset: (id?: string) => void
  remove: (id: string) => void
}
declare global { interface Window { turnstile?: TurnstileApi } }

const SCRIPT = 'https://challenges.cloudflare.com/turnstile/v0/api.js?render=explicit'
let loading: Promise<void> | null = null

/** Loads Cloudflare's script once, only on pages that show the check. */
function loadScript(): Promise<void> {
  if (window.turnstile) return Promise.resolve()
  loading ??= new Promise((resolve, reject) => {
    const s = document.createElement('script')
    s.src = SCRIPT; s.async = true; s.defer = true
    s.onload = () => resolve(); s.onerror = () => { loading = null; reject(new Error('The check could not load')) }
    document.head.appendChild(s)
  })
  return loading
}

export type TurnstileHandle = { reset: () => void }

/**
 * Cloudflare Turnstile: proves a person is filling in the form. Most people see a tick and nothing else. Calls
 * `onToken` with a one-time token (null when it expires or fails); call `reset()` after a refused submit, since a
 * token works once.
 */
export const Turnstile = forwardRef<TurnstileHandle, { siteKey: string; onToken: (token: string | null) => void }>(function Turnstile({ siteKey, onToken }, ref) {
  const box = useRef<HTMLDivElement>(null)
  const widget = useRef<string | null>(null)
  const [failed, setFailed] = useState(false)
  const callback = useRef(onToken)
  callback.current = onToken
  useImperativeHandle(ref, () => ({ reset: () => { callback.current(null); if (widget.current) window.turnstile?.reset(widget.current) } }), [])
  useEffect(() => {
    let cancelled = false
    loadScript().then(() => {
      if (cancelled || !box.current || !window.turnstile) return
      widget.current = window.turnstile.render(box.current, {
        sitekey: siteKey, action: 'signup', theme: 'auto',
        callback: (t: string) => callback.current(t),
        'expired-callback': () => callback.current(null),
        'error-callback': () => callback.current(null),
      })
    }).catch(() => { if (!cancelled) setFailed(true) })
    return () => { cancelled = true; if (widget.current) window.turnstile?.remove(widget.current); widget.current = null }
  }, [siteKey])
  return (
    <div style={{ margin: '4px 0 12px' }}>
      <div ref={box} />
      {failed && <div className="small" style={{ color: 'var(--danger)' }}>The check that you're not a robot couldn't load. Check your connection or ad blocker, then reload the page.</div>}
    </div>
  )
})
