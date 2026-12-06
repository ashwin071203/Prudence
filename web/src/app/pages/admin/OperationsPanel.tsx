import { Link } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { RefreshCw } from 'lucide-react'
import { api } from '../../../lib/api'
import { dateTime, relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import type { OperationsView, WorkerStatus } from '../../../lib/types'
import { Badge, Button, ErrorState, SkeletonRows } from '../../../components/ui'
import { ColumnChart } from '../../../components/charts'
import { errorText } from '../knowledge/shared'

const WORKER_TONE: Record<WorkerStatus['status'], 'ok' | 'warn' | 'danger' | 'info' | undefined> = {
  healthy: 'ok', working: 'info', starting: undefined, stalled: 'danger', failing: 'danger',
}

const QUEUE_LABELS: Record<string, string> = {
  syncQueued: 'Syncs queued',
  syncRunning: 'Syncs running',
  investigationsQueued: 'Investigations queued',
  investigationsRunning: 'Investigations running',
  recordsAwaitingNormalization: 'Records awaiting processing',
  normalizationErrors: 'Records that failed processing',
  passagesAwaitingEmbedding: 'Passages awaiting embedding',
  plansExecuting: 'Plans executing',
}

/** Operations for administrators: background workers, queues, failures with their retry paths, alerts and API usage. */
export function OperationsPanel() {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['operations'], queryFn: () => api<OperationsView>('/api/platform/operations'), refetchInterval: 30_000 })
  const check = useMutation({
    mutationFn: () => api<unknown[]>('/api/platform/operations/check', { method: 'POST' }),
    onSuccess: (c) => { toast.ok(c.length === 0 ? 'Checked: no operational problems.' : `Checked: ${c.length} open problem(s).`); qc.invalidateQueries({ queryKey: ['operations'] }) },
    onError: (e) => toast.error(errorText(e, 'Could not run the check.')),
  })

  if (q.isPending) return <section className="panel"><SkeletonRows rows={6} /></section>
  if (q.isError) return <section className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></section>
  const d = q.data
  const open = d.alerts.filter((a) => !a.resolvedAt)
  const resolved = d.alerts.filter((a) => a.resolvedAt)
  const failures = [...d.failures.syncs, ...d.failures.investigations, ...d.failures.executions].length + d.failures.normalization.length

  return (
    <>
      <section className="panel" aria-labelledby="ops-alerts-h">
        <div className="panel-head">
          <h2 id="ops-alerts-h" className="panel-title">Operational alerts</h2>
          <Button size="sm" variant="ghost" loading={check.isPending} onClick={() => check.mutate()}><RefreshCw />Check now</Button>
        </div>
        {open.length === 0 ? <p className="subtle" style={{ margin: 0 }}>No open alerts. Checked {relativeTime(d.checkedAt)}; the monitor also checks every few minutes and notifies administrators when a problem starts.</p> : (
          <ul className="ops-alerts">
            {open.map((a) => (
              <li key={a.id} className={`is-${a.severity}`}>
                <div><Badge tone={a.severity === 'critical' ? 'danger' : 'warn'}>{a.severity}</Badge> <strong>{a.title}</strong></div>
                <span>{a.detail}</span>
                <span className="subtle">since {dateTime(a.firstSeenAt)} · seen {a.occurrences}× {a.link && <>· <Link to={a.link}>open</Link></>}</span>
              </li>
            ))}
          </ul>
        )}
        {resolved.length > 0 && (
          <details style={{ marginTop: 'var(--s-3)' }}>
            <summary className="subtle">Resolved in the last 7 days ({resolved.length})</summary>
            <ul className="ops-alerts" style={{ marginTop: 'var(--s-3)' }}>
              {resolved.map((a) => (
                <li key={a.id} className="is-resolved">
                  <div><Badge tone="ok">resolved</Badge> <strong>{a.title}</strong></div>
                  <span className="subtle">{dateTime(a.firstSeenAt)} → {dateTime(a.resolvedAt)}</span>
                </li>
              ))}
            </ul>
          </details>
        )}
      </section>

      <section className="panel" aria-labelledby="ops-workers-h">
        <div className="panel-head"><h2 id="ops-workers-h" className="panel-title">Background workers</h2><span className="subtle">this API instance</span></div>
        {d.workers.length === 0 ? <p className="subtle">No background workers have reported yet.</p> : (
          <div className="ops-grid">
            {d.workers.map((w) => (
              <article key={w.key} className="ops-worker">
                <header><strong>{w.label}</strong><Badge tone={WORKER_TONE[w.status]}>{w.status}</Badge></header>
                <span className="subtle">
                  {w.lastSuccessAt ? `last success ${relativeTime(w.lastSuccessAt)}` : 'no successful run yet'}
                  {w.lastDurationSeconds != null && ` · took ${w.lastDurationSeconds < 1 ? '<1' : Math.round(w.lastDurationSeconds)} s`}
                </span>
                <span className="subtle">{w.runs} run(s) · {w.failures} failure(s) · expected at least every {Math.round(w.expectedEverySeconds / 60)} min</span>
                {w.lastError && w.status === 'failing' && <span className="field-error">{w.lastError}</span>}
              </article>
            ))}
          </div>
        )}
      </section>

      <section className="panel" aria-labelledby="ops-queues-h">
        <div className="panel-head"><h2 id="ops-queues-h" className="panel-title">Queues</h2></div>
        <dl className="ops-queues">
          {Object.entries(d.queues).map(([k, v]) => <div key={k}><dt>{QUEUE_LABELS[k] ?? k}</dt><dd>{v.toLocaleString()}</dd></div>)}
        </dl>
      </section>

      <section className="panel" aria-labelledby="ops-fail-h">
        <div className="panel-head"><h2 id="ops-fail-h" className="panel-title">Failures in the last 7 days</h2><span className="subtle">{failures} item(s)</span></div>
        {failures === 0 ? <p className="subtle" style={{ margin: 0 }}>No failed syncs, investigations, provider writes or record processing.</p> : (
          <div className="table-wrap">
            <table className="table">
              <thead><tr><th>What</th><th>Error</th><th>When</th><th>Retry</th></tr></thead>
              <tbody>
                {d.failures.syncs.map((f) => <tr key={f.id}><td>Sync of {f.integration ?? 'an integration'} <span className="subtle">({f.status}, {f.trigger})</span></td><td className="subtle">{f.message ?? '—'}</td><td>{relativeTime(f.finishedAt)}</td><td><Link to={f.retry}>Sync activity</Link></td></tr>)}
                {d.failures.investigations.map((f) => <tr key={f.id}><td>Investigation: {f.title}</td><td className="subtle">{f.error ?? '—'}</td><td>{relativeTime(f.completedAt)}</td><td><Link to={f.retry}>Open</Link></td></tr>)}
                {d.failures.executions.map((f) => <tr key={f.id}><td>{f.operation} {f.connector && <span className="subtle">({f.connector})</span>}</td><td className="subtle">{f.error ?? '—'}</td><td>{relativeTime(f.startedAt)}</td><td><Link to={f.retry}>Plan</Link></td></tr>)}
                {d.failures.normalization.map((f) => <tr key={f.id}><td>Processing {f.title ?? 'a record'} <span className="subtle">({f.connectorKey})</span></td><td className="subtle">{f.normalizationError}</td><td>{relativeTime(f.changedAt)}</td><td><Link to="/app/data-explorer">Data explorer</Link></td></tr>)}
              </tbody>
            </table>
          </div>
        )}
      </section>

      <section className="panel" aria-labelledby="ops-api-h">
        <div className="panel-head"><h2 id="ops-api-h" className="panel-title">API usage, last 24 hours</h2><span className="subtle">this organization · counted since {relativeTime(d.apiUsage.since)}</span></div>
        <ColumnChart title="Requests per hour" labels={d.apiUsage.hours.map((h) => new Date(h.hour).toLocaleTimeString([], { hour: '2-digit' }))}
          values={d.apiUsage.hours.map((h) => h.requests)} tone="actual" valueName="requests" height={140} integer
          highlight={(i) => (d.apiUsage.hours[i].errors ? `${d.apiUsage.hours[i].errors} error response(s)` : null)} />
        {d.apiUsage.routes.length > 0 && (
          <div className="table-wrap" style={{ marginTop: 'var(--s-4)' }}>
            <table className="table">
              <thead><tr><th>Endpoint</th><th className="num">Requests</th><th className="num">4xx</th><th className="num">5xx</th></tr></thead>
              <tbody>{d.apiUsage.routes.map((r) => <tr key={r.route}><td className="mono" style={{ fontSize: 12 }}>{r.route}</td><td className="num">{r.requests.toLocaleString()}</td><td className="num">{r.clientErrors}</td><td className="num">{r.serverErrors}</td></tr>)}</tbody>
            </table>
          </div>
        )}
      </section>

      <section className="panel" aria-labelledby="ops-tel-h">
        <div className="panel-head"><h2 id="ops-tel-h" className="panel-title">Telemetry</h2></div>
        <ul className="bullet-list">
          <li><span className="mono">/health/live</span> — process liveness; <span className="mono">/health/ready</span> — PostgreSQL and background workers (a stalled worker reports “degraded”).</li>
          <li>Metrics: {d.telemetry.metrics ?? 'not exposed on this instance (set Observability__MetricsPort to serve Prometheus metrics on an internal port)'}.</li>
          <li>Traces and metrics export over OTLP: {d.telemetry.otlp ? 'enabled' : 'off (set OTEL_EXPORTER_OTLP_ENDPOINT to enable)'}.</li>
          <li>{d.telemetry.logs}; every response carries an <span className="mono">X-Correlation-Id</span>, also recorded in the audit log.</li>
        </ul>
      </section>
    </>
  )
}
