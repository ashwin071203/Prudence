import * as Popover from '@radix-ui/react-popover'
import { Link } from 'react-router'
import { ArrowUpRight, Info } from 'lucide-react'
import { relativeTime, dateTime } from '../lib/format'
import type { Metric } from '../lib/types'
import { AnimatedNumber } from './AnimatedNumber'

const KIND_LABEL = { measured: 'Measured', estimated: 'Estimated', interpreted: 'AI interpretation' } as const

/** Every KPI shows where it came from, how it is calculated, how fresh it is, and whether it is measured or inferred. */
export function MetricTile({ metric }: { metric: Metric }) {
  return (
    <article className="metric" aria-label={metric.label}>
      <div className="metric-label">
        <span>{metric.label}</span>
        <Popover.Root>
          <Popover.Trigger asChild>
            <button className="btn btn-ghost btn-icon btn-sm" aria-label={`How ${metric.label} is calculated`}><Info /></button>
          </Popover.Trigger>
          <Popover.Portal>
            <Popover.Content className="menu provenance" align="end" sideOffset={6}>
              <dl style={{ display: 'grid', gap: 12, margin: 0 }}>
                <div><dt>Type</dt><dd><span className={`kind kind-${metric.kind}`}>{KIND_LABEL[metric.kind]}</span></dd></div>
                <div><dt>Definition</dt><dd>{metric.definition}</dd></div>
                <div><dt>Source</dt><dd className="mono" style={{ fontSize: 12 }}>{metric.source}</dd></div>
                <div><dt>As of</dt><dd>{dateTime(metric.asOf)}</dd></div>
              </dl>
            </Popover.Content>
          </Popover.Portal>
        </Popover.Root>
      </div>
      {metric.value === null
        ? <div className="metric-value unavailable">Not yet available — no source connected.</div>
        : <div className="metric-value"><AnimatedNumber value={metric.value} /></div>}
      <div className="metric-foot">
        <span className={`kind kind-${metric.kind}`}>{KIND_LABEL[metric.kind]}</span>
        <span title={dateTime(metric.asOf)}>{relativeTime(metric.asOf)}</span>
        {metric.link && <Link to={metric.link} className="btn btn-ghost btn-icon btn-sm" aria-label={`Open ${metric.label}`}><ArrowUpRight /></Link>}
      </div>
    </article>
  )
}
