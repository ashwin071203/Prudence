import { useEffect } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { useAuth } from './auth'
import { toast } from './toast'
import type { Notification, SyncJob } from './types'

export type LiveStatus = 'connecting' | 'live' | 'offline'
type Listener = (s: LiveStatus) => void
const listeners = new Set<Listener>()
let current: LiveStatus = 'offline'
const setStatus = (s: LiveStatus) => { current = s; listeners.forEach((l) => l(s)) }
export const subscribeLiveStatus = (l: Listener) => { listeners.add(l); l(current); return () => { listeners.delete(l) } }

/** Real-time channel (SignalR). Scoped server-side to the active organization and user. */
export function useLiveConnection() {
  const orgId = useAuth((s) => s.session?.organization.id)
  const qc = useQueryClient()

  useEffect(() => {
    if (!orgId) return
    let stopped = false
    let conn: import('@microsoft/signalr').HubConnection | undefined
    setStatus('connecting')
    ;(async () => {
      const signalR = await import('@microsoft/signalr')
      conn = new signalR.HubConnectionBuilder()
        .withUrl('/hubs/live', { accessTokenFactory: () => useAuth.getState().session?.accessToken ?? '' })
        .withAutomaticReconnect([0, 2000, 5000, 15000, 30000])
        .configureLogging(signalR.LogLevel.None)
        .build()
      conn.on('notification', (n: Notification) => {
        qc.invalidateQueries({ queryKey: ['notifications'] })
        toast.info(n.title)
      })
      // Sync progress carries counts only, never record content. Refresh whatever views show it.
      conn.on('sync', (job: SyncJob) => {
        qc.setQueryData(['sync-job', job.id], job)
        qc.invalidateQueries({ queryKey: ['sync', job.installationId] })
        qc.invalidateQueries({ queryKey: ['sync-jobs'] })
        if (job.status !== 'running' && job.status !== 'queued') {
          qc.invalidateQueries({ queryKey: ['integration', job.installationId] })
          qc.invalidateQueries({ queryKey: ['data'] })
          qc.invalidateQueries({ queryKey: ['overview'] })
        }
      })
      // The knowledge worker finished a batch: graph, memory and lineage views may be stale. Counts only, no content.
      conn.on('knowledge', () => {
        qc.invalidateQueries({ queryKey: ['knowledge'] })
        qc.invalidateQueries({ queryKey: ['analytics', 'series'] })
        qc.invalidateQueries({ queryKey: ['memory'] })
        qc.invalidateQueries({ queryKey: ['data', 'lineage'] })
        qc.invalidateQueries({ queryKey: ['overview'] })
      })
      // Event detection changed something: refresh event views. Counts only.
      conn.on('events', () => {
        qc.invalidateQueries({ queryKey: ['events'] })
        qc.invalidateQueries({ queryKey: ['overview'] })
      })
      // An investigation moved forward (status and phase only; details are fetched with permission checks).
      conn.on('investigation', (i: { id: string; status: string }) => {
        qc.invalidateQueries({ queryKey: ['investigations'] })
        qc.invalidateQueries({ queryKey: ['investigation', i.id] })
        qc.invalidateQueries({ queryKey: ['agents'] })
        qc.invalidateQueries({ queryKey: ['events'] })
      })
      // Predictions were trained, scored or resolved in the background. Counts only.
      conn.on('predictions', () => {
        qc.invalidateQueries({ queryKey: ['predictions'] })
        qc.invalidateQueries({ queryKey: ['overview'] })
      })
      // Recommendations were refreshed or executed plans re-checked. Counts only; details are fetched with permission checks.
      conn.on('decisions', () => {
        qc.invalidateQueries({ queryKey: ['decisions'] })
        qc.invalidateQueries({ queryKey: ['actions'] })
        qc.invalidateQueries({ queryKey: ['overview'] })
        qc.invalidateQueries({ queryKey: ['analytics', 'series'] })
      })
      // An action plan was executed (plan id only).
      conn.on('actions', () => {
        qc.invalidateQueries({ queryKey: ['actions'] })
        qc.invalidateQueries({ queryKey: ['calendar'] })
        qc.invalidateQueries({ queryKey: ['decisions'] })
      })
      conn.onreconnecting(() => setStatus('connecting'))
      conn.onreconnected(() => setStatus('live'))
      conn.onclose(() => setStatus('offline'))
      try {
        await conn.start()
        if (stopped) await conn.stop()
        else setStatus('live')
      } catch {
        setStatus('offline')
      }
    })()
    return () => { stopped = true; conn?.stop(); setStatus('offline') }
  }, [orgId, qc])
}
