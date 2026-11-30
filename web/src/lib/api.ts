export type Problem = { title?: string; detail?: string; status?: number; code?: string; method?: 'Authenticator' | 'Email'; sentTo?: string; resendInSeconds?: number }

export class ApiError extends Error {
  constructor(public status: number, public problem: Problem) {
    super(problem.detail || problem.title || `Request failed (${status})`)
  }
}

const TOKEN_KEY = 'ecosys.payroll.token'
/** An Ecosys support session lives in its own tab only, so it never replaces the operator's own sign-in. */
const SUPPORT_KEY = 'ecosys.payroll.support-token'
const supportToken = () => { try { return sessionStorage.getItem(SUPPORT_KEY) } catch { return null } }

export const tokenStore = {
  get: () => { try { return supportToken() ?? localStorage.getItem(TOKEN_KEY) } catch { return null } },
  set: (t: string) => { try { if (supportToken()) sessionStorage.setItem(SUPPORT_KEY, t); else localStorage.setItem(TOKEN_KEY, t) } catch { /* ignore */ } },
  clear: () => { try { if (supportToken()) sessionStorage.removeItem(SUPPORT_KEY); else localStorage.removeItem(TOKEN_KEY) } catch { /* ignore */ } },
  /** Called by the support-session page before the app starts. */
  startSupport: (t: string) => { try { sessionStorage.setItem(SUPPORT_KEY, t) } catch { /* ignore */ } },
  inSupport: () => !!supportToken(),
}

async function request<T>(method: string, url: string, body?: unknown, raw = false): Promise<T> {
  const headers: Record<string, string> = {}
  const token = tokenStore.get()
  if (token) headers.Authorization = `Bearer ${token}`
  if (body !== undefined) headers['Content-Type'] = 'application/json'
  const res = await fetch(url, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) })
  if (res.status === 401) { tokenStore.clear(); window.dispatchEvent(new Event('ecosys:unauthorised')) }
  if (!res.ok) {
    let problem: Problem = { status: res.status }
    try { problem = await res.json() } catch { /* no body */ }
    throw new ApiError(res.status, problem)
  }
  if (raw) return res as unknown as T
  if (res.status === 204) return undefined as T
  return res.json() as Promise<T>
}

export const api = {
  get: <T>(url: string) => request<T>('GET', url),
  post: <T>(url: string, body?: unknown) => request<T>('POST', url, body ?? {}),
  put: <T>(url: string, body: unknown) => request<T>('PUT', url, body),
  del: <T>(url: string) => request<T>('DELETE', url),
  upload: async <T>(url: string, form: FormData): Promise<T> => {
    const headers: Record<string, string> = {}
    const token = tokenStore.get()
    if (token) headers.Authorization = `Bearer ${token}`
    const res = await fetch(url, { method: 'POST', headers, body: form })
    if (!res.ok) { let problem: Problem = { status: res.status }; try { problem = await res.json() } catch { /* empty */ } throw new ApiError(res.status, problem) }
    return res.json() as Promise<T>
  },
  /** Fetches a file with the caller's token. */
  fetchFile: async (url: string, body?: unknown): Promise<{ blob: Blob; name: string }> => {
    const res = await request<Response>(body === undefined ? 'GET' : 'POST', url, body, true)
    const blob = await res.blob()
    const cd = res.headers.get('Content-Disposition') || ''
    const m = /filename\*?=(?:UTF-8'')?"?([^";]+)/i.exec(cd)
    return { blob, name: m ? decodeURIComponent(m[1]) : 'download' }
  },
  /** Saves a file to the device. */
  download: async (url: string, body?: unknown) => {
    const { blob, name } = await api.fetchFile(url, body)
    saveBlob(blob, name)
    return name
  },
  /**
   * Opens a document in the in-app viewer (PDFs and images), with a Download button; other types offer a download.
   * `downloadUrl` is fetched for the Download button when it differs (e.g. to audit a download separately from a view).
   */
  preview: (url: string, downloadUrl?: string) => { window.dispatchEvent(new CustomEvent<PreviewRequest>('ecosys:preview', { detail: { url, downloadUrl } })) },
}

export type PreviewRequest = { url: string; downloadUrl?: string }

export function saveBlob(blob: Blob, name: string) {
  const a = document.createElement('a')
  a.href = URL.createObjectURL(blob); a.download = name; a.click()
  setTimeout(() => URL.revokeObjectURL(a.href), 2000)
}

/** Kenya: East Africa Time (UTC+3, no daylight saving). Dates are business dates in this zone, not the browser's UTC date. */
export const TZ = 'Africa/Nairobi'
/** Today's date (or N days from now) as YYYY-MM-DD in Nairobi. */
export const isoDate = (addDays = 0) => new Intl.DateTimeFormat('en-CA', { timeZone: TZ }).format(new Date(Date.now() + addDays * 864e5))

/** First day of next month (YYYY-MM-DD) in Nairobi. */
export const nextMonthStart = () => { const [y, m] = isoDate().split('-').map(Number); return m === 12 ? `${y + 1}-01-01` : `${y}-${String(m + 1).padStart(2, '0')}-01` }

export const fmt = {
  money: (v: number | null | undefined, currency = 'KES') =>
    v === null || v === undefined ? '—' : new Intl.NumberFormat('en-KE', { style: 'currency', currency, minimumFractionDigits: 2 }).format(v),
  num: (v: number | null | undefined) => (v === null || v === undefined ? '—' : new Intl.NumberFormat('en-KE', { minimumFractionDigits: 2, maximumFractionDigits: 2 }).format(v)),
  int: (v: number | null | undefined) => (v === null || v === undefined ? '—' : new Intl.NumberFormat('en-KE').format(v)),
  date: (v: string | null | undefined) => (v ? new Date(v.length === 10 ? v + 'T00:00:00' : v).toLocaleDateString('en-GB', { day: '2-digit', month: 'short', year: 'numeric' }) : '—'),
  dateTime: (v: string | null | undefined) => (v ? new Date(v).toLocaleString('en-GB', { day: '2-digit', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit', timeZone: TZ }) : '—'),
  pct: (v: number | null | undefined) => (v === null || v === undefined ? '—' : `${v.toFixed(1)}%`),
}
