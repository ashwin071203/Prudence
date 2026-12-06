import { useEffect, useState } from 'react'
import { Link, useNavigate, useSearchParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Plus, RefreshCw, Scale, Trash2 } from 'lucide-react'
import { api, ApiError } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { dateTime, relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import { Permission, type RecommendationList } from '../../../lib/types'
import { Button, Callout, Dialog, EmptyState, ErrorState, Field, Input, PermissionDenied, Select, SkeletonRows, Textarea } from '../../../components/ui'
import { PageHeader } from '../OverviewPage'
import { errorText } from '../knowledge/shared'
import { pct } from '../predictions/shared'
import { REC_STATUS, RecStatusBadge, SOURCES, UrgencyBadge, dateOnly } from './shared'

const VIEWS = [
  { key: 'open', label: 'Open' },
  { key: 'decided', label: 'Decided' },
  { key: 'obsolete', label: 'No longer detected' },
  { key: 'all', label: 'All' },
]

export function DecisionsPage() {
  const canRead = useCan(Permission.DataRead)
  const canDecide = useCan(Permission.DecisionsApprove)
  const qc = useQueryClient()
  const [params, setParams] = useSearchParams()
  const status = params.get('status') ?? 'open'
  const source = params.get('source') ?? ''
  const urgency = params.get('urgency') ?? ''
  const [creating, setCreating] = useState(false)
  useEffect(() => { document.title = 'Decisions · PRUDENCE' }, [])
  const set = (k: string, v: string) => { const p = new URLSearchParams(params); if (v) p.set(k, v); else p.delete(k); setParams(p, { replace: true }) }

  const q = useQuery({
    queryKey: ['decisions', 'list', status, source, urgency],
    queryFn: () => api<RecommendationList>(`/api/recommendations?status=${status}&source=${source}&urgency=${urgency}`),
    enabled: canRead,
  })
  const refresh = useMutation({
    mutationFn: () => api<{ created: number; updated: number; obsolete: number; reopened: number; outcomes: number }>('/api/recommendations/refresh', { method: 'POST' }),
    onSuccess: (r) => {
      toast.ok(`Recommendations refreshed: ${r.created} new, ${r.updated} updated, ${r.obsolete} no longer detected${r.outcomes ? `, ${r.outcomes} outcome(s) evaluated` : ''}.`)
      qc.invalidateQueries({ queryKey: ['decisions'] })
    },
    onError: (e) => toast.error(errorText(e, 'Could not refresh recommendations.')),
  })

  const counts = q.data?.counts ?? {}
  const openCount = (counts.proposed ?? 0) + (counts.deferred ?? 0) + (counts.investigating ?? 0)
  const decidedCount = (counts.accepted ?? 0) + (counts.rejected ?? 0) + (counts.completed ?? 0)
  const countFor = (k: string) => k === 'open' ? openCount : k === 'decided' ? decidedCount : k === 'all' ? Object.values(counts).reduce((a, b) => a + b, 0) : counts[k] ?? 0

  return (
    <div className="page-inner">
      <PageHeader eyebrow="Act" title="Decisions"
        lede="Prioritised recommendations built from detected events, investigations, predictions and simulations. Each one shows its evidence, why it ranks where it does and how confident PRUDENCE is. Nothing happens until a person decides."
        actions={canRead && canDecide ? (
          <>
            <Button onClick={() => refresh.mutate()} loading={refresh.isPending}><RefreshCw />Refresh</Button>
            <Button variant="primary" onClick={() => setCreating(true)}><Plus />New recommendation</Button>
          </>
        ) : undefined} />
      {!canRead ? <div className="panel"><PermissionDenied what="Recommendations are built from synchronized data and require the data.read permission." /></div> : (
        <>
          <div className="filter-bar" style={{ marginBottom: 'var(--s-4)' }}>
            <div className="seg" role="group" aria-label="Status">
              {VIEWS.map((v) => (
                <button key={v.key} type="button" className={status === v.key ? 'seg-on' : ''} aria-pressed={status === v.key} onClick={() => set('status', v.key === 'open' ? '' : v.key)}>
                  {v.label}{q.data && <span className="subtle"> {countFor(v.key)}</span>}
                </button>
              ))}
            </div>
            <Select aria-label="Source" value={source} onChange={(e) => set('source', e.target.value)}>
              <option value="">All sources</option>
              {Object.entries(SOURCES).map(([k, v]) => <option key={k} value={k}>{v}</option>)}
            </Select>
            <Select aria-label="Urgency" value={urgency} onChange={(e) => set('urgency', e.target.value)}>
              <option value="">Any urgency</option>
              {['critical', 'high', 'medium', 'low'].map((u) => <option key={u} value={u}>{u}</option>)}
            </Select>
            {q.data?.lastDetectedAt && <span className="subtle" title={dateTime(q.data.lastDetectedAt)}>Last detection {relativeTime(q.data.lastDetectedAt)}</span>}
          </div>
          {q.isPending ? <div className="panel"><SkeletonRows rows={6} /></div> : q.isError ? <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div> : (
            <section className="panel" aria-label="Recommendations">
              {q.data.items.length === 0 ? (
                status === 'open' && !source && !urgency ? (
                  <EmptyState icon={<Scale />} title="No open recommendations"
                    action={canDecide ? <Button onClick={() => refresh.mutate()} loading={refresh.isPending}><RefreshCw />Check now</Button> : undefined}>
                    PRUDENCE proposes actions when it detects blocked or overdue work, finishes an investigation with follow-ups, estimates a deadline risk of 60% or more, or finds a simulated scenario that clearly beats the current plan. It checks every 10 minutes.
                  </EmptyState>
                ) : <EmptyState icon={<Scale />} title="Nothing matches these filters" action={<Button size="sm" onClick={() => setParams({}, { replace: true })}>Clear filters</Button>} />
              ) : (
                <div className="table-wrap">
                  <table className="table">
                    <thead><tr><th className="num">Priority</th><th>Recommendation</th><th>Urgency</th><th>Confidence</th><th>Suggested owner</th><th>Deadline</th><th>Status</th><th>Updated</th></tr></thead>
                    <tbody>
                      {q.data.items.map((r) => (
                        <tr key={r.id}>
                          <td className="num"><strong>{r.priority}</strong></td>
                          <td>
                            <Link to={`/app/decisions/${r.id}`}>{r.title}</Link>
                            <div className="subtle">{SOURCES[r.source] ?? r.source}{r.groupTitle ? ` · ${r.groupTitle}` : ''} · {r.evidenceCount} evidence</div>
                          </td>
                          <td><UrgencyBadge urgency={r.urgency} /></td>
                          <td>{pct(r.confidence)}</td>
                          <td>{r.owner?.name ?? <span className="subtle">unknown</span>}</td>
                          <td>{dateOnly(r.proposedDeadline)}</td>
                          <td>
                            <RecStatusBadge status={r.status} />
                            {r.status === 'deferred' && r.deferredUntil && <div className="subtle">until {dateOnly(r.deferredUntil)}</div>}
                            {r.planId && <div><Link className="subtle" to={`/app/action-center/${r.planId}`}>action plan</Link></div>}
                          </td>
                          <td title={dateTime(r.updatedAt)}>{relativeTime(r.updatedAt)}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              )}
            </section>
          )}
          <p className="subtle" style={{ marginTop: 'var(--s-3)', fontSize: 'var(--text-xs)' }}>
            Priority (0–100) adds urgency points, confidence and source-specific factors; open a recommendation to see each factor. Statuses: {Object.values(REC_STATUS).map((s) => s.label.toLowerCase()).join(', ')}.
          </p>
        </>
      )}
      {creating && <ManualDialog onClose={() => setCreating(false)} />}
    </div>
  )
}

interface TaskDraft { title: string; effortHours: string }

function ManualDialog({ onClose }: { onClose: () => void }) {
  const qc = useQueryClient()
  const navigate = useNavigate()
  const [title, setTitle] = useState('')
  const [problem, setProblem] = useState('')
  const [urgency, setUrgency] = useState('medium')
  const [deadline, setDeadline] = useState('')
  const [tasks, setTasks] = useState<TaskDraft[]>([{ title: '', effortHours: '2' }])
  const [errors, setErrors] = useState<Record<string, string[]>>({})
  const create = useMutation({
    mutationFn: () => api<{ id: string }>('/api/recommendations', {
      method: 'POST',
      body: {
        title: title.trim(), problem: problem.trim(), urgency, proposedDeadline: deadline || null,
        tasks: tasks.filter((t) => t.title.trim()).map((t) => ({ title: t.title.trim(), effortHours: Number(t.effortHours) || null })),
      },
    }),
    onSuccess: (r) => { toast.ok('Recommendation created.'); qc.invalidateQueries({ queryKey: ['decisions'] }); onClose(); navigate(`/app/decisions/${r.id}`) },
    onError: (e) => { if (e instanceof ApiError && Object.keys(e.fieldErrors).length) setErrors(e.fieldErrors); else toast.error(errorText(e, 'Could not create it.')) },
  })
  const err = (k: string) => errors[k]?.[0]
  return (
    <Dialog open onOpenChange={(o) => !o && onClose()} wide title="New recommendation" description="Record a recommendation of your own. It goes through the same decision, approval and execution steps as detected ones.">
      <form className="stack" onSubmit={(e) => { e.preventDefault(); setErrors({}); create.mutate() }}>
        <Field label="Title" htmlFor="mr-t" error={err('title')}><Input id="mr-t" value={title} onChange={(e) => setTitle(e.target.value)} maxLength={300} required invalid={!!err('title')} /></Field>
        <Field label="Problem" htmlFor="mr-p" error={err('problem')} hint="What is wrong, and how do you know?"><Textarea id="mr-p" rows={3} value={problem} onChange={(e) => setProblem(e.target.value)} maxLength={4000} required /></Field>
        <div className="form-row">
          <Field label="Urgency" htmlFor="mr-u"><Select id="mr-u" value={urgency} onChange={(e) => setUrgency(e.target.value)}>{['low', 'medium', 'high', 'critical'].map((u) => <option key={u}>{u}</option>)}</Select></Field>
          <Field label="Proposed deadline (optional)" htmlFor="mr-d"><Input id="mr-d" type="date" value={deadline} onChange={(e) => setDeadline(e.target.value)} /></Field>
        </div>
        <fieldset className="task-fieldset">
          <legend className="field-label">Proposed tasks</legend>
          {tasks.map((t, i) => (
            <div key={i} className="task-draft-row">
              <Input aria-label={`Task ${i + 1} title`} placeholder="Task title" value={t.title} invalid={!!err(`tasks[${i}].title`)}
                onChange={(e) => setTasks(tasks.map((x, j) => j === i ? { ...x, title: e.target.value } : x))} />
              <Input aria-label={`Task ${i + 1} effort in hours`} type="number" min={0.5} max={400} step={0.5} value={t.effortHours}
                onChange={(e) => setTasks(tasks.map((x, j) => j === i ? { ...x, effortHours: e.target.value } : x))} />
              <Button type="button" variant="ghost" icon size="sm" aria-label={`Remove task ${i + 1}`} disabled={tasks.length === 1} onClick={() => setTasks(tasks.filter((_, j) => j !== i))}><Trash2 /></Button>
            </div>
          ))}
          {err('tasks') && <span className="field-error">{err('tasks')}</span>}
          <Button type="button" size="sm" onClick={() => setTasks([...tasks, { title: '', effortHours: '2' }])} disabled={tasks.length >= 20}><Plus />Add task</Button>
          <span className="field-hint">Effort in hours. Tasks without a title are ignored.</span>
        </fieldset>
        <Callout>This only records the recommendation. Nothing is created in Jira, GitHub or Google Calendar until a plan is approved and executed.</Callout>
        <div className="stack-actions">
          <Button type="submit" variant="primary" loading={create.isPending}><Plus />Create</Button>
          <Button type="button" variant="ghost" onClick={onClose}>Cancel</Button>
        </div>
      </form>
    </Dialog>
  )
}

