import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { api, ApiError, refreshSession } from './api'
import { useAuth } from './auth'
import type { Session } from './types'

const session = (token: string): Session => ({
  accessToken: token, accessTokenExpiresAt: new Date(Date.now() + 900_000).toISOString(),
  user: { id: 'u', email: 'a@b.co', displayName: 'A' },
  organization: { id: 'o', name: 'Org', slug: 'org', origin: 'Live', onboardingCompletedAt: null },
  role: 'Owner', permissions: ['organization.read'], memberships: [],
})
const json = (status: number, body: unknown) => new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } })

describe('api client', () => {
  beforeEach(() => useAuth.setState({ status: 'authenticated', session: session('old') }))
  afterEach(() => vi.restoreAllMocks())

  it('refreshes once on 401 and retries with the new token', async () => {
    const calls: string[] = []
    vi.stubGlobal('fetch', vi.fn(async (url: string, init: RequestInit) => {
      calls.push(`${url} ${(init.headers as Record<string, string>).authorization ?? ''}`)
      if (url === '/api/auth/refresh') return json(200, session('new'))
      return (init.headers as Record<string, string>).authorization === 'Bearer new' ? json(200, { ok: true }) : json(401, {})
    }))
    await expect(api('/api/members')).resolves.toEqual({ ok: true })
    expect(calls).toEqual(['/api/members Bearer old', '/api/auth/refresh ', '/api/members Bearer new'])
  })

  it('shares a single refresh across concurrent callers', async () => {
    let refreshes = 0
    vi.stubGlobal('fetch', vi.fn(async (url: string) => {
      if (url === '/api/auth/refresh') { refreshes++; await new Promise((r) => setTimeout(r, 10)); return json(200, session('new')) }
      return json(200, {})
    }))
    await Promise.all([refreshSession(), refreshSession(), refreshSession()])
    expect(refreshes).toBe(1)
  })

  it('signs the user out when refresh fails', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => json(401, { title: 'Not signed in' })))
    await expect(api('/api/members')).rejects.toBeInstanceOf(ApiError)
    expect(useAuth.getState().status).toBe('anonymous')
  })

  it('surfaces RFC 9457 field errors', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => json(400, { title: 'One or more validation errors occurred.', errors: { email: ['Enter a valid email address.'] } })))
    const err = await api<never>('/api/invitations', { method: 'POST', body: {} }).catch((e: ApiError) => e)
    expect(err).toBeInstanceOf(ApiError)
    expect(err.fieldErrors.email).toEqual(['Enter a valid email address.'])
  })

  it('reports network failures distinctly', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => { throw new TypeError('Failed to fetch') }))
    const err = await api<never>('/api/overview').catch((e: ApiError) => e)
    expect(err.isNetwork).toBe(true)
  })
})

describe('refresh resilience', () => {
  afterEach(() => vi.restoreAllMocks())

  it('does not sign the user out on a rate-limited refresh; it retries', async () => {
    useAuth.setState({ status: 'authenticated', session: session('old') })
    let n = 0
    vi.stubGlobal('fetch', vi.fn(async () => (++n === 1 ? new Response('', { status: 429, headers: { 'retry-after': '0' } }) : json(200, session('new')))))
    const s = await refreshSession()
    expect(s?.accessToken).toBe('new')
    expect(useAuth.getState().status).toBe('authenticated')
  })

  it('keeps an existing session when the server stays unavailable', async () => {
    vi.useFakeTimers()
    useAuth.setState({ status: 'authenticated', session: session('kept') })
    vi.stubGlobal('fetch', vi.fn(async () => new Response('', { status: 503 })))
    const p = refreshSession()
    await vi.runAllTimersAsync()
    expect((await p)?.accessToken).toBe('kept')
    expect(useAuth.getState().status).toBe('authenticated')
    vi.useRealTimers()
  })
})
