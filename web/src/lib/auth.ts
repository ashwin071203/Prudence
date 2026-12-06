import { create } from 'zustand'
import type { Session } from './types'

type Status = 'unknown' | 'authenticated' | 'anonymous'

interface AuthState {
  status: Status
  session: Session | null
  setSession: (s: Session) => void
  clear: () => void
  can: (permission: string) => boolean
}

/** Access token lives only in memory. The refresh token is an HttpOnly cookie the script can never read. */
export const useAuth = create<AuthState>((set, get) => ({
  status: 'unknown',
  session: null,
  setSession: (session) => set({ session, status: 'authenticated' }),
  clear: () => set({ session: null, status: 'anonymous' }),
  can: (permission) => get().session?.permissions.includes(permission) ?? false,
}))

export const useCan = (permission: string) => useAuth((s) => s.session?.permissions.includes(permission) ?? false)
