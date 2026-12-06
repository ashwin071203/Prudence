import { useEffect, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { api } from '../../../lib/api'
import type { OutcomeStatus, Page, PersonRow, PlanStatus, RecommendationStatus, TaskState, Urgency } from '../../../lib/types'
import { Badge, Input } from '../../../components/ui'

type Tone = 'wine' | 'ok' | 'warn' | 'danger' | 'info' | undefined

export const REC_STATUS: Record<RecommendationStatus, { label: string; tone: Tone; help: string }> = {
  proposed: { label: 'Proposed', tone: 'wine', help: 'Waiting for a decision.' },
  accepted: { label: 'Accepted', tone: 'ok', help: 'Accepted; plan the actions next.' },
  rejected: { label: 'Rejected', tone: undefined, help: 'Rejected with a recorded reason.' },
  deferred: { label: 'Deferred', tone: 'info', help: 'Comes back as proposed on the chosen date.' },
  investigating: { label: 'Investigating', tone: 'info', help: 'An investigation is gathering more evidence.' },
  obsolete: { label: 'No longer detected', tone: undefined, help: 'The condition that produced it is gone. It reopens if detected again.' },
  completed: { label: 'Completed', tone: 'ok', help: 'Its action plan was completed.' },
}

export function RecStatusBadge({ status }: { status: RecommendationStatus }) {
  const s = REC_STATUS[status] ?? { label: status, tone: undefined, help: '' }
  return <Badge tone={s.tone} title={s.help}>{s.label}</Badge>
}

export const URGENCY_TONE: Record<Urgency, Tone> = { critical: 'danger', high: 'warn', medium: 'info', low: undefined }
export function UrgencyBadge({ urgency }: { urgency: Urgency }) {
  return <Badge tone={URGENCY_TONE[urgency]}>{urgency}</Badge>
}

export const SOURCES: Record<string, string> = {
  event: 'Detected event', investigation: 'Investigation', prediction: 'Prediction (estimate)', simulation: 'Simulation (estimate)', manual: 'Entered by a person', monitoring: 'Plan monitoring',
}

export const PLAN_STATUS: Record<PlanStatus, { label: string; tone: Tone }> = {
  draft: { label: 'Draft', tone: undefined },
  pending_approval: { label: 'Awaiting approval', tone: 'warn' },
  approved: { label: 'Approved', tone: 'info' },
  executing: { label: 'Executing', tone: 'info' },
  active: { label: 'In progress', tone: 'wine' },
  attention: { label: 'Needs attention', tone: 'danger' },
  completed: { label: 'Completed', tone: 'ok' },
  cancelled: { label: 'Cancelled', tone: undefined },
}
export function PlanStatusBadge({ status }: { status: PlanStatus }) {
  const s = PLAN_STATUS[status] ?? { label: status, tone: undefined }
  return <Badge tone={s.tone}>{s.label}</Badge>
}

export const TASK_STATE: Record<TaskState, { label: string; tone: Tone; help: string }> = {
  planned: { label: 'Planned', tone: undefined, help: 'Not created anywhere yet.' },
  creating: { label: 'Creating', tone: 'warn', help: 'Creation started but the outcome is not confirmed. Running the plan again checks the target first, so it is never created twice.' },
  created: { label: 'Open', tone: 'wine', help: 'Exists in its system (or in PRUDENCE) and is not done.' },
  failed: { label: 'Failed', tone: 'danger', help: 'The target system refused it. See the error and run the plan again.' },
  done: { label: 'Done', tone: 'ok', help: 'Verified done.' },
  cancelled: { label: 'Cancelled', tone: undefined, help: 'Closed without completion, or deleted in its system.' },
}
export function TaskStateBadge({ state }: { state: TaskState }) {
  const s = TASK_STATE[state] ?? { label: state, tone: undefined, help: '' }
  return <Badge tone={s.tone} title={s.help}>{s.label}</Badge>
}

export const OUTCOME: Record<OutcomeStatus, { label: string; tone: Tone }> = {
  pending: { label: 'Outcome pending', tone: undefined },
  met: { label: 'Outcome met', tone: 'ok' },
  missed: { label: 'Outcome missed', tone: 'danger' },
  unknown: { label: 'Outcome unknown', tone: 'warn' },
  not_applicable: { label: 'Not evaluated', tone: undefined },
}
export function OutcomeBadge({ status }: { status: OutcomeStatus | null }) {
  if (!status) return null
  const s = OUTCOME[status] ?? { label: status, tone: undefined }
  return <Badge tone={s.tone}>{s.label}</Badge>
}

export const dateOnly = (iso: string | null | undefined) => (iso ? new Date(`${iso.slice(0, 10)}T00:00:00`).toLocaleDateString(undefined, { month: 'short', day: 'numeric', year: 'numeric' }) : '—')
export const todayIso = () => { const d = new Date(); return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}` }
export const browserZone = () => Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC'
export const hours = (h: number | null | undefined) => (h == null ? '—' : `${Number.isInteger(h) ? h : h.toFixed(1)} h`)
export const timeRange = (start: string, end: string) => {
  const s = new Date(start), e = new Date(end)
  const day = s.toLocaleDateString(undefined, { weekday: 'short', month: 'short', day: 'numeric' })
  const t = (d: Date) => d.toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit' })
  return `${day}, ${t(s)}–${t(e)}`
}

/** Picks a known person from the organization map. Only people PRUDENCE has seen in a connected system can own work. */
export function PersonPicker({ id, value, onChange }: { id: string; value: { id: string; name: string } | null; onChange: (p: { id: string; name: string } | null) => void }) {
  const [text, setText] = useState(value?.name ?? '')
  const [debounced, setDebounced] = useState('')
  const [open, setOpen] = useState(false)
  useEffect(() => { const t = setTimeout(() => setDebounced(text.trim()), 250); return () => clearTimeout(t) }, [text])
  const q = useQuery({
    queryKey: ['knowledge', 'people', debounced],
    queryFn: () => api<Page<PersonRow>>(`/api/knowledge/people?q=${encodeURIComponent(debounced)}`),
    enabled: open,
  })
  const people = (q.data?.items ?? []).filter((p) => !p.bot).slice(0, 8)
  return (
    <div className="person-picker">
      <Input id={id} value={text} autoComplete="off" role="combobox" aria-expanded={open} aria-controls={`${id}-list`} placeholder="Search people…"
        onFocus={() => setOpen(true)} onBlur={() => setTimeout(() => setOpen(false), 150)}
        onChange={(e) => { setText(e.target.value); setOpen(true); if (value && e.target.value !== value.name) onChange(null) }} />
      {open && (
        <ul className="pick-list" id={`${id}-list`} role="listbox">
          {q.isPending ? <li className="subtle">Searching…</li> : q.isError ? <li className="subtle">People could not be loaded.</li>
            : people.length === 0 ? <li className="subtle">No matching person. People appear after Jira, GitHub or Slack are synced.</li>
            : people.map((p) => (
              <li key={p.entity.id} role="option" aria-selected={value?.id === p.entity.id}>
                <button type="button" onMouseDown={(e) => e.preventDefault()} onClick={() => { onChange({ id: p.entity.id, name: p.entity.title }); setText(p.entity.title); setOpen(false) }}>
                  {p.entity.title}<span className="subtle"> · {p.systems.join(', ') || 'no linked system'}</span>
                </button>
              </li>
            ))}
        </ul>
      )}
    </div>
  )
}
