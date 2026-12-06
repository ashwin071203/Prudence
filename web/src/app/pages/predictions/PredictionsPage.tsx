import { useEffect, useState } from 'react'
import { Link, useSearchParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import * as Tabs from '@radix-ui/react-tabs'
import { AlertTriangle, ChevronLeft, ChevronRight, RefreshCw, ServerOff, TrendingUp } from 'lucide-react'
import { api } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { dateTime, relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import {
  Permission, type AccuracyRow, type ForecastSeries, type Page, type PredictionAccuracy, type PredictionModelInfo, type PredictionOverview,
  type PredictionRow, type PredictionRunResult,
} from '../../../lib/types'
import { Badge, Button, Callout, EmptyState, ErrorState, PermissionDenied, SkeletonRows } from '../../../components/ui'
import { LineChart, ProbabilityMeter, Refetching } from '../../../components/charts'
import { PageHeader } from '../OverviewPage'
import { errorText } from '../knowledge/shared'
import { n } from '../ingestion/shared'
import { BasisBadge, CORRELATION_NOTE, EstimateText, Factors, algorithmName, days, metricLine, pct, shortDate, weekLabel } from './shared'

const TABS = [
  ['overview', 'Overview'], ['risk', 'Deadline risk'], ['completion', 'Completion estimates'], ['forecasts', 'Intake forecasts'], ['accuracy', 'Accuracy'], ['models', 'Model history'],
] as const

export function PredictionsPage() {
  const canRead = useCan(Permission.DataRead)
  const canManage = useCan(Permission.PredictionsManage)
  const [params, setParams] = useSearchParams()
  const tab = params.get('tab') ?? 'overview'
  useEffect(() => { document.title = 'Predictions · PRUDENCE' }, [])
  return (
    <div className="page-inner">
      <PageHeader eyebrow="Anticipate" title="Predictions"
        lede="Statistical estimates of completion time, deadline risk and weekly intake. Every model is validated on later data than it learned from, compared with a simple baseline, and checked against what actually happened." />
      {!canRead ? <div className="panel"><PermissionDenied what="Predictions read synchronized data and require the data.read permission." /></div> : (
        <>
          <Callout icon={<AlertTriangle size={16} />}>These are <strong>estimates</strong>: ranges and probabilities learned from past work, not commitments or facts. {CORRELATION_NOTE}</Callout>
          <Tabs.Root value={tab} onValueChange={(v) => setParams(v === 'overview' ? {} : { tab: v }, { replace: true })}>
            <Tabs.List className="tabs-list" aria-label="Prediction sections">
              {TABS.map(([k, l]) => <Tabs.Trigger key={k} value={k} className="tab">{l}</Tabs.Trigger>)}
            </Tabs.List>
            <Tabs.Content value="overview" className="tab-panel"><Overview canManage={canManage} /></Tabs.Content>
            <Tabs.Content value="risk" className="tab-panel"><PredictionList kind="deadline_risk" /></Tabs.Content>
            <Tabs.Content value="completion" className="tab-panel"><PredictionList kind="completion_time" /></Tabs.Content>
            <Tabs.Content value="forecasts" className="tab-panel"><Forecasts /></Tabs.Content>
            <Tabs.Content value="accuracy" className="tab-panel"><Accuracy /></Tabs.Content>
            <Tabs.Content value="models" className="tab-panel"><Models /></Tabs.Content>
          </Tabs.Root>
        </>
      )}
    </div>
  )
}

function Overview({ canManage }: { canManage: boolean }) {
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['predictions', 'overview'], queryFn: () => api<PredictionOverview>('/api/predictions/overview') })
  const run = useMutation({
    mutationFn: () => api<PredictionRunResult>('/api/predictions/run', { method: 'POST', body: { retrain: true } }),
    onSuccess: (r) => {
      if (r.messages.length) toast.error(r.messages[0])
      else toast.ok(`Done: ${r.trained.length ? `${r.trained.length} model(s) trained, ` : ''}${r.scored} estimate(s), ${r.resolved} outcome(s) checked.`)
      qc.invalidateQueries({ queryKey: ['predictions'] })
      qc.invalidateQueries({ queryKey: ['overview'] })
    },
    onError: (e) => toast.error(errorText(e, 'Could not run predictions.')),
  })
  if (q.isPending) return <div className="panel"><SkeletonRows rows={6} /></div>
  if (q.isError) return <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
  const o = q.data
  return (
    <div className="stack">
      {!o.ml.reachable && (
        <Callout tone="warn" icon={<ServerOff size={16} />}>
          {o.ml.message} New models cannot be trained; estimates fall back to measured history. Start it with <code>docker compose up -d ml</code>.
        </Callout>
      )}
      <section className="panel" aria-label="Models">
        <div className="panel-head">
          <div>
            <h2 className="panel-title">Models</h2>
            <p className="subtle">
              {n(o.workItems.total)} work items · {n(o.workItems.completedWithTime)} completed with a known completion time · {n(o.workItems.open)} open.
              {o.lastPredictionAt ? ` Last estimate ${relativeTime(o.lastPredictionAt)}.` : ' No estimates yet.'} Recomputed every 6 hours and after syncs.
            </p>
          </div>
          {canManage && <Button variant="primary" loading={run.isPending} onClick={() => run.mutate()}><RefreshCw />Retrain and refresh</Button>}
        </div>
        <div className="panel-body model-cards">
          {o.kinds.map((k) => <ModelCard key={k.kind} name={k.name} kind={k.kind} active={k.active} latest={k.latest} open={k.open} accuracy={o.accuracy.filter((a) => a.kind === k.kind)} />)}
        </div>
      </section>
      <section className="panel" aria-label="Rule-based indicators">
        <div className="panel-head"><div><h2 className="panel-title">Rule-based indicators</h2><p className="subtle">Counted directly from current data, no model involved. Useful even before there is enough history to predict.</p></div></div>
        <div className="panel-body indicator-list">
          {o.indicators.map((i) => (
            <div className="indicator" key={i.key}>
              <span className="indicator-n">{n(i.count)}</span>
              <span>{i.label}</span>
              <span className="kind kind-measured">measured</span>
              {i.sample.length > 0 && (
                <ul className="factor-list">{i.sample.map((s) => <li key={s.id}><Link to={`/app/organization-map/entities/${s.id}`}>{s.title}</Link></li>)}</ul>
              )}
            </div>
          ))}
        </div>
      </section>
    </div>
  )
}

