import { useState } from 'react'
import { Link } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { CircleStop, Database, History, Play, RefreshCw, TriangleAlert } from 'lucide-react'
import { api, ApiError } from '../../../lib/api'
import { dateTime, relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import type { SyncJob, SyncMode, SyncOverview } from '../../../lib/types'
import { Badge, Button, Callout, EmptyState, ErrorState, Field, Select, SkeletonRows } from '../../../components/ui'
import { SyncStatusBadge, countsSummary, duration, intervalLabel, isActive, n, progress } from './shared'

const errorText = (e: unknown, fallback: string) => (e instanceof ApiError ? (e.detail ?? e.title) : fallback)

export function SyncTab({ installationId, canManage, connected }: { installationId: string; canManage: boolean; connected: boolean }) {
  const qc = useQueryClient()
  const [mode, setMode] = useState<SyncMode>('incremental')
  const q = useQuery({
    queryKey: ['sync', installationId],
    queryFn: () => api<SyncOverview>(`/api/integrations/${installationId}/sync`),
    // Live updates arrive over SignalR; polling is only a fallback while a job is active.
    refetchInterval: (query) => (isActive(query.state.data?.activeJob?.status) ? 3000 : false),
  })
  const refresh = () => {
    qc.invalidateQueries({ queryKey: ['sync', installationId] })
    qc.invalidateQueries({ queryKey: ['integration', installationId] })
  }
  const start = useMutation({
    mutationFn: () => api<SyncJob>(`/api/integrations/${installationId}/sync`, { method: 'POST', body: { mode } }),
    onSuccess: () => { toast.ok(mode === 'full_refresh' ? 'Full refresh queued.' : 'Sync queued.'); refresh() },
    onError: (e) => toast.error(errorText(e, 'Could not start the sync.')),
  })
  const cancel = useMutation({
    mutationFn: (jobId: string) => api<SyncJob>(`/api/sync/jobs/${jobId}/cancel`, { method: 'POST' }),
    onSuccess: () => { toast.info('Cancellation requested. Records already stored are kept.'); refresh() },
    onError: (e) => toast.error(errorText(e, 'Could not cancel.')),
  })
  const schedule = useMutation({
    mutationFn: (intervalMinutes: number | null) => api(`/api/integrations/${installationId}/schedule`, { method: 'PUT', body: { intervalMinutes } }),
    onSuccess: (_r, v) => { toast.ok(`Schedule: ${intervalLabel(v).toLowerCase()}.`); refresh() },
    onError: (e) => toast.error(errorText(e, 'Could not change the schedule.')),
  })

  if (q.isPending) return <div className="panel"><SkeletonRows rows={5} /></div>
  if (q.isError) return <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
  const s = q.data
  if (!s.syncable) return <div className="panel"><EmptyState icon={<Database />} title="Nothing to synchronize">{s.note}</EmptyState></div>

  const active = s.activeJob
  const syncableResources = s.resources.filter((r) => r.streams.length > 0)
  const canStart = canManage && connected && !active && syncableResources.length > 0

  return (
    <>
      {s.note && <Callout>{s.note}</Callout>}
      {!connected && <Callout tone="warn" icon={<TriangleAlert aria-hidden />}>Syncs run only while the integration is connected. Test the connection or reconnect it first.</Callout>}

      <div className="grid-2">
        <section className="panel" aria-labelledby="run-h">
          <div className="panel-head"><h2 id="run-h" className="panel-title">Synchronization</h2>{s.lastStatus && <SyncStatusBadge status={s.lastStatus} />}</div>
          <div className="panel-body form-grid">
            <dl className="kv">
              <div><dt>Data as of</dt><dd title={dateTime(s.lastSuccessAt)}>{s.lastSuccessAt ? relativeTime(s.lastSuccessAt) : 'Never synchronized'}</dd></div>
              <div><dt>Last run</dt><dd title={dateTime(s.lastSyncAt)}>{s.lastSyncAt ? relativeTime(s.lastSyncAt) : '—'}</dd></div>
              <div><dt>Records stored</dt><dd>{n(s.records - s.deleted)}{s.deleted > 0 && <span className="subtle"> · {n(s.deleted)} deleted at source</span>}</dd></div>
              <div><dt>Earlier versions kept</dt><dd>{n(s.versions)}</dd></div>
            </dl>
            {active ? <ActiveJob job={active} onCancel={canManage ? () => cancel.mutate(active.id) : undefined} cancelling={cancel.isPending} />
              : canManage && (
                <div className="sync-run">
                  {s.incremental && (
                    <Field label="Mode" htmlFor="sync-mode" hint={mode === 'incremental' ? 'Reads only what changed since the last checkpoint.' : 'Re-reads everything and flags records the provider no longer returns as deleted. Slower.'}>
                      <Select id="sync-mode" value={mode} onChange={(e) => setMode(e.target.value as SyncMode)}>
                        <option value="incremental">Incremental</option>
                        <option value="full_refresh">Full refresh</option>
                      </Select>
                    </Field>
                  )}
                  <div className="form-actions"><Button variant="primary" disabled={!canStart} loading={start.isPending} onClick={() => start.mutate()}><Play />Sync now</Button></div>
                </div>
              )}
          </div>
        </section>

        <section className="panel" aria-labelledby="sched-h">
          <div className="panel-head"><h2 id="sched-h" className="panel-title">Schedule</h2></div>
          <div className="panel-body form-grid">
            <Field label="Run automatically" htmlFor="sync-schedule" hint="Scheduled runs are incremental. A run is skipped while another one is active.">
              <Select id="sync-schedule" value={s.intervalMinutes ?? ''} disabled={!canManage || schedule.isPending}
                onChange={(e) => schedule.mutate(e.target.value === '' ? null : Number(e.target.value))}>
                <option value="">Manual only</option>
                {s.allowedIntervals.map((m) => <option key={m} value={m}>{intervalLabel(m)}</option>)}
              </Select>
            </Field>
            {!canManage && <p className="subtle" style={{ margin: 0, fontSize: 12 }}>Changing the schedule requires the integrations.manage permission.</p>}
          </div>
        </section>
      </div>

      <section className="panel" aria-labelledby="streams-h">
        <div className="panel-head"><h2 id="streams-h" className="panel-title">Selected resources</h2><span className="subtle" style={{ fontSize: 12 }}>Change the selection on the Resources tab</span></div>
        {s.resources.length === 0 ? <EmptyState icon={<Database />} title="Nothing selected">Select resources on the Resources tab to synchronize them.</EmptyState> : (
          <div className="table-wrap">
            <table className="table">
              <thead><tr><th>Resource</th><th>Streams</th><th>Checkpoint</th><th>Last retrieved</th></tr></thead>
              <tbody>
                {s.resources.map((r) => {
                  const last = r.counts.map((c) => c.lastRetrievedAt).filter(Boolean).sort().at(-1) ?? null
                  return (
                    <tr key={r.key} className={r.streams.length ? '' : 'row-muted'}>
                      <td><div style={{ fontWeight: 550 }}>{r.name}</div><div className="subtle" style={{ fontSize: 12 }}>{r.type.replace(/_/g, ' ')}</div></td>
                      <td>
                        {r.streams.length === 0 ? <span className="subtle">Holds no records</span> : (
                          <ul className="stream-list">
                            {r.streams.map((st) => {
                              const c = r.counts.find((x) => x.stream === st)
                              return (
                                <li key={st}>
                                  <Link to={`/app/data-explorer?installationId=${installationId}&resourceKey=${encodeURIComponent(r.key)}&stream=${encodeURIComponent(st)}`}>{st.replace(/_/g, ' ')}</Link>
                                  <span className="mono subtle">{c ? n(c.records - c.deleted) : '0'}</span>
                                </li>
                              )
                            })}
                          </ul>
                        )}
                      </td>
                      <td className="mono subtle" style={{ fontSize: 12 }}>
                        {r.checkpoints.length === 0 ? '—' : r.checkpoints.map((c) => <div key={c.key} title={`Committed ${dateTime(c.updatedAt)}`}>{c.key}: {c.cursor.length > 32 ? `${c.cursor.slice(0, 32)}…` : c.cursor}</div>)}
                      </td>
                      <td className="subtle" title={dateTime(last)}>{last ? relativeTime(last) : 'Never'}</td>
                    </tr>
                  )
                })}
              </tbody>
            </table>
          </div>
        )}
        <div className="panel-foot">A checkpoint is saved only after the records before it are stored, so an interrupted run resumes without gaps.</div>
      </section>

      <section className="panel" aria-labelledby="jobs-h">
        <div className="panel-head"><h2 id="jobs-h" className="panel-title"><History size={16} aria-hidden />Run history</h2><Button size="sm" variant="ghost" onClick={() => q.refetch()}><RefreshCw />Refresh</Button></div>
        {s.recentJobs.length === 0 ? <EmptyState icon={<History />} title="No runs yet">Runs appear here with their counts, duration and any problems.</EmptyState> : <JobList jobs={s.recentJobs} />}
      </section>
    </>
  )
}

function ActiveJob({ job, onCancel, cancelling }: { job: SyncJob; onCancel?: () => void; cancelling: boolean }) {
  const pct = progress(job)
  return (
    <div className="sync-active" aria-live="polite">
      <div className="sync-active-head">
        <SyncStatusBadge status={job.status} />
        <span className="subtle">{job.mode === 'full_refresh' ? 'Full refresh' : 'Incremental'} · started {job.startedAt ? relativeTime(job.startedAt) : 'soon'}</span>
      </div>
      <div className="progress" role="progressbar" aria-label="Resources processed" aria-valuemin={0} aria-valuemax={100} aria-valuenow={pct ?? undefined}>
        <div className={`progress-bar ${pct === null ? 'progress-indeterminate' : ''}`} style={pct === null ? undefined : { width: `${Math.max(pct, 3)}%` }} />
      </div>
      <p className="muted" style={{ margin: 0, fontSize: 13 }}>{job.resourcesTotal ? `${job.resourcesDone} of ${job.resourcesTotal} resources · ` : ''}{countsSummary(job)}</p>
      {onCancel && <div><Button size="sm" onClick={onCancel} loading={cancelling} disabled={job.cancelRequested}><CircleStop />{job.cancelRequested ? 'Cancelling…' : 'Cancel'}</Button></div>}
    </div>
  )
}

export function JobList({ jobs, showIntegration = false }: { jobs: SyncJob[]; showIntegration?: boolean }) {
  return (
    <ul className="job-list">
      {jobs.map((j) => (
        <li key={j.id}>
          <details>
            <summary>
              <SyncStatusBadge status={j.status} />
              <span className="job-main">
                {showIntegration && <strong>{j.installationName ?? 'Removed integration'} · </strong>}
                {j.mode === 'full_refresh' ? 'Full refresh' : 'Incremental'} · {j.trigger === 'schedule' ? 'scheduled' : `started by ${j.requestedBy ?? 'a member'}`}
                <span className="subtle"> · {countsSummary(j)}</span>
              </span>
              <span className="subtle job-time" title={dateTime(j.createdAt)}>{relativeTime(j.createdAt)} · {duration(j.durationMs)}</span>
            </summary>
            <div className="job-detail">
              {j.message && <p>{j.message}</p>}
              {j.warnings.length > 0 && <ul className="job-warnings">{j.warnings.map((w) => <li key={w}><TriangleAlert size={13} aria-hidden />{w}</li>)}</ul>}
              {j.results.length > 0 && (
                <table className="table table-compact">
                  <thead><tr><th>Resource</th><th>Result</th><th>Read</th><th>New</th><th>Changed</th><th>Deleted</th></tr></thead>
                  <tbody>
                    {j.results.map((r) => (
                      <tr key={r.resourceKey}>
                        <td>{r.name}{r.error && <div className="subtle" style={{ fontSize: 12 }}>{r.error}</div>}</td>
                        <td><Badge tone={r.status === 'succeeded' ? 'ok' : r.status === 'failed' ? 'danger' : 'warn'}>{r.status}</Badge></td>
                        <td className="mono">{n(r.read)}</td><td className="mono">{n(r.created)}</td><td className="mono">{n(r.updated)}</td><td className="mono">{n(r.deleted)}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              )}
            </div>
          </details>
        </li>
      ))}
    </ul>
  )
}
