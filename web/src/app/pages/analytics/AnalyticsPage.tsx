import { useEffect, useMemo, useState } from 'react'
import { Link, useSearchParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ArrowDownRight, ArrowUpRight, BarChart3, Download, FileText, Minus, Save, SlidersHorizontal, Trash2 } from 'lucide-react'
import { api } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { dateTime, relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import {
  Permission, type AnalyticsContainer, type AnalyticsDashboard, type DrillResponse, type KpiDefinition, type KpiSeries, type ReportSummary, type SeriesResponse,
} from '../../../lib/types'
import { Badge, Button, Callout, Dialog, EmptyState, ErrorState, Field, Input, PermissionDenied, Select, SkeletonRows } from '../../../components/ui'
import { ColumnChart, LineChart, Refetching } from '../../../components/charts'
import { PageHeader } from '../OverviewPage'
import { errorText } from '../knowledge/shared'

const RANGES = [4, 12, 26, 52] as const
const DEFAULT_KPIS = ['throughput', 'intake', 'cycle_time', 'on_time_rate', 'open_items', 'overdue_open', 'acceptance_rate', 'action_tasks_done']

export function formatKpi(k: Pick<KpiDefinition, 'unit'>, v: number | null | undefined): string {
  if (v == null) return '—'
  switch (k.unit) {
    case '%': return `${Math.round(v * 1000) / 10}%`
    case 'days': return `${Math.round(v * 10) / 10} d`
    case 'hours': return `${Math.round(v * 10) / 10} h`
    case 'score': return (Math.round(v * 1000) / 1000).toString()
    default: return Math.round(v).toLocaleString()
  }
}

const weekLabel = (iso: string) => new Date(`${iso}T00:00:00Z`).toLocaleDateString(undefined, { month: 'short', day: 'numeric', timeZone: 'UTC' })

async function download(path: string, name: string, type: string) {
  const body = await api<string>(path, { text: true })
  const url = URL.createObjectURL(new Blob([body], { type }))
  const a = document.createElement('a')
  a.href = url
  a.download = name
  a.click()
  URL.revokeObjectURL(url)
}

export function AnalyticsPage() {
  const canRead = useCan(Permission.DataRead)
  const qc = useQueryClient()
  const [params, setParams] = useSearchParams()
  useEffect(() => { document.title = 'Analytics · PRUDENCE' }, [])

  const catalog = useQuery({ queryKey: ['analytics', 'kpis'], queryFn: () => api<KpiDefinition[]>('/api/analytics/kpis'), enabled: canRead })
  const containers = useQuery({ queryKey: ['analytics', 'containers'], queryFn: () => api<AnalyticsContainer[]>('/api/analytics/containers'), enabled: canRead })
  const dashboards = useQuery({ queryKey: ['analytics', 'dashboards'], queryFn: () => api<AnalyticsDashboard[]>('/api/analytics/dashboards'), enabled: canRead })

  const dashboardId = params.get('dashboard')
  const dashboard = dashboards.data?.find((d) => d.id === dashboardId) ?? null
  const visible = useMemo(() => new Set((catalog.data ?? []).map((k) => k.key)), [catalog.data])
  const kpis = (params.get('kpis')?.split(',').filter(Boolean) ?? dashboard?.kpis ?? DEFAULT_KPIS).filter((k) => visible.has(k))
  const weeks = Number(params.get('weeks') ?? dashboard?.weeks ?? 12)
  const containerId = params.get('project') ?? dashboard?.containerId ?? ''
  const query = `kpis=${kpis.join(',')}&weeks=${weeks}${containerId ? `&containerId=${containerId}` : ''}`

  const update = (patch: Record<string, string | null>) => {
    const next = new URLSearchParams(params)
    for (const [k, v] of Object.entries(patch)) { if (v == null || v === '') next.delete(k); else next.set(k, v) }
    setParams(next, { replace: true })
  }

  const ready = catalog.isSuccess && kpis.length > 0
  const series = useQuery({ queryKey: ['analytics', 'series', query], queryFn: () => api<SeriesResponse>(`/api/analytics/series?${query}`), enabled: canRead && ready, placeholderData: (p) => p })
  const report = useQuery({ queryKey: ['analytics', 'report', query], queryFn: () => api<ReportSummary>(`/api/analytics/report?${query}`), enabled: canRead && ready, placeholderData: (p) => p })

  const [drill, setDrill] = useState<{ key: string; week: string } | null>(null)
  const [picking, setPicking] = useState(false)
  const [saving, setSaving] = useState<'new' | 'update' | null>(null)

  const remove = useMutation({
    mutationFn: (id: string) => api(`/api/analytics/dashboards/${id}`, { method: 'DELETE' }),
    onSuccess: () => { toast.ok('Dashboard deleted.'); update({ dashboard: null }); qc.invalidateQueries({ queryKey: ['analytics', 'dashboards'] }) },
    onError: (e) => toast.error(errorText(e, 'Could not delete the dashboard.')),
  })

  if (!canRead) return <div className="page-inner"><PageHeader eyebrow="Measure" title="Analytics" /><div className="panel"><PermissionDenied what="Analytics reads synchronized data and requires the data.read permission." /></div></div>

  const exportCsv = () => download(`/api/analytics/export.csv?${query}`, `prudence-kpis-${new Date().toISOString().slice(0, 10)}.csv`, 'text/csv')
    .catch((e) => toast.error(errorText(e, 'Could not export the KPIs.')))
  const exportReport = () => download(`/api/analytics/report?${query}&format=md`, `prudence-summary-${new Date().toISOString().slice(0, 10)}.md`, 'text/markdown')
    .catch((e) => toast.error(errorText(e, 'Could not build the summary.')))

  const groups = Array.from(new Set((series.data?.series ?? []).map((s) => s.kpi.group)))
  const noData = series.data && series.data.series.every((s) => s.summary.currentN === 0 && s.summary.previousN === 0)
  const containerTitle = containers.data?.find((c) => c.id === containerId)?.title

  return (
    <div className="page-inner">
      <PageHeader eyebrow="Measure" title="Analytics"
        lede="Organization-level KPIs computed from your synced work and PRUDENCE's own history. Every number has a definition, its sources and data age, and the records behind it — none of them describe an individual person."
        actions={<>
          <Button variant="ghost" onClick={exportCsv} disabled={!ready}><Download />Export CSV</Button>
          <Button variant="ghost" onClick={exportReport} disabled={!ready}><FileText />Executive summary</Button>
        </>} />

      <div className="filter-bar analytics-filters" role="group" aria-label="Analytics view">
        <label className="filter-field">
          <span>Dashboard</span>
          <Select value={dashboard?.id ?? ''} onChange={(e) => update({ dashboard: e.target.value || null, kpis: null, weeks: null, project: null })} aria-label="Saved dashboard">
            <option value="">Default view</option>
            {(dashboards.data ?? []).map((d) => <option key={d.id} value={d.id}>{d.name}{d.shared ? (d.mine ? ' (shared)' : ` (shared by ${d.owner ?? 'a colleague'})`) : ''}</option>)}
          </Select>
        </label>
        <div className="seg" role="group" aria-label="Range">
          {RANGES.map((r) => (
            <button key={r} type="button" className={weeks === r ? 'seg-on' : ''} aria-pressed={weeks === r} onClick={() => update({ weeks: String(r) })}>{r} weeks</button>
          ))}
        </div>
        <label className="filter-field">
          <span>Project</span>
          <Select value={containerId} onChange={(e) => update({ project: e.target.value || null })} aria-label="Project or repository">
            <option value="">All projects</option>
            {(containers.data ?? []).map((c) => <option key={c.id} value={c.id}>{c.title} ({c.kind === 'repository' ? 'repository' : 'project'})</option>)}
          </Select>
        </label>
        <Button variant="ghost" onClick={() => setPicking(true)} disabled={!catalog.isSuccess}><SlidersHorizontal />KPIs ({kpis.length})</Button>
        {dashboard?.mine
          ? <Button variant="ghost" onClick={() => setSaving('update')}><Save />Update dashboard</Button>
          : <Button variant="ghost" onClick={() => setSaving('new')} disabled={kpis.length === 0}><Save />Save as dashboard</Button>}
        {dashboard?.mine && <Button variant="ghost" onClick={() => { if (confirm(`Delete the dashboard "${dashboard.name}"?`)) remove.mutate(dashboard.id) }} aria-label="Delete dashboard"><Trash2 /></Button>}
      </div>

      {catalog.isPending || (ready && series.isPending) ? <div className="panel"><SkeletonRows rows={8} /></div>
        : catalog.isError ? <div className="panel"><ErrorState error={catalog.error} onRetry={() => catalog.refetch()} /></div>
        : kpis.length === 0 ? (
          <div className="panel"><EmptyState icon={<BarChart3 />} title="No KPIs selected" action={<Button onClick={() => setPicking(true)}>Choose KPIs</Button>}>Pick the KPIs to show; you can save the selection as a dashboard.</EmptyState></div>
        ) : series.isError ? <div className="panel"><ErrorState error={series.error} onRetry={() => series.refetch()} /></div>
        : (
          <Refetching active={series.isFetching}>
            {noData && (
              <Callout tone="warn">
                No data for these KPIs in the last {weeks * 2} weeks{containerTitle ? ` for ${containerTitle}` : ''}. Delivery KPIs come from synced Jira and GitHub work items —{' '}
                <Link to="/app/integrations">connect and sync an integration</Link>; decision and action KPIs fill as recommendations are decided and plans executed.
              </Callout>
            )}
            {report.data && !noData && <ExecutiveSummary report={report.data} series={series.data!.series} />}
            {groups.map((g) => (
              <section key={g} className="kpi-group" aria-labelledby={`grp-${g}`}>
                <h2 id={`grp-${g}`} className="panel-title">{g}</h2>
                <div className="kpi-grid">
                  {series.data!.series.filter((s) => s.kpi.group === g).map((s) => (
                    <KpiCard key={s.kpi.key} s={s} weeks={weeks} filtered={!!containerId}
                      selected={drill?.key === s.kpi.key ? drill.week : null} onSelect={(week) => setDrill({ key: s.kpi.key, week })} />
                  ))}
                </div>
              </section>
            ))}
            <p className="subtle analytics-foot">Computed {relativeTime(series.data!.generatedAt)} · weeks start Monday (UTC); the current week is partial. Change compares the last {weeks} weeks with the {weeks} before.</p>
          </Refetching>
        )}

      {drill && <DrillDialog kpi={drill.key} week={drill.week} containerId={containerId} onClose={() => setDrill(null)} />}
      {picking && catalog.data && <KpiPicker catalog={catalog.data} selected={kpis} onClose={() => setPicking(false)} onApply={(keys) => { update({ kpis: keys.join(',') }); setPicking(false) }} />}
      {saving && (
        <SaveDialog mode={saving} dashboard={dashboard} kpis={kpis} weeks={weeks} containerId={containerId || null} onClose={() => setSaving(null)}
          onSaved={(d) => { setSaving(null); qc.invalidateQueries({ queryKey: ['analytics', 'dashboards'] }); update({ dashboard: d.id, kpis: null, weeks: null, project: null }) }} />
      )}
    </div>
  )
}

function Direction({ s }: { s: KpiSeries }) {
  const { direction, change } = s.summary
  if (direction === 'unknown') return <span className="kpi-change subtle">no earlier data</span>
  const unit = s.kpi.unit === '%' ? ' pts' : '%'
  const amount = change == null ? '' : `${change > 0 ? '+' : ''}${change}${unit}`
  const tone = direction === 'improved' ? 'ok' : direction === 'worsened' ? 'danger' : undefined
  const Icon = direction === 'flat' ? Minus : (s.summary.current ?? 0) > (s.summary.previous ?? 0) ? ArrowUpRight : ArrowDownRight
  const word = { improved: 'better', worsened: 'worse', flat: 'about the same', up: 'more', down: 'less' }[direction]
  return <span className={`kpi-change${tone ? ` kpi-${tone}` : ''}`}><Icon aria-hidden size={14} />{amount} <span className="subtle">{word}</span></span>
}

function KpiCard({ s, weeks, filtered, selected, onSelect }: { s: KpiSeries; weeks: number; filtered: boolean; selected: string | null; onSelect: (week: string) => void }) {
  const k = s.kpi
  const labels = s.points.map((p) => weekLabel(p.week) + (p.partial ? ' (so far)' : ''))
  const sel = selected ? s.points.findIndex((p) => p.week === selected) : null
  const hasValues = s.points.some((p) => p.value != null)
  const fmt = (v: number) => formatKpi(k, v)
  const period = k.aggregation === 'level' ? 'now' : `last ${weeks} wks`
  return (
    <article className="panel kpi-card" aria-labelledby={`kpi-${k.key}`}>
      <header className="kpi-head">
        <div>
          <h3 id={`kpi-${k.key}`} className="kpi-name">{k.name}</h3>
          <p className="subtle kpi-def">{k.definition}</p>
        </div>
        <Badge tone={k.basis === 'estimated' ? 'warn' : 'info'} title={k.basis === 'estimated' ? 'Reconstructed from dates; see how it is calculated' : 'Counted from records'}>{k.basis}</Badge>
      </header>
      <div className="kpi-figure">
        <strong className="kpi-value">{formatKpi(k, s.summary.current)}</strong>
        <span className="subtle">{period}{k.aggregation === 'sum' ? '' : ` · ${s.summary.currentN} record${s.summary.currentN === 1 ? '' : 's'}`}</span>
        <Direction s={s} />
      </div>
      {hasValues ? (k.aggregation === 'sum'
        ? <ColumnChart title={`${k.name} per week`} labels={labels} values={s.points.map((p) => p.value ?? 0)} tone="actual" format={fmt} valueName={k.unit} height={150} integer
            onSelect={(i) => onSelect(s.points[i].week)} selected={sel} highlight={(i) => (s.points[i].value ? 'Select to list the records' : null)} />
        : <LineChart title={`${k.name} per week`} x={labels} series={[{ key: k.key, name: k.name, tone: 'actual', values: s.points.map((p) => p.value) }]} format={fmt} height={150}
            onSelect={(i) => onSelect(s.points[i].week)} selected={sel} />)
        : <p className="subtle kpi-empty">No records in this period.</p>}
      <details className="kpi-lineage">
        <summary>How it is calculated</summary>
        <p>{k.calculation}</p>
        <dl className="kpi-meta">
          <dt>Sources</dt><dd>{k.sources.join(', ')}</dd>
          <dt>Data as of</dt><dd>{s.dataAsOf ? <span title={dateTime(s.dataAsOf)}>{relativeTime(s.dataAsOf)}</span> : 'never synced'}</dd>
          <dt>Better when</dt><dd>{k.key === 'intake' ? 'neither — it describes demand' : k.higherIsBetter ? 'higher' : 'lower'}</dd>
          {filtered && !k.projectFilter && <><dt>Project filter</dt><dd>not applied (organization-wide)</dd></>}
        </dl>
        {s.note && <p className="subtle">{s.note}</p>}
      </details>
    </article>
  )
}

function ExecutiveSummary({ report, series }: { report: ReportSummary; series: KpiSeries[] }) {
  const name = (key: string) => series.find((s) => s.kpi.key === key)?.kpi.name ?? key
  return (
    <section className="panel exec-summary" aria-labelledby="exec-title">
      <h2 id="exec-title" className="panel-title">Executive summary</h2>
      <div className="badge-row">
        {report.improved.length > 0 ? report.improved.map((k) => <Badge key={k} tone="ok">improved: {name(k)}</Badge>) : <Badge>nothing improved by more than 2%</Badge>}
        {report.worsened.map((k) => <Badge key={k} tone="danger">worsened: {name(k)}</Badge>)}
      </div>
      <ul className="exec-list">
        {report.sentences.map((s) => <li key={s.key}>{renderBold(s.text)}</li>)}
      </ul>
    </section>
  )
}

/** The summary uses **bold** for KPI names; render that without interpreting any other markup. */
function renderBold(text: string) {
  return text.split(/(\*\*[^*]+\*\*)/).map((part, i) => (part.startsWith('**') && part.endsWith('**') ? <strong key={i}>{part.slice(2, -2)}</strong> : part))
}

function DrillDialog({ kpi, week, containerId, onClose }: { kpi: string; week: string; containerId: string; onClose: () => void }) {
  const q = useQuery({
    queryKey: ['analytics', 'drill', kpi, week, containerId],
    queryFn: () => api<DrillResponse>(`/api/analytics/kpis/${kpi}/drill?week=${week}${containerId ? `&containerId=${containerId}` : ''}`),
  })
  const k = q.data?.kpi
  return (
    <Dialog open onOpenChange={(o) => { if (!o) onClose() }} wide title={k ? `${k.name} · week of ${weekLabel(week)}` : 'Records behind the value'}
      description={k ? `${formatKpi(k, q.data!.value)} from ${q.data!.total} record${q.data!.total === 1 ? '' : 's'}. ${k.calculation}` : undefined}>
      {q.isPending ? <SkeletonRows rows={5} /> : q.isError ? <ErrorState error={q.error} onRetry={() => q.refetch()} /> : q.data.rows.length === 0 ? (
        <EmptyState icon={<BarChart3 />} title="No records this week">Nothing contributed to this KPI in the week of {weekLabel(week)}.</EmptyState>
      ) : (
        <>
          <div className="table-wrap" tabIndex={0} role="region" aria-label="Contributing records">
            <table className="table">
              <thead><tr><th>Record</th><th>Detail</th><th className="num">{k!.aggregation === 'sum' && k!.unit !== 'records' ? 'Counts' : 'Value'}</th><th>When</th></tr></thead>
              <tbody>
                {q.data.rows.map((r) => (
                  <tr key={r.id}>
                    <td>{r.link ? <Link to={r.link} onClick={onClose}>{r.title}</Link> : r.title}</td>
                    <td className="subtle">{r.detail ?? '—'}</td>
                    <td className="num">{k!.aggregation === 'rate' ? (r.value >= 0.5 ? 'yes' : 'no') : formatKpi(k!, r.value)}</td>
                    <td title={dateTime(r.at)}>{new Date(r.at).toLocaleDateString()}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          {q.data.truncated && <p className="subtle">Showing the first {q.data.rows.length} of {q.data.total} records.</p>}
        </>
      )}
    </Dialog>
  )
}

function KpiPicker({ catalog, selected, onClose, onApply }: { catalog: KpiDefinition[]; selected: string[]; onClose: () => void; onApply: (keys: string[]) => void }) {
  const [keys, setKeys] = useState<string[]>(selected)
  const groups = Array.from(new Set(catalog.map((k) => k.group)))
  const toggle = (key: string) => setKeys((ks) => (ks.includes(key) ? ks.filter((k) => k !== key) : [...ks, key]))
  return (
    <Dialog open onOpenChange={(o) => { if (!o) onClose() }} wide title="Choose KPIs" description="Only KPIs your role may see are listed. Order follows the catalogue.">
      <div className="kpi-picker">
        {groups.map((g) => (
          <fieldset key={g}>
            <legend>{g}</legend>
            {catalog.filter((k) => k.group === g).map((k) => (
              <label key={k.key} className="check-inline">
                <input type="checkbox" checked={keys.includes(k.key)} onChange={() => toggle(k.key)} />
                <span>{k.name}<span className="subtle"> — {k.definition}</span></span>
              </label>
            ))}
          </fieldset>
        ))}
      </div>
      <div className="stack-actions">
        <Button variant="primary" onClick={() => onApply(catalog.map((k) => k.key).filter((k) => keys.includes(k)))} disabled={keys.length === 0 || keys.length > 20}>Show {keys.length} KPI{keys.length === 1 ? '' : 's'}</Button>
        <Button variant="ghost" onClick={onClose}>Cancel</Button>
      </div>
    </Dialog>
  )
}

function SaveDialog({ mode, dashboard, kpis, weeks, containerId, onClose, onSaved }: {
  mode: 'new' | 'update'; dashboard: AnalyticsDashboard | null; kpis: string[]; weeks: number; containerId: string | null
  onClose: () => void; onSaved: (d: AnalyticsDashboard) => void
}) {
  const [name, setName] = useState(mode === 'update' ? dashboard?.name ?? '' : '')
  const [shared, setShared] = useState(mode === 'update' ? dashboard?.shared ?? false : false)
  const save = useMutation({
    mutationFn: () => api<AnalyticsDashboard>(mode === 'update' ? `/api/analytics/dashboards/${dashboard!.id}` : '/api/analytics/dashboards', {
      method: mode === 'update' ? 'PUT' : 'POST', body: { name, shared, kpis, weeks, containerId },
    }),
    onSuccess: (d) => { toast.ok(mode === 'update' ? 'Dashboard updated.' : 'Dashboard saved.'); onSaved(d) },
    onError: (e) => toast.error(errorText(e, 'Could not save the dashboard.')),
  })
  return (
    <Dialog open onOpenChange={(o) => { if (!o) onClose() }} title={mode === 'update' ? 'Update dashboard' : 'Save as dashboard'}
      description={`Saves ${kpis.length} KPI(s), the ${weeks}-week range and the project filter.`}>
      <form onSubmit={(e) => { e.preventDefault(); save.mutate() }} className="stack">
        <Field label="Name" htmlFor="dash-name"><Input id="dash-name" value={name} maxLength={80} onChange={(e) => setName(e.target.value)} required /></Field>
        <label className="check-inline">
          <input type="checkbox" checked={shared} onChange={(e) => setShared(e.target.checked)} />
          Share with everyone in the organization (they can view it; only you can change it)
        </label>
        <div className="stack-actions">
          <Button type="submit" variant="primary" loading={save.isPending} disabled={!name.trim()}>Save</Button>
          <Button variant="ghost" type="button" onClick={onClose}>Cancel</Button>
        </div>
      </form>
    </Dialog>
  )
}
