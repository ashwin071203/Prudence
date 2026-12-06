import { Badge } from '../../../components/ui'
import type { FindingBasis, InvestigationStatus, EventSeverity } from '../../../lib/types'

export const SEVERITIES: EventSeverity[] = ['critical', 'high', 'medium', 'low', 'info']

const SEVERITY_TONE: Record<EventSeverity, 'danger' | 'warn' | 'info' | undefined> = { critical: 'danger', high: 'danger', medium: 'warn', low: 'info', info: undefined }

export function SeverityBadge({ severity, score }: { severity: EventSeverity; score?: number }) {
  return (
    <span className={`sev sev-${severity}`} title={score !== undefined ? `Score ${score} of 100 — the factors are listed in the event` : undefined}>
      <span className="sev-dot" aria-hidden />{severity}{score !== undefined && <span className="sev-score">{score}</span>}
    </span>
  )
}
export const severityTone = (s: EventSeverity) => SEVERITY_TONE[s]

export function CertaintyBadges({ kind, certainty }: { kind: string; certainty: string }) {
  return (
    <>
      <Badge title={kind === 'raw' ? 'Reported directly by a connected application.' : 'Derived by a PRUDENCE rule from synchronized data.'}>{kind === 'raw' ? 'reported' : 'inferred'}</Badge>
      {certainty === 'potential'
        ? <Badge tone="warn" title="Based on a signal such as a keyword match. A person should confirm it.">potential</Badge>
        : <Badge tone="ok" title="Backed by structured data from the source.">confirmed</Badge>}
    </>
  )
}

export const BASIS: Record<FindingBasis, { label: string; cls: string; help: string }> = {
  measured: { label: 'Measured', cls: 'kind-measured', help: 'Read directly from synchronized data.' },
  inferred: { label: 'Inferred', cls: 'kind-estimated', help: 'Derived by a deterministic rule from measured data.' },
  estimated: { label: 'Estimate', cls: 'kind-estimated', help: 'A statistical estimate (validated model, measured history or simulation). It describes likely outcomes, not facts or causes.' },
  ai_interpreted: { label: 'AI interpretation', cls: 'kind-interpreted', help: 'Written by the local language model from the cited evidence. Check it against the sources.' },
}

export function BasisTag({ basis }: { basis: FindingBasis }) {
  const b = BASIS[basis] ?? BASIS.inferred
  return <span className={`kind ${b.cls}`} title={b.help}>{b.label}</span>
}

const STATUS: Record<InvestigationStatus, { label: string; tone?: 'ok' | 'warn' | 'danger' | 'info' }> = {
  queued: { label: 'queued', tone: 'info' },
  running: { label: 'running', tone: 'info' },
  completed: { label: 'completed', tone: 'ok' },
  needs_review: { label: 'needs review', tone: 'warn' },
  failed: { label: 'failed', tone: 'danger' },
  cancelled: { label: 'cancelled' },
}
export function InvestigationStatusBadge({ status }: { status: InvestigationStatus }) {
  const s = STATUS[status] ?? { label: status }
  return <Badge tone={s.tone}>{s.label}</Badge>
}

export const TRIGGERS: Record<string, string> = { manual: 'asked by a person', event: 'started by an event', recurring: 'scheduled review', monitoring: 'started by plan monitoring' }

export function Confidence({ value, label = 'confidence' }: { value: number | null | undefined; label?: string }) {
  if (value === null || value === undefined) return <span className="subtle">—</span>
  const pct = Math.round(value * 100)
  return (
    <span className="conf" title={`${label}: ${pct}%. Confidence reflects how much evidence supports the statement, not a probability of being right.`}>
      <span className="conf-bar" aria-hidden><span style={{ width: `${pct}%` }} /></span>{pct}%
    </span>
  )
}

export const ms = (v: number | null | undefined) => (v === null || v === undefined ? '—' : v < 1000 ? `${Math.round(v)} ms` : `${(v / 1000).toFixed(v < 10000 ? 1 : 0)} s`)
