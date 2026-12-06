import { create } from 'zustand'

export interface Toast { id: number; kind: 'ok' | 'error' | 'info'; message: string }

interface ToastState { toasts: Toast[]; push: (kind: Toast['kind'], message: string) => void; dismiss: (id: number) => void }

let seq = 0
export const useToasts = create<ToastState>((set, get) => ({
  toasts: [],
  push: (kind, message) => {
    const id = ++seq
    set({ toasts: [...get().toasts.slice(-3), { id, kind, message }] })
    setTimeout(() => get().dismiss(id), kind === 'error' ? 7000 : 4500)
  },
  dismiss: (id) => set({ toasts: get().toasts.filter((t) => t.id !== id) }),
}))

export const toast = {
  ok: (m: string) => useToasts.getState().push('ok', m),
  error: (m: string) => useToasts.getState().push('error', m),
  info: (m: string) => useToasts.getState().push('info', m),
}
