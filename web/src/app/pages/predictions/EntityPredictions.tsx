import { Link } from 'react-router'
import { useQuery } from '@tanstack/react-query'
import { TrendingUp } from 'lucide-react'
import { api } from '../../../lib/api'
import { dateTime, relativeTime } from '../../../lib/format'
import type { EntityPredictions } from '../../../lib/types'
import { Callout, EmptyState, ErrorState, SkeletonRows } from '../../../components/ui'
import { ProbabilityMeter } from '../../../components/charts'
import { BasisBadge, CORRELATION_NOTE, EstimateText, Factors, algorithmName, days, metricLine, pct, shortDate } from './shared'

export const PREDICTABLE_KINDS = ['work_item', 'project', 'repository']

export function EntityPredictionsTab({ id, kind }: { id: string; kind: string }) {
  const q = useQuery({ queryKey: ['predictions', 'entity', id], queryFn: () => api<EntityPredictions>(`/api/predictions/entity/${id}`) })
  if (q.isPending) return <div className="panel"><SkeletonRows rows={4} /></div>
  if (q.isError) return <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
  const d = q.data
  return (
    <div className="stack">
      <Callout>Estimates from past work, not facts. {CORRELATION_NOTE}</Callout>
      {d.latest.length === 0 ? (
        <div className="panel"><EmptyState icon={<TrendingUp />} title="No current estimate">{d.unavailable ?? 'Nothing to predict right now.'}</EmptyState></div>
      ) : (
        <section className="panel" aria-label="Current estimates">
          <div className="table-wrap"><table className="table">
            <thead><tr><th>Estimate</th><th>Value</th><th>Basis</th><th>What it relies on</th><th>Made</th></tr></thead>
            <tbody>{d.latest.map((p) => {
              const model = d.models.find((m) => m.kind === p.kind && m.version === p.modelVersion)
              return (
                <tr key={p.id}>
                  <td>{p.kindName}{p.kind === 'intake_volume' && <div className="subtle">week of {shortDate(p.targetDate)}</div>}</td>
                  <td>{p.kind === 'deadline_risk' && p.probability != null
                    ? <><ProbabilityMeter value={p.probability} label="Chance of missing the due date" /><div className="subtle">due {shortDate(p.targetDate)}</div></>
                    : <><EstimateText p={p} />{p.kind === 'completion_time' && <div className="subtle">around {shortDate(p.targetDate)}</div>}</>}</td>
                  <td><BasisBadge basis={p.basis} />{model && <div className="subtle">{algorithmName(model.algorithm)} v{model.version}<br />{metricLine(model.metrics)}</div>}</td>
                  <td>{p.basis === 'model' ? <Factors factors={p.factors} /> : <span className="subtle">{p.factors[0]?.label}</span>}{p.note && <div className="subtle">{p.note}</div>}</td>
                  <td title={dateTime(p.madeAt)}>{relativeTime(p.madeAt)}</td>
                </tr>
              )
            })}</tbody>
          </table></div>
        </section>
      )}
      {d.history.length > 0 && (
        <section className="panel" aria-label="Earlier estimates and outcomes">
          <div className="panel-head"><h2 className="panel-title">Earlier estimates and what happened</h2></div>
          <div className="table-wrap"><table className="table">
            <thead><tr><th>Estimate</th><th>Said</th><th>Actual</th><th>Made</th></tr></thead>
            <tbody>{d.history.map((p) => (
              <tr key={p.id}>
                <td>{p.kindName} <BasisBadge basis={p.basis} /></td>
                <td><EstimateText p={p} /></td>
                <td>{p.status === 'void' ? <span className="subtle">{p.note}</span>
                  : p.kind === 'deadline_risk' ? (p.actual ? 'missed' : 'on time') : p.kind === 'completion_time' ? days(p.actual) : `${p.actual} items`}
                  {p.withinInterval != null && <div className="subtle">{p.withinInterval ? 'inside the range' : 'outside the range'}</div>}
                  {p.kind === 'deadline_risk' && p.absoluteError != null && <div className="subtle">error {pct(p.absoluteError)}</div>}</td>
                <td title={dateTime(p.madeAt)}>{relativeTime(p.madeAt)}</td>
              </tr>
            ))}</tbody>
          </table></div>
        </section>
      )}
      {(kind === 'project' || kind === 'repository') && <p className="subtle">To compare delivery decisions for this {kind}, open the <Link to="/app/simulations">Decision Simulation Lab</Link>.</p>}
    </div>
  )
}