const KIND_HELP: Record<string, string> = {
  completion_time: 'Days from creation to completion of a work item.',
  deadline_risk: 'Chance that an item with a due date finishes after it.',
  intake_volume: 'New work items per week in each project or repository.',
}

function ModelCard({ name, kind, active, latest, open, accuracy }: { name: string; kind: string; active: PredictionModelInfo | null; latest: PredictionModelInfo | null; open: number; accuracy: AccuracyRow[] }) {
  const live = accuracy.find((a) => a.basis === 'model') ?? accuracy[0]
  if (kind === 'intake_volume')
    return (
      <article className="model-card">
        <h3>{name}</h3>
        <p className="subtle">{KIND_HELP[kind]} Each project’s own weekly history is backtested against a 4-week average; the method that beats it is used.</p>
        <dl>
          <dt>Forecasts</dt><dd>{open ? `${n(open)} project(s)/repositories` : 'none yet — needs 8 weeks of history'}</dd>
          <dt>Checked</dt><dd>{live ? `${n(live.resolved)} weeks · mean error ${live.mae?.toFixed(1)} items · ${pct(live.coverage)} inside the range` : 'no completed weeks yet'}</dd>
        </dl>
      </article>
    )
  return (
    <article className="model-card">
      <header className="row-between"><h3>{name}</h3>{active ? <Badge tone="ok">ready</Badge> : latest?.status === 'insufficient_data' ? <Badge tone="warn">not enough data</Badge> : latest?.status === 'failed' ? <Badge tone="danger">failed</Badge> : <Badge>not trained</Badge>}</header>
      <p className="subtle">{KIND_HELP[kind]}</p>
      {!active && (
        <Callout tone="warn">
          {latest?.reason ?? 'No model has been trained yet.'} Until then, estimates use measured history of comparable completed items, labelled as such.
        </Callout>
      )}
      {active && (
        <dl>
          <dt>Method</dt><dd>{algorithmName(active.algorithm)} · v{active.version}</dd>
          <dt>Validation</dt><dd className="metric-compare">{metricLine(active.metrics)}</dd>
          {'skill' in active.metrics && <><dt>Improvement</dt><dd>{pct(active.metrics.skill)} better than the baseline</dd></>}
          {'interval_coverage_last_fold' in active.metrics && active.metrics.interval_coverage_last_fold != null &&
            <><dt>80% range</dt><dd>held the actual value {pct(active.metrics.interval_coverage_last_fold)} of the time</dd></>}
          <dt>Trained on</dt><dd>{n(active.rows)} items{active.dataSummary.window ? `, created ${shortDate(active.dataSummary.window.from)} – ${shortDate(active.dataSummary.window.to)}` : ''}</dd>
          <dt>Trained</dt><dd title={dateTime(active.trainedAt)}>{relativeTime(active.trainedAt)}</dd>
          <dt>Live accuracy</dt>
          <dd>{live ? (live.brier != null ? `Brier ${live.brier.toFixed(3)} over ${n(live.resolved)} outcomes (always guessing the rate: ${live.baseRateBrier?.toFixed(3)})` : `mean error ${days(live.mae)} over ${n(live.resolved)} items · ${pct(live.coverage)} inside the range`) : 'no outcomes yet'}</dd>
          <dt>Open estimates</dt><dd>{n(open)}</dd>
        </dl>
      )}
      {active?.algorithm?.startsWith('baseline') && <p className="subtle">No model beat the simple baseline, so the baseline is used. That is an honest result, not a failure.</p>}
    </article>
  )
}

