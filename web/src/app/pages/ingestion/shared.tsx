import { Badge } from '../../../components/ui'
import type { SyncJob, SyncStatus } from '../../../lib/types'

export const SYNC_LABEL: Record<SyncStatus, string> = {
  queued: 'Queued',
  running: 'Running',
  succeeded: 'Succeeded',
  partial: 'Partly completed',
  failed: 'Failed',
  cancelled: 'Cancelled',
}

export function SyncStatusBadge({ status }: { status: SyncStatus }) {
  const tone = status === 'succeeded' ? 'ok' : status === 'failed' ? 'danger' : status === 'partial' ? 'warn' : status === 'running' || status === 'queued' ? 'info' : undefined
  const dot = status === 'succeeded' ? 'dot-ok' : status === 'failed' ? 'dot-danger' : status === 'partial' ? 'dot-warn' : status === 'running' ? 'dot-live' : 'dot-idle'
  return <Badge tone={tone}><span className={`dot ${dot}`} aria-hidden />{SYNC_LABEL[status]}</Badge>
}

export const isActive = (s: SyncStatus | null | undefined) => s === 'queued' || s === 'running'

export const n = (v: number) => v.toLocaleString('en')

export function duration(ms: number | null): string {
  if (ms === null) return '—'
  if (ms < 1000) return `${ms} ms`
  const s = Math.round(ms / 1000)
  return s < 60 ? `${s} s` : `${Math.floor(s / 60)} min ${s % 60} s`
}

export function intervalLabel(minutes: number | null): string {
  if (minutes === null) return 'Manual only'
  if (minutes < 60) return `Every ${minutes} minutes`
  if (minutes === 60) return 'Hourly'
  if (minutes === 1440) return 'Daily'
  return `Every ${minutes / 60} hours`
}

/** One-line description of a job's record counts. */
export function countsSummary(job: SyncJob): string {
  const r = job.records
  const parts = [`${n(r.read)} read`, `${n(r.created)} new`, `${n(r.updated)} changed`]
  if (r.deleted) parts.push(`${n(r.deleted)} deleted at source`)
  return parts.join(' · ')
}

/** Progress through the job's resources, 0–100; null when the total is not known yet. */
export function progress(job: SyncJob): number | null {
  if (!job.resourcesTotal) return null
  return Math.round((job.resourcesDone / job.resourcesTotal) * 100)
}
