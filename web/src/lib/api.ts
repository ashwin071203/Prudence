import { useAuth } from './auth'
import type { Session } from './types'

export class ApiError extends Error {
  status: number
  title: string
  detail?: string
  fieldErrors: Record<string, string[]>
  /** The full RFC 9457 problem body, including extensions such as `check` or `issues`. */
  problem: Record<string, unknown>

  constructor(status: number, title: string, detail?: string, fieldErrors: Record<string, string[]> = {}, problem: Record<string, unknown> = {}) {
    super(detail ?? title)
    this.status = status
    this.title = title
    this.detail = detail
    this.fieldErrors = fieldErrors
    this.problem = problem
  }

  get isForbidden() { return this.status === 403 }
  get isNotFound() { return this.status === 404 }
  get isNetwork() { return this.status === 0 }
}

async function toError(res: Response): Promise<ApiError> {
  let body: { title?: string; detail?: string; errors?: Record<string, string[]> } & Record<string, unknown> = {}
  try { body = await res.json() } catch { /* non-JSON error body */ }
  const fallback = res.status === 429 ? 'Too many requests — please wait a moment.' : `Request failed (${res.status})`
  return new ApiError(res.status, body.title ?? fallback, body.detail, body.errors ?? {}, body)
}

let refreshing: Promise<Session | null> | null = null
const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms))

/**
 * Rotates the HttpOnly refresh cookie. Single-flight: concurrent 401s share one refresh.
 * Passing organizationId switches the active workspace.
 */
export function refreshSession(organizationId?: string): Promise<Session | null> {
  if (refreshing && !organizationId) return refreshing
  const p = (async () => {
    try {
      // Only an explicit 401/403 means the session is over. Rate limits, server errors and network blips are
      // transient: retry with backoff, and never discard a session that may still be valid.
      for (let attempt = 0; ; attempt++) {
        let res: Response | null = null
        try {
          res = await fetch('/api/auth/refresh', {
            method: 'POST',
            credentials: 'same-origin',
            headers: { 'content-type': 'application/json', 'X-Requested-With': 'prudence' },
            body: JSON.stringify(organizationId ? { organizationId } : {}),
          })
        } catch { /* network failure — treated as transient below */ }

        if (res?.ok) {
          const session = (await res.json()) as Session
          useAuth.getState().setSession(session)
          return session
        }
        if (res && (res.status === 401 || res.status === 403)) {
          if (organizationId) throw await toError(res)
          useAuth.getState().clear()
          return null
        }
        if (attempt >= 2) {
          if (organizationId && res) throw await toError(res)
          // Still unreachable: keep an existing session; with none, the visitor is effectively signed out.
          if (!useAuth.getState().session) useAuth.getState().clear()
          return useAuth.getState().session
        }
        const retryAfter = Number(res?.headers.get('retry-after'))
        await sleep(Number.isFinite(retryAfter) && retryAfter > 0 ? Math.min(retryAfter, 10) * 1000 : 800 * 3 ** attempt)
      }
    } finally {
      if (!organizationId) refreshing = null
    }
  })()
  if (!organizationId) refreshing = p
  return p
}

type Options = { method?: string; body?: unknown; signal?: AbortSignal; anonymous?: boolean; /** Return the body as text instead of parsing JSON. */ text?: boolean }

export async function api<T>(path: string, opts: Options = {}, retried = false): Promise<T> {
  const token = useAuth.getState().session?.accessToken
  const headers: Record<string, string> = { accept: 'application/json' }
  if (opts.body !== undefined) headers['content-type'] = 'application/json'
  if (token && !opts.anonymous) headers.authorization = `Bearer ${token}`

  let res: Response
  try {
    res = await fetch(path, {
      method: opts.method ?? 'GET',
      headers,
      body: opts.body === undefined ? undefined : JSON.stringify(opts.body),
      signal: opts.signal,
      credentials: 'same-origin',
    })
  } catch (e) {
    if ((e as Error).name === 'AbortError') throw e
    throw new ApiError(0, 'PRUDENCE is unreachable', 'Check that the API is running and your connection is available.')
  }

  if (res.status === 401 && !opts.anonymous && !retried) {
    const session = await refreshSession()
    if (session) return api<T>(path, opts, true)
  }
  if (!res.ok) throw await toError(res)
  if (res.status === 204) return undefined as T
  const text = await res.text()
  if (opts.text) return text as T
  return (text ? JSON.parse(text) : undefined) as T
}

export async function signOut() {
  try {
    await fetch('/api/auth/logout', { method: 'POST', credentials: 'same-origin', headers: { 'X-Requested-With': 'prudence' } })
  } finally {
    useAuth.getState().clear()
  }
}