function PredictionList({ kind }: { kind: 'deadline_risk' | 'completion_time' }) {
  const [page, setPage] = useState(1)
  const q = useQuery({
    queryKey: ['predictions', 'list', kind, page],
    queryFn: () => api<Page<PredictionRow>>(`/api/predictions?kind=${kind}&page=${page}`),
    placeholderData: (p) => p,
  })
  if (q.isPending) return <div className="panel"><SkeletonRows rows={6} /></div>
  if (q.isError) return <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
  const pages = Math.max(1, Math.ceil(q.data.total / q.data.pageSize))
  return (
    <section className="panel" aria-label={kind === 'deadline_risk' ? 'Deadline risk' : 'Completion estimates'}>
      <div className="panel-head"><p className="subtle">{kind === 'deadline_risk'
        ? 'Open items with a due date still ahead, highest risk first. Items already past due are listed as rule-based indicators instead.'
        : 'Estimated total days from creation to completion for open items, with an 80% range.'}</p></div>
      {q.data.items.length === 0 ? (
        <EmptyState icon={<TrendingUp />} title="No estimates yet">
          A reliable estimate needs a trained model (at least 30 completed items with known completion times) or, as a fallback, at least 10 comparable completed items. {kind === 'deadline_risk' ? 'Only items with a due date get a deadline-risk estimate.' : ''}
        </EmptyState>
      ) : (
        <Refetching active={q.isFetching && q.isPlaceholderData}>
          <div className="table-wrap">
            <table className="table">
              <thead><tr><th>Item</th><th>Estimate</th><th>Basis</th><th>What it relies on</th><th>Made</th></tr></thead>
              <tbody>
                {q.data.items.map((p) => (
                  <tr key={p.id}>
                    <td>{p.subject ? <Link to={`/app/organization-map/entities/${p.subject.id}`}>{p.subject.title}</Link> : 'Unknown item'}</td>
                    <td>
                      {kind === 'deadline_risk' && p.probability != null ? <><ProbabilityMeter value={p.probability} label="Chance of missing the due date" /><div className="subtle">due {shortDate(p.targetDate)}</div></>
                        : <><EstimateText p={p} /><div className="subtle">around {shortDate(p.targetDate)}</div></>}
                    </td>
                    <td><BasisBadge basis={p.basis} />{p.modelVersion != null && <div className="subtle">v{p.modelVersion}</div>}</td>
                    <td>{p.basis === 'model' ? <Factors factors={p.factors} /> : <span className="subtle">{p.factors[0]?.label}</span>}{p.note && <div className="subtle">{p.note}</div>}</td>
                    <td title={dateTime(p.madeAt)}>{relativeTime(p.madeAt)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          {pages > 1 && (
            <div className="panel-foot pager">
              <span>{n(q.data.total)} items · page {page} of {pages}</span>
              <span>
                <Button size="sm" variant="ghost" disabled={page <= 1} onClick={() => setPage(page - 1)} aria-label="Previous page"><ChevronLeft /></Button>
                <Button size="sm" variant="ghost" disabled={page >= pages} onClick={() => setPage(page + 1)} aria-label="Next page"><ChevronRight /></Button>
              </span>
            </div>
          )}
        </Refetching>
      )}
    </section>
  )
}

function Forecasts() {
  const q = useQuery({ queryKey: ['predictions', 'forecasts'], queryFn: () => api<{ items: ForecastSeries[] }>('/api/predictions/forecasts') })
  if (q.isPending) return <div className="panel"><SkeletonRows rows={6} /></div>
  if (q.isError) return <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
  if (q.data.items.length === 0)
    return <div className="panel"><EmptyState icon={<TrendingUp />} title="No intake forecasts yet">A project or repository needs at least 8 complete weeks of work-item history before its weekly intake can be forecast and backtested.</EmptyState></div>
  return <div className="forecast-grid">{q.data.items.map((f) => <ForecastCard key={f.subject.id} f={f} />)}</div>
}

function ForecastCard({ f }: { f: ForecastSeries }) {
  const weeks = [...f.history.map((h) => h.week), ...f.points.map((p) => p.week)]
  const h = f.history.length
  const actual = [...f.history.map((x) => x.count), ...f.points.map(() => null)]
  // The forecast line starts at the last measured week so the two read as one timeline.
  const estimate = weeks.map((_, i) => (i === h - 1 ? f.history[h - 1].count : i >= h ? f.points[i - h].value : null))
  const band = weeks.map((_, i): [number, number] | null => (i >= h ? [f.points[i - h].lower, f.points[i - h].upper] : null))
  const m = f.factors.metrics
  return (
    <article className="forecast-card">
      <header className="row-between">
        <div><h3 className="panel-title"><Link to={`/app/organization-map/entities/${f.subject.id}`}>{f.subject.title}</Link></h3>
          <p className="subtle">{algorithmName(f.factors.algorithm)} · backtested on {m.backtest_weeks ?? '—'} weeks: mean error {m.model?.toFixed(1)} vs {m.baseline?.toFixed(1)} for the 4-week average</p></div>
        <BasisBadge basis="model" />
      </header>
      <LineChart title="New items per week" x={weeks.map(weekLabel)} references={[{ index: h - 1, label: 'last full week' }]}
        series={[{ key: 'a', name: 'Measured', tone: 'actual', values: actual }, { key: 'f', name: 'Forecast', tone: 'estimate', values: estimate, band }]} />
      {f.note && <p className="subtle">{f.note}</p>}
      {f.factors.anomalies.length > 0 && <p className="subtle">Unusual weeks (robust z-score above 3.5): {f.factors.anomalies.map((a) => `${weekLabel(a.week)} (${a.value})`).join(', ')}.</p>}
      {f.past.length > 0 && <p className="subtle">Past forecasts: {f.past.filter((p) => p.withinInterval).length} of {f.past.length} weeks landed inside the 80% range.</p>}
    </article>
  )
}

function Accuracy() {
  const q = useQuery({ queryKey: ['predictions', 'accuracy'], queryFn: () => api<PredictionAccuracy>('/api/predictions/accuracy') })
  if (q.isPending) return <div className="panel"><SkeletonRows rows={6} /></div>
  if (q.isError) return <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
  const a = q.data
  if (a.byKind.length === 0)
    return <div className="panel"><EmptyState icon={<TrendingUp />} title="No outcomes to compare yet">Each estimate is stored as it was made. When the item finishes (or the forecast week ends), PRUDENCE compares it with what happened and reports the error here.{a.voided ? ` ${a.voided} estimate(s) were voided because their item was cancelled or removed.` : ''}</EmptyState></div>
  return (
    <div className="stack">
      <section className="panel" aria-label="Live accuracy by kind">
        <div className="panel-head"><div><h2 className="panel-title">Live accuracy</h2><p className="subtle">Estimates compared with outcomes that happened after they were made. {a.voided} voided (cancelled or removed items).</p></div></div>
        <AccuracyTable rows={a.byVersion} />
      </section>
      {a.calibration.length > 0 && (
        <section className="panel" aria-label="Calibration">
          <div className="panel-head"><div><h2 className="panel-title">Deadline-risk calibration</h2><p className="subtle">When PRUDENCE said “70%”, did about 70% of those items miss? Close numbers mean the probabilities can be taken at face value.</p></div></div>
          <div className="table-wrap"><table className="table">
            <thead><tr><th>Estimated</th><th className="num">Average estimate</th><th className="num">Actually missed</th><th className="num">Items</th></tr></thead>
            <tbody>{a.calibration.map((c) => <tr key={c.bucket}><td>{c.bucket}</td><td className="num">{pct(c.predicted)}</td><td className="num">{pct(c.observed)}</td><td className="num">{n(c.count)}</td></tr>)}</tbody>
          </table></div>
        </section>
      )}
      <section className="panel" aria-label="Recent outcomes">
        <div className="panel-head"><h2 className="panel-title">Recent outcomes</h2></div>
        <div className="table-wrap"><table className="table">
          <thead><tr><th>Subject</th><th>Estimated</th><th>Actual</th><th>Basis</th><th>Resolved</th></tr></thead>
          <tbody>{a.recent.map((p) => (
            <tr key={p.id}>
              <td>{p.subject ? <Link to={`/app/organization-map/entities/${p.subject.id}`}>{p.subject.title}</Link> : '—'}<div className="subtle">{p.kindName}</div></td>
              <td><EstimateText p={p} /></td>
              <td>{p.kind === 'deadline_risk' ? (p.actual ? 'missed' : 'on time') : p.kind === 'completion_time' ? days(p.actual) : `${p.actual} items`}
                {p.withinInterval != null && <div className="subtle">{p.withinInterval ? 'inside the range' : 'outside the range'}</div>}</td>
              <td><BasisBadge basis={p.basis} /></td>
              <td title={dateTime(p.resolvedAt)}>{relativeTime(p.resolvedAt)}</td>
            </tr>
          ))}</tbody>
        </table></div>
      </section>
    </div>
  )
}

const KIND_NAMES: Record<string, string> = { completion_time: 'Completion time', deadline_risk: 'Deadline risk', intake_volume: 'Weekly intake' }

function AccuracyTable({ rows }: { rows: AccuracyRow[] }) {
  return (
    <div className="table-wrap"><table className="table">
      <thead><tr><th>Estimate</th><th>Basis</th><th className="num">Outcomes</th><th className="num">Mean error</th><th className="num">Inside 80% range</th><th className="num">Brier (lower is better)</th></tr></thead>
      <tbody>{rows.map((r) => (
        <tr key={`${r.kind}-${r.basis}-${r.modelVersion}`}>
          <td>{KIND_NAMES[r.kind] ?? r.kind}</td>
          <td>{r.basis === 'model' ? `model${r.modelVersion != null ? ` v${r.modelVersion}` : ''}` : 'measured history'}</td>
          <td className="num">{n(r.resolved)}</td>
          <td className="num">{r.mae == null ? '—' : r.kind === 'completion_time' ? days(r.mae) : r.mae.toFixed(1)}</td>
          <td className="num">{pct(r.coverage)}</td>
          <td className="num">{r.brier == null ? '—' : <>{r.brier.toFixed(3)} <span className="subtle">vs {r.baseRateBrier?.toFixed(3)}</span></>}</td>
        </tr>
      ))}</tbody>
    </table></div>
  )
}

function Models() {
  const q = useQuery({ queryKey: ['predictions', 'models'], queryFn: () => api<PredictionModelInfo[]>('/api/predictions/models') })
  if (q.isPending) return <div className="panel"><SkeletonRows rows={6} /></div>
  if (q.isError) return <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
  if (q.data.length === 0) return <div className="panel"><EmptyState icon={<TrendingUp />} title="No training runs yet">Training runs every 6 hours and after syncs once work items exist. Managers can also start it from the overview.</EmptyState></div>
  return (
    <section className="panel" aria-label="Model history">
      <div className="table-wrap"><table className="table">
        <thead><tr><th>Model</th><th>Status</th><th>Method</th><th>Validation</th><th>Data</th><th>Trained</th></tr></thead>
        <tbody>{q.data.map((m) => (
          <tr key={m.id}>
            <td>{m.kindName} v{m.version} {m.active && <Badge tone="ok">active</Badge>}</td>
            <td>{m.status.replace('_', ' ')}{m.reason && <div className="subtle">{m.reason}</div>}</td>
            <td>{algorithmName(m.algorithm)}</td>
            <td className="metric-compare">{metricLine(m.metrics) ?? '—'}</td>
            <td>{n(m.rows)} examples
              {m.dataSummary.excluded && <div className="subtle">excluded: {Object.entries(m.dataSummary.excluded).filter(([, v]) => v > 0).map(([k, v]) => `${v} ${k.replaceAll('_', ' ')}`).join(', ') || 'none'}</div>}
              {m.features.imputed_values ? <div className="subtle">{m.features.imputed_values} missing values filled with medians</div> : null}</td>
            <td title={dateTime(m.trainedAt)}>{relativeTime(m.trainedAt)}{m.versions?.scikit_learn && <div className="subtle">scikit-learn {m.versions.scikit_learn}</div>}</td>
          </tr>
        ))}</tbody>
      </table></div>
    </section>
  )
}
