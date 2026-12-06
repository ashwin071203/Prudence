import type { ModelMetrics, PredictionFactor, PredictionRow } from '../../../lib/types'
import { Badge } from '../../../components/ui'

export const pct = (v: number | null | undefined, digits = 0) => (v == null ? '—' : `${(v * 100).toFixed(digits)}%`)
export const days = (v: number | null | undefined) => (v == null ? '—' : v < 1 ? '<1 day' : `${v < 10 ? v.toFixed(1) : Math.round(v)} days`)
export const shortDate = (iso: string | null | undefined) => (iso ? new Date(iso).toLocaleDateString(undefined, { month: 'short', day: 'numeric', year: 'numeric' }) : '—')
export const weekLabel = (iso: string) => new Date(iso).toLocaleDateString(undefined, { month: 'short', day: 'numeric' })

export const ALGORITHMS: Record<string, string> = {
  baseline_median: 'Median of past items (baseline)',
  baseline_rate: 'Historical miss rate (baseline)',
  baseline_mean_4_weeks: '4-week average (baseline)',
  ridge: 'Ridge regression',
  logistic: 'Logistic regression',
  gradient_boosting: 'Gradient-boosted trees',
  last_week: 'Last week’s value',
  linear_trend: 'Linear trend',
}
export const algorithmName = (a: string | null | undefined) => (a ? ALGORITHMS[a] ?? a : '—')

/** How an estimate was produced: a validated model, or measured history when no model is reliable yet. */
export function BasisBadge({ basis }: { basis: 'model' | 'history' | string }) {
  return basis === 'model'
    ? <Badge tone="wine" title="A statistical model that beat a simple baseline in time-ordered validation.">model estimate</Badge>
    : <Badge tone="info" title="No reliable model yet: this is a descriptive statistic of comparable completed items, not a model.">measured history</Badge>
}

export function metricLine(m: ModelMetrics | Record<string, never> | undefined) {
  if (!m || !('metric' in m)) return null
  if (m.metric === 'brier')
    return `Brier ${m.model.toFixed(3)} vs ${m.baseline.toFixed(3)} for the historical rate${m.auc != null ? ` · AUC ${m.auc.toFixed(2)}` : ''}`
  return `Mean error ${m.model.toFixed(1)} ${m.unit} vs ${m.baseline.toFixed(1)} for the baseline`
}

export function EstimateText({ p }: { p: PredictionRow }) {
  if (p.kind === 'deadline_risk') return <>{pct(p.probability)} chance of missing {shortDate(p.targetDate)}</>
  if (p.kind === 'completion_time') return <>{days(p.value)} <span className="subtle">({days(p.lower)}–{days(p.upper)})</span></>
  return <>{p.value?.toFixed(1)} items <span className="subtle">({p.lower?.toFixed(1)}–{p.upper?.toFixed(1)})</span></>
}

export function Factors({ factors }: { factors: PredictionFactor[] }) {
  if (factors.length === 0) return null
  return (
    <ul className="factor-list" aria-label="Contributing factors">
      {factors.map((f) => (
        <li key={f.feature}>
          {f.label}
          {f.value !== undefined && <>: <strong>{f.value == null ? 'unknown' : fmt(f.value)}</strong>{f.typical != null && <> (typical {fmt(f.typical)})</>}</>}
        </li>
      ))}
    </ul>
  )
}

const fmt = (v: number) => (Number.isInteger(v) ? v.toString() : v.toFixed(1))

export const CORRELATION_NOTE = 'Factors show what the model relies on, not what causes delays. Correlation is not causation.'
