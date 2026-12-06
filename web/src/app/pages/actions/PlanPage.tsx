import { useEffect, useState } from 'react'
import { Link, useParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import {
  ArrowLeft, CalendarClock, CalendarPlus, Check, CircleSlash, ExternalLink, ListChecks, Pencil, Play, Plus, RefreshCw, Send, ShieldCheck, Trash2, Undo2, Wand2,
} from 'lucide-react'
import { api, ApiError } from '../../../lib/api'
import { useAuth, useCan } from '../../../lib/auth'
import { dateTime, humanizeAction, relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import {
  Permission, type ActionTargets, type ActionTaskDto, type BookingDto, type ExecutionSummary, type PlanDetail, type RefreshSummary,
} from '../../../lib/types'
import { Badge, Button, Callout, Dialog, EmptyState, ErrorState, Field, Input, PermissionDenied, Select, SkeletonRows, Textarea, Tip } from '../../../components/ui'
import { errorText } from '../knowledge/shared'
import { PersonPicker, PlanStatusBadge, RecStatusBadge, TaskStateBadge, dateOnly, hours, timeRange } from '../decisions/shared'

const DAYS = ['Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat', 'Sun']
const CONNECTOR: Record<string, string> = { jira: 'Jira', github: 'GitHub', 'google-calendar': 'Google Calendar' }
type FieldErrors = Record<string, string[]>
const fieldErrors = (e: unknown) => (e instanceof ApiError ? e.fieldErrors : {})

export function PlanPage() {
  const { id = '' } = useParams()
  const canRead = useCan(Permission.DataRead)
  const me = useAuth((s) => s.session?.user.displayName)
  const qc = useQueryClient()
  const key = ['actions', 'plan', id]
  const q = useQuery({
    queryKey: key, queryFn: () => api<PlanDetail>(`/api/actions/plans/${id}`), enabled: canRead,
    refetchInterval: (query) => (query.state.data?.plan.status === 'executing' ? 3000 : false),
  })
  useEffect(() => { document.title = `${q.data?.plan.title ?? 'Action plan'} · PRUDENCE` }, [q.data?.plan.title])
  const [dialog, setDialog] = useState<null | { kind: 'settings' } | { kind: 'task'; task: ActionTaskDto | null } | { kind: 'executed-task'; task: ActionTaskDto }
    | { kind: 'booking'; booking: BookingDto | null } | { kind: 'note'; action: 'approve' | 'return' | 'cancel' } | { kind: 'execute' }>(null)

  const apply = (d: PlanDetail) => { qc.setQueryData(key, d); qc.invalidateQueries({ queryKey: ['actions', 'plans'] }); qc.invalidateQueries({ queryKey: ['overview'] }) }
  const act = useMutation({
    mutationFn: ({ path, body, method = 'POST' }: { path: string; body?: unknown; method?: string; ok: string }) => api<PlanDetail>(`/api/actions/plans/${id}${path}`, { method, body }),
    onSuccess: (d, v) => { apply(d); toast.ok(v.ok) },
    onError: (e) => toast.error(errorText(e, 'That did not work.')),
  })
  const suggest = useMutation({
    mutationFn: (overwriteManual: boolean) => api<{ notes: string[]; plan: PlanDetail }>(`/api/actions/plans/${id}/suggest-deadlines`, { method: 'POST', body: { overwriteManual } }),
    onSuccess: (r) => { apply(r.plan); toast.ok(r.notes[0] ?? 'Deadlines suggested.') },
    onError: (e) => toast.error(errorText(e, 'Could not suggest deadlines.')),
  })
  const refresh = useMutation({
    mutationFn: () => api<{ summary: RefreshSummary; plan: PlanDetail }>(`/api/actions/plans/${id}/refresh`, { method: 'POST' }),
    onSuccess: (r) => {
      apply(r.plan)
      const s = r.summary
      toast.ok(`Checked ${s.checked} task(s): ${s.done} done, ${s.reopened} reopened, ${s.cancelled} cancelled${s.errors ? `, ${s.errors} could not be read` : ''}.${s.planCompleted ? ' The plan is complete.' : ''}`)
      qc.invalidateQueries({ queryKey: ['decisions'] })
    },
    onError: (e) => toast.error(errorText(e, 'Could not refresh.')),
  })

  if (!canRead) return <div className="page-inner"><div className="panel"><PermissionDenied what="Action plans require the data.read permission." /></div></div>
  if (q.isPending) return <div className="page-inner"><div className="panel"><SkeletonRows rows={10} /></div></div>
  if (q.isError) {
    const notFound = q.error instanceof ApiError && q.error.status === 404
    return (
      <div className="page-inner"><div className="panel">{notFound
        ? <EmptyState icon={<ListChecks />} title="Action plan not found" action={<Link className="btn" to="/app/action-center">All plans</Link>}>It may belong to another organization.</EmptyState>
        : <ErrorState error={q.error} onRetry={() => q.refetch()} />}</div></div>
    )
  }
  const d = q.data
  const { plan: p, can } = d
  const running = p.status === 'active' || p.status === 'attention'
  const taskTitle = (tid: string) => d.tasks.find((t) => t.id === tid)?.title ?? 'removed task'

  return (
    <div className="page-inner">
      <Link className="back-link" to="/app/action-center"><ArrowLeft size={14} aria-hidden />Action Center</Link>
      <header className="page-head">
        <div>
          <p className="eyebrow"><ListChecks aria-hidden />Action plan · version {p.version}</p>
          <h1 className="display page-title">{p.title}</h1>
          <div className="badge-row">
            <PlanStatusBadge status={p.status} />
            {d.recommendation && <span>For <Link to={`/app/decisions/${d.recommendation.id}`}>{d.recommendation.title}</Link> <RecStatusBadge status={d.recommendation.status} /></span>}
            <span className="subtle" title={dateTime(p.updatedAt)}>updated {relativeTime(p.updatedAt)}</span>
          </div>
        </div>
        <div className="page-actions">
          {can.submit && <Button variant="primary" onClick={() => act.mutate({ path: '/submit', ok: 'Submitted for approval.' })} loading={act.isPending && act.variables?.path === '/submit'}><Send />Submit for approval</Button>}
          {can.approve && <Button variant="primary" onClick={() => setDialog({ kind: 'note', action: 'approve' })}><ShieldCheck />Approve</Button>}
          {(p.status === 'pending_approval' || p.status === 'approved') && can.edit && <Button onClick={() => setDialog({ kind: 'note', action: 'return' })}><Undo2 />Return to draft</Button>}
          {can.execute && <Button variant="primary" onClick={() => setDialog({ kind: 'execute' })}><Play />{p.status === 'approved' ? 'Execute' : 'Retry execution'}</Button>}
          {can.refresh && <Button onClick={() => refresh.mutate()} loading={refresh.isPending}><RefreshCw />Check status</Button>}
          {can.cancel && <Button variant="ghost" onClick={() => setDialog({ kind: 'note', action: 'cancel' })}><CircleSlash />Cancel plan</Button>}
        </div>
      </header>

      <ApprovalCallout d={d} />
      {d.warnings.length > 0 && p.status !== 'completed' && p.status !== 'cancelled' && (
        <Callout tone="warn"><ul className="plain-list">{d.warnings.map((w) => <li key={w}>{w}</li>)}</ul></Callout>
      )}

      <section className="panel" style={{ marginTop: 'var(--s-4)' }}>
        <div className="panel-head">
          <h2 className="panel-title">Tasks</h2>
          {can.edit && (
            <div className="row-actions">
              <Tip label="Orders tasks by dependency and priority and fits effort into each owner’s working hours, using Google Calendar free/busy when connected.">
                <Button size="sm" onClick={() => suggest.mutate(false)} loading={suggest.isPending}><Wand2 />Suggest deadlines</Button>
              </Tip>
              <Button size="sm" onClick={() => setDialog({ kind: 'task', task: null })} disabled={d.tasks.length >= 30}><Plus />Add task</Button>
            </div>
          )}
        </div>
        {d.tasks.length === 0 ? (
          <EmptyState icon={<ListChecks />} title="No tasks" action={can.edit ? <Button size="sm" onClick={() => setDialog({ kind: 'task', task: null })}><Plus />Add task</Button> : undefined}>A plan needs at least one task before it can be submitted.</EmptyState>
        ) : (
          <div className="table-wrap">
            <table className="table">
              <thead><tr><th>#</th><th>Task</th><th>Owner</th><th>Due</th><th>Where</th><th>Status</th><th><span className="sr-only">Actions</span></th></tr></thead>
              <tbody>
                {d.tasks.map((t, i) => (
                  <tr key={t.id}>
                    <td className="num">{i + 1}</td>
                    <td>
                      <strong>{t.title}</strong> <span className="subtle">{hours(t.effortHours)} · {t.priority}</span>
                      {t.completionCriteria && <div className="subtle">Done when: {t.completionCriteria}</div>}
                      {t.dependsOn.length > 0 && <div className="subtle">After: {t.dependsOn.map(taskTitle).join(', ')}</div>}
                      {t.lastError && <div className="field-error">{t.lastError}</div>}
                    </td>
                    <td>{t.ownerName ?? <span className="subtle">none</span>}{t.ownerBasis && <div className="subtle">{t.ownerBasis}</div>}{t.externalAssignee && t.externalAssignee !== t.ownerName && <div className="subtle">in {CONNECTOR[t.targetConnector ?? ''] ?? 'system'}: {t.externalAssignee}</div>}</td>
                    <td>
                      {dateOnly(t.externalDue ?? t.due)}
                      {t.overdue && <> <Badge tone="danger">overdue</Badge></>}
                      {t.dueExplanation && <div className="subtle">{t.dueBasis === 'suggested' ? 'Suggested: ' : ''}{t.dueExplanation}</div>}
                    </td>
                    <td>
                      {t.targetInstallationId ? <>{CONNECTOR[t.targetConnector ?? ''] ?? t.targetConnector} · {t.targetContainer}<div className="subtle">{t.target}</div></> : <span className="subtle">PRUDENCE only</span>}
                    </td>
                    <td>
                      <TaskStateBadge state={t.state} />
                      {t.externalUrl && <div><a href={t.externalUrl} target="_blank" rel="noreferrer noopener">{t.externalKey ?? 'open'} <ExternalLink size={12} aria-hidden /></a></div>}
                      {t.externalStatus && <div className="subtle">{t.externalStatus}</div>}
                      {t.verifiedBy && <div className="subtle">verified {t.verifiedBy === 'manual' ? `by ${t.verifiedByUser ?? 'a person'}` : `in ${CONNECTOR[t.verifiedBy] ?? t.verifiedBy}`}</div>}
                    </td>
                    <td className="row-actions">
                      {can.edit && <>
                        <Button size="sm" variant="ghost" icon aria-label={`Edit ${t.title}`} onClick={() => setDialog({ kind: 'task', task: t })}><Pencil /></Button>
                        <Button size="sm" variant="ghost" icon aria-label={`Remove ${t.title}`} onClick={() => act.mutate({ path: `/tasks/${t.id}`, method: 'DELETE', ok: 'Task removed.' })}><Trash2 /></Button>
                      </>}
                      {can.changeExecuted && running && t.state === 'created' && <Button size="sm" variant="ghost" icon aria-label={`Change ${t.title}`} onClick={() => setDialog({ kind: 'executed-task', task: t })}><Pencil /></Button>}
                      {can.changeExecuted && running && t.state === 'created' && !t.externalKey && (
                        <Button size="sm" onClick={() => act.mutate({ path: `/tasks/${t.id}/complete`, body: {}, ok: 'Marked done.' })}><Check />Done</Button>
                      )}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </section>

      <div className="grid-2" style={{ marginTop: 'var(--s-4)' }}>
        <BookingsPanel d={d} onAdd={() => setDialog({ kind: 'booking', booking: null })} onEdit={(b) => setDialog({ kind: 'booking', booking: b })}
          onRemove={(b) => act.mutate({ path: `/bookings/${b.id}`, method: 'DELETE', ok: b.state === 'scheduled' ? 'Event cancelled in Google Calendar.' : 'Event removed.' })}
          onUseSlot={(b, start) => act.mutate({ path: `/bookings/${b.id}`, method: 'PUT', body: { start }, ok: b.state === 'scheduled' ? 'Event moved in Google Calendar.' : 'Time changed.' })} />
        <section className="panel">
          <div className="panel-head">
            <h2 className="panel-title">Settings</h2>
            {can.edit && <Button size="sm" variant="ghost" onClick={() => setDialog({ kind: 'settings' })}><Pencil />Edit</Button>}
          </div>
          <div className="panel-body">
            {p.goal && <p className="prose">{p.goal}</p>}
            <dl className="kv kv-2">
              <div><dt>Start</dt><dd>{dateOnly(p.startDate)}</dd></div>
              <div><dt>Deadline</dt><dd>{dateOnly(p.deadline)}</dd></div>
              <div><dt>Time zone</dt><dd>{p.timeZone}</dd></div>
              <div><dt>Working days</dt><dd>{p.workingDays.map((x) => DAYS[x - 1]).join(', ')}</dd></div>
              <div><dt>Working hours</dt><dd>{p.workdayStartHour}:00–{p.workdayEndHour}:00</dd></div>
              <div><dt>Focus hours per day</dt><dd>{p.hoursPerDay} h</dd></div>
              <div><dt>Created</dt><dd>{p.createdBy ?? '—'} · {dateTime(p.createdAt)}</dd></div>
              {p.executedAt && <div><dt>Executed</dt><dd>{p.executedBy ?? '—'} · {dateTime(p.executedAt)}</dd></div>}
              {p.lastCheckedAt && <div><dt>Status checked</dt><dd title={dateTime(p.lastCheckedAt)}>{relativeTime(p.lastCheckedAt)}</dd></div>}
              {p.completedAt && <div><dt>Completed</dt><dd>{dateTime(p.completedAt)}</dd></div>}
            </dl>
          </div>
        </section>
      </div>

      <div className="grid-2" style={{ marginTop: 'var(--s-4)' }}>
        <section className="panel">
          <div className="panel-head"><h2 className="panel-title">Executions</h2><span className="subtle">every call to another system</span></div>
          {d.executions.length === 0 ? <div className="panel-body subtle">Nothing has been sent to another system yet.</div> : (
            <div className="table-wrap">
              <table className="table table-compact">
                <thead><tr><th>When</th><th>Operation</th><th>Result</th></tr></thead>
                <tbody>
                  {d.executions.map((e) => (
                    <tr key={e.id}>
                      <td title={dateTime(e.startedAt)}>{relativeTime(e.startedAt)}<div className="subtle">{e.executedBy ?? 'system'}{e.approvedBy ? ` · approved by ${e.approvedBy}` : ''}</div></td>
                      <td>{e.operation}{e.connector && <div className="subtle">{CONNECTOR[e.connector] ?? e.connector}{e.target ? ` · ${e.target}` : ''}</div>}</td>
                      <td><Badge tone={e.status === 'succeeded' ? 'ok' : e.status === 'failed' ? 'danger' : e.status === 'reused' ? 'info' : undefined}>{e.status === 'reused' ? 'found existing' : e.status}</Badge>{e.error && <div className="field-error">{e.error}</div>}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </section>
        <section className="panel">
          <div className="panel-head"><h2 className="panel-title">History</h2><span className="subtle">from the audit log</span></div>
          <div className="panel-body">
            {d.history.length === 0 ? <p className="subtle">No history.</p> : (
              <ol className="activity-list">
                {d.history.map((h, i) => (
                  <li key={i}><div><strong>{humanizeAction(h.action)}</strong><span className="subtle"> · {h.user ?? 'system'} · <span title={dateTime(h.occurredAt)}>{relativeTime(h.occurredAt)}</span></span></div><p className="prose subtle">{h.summary}</p></li>
                ))}
              </ol>
            )}
          </div>
        </section>
      </div>

      {dialog?.kind === 'settings' && <SettingsDialog d={d} onClose={() => setDialog(null)} onSaved={apply} />}
      {dialog?.kind === 'task' && <TaskDialog d={d} task={dialog.task} onClose={() => setDialog(null)} onSaved={apply} />}
      {dialog?.kind === 'executed-task' && <ExecutedTaskDialog planId={id} task={dialog.task} onClose={() => setDialog(null)} onSaved={apply} />}
      {dialog?.kind === 'booking' && <BookingDialog d={d} booking={dialog.booking} onClose={() => setDialog(null)} onSaved={apply} />}
      {dialog?.kind === 'note' && <NoteDialog planId={id} action={dialog.action} selfSubmitted={!!me && d.plan.submittedBy === me} onClose={() => setDialog(null)} onSaved={(x) => { if (x) apply(x); else { q.refetch(); qc.invalidateQueries({ queryKey: ['actions', 'plans'] }); qc.invalidateQueries({ queryKey: ['decisions'] }) } }} />}
      {dialog?.kind === 'execute' && <ExecuteDialog d={d} onClose={() => setDialog(null)} onDone={(x) => { apply(x); qc.invalidateQueries({ queryKey: ['calendar'] }) }} />}
    </div>
  )
}

function ApprovalCallout({ d }: { d: PlanDetail }) {
  const p = d.plan
  if (p.status === 'draft' && p.approvalNote) return <Callout tone="warn">Returned to draft: {p.approvalNote}</Callout>
  if (p.status === 'draft') return <Callout>Draft. Edit tasks, owners, deadlines and calendar time, then submit it for approval. Nothing is created in other systems until an approved plan is executed.</Callout>
  if (p.status === 'pending_approval') return <Callout tone="warn">Submitted by {p.submittedBy ?? 'someone'} {relativeTime(p.submittedAt)} (version {p.version}). Any change returns it to draft.</Callout>
  if (p.status === 'approved') return (
    <Callout tone="ok">
      Version {p.approvedVersion} approved by {p.approvedBy ?? 'someone'} {relativeTime(p.approvedAt)}{p.approvalNote ? `: “${p.approvalNote}”` : '.'}
      {p.selfApproved && <> <Badge tone="warn" title="The person who submitted the plan also approved it.">self-approved</Badge></>} Ready to execute.
    </Callout>
  )
  if (p.status === 'attention') return <Callout tone="warn">Some tasks or events failed or need checking. Fix the cause shown on each, then retry execution; tasks that already exist are found by their marker and never created twice.</Callout>
  if (p.status === 'cancelled') return <Callout>Cancelled{p.approvalNote ? `: ${p.approvalNote}` : '.'} Tasks already created stay in their systems.</Callout>
  if (p.status === 'completed') return <Callout tone="ok">Completed {relativeTime(p.completedAt)}: every task is verified done or cancelled.</Callout>
  return null
}

function BookingsPanel({ d, onAdd, onEdit, onRemove, onUseSlot }: {
  d: PlanDetail; onAdd: () => void; onEdit: (b: BookingDto) => void; onRemove: (b: BookingDto) => void; onUseSlot: (b: BookingDto, start: string) => void
}) {
  const canChange = d.can.edit || d.can.changeExecuted
  const open = d.plan.status !== 'completed' && d.plan.status !== 'cancelled'
  const list = d.bookings.filter((x) => x.booking.state !== 'cancelled')
  return (
    <section className="panel">
      <div className="panel-head">
        <h2 className="panel-title"><CalendarClock aria-hidden />Calendar time</h2>
        {canChange && open && <Button size="sm" onClick={onAdd}><CalendarPlus />Add event</Button>}
      </div>
      <div className="panel-body">
        {list.length === 0 ? <p className="subtle">No calendar events. Add focus time for a task or a follow-up checkpoint; it is booked in Google Calendar when the plan is executed.</p> : (
          <ul className="booking-list">
            {list.map(({ booking: b, calendar }) => (
              <li key={b.id}>
                <div className="booking-head">
                  <div>
                    <strong>{b.title}</strong> <Badge tone={b.state === 'scheduled' ? 'ok' : b.state === 'failed' ? 'danger' : undefined}>{b.state}</Badge>
                    <div className="subtle">{timeRange(b.start, b.end)}{b.occurrences > 1 ? ` · weekly ×${b.occurrences}` : ''} · {calendar ?? 'no calendar'}{b.attendees.length ? ` · ${b.attendees.length} attendee(s)` : ''}</div>
                  </div>
                  {canChange && (b.state !== 'scheduled' || d.can.changeExecuted) && (
                    <div className="row-actions">
                      <Button size="sm" variant="ghost" icon aria-label={`Edit ${b.title}`} onClick={() => onEdit(b)}><Pencil /></Button>
                      <Button size="sm" variant="ghost" icon aria-label={b.state === 'scheduled' ? `Cancel ${b.title} in Google Calendar` : `Remove ${b.title}`} onClick={() => onRemove(b)}><Trash2 /></Button>
                    </div>
                  )}
                </div>
                <div className="badge-row">
                  {b.availability === 'measured'
                    ? (b.conflicts?.length ? <Badge tone="warn">overlaps {b.conflicts.length} busy period(s)</Badge> : <Badge tone="ok">free (measured)</Badge>)
                    : <Badge title="Free/busy could not be read; the time was not checked.">availability unknown</Badge>}
                  {b.externalUrl && <a href={b.externalUrl} target="_blank" rel="noreferrer noopener">open in Google Calendar <ExternalLink size={12} aria-hidden /></a>}
                </div>
                {b.lastError && <div className="subtle">{b.lastError}</div>}
                {b.rescheduleReason && <div className="subtle">{b.rescheduleReason}</div>}
                {!!b.alternatives?.length && canChange && (b.state !== 'scheduled' || d.can.changeExecuted) && (
                  <div className="slot-row">
                    <span className="subtle">Free alternatives:</span>
                    {b.alternatives.map((s) => <Button key={s.start} size="sm" variant="ghost" onClick={() => onUseSlot(b, s.start)}>{timeRange(s.start, s.end)}</Button>)}
                  </div>
                )}
              </li>
            ))}
          </ul>
        )}
      </div>
    </section>
  )
}

function SettingsDialog({ d, onClose, onSaved }: { d: PlanDetail; onClose: () => void; onSaved: (x: PlanDetail) => void }) {
  const p = d.plan
  const [f, setF] = useState({ title: p.title, goal: p.goal, startDate: p.startDate, deadline: p.deadline ?? '', timeZone: p.timeZone, hoursPerDay: String(p.hoursPerDay), start: String(p.workdayStartHour), end: String(p.workdayEndHour) })
  const [days, setDays] = useState<number[]>(p.workingDays)
  const [errors, setErrors] = useState<FieldErrors>({})
  const m = useMutation({
    mutationFn: () => api<PlanDetail>(`/api/actions/plans/${p.id}`, {
      method: 'PUT',
      body: {
        title: f.title, goal: f.goal, startDate: f.startDate, deadline: f.deadline || null, clearDeadline: !f.deadline, timeZone: f.timeZone,
        hoursPerDay: Number(f.hoursPerDay), workingDays: days, workdayStartHour: Number(f.start), workdayEndHour: Number(f.end),
      },
    }),
    onSuccess: (x) => { onSaved(x); toast.ok('Plan updated.'); onClose() },
    onError: (e) => { setErrors(fieldErrors(e)); if (!Object.keys(fieldErrors(e)).length) toast.error(errorText(e, 'Could not save.')) },
  })
  const err = (k: string) => errors[k]?.[0]
  return (
    <Dialog open onOpenChange={(o) => !o && onClose()} wide title="Plan settings" description={p.status !== 'draft' ? 'Saving returns the plan to draft; it must be approved again.' : undefined}>
      <form className="stack" onSubmit={(e) => { e.preventDefault(); setErrors({}); m.mutate() }}>
        <Field label="Title" htmlFor="ps-t" error={err('title')}><Input id="ps-t" value={f.title} onChange={(e) => setF({ ...f, title: e.target.value })} maxLength={300} /></Field>
        <Field label="Goal" htmlFor="ps-g" error={err('goal')}><Textarea id="ps-g" rows={2} value={f.goal} onChange={(e) => setF({ ...f, goal: e.target.value })} maxLength={2000} /></Field>
        <div className="form-row">
          <Field label="Start" htmlFor="ps-s" error={err('startDate')}><Input id="ps-s" type="date" value={f.startDate} onChange={(e) => setF({ ...f, startDate: e.target.value })} required /></Field>
          <Field label="Deadline" htmlFor="ps-d" error={err('deadline')}><Input id="ps-d" type="date" value={f.deadline} onChange={(e) => setF({ ...f, deadline: e.target.value })} /></Field>
          <Field label="Time zone" htmlFor="ps-z" error={err('timeZone')} hint="IANA name, e.g. Europe/Berlin"><Input id="ps-z" value={f.timeZone} onChange={(e) => setF({ ...f, timeZone: e.target.value })} /></Field>
        </div>
        <fieldset className="task-fieldset">
          <legend className="field-label">Working days</legend>
          <div className="day-picks">
            {DAYS.map((name, i) => (
              <label key={name} className="check-inline"><input type="checkbox" checked={days.includes(i + 1)} onChange={(e) => setDays(e.target.checked ? [...days, i + 1].sort() : days.filter((x) => x !== i + 1))} />{name}</label>
            ))}
          </div>
          {err('workingDays') && <span className="field-error">{err('workingDays')}</span>}
        </fieldset>
        <div className="form-row">
          <Field label="Day starts (hour)" htmlFor="ps-ws" error={err('workdayStartHour')}><Input id="ps-ws" type="number" min={0} max={22} value={f.start} onChange={(e) => setF({ ...f, start: e.target.value })} /></Field>
          <Field label="Day ends (hour)" htmlFor="ps-we" error={err('workdayEndHour')}><Input id="ps-we" type="number" min={1} max={24} value={f.end} onChange={(e) => setF({ ...f, end: e.target.value })} /></Field>
          <Field label="Focus hours per day" htmlFor="ps-h" error={err('hoursPerDay')} hint="Per owner, for deadline suggestions"><Input id="ps-h" type="number" min={0.5} max={12} step={0.5} value={f.hoursPerDay} onChange={(e) => setF({ ...f, hoursPerDay: e.target.value })} /></Field>
        </div>
        <div className="stack-actions">
          <Button type="submit" variant="primary" loading={m.isPending}>Save</Button>
          <Button type="button" variant="ghost" onClick={onClose}>Cancel</Button>
        </div>
      </form>
    </Dialog>
  )
}

function TaskDialog({ d, task, onClose, onSaved }: { d: PlanDetail; task: ActionTaskDto | null; onClose: () => void; onSaved: (x: PlanDetail) => void }) {
  const targets = useQuery({ queryKey: ['actions', 'targets'], queryFn: () => api<ActionTargets>('/api/actions/targets') })
  const [f, setF] = useState({
    title: task?.title ?? '', description: task?.description ?? '', criteria: task?.completionCriteria ?? '', priority: task?.priority ?? 'medium',
    effort: String(task?.effortHours ?? 2), due: task?.due ?? '', inst: task?.targetInstallationId ?? '', container: task?.targetContainerId ?? '',
  })
  const [deps, setDeps] = useState<string[]>(task?.dependsOn ?? [])
  const [owner, setOwner] = useState<{ id: string; name: string } | null>(task?.ownerPersonId ? { id: task.ownerPersonId, name: task.ownerName ?? '' } : null)
  const [errors, setErrors] = useState<FieldErrors>({})
  const target = targets.data?.tasks.find((t) => t.installationId === f.inst)
  const m = useMutation({
    mutationFn: () => api<PlanDetail>(`/api/actions/plans/${d.plan.id}/tasks${task ? `/${task.id}` : ''}`, {
      method: task ? 'PUT' : 'POST',
      body: {
        title: f.title, description: f.description, completionCriteria: f.criteria, priority: f.priority, effortHours: Number(f.effort) || null, dependsOn: deps,
        ownerPersonId: owner?.id ?? null, clearOwner: !owner, due: f.due || null, clearDue: !f.due,
        targetInstallationId: f.inst || null, targetContainerId: f.inst ? f.container || null : null, clearTarget: !f.inst,
      },
    }),
    onSuccess: (x) => { onSaved(x); toast.ok(task ? 'Task updated.' : 'Task added.'); onClose() },
    onError: (e) => { setErrors(fieldErrors(e)); if (!Object.keys(fieldErrors(e)).length) toast.error(errorText(e, 'Could not save.')) },
  })
  const err = (k: string) => errors[k]?.[0]
  const others = d.tasks.filter((t) => t.id !== task?.id)
  return (
    <Dialog open onOpenChange={(o) => !o && onClose()} wide title={task ? 'Edit task' : 'Add task'} description={d.plan.status !== 'draft' ? 'Saving returns the plan to draft; it must be approved again.' : undefined}>
      <form className="stack" onSubmit={(e) => { e.preventDefault(); setErrors({}); m.mutate() }}>
        <Field label="Title" htmlFor="tk-t" error={err('title')}><Input id="tk-t" value={f.title} onChange={(e) => setF({ ...f, title: e.target.value })} maxLength={250} required /></Field>
        <Field label="Description" htmlFor="tk-d" error={err('description')}><Textarea id="tk-d" rows={3} value={f.description} onChange={(e) => setF({ ...f, description: e.target.value })} maxLength={8000} /></Field>
        <Field label="Completion criteria" htmlFor="tk-c" error={err('completionCriteria')}><Input id="tk-c" value={f.criteria} onChange={(e) => setF({ ...f, criteria: e.target.value })} maxLength={2000} placeholder="Done when…" /></Field>
        <div className="form-row">
          <Field label="Priority" htmlFor="tk-p"><Select id="tk-p" value={f.priority} onChange={(e) => setF({ ...f, priority: e.target.value as typeof f.priority })}><option>low</option><option>medium</option><option>high</option></Select></Field>
          <Field label="Effort (hours)" htmlFor="tk-e" error={err('effortHours')}><Input id="tk-e" type="number" min={0.5} max={400} step={0.5} value={f.effort} onChange={(e) => setF({ ...f, effort: e.target.value })} /></Field>
          <Field label="Due" htmlFor="tk-due" error={err('due')} hint="Leave empty and use “Suggest deadlines”"><Input id="tk-due" type="date" min={d.plan.startDate} value={f.due} onChange={(e) => setF({ ...f, due: e.target.value })} /></Field>
        </div>
        <Field label="Owner" htmlFor="tk-o" error={err('ownerPersonId')} hint="Assigned in Jira or GitHub only if the person has a linked account there."><PersonPicker id="tk-o" value={owner} onChange={setOwner} /></Field>
        <Field label="Create in" htmlFor="tk-i" error={err('targetInstallationId') ?? err('targetContainerId')}>
          {targets.isPending ? <SkeletonRows rows={1} /> : targets.isError ? <ErrorState error={targets.error} onRetry={() => targets.refetch()} /> : (
            <div className="form-row">
              <Select id="tk-i" value={f.inst} onChange={(e) => setF({ ...f, inst: e.target.value, container: '' })}>
                <option value="">PRUDENCE only (marked done by a person)</option>
                {targets.data.tasks.map((t) => <option key={t.installationId} value={t.installationId} disabled={!t.healthy}>{CONNECTOR[t.connector] ?? t.connector}: {t.name}{t.healthy ? '' : ' (not connected)'}</option>)}
              </Select>
              {target && (
                <Select aria-label={target.containerKind} value={f.container} onChange={(e) => setF({ ...f, container: e.target.value })} required>
                  <option value="">Choose a {target.containerKind}…</option>
                  {target.containers.map((c) => <option key={c.id} value={c.id}>{c.title} ({c.key})</option>)}
                </Select>
              )}
            </div>
          )}
        </Field>
        {target && target.containers.length === 0 && <Callout tone="warn">No {target.containerKind} of {target.name} is known yet. Sync the integration first.</Callout>}
        {target?.limitations.map((l) => <p key={l} className="subtle">{l}</p>)}
        {targets.data && targets.data.tasks.length === 0 && <p className="subtle">Connect Jira or GitHub in Integrations to create tasks there.</p>}
        {others.length > 0 && (
          <fieldset className="task-fieldset">
            <legend className="field-label">Starts after</legend>
            {others.map((o) => <label key={o.id} className="check-inline"><input type="checkbox" checked={deps.includes(o.id)} onChange={(e) => setDeps(e.target.checked ? [...deps, o.id] : deps.filter((x) => x !== o.id))} />{o.title}</label>)}
            {err('dependsOn') && <span className="field-error">{err('dependsOn')}</span>}
          </fieldset>
        )}
        <div className="stack-actions">
          <Button type="submit" variant="primary" loading={m.isPending}>{task ? 'Save' : 'Add task'}</Button>
          <Button type="button" variant="ghost" onClick={onClose}>Cancel</Button>
        </div>
      </form>
    </Dialog>
  )
}

function ExecutedTaskDialog({ planId, task, onClose, onSaved }: { planId: string; task: ActionTaskDto; onClose: () => void; onSaved: (x: PlanDetail) => void }) {
  const [title, setTitle] = useState(task.title)
  const [due, setDue] = useState(task.externalDue ?? task.due ?? '')
  const [owner, setOwner] = useState<{ id: string; name: string } | null>(task.ownerPersonId ? { id: task.ownerPersonId, name: task.ownerName ?? '' } : null)
  const [errors, setErrors] = useState<FieldErrors>({})
  const m = useMutation({
    mutationFn: () => api<PlanDetail>(`/api/actions/plans/${planId}/tasks/${task.id}`, {
      method: 'PUT',
      body: {
        title: title.trim() !== task.title ? title.trim() : null,
        ownerPersonId: owner && owner.id !== task.ownerPersonId ? owner.id : null,
        due: due && due !== (task.externalDue ?? task.due) ? due : null, clearDue: !due && !!(task.externalDue ?? task.due),
      },
    }),
    onSuccess: (x) => { onSaved(x); toast.ok(task.externalKey ? `Updated in ${CONNECTOR[task.targetConnector ?? ''] ?? 'the target system'}.` : 'Task updated.'); onClose() },
    onError: (e) => { setErrors(fieldErrors(e)); if (!Object.keys(fieldErrors(e)).length) toast.error(errorText(e, 'Could not save.')) },
  })
  return (
    <Dialog open onOpenChange={(o) => !o && onClose()} title="Change task" description={task.externalKey ? `The change is sent to ${CONNECTOR[task.targetConnector ?? ''] ?? 'its system'} (${task.externalKey}) right away and recorded in the audit log.` : 'This task is tracked in PRUDENCE only.'}>
      <form className="stack" onSubmit={(e) => { e.preventDefault(); setErrors({}); m.mutate() }}>
        <Field label="Title" htmlFor="xt-t" error={errors.title?.[0]}><Input id="xt-t" value={title} onChange={(e) => setTitle(e.target.value)} maxLength={250} /></Field>
        <Field label="Owner" htmlFor="xt-o" error={errors.ownerPersonId?.[0]}><PersonPicker id="xt-o" value={owner} onChange={setOwner} /></Field>
        <Field label="Due" htmlFor="xt-d"><Input id="xt-d" type="date" value={due} onChange={(e) => setDue(e.target.value)} /></Field>
        <div className="stack-actions">
          <Button type="submit" variant="primary" loading={m.isPending}>Save</Button>
          <Button type="button" variant="ghost" onClick={onClose}>Cancel</Button>
        </div>
      </form>
    </Dialog>
  )
}

const toLocalInput = (iso: string) => { const d = new Date(iso); const p = (n: number) => String(n).padStart(2, '0'); return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())}T${p(d.getHours())}:${p(d.getMinutes())}` }

function BookingDialog({ d, booking, onClose, onSaved }: { d: PlanDetail; booking: BookingDto | null; onClose: () => void; onSaved: (x: PlanDetail) => void }) {
  const targets = useQuery({ queryKey: ['actions', 'targets'], queryFn: () => api<ActionTargets>('/api/actions/targets') })
  const scheduled = booking?.state === 'scheduled'
  const [f, setF] = useState({
    taskId: booking?.taskId ?? '', kind: booking?.kind ?? 'focus', title: booking?.title ?? '', description: booking?.description ?? '',
    duration: booking ? String(Math.round((new Date(booking.end).getTime() - new Date(booking.start).getTime()) / 60000)) : '',
    start: booking ? toLocalInput(booking.start) : '', inst: booking?.installationId ?? '', calendarId: booking?.calendarId ?? 'primary',
    attendees: booking?.attendees.join(', ') ?? '', reminder: String(booking?.reminderMinutes ?? 10), occurrences: String(booking?.occurrences ?? 1), notify: booking?.notifyAttendees ?? false,
  })
  const [pickFree, setPickFree] = useState(!booking)
  const [errors, setErrors] = useState<FieldErrors>({})
  const writable = targets.data?.calendars ?? []
  useEffect(() => { if (!f.inst && writable.length) setF((x) => ({ ...x, inst: writable.find((c) => c.healthy)?.installationId ?? '' })) }, [writable, f.inst])
  const cal = writable.find((c) => c.installationId === f.inst)
  const m = useMutation({
    mutationFn: () => api<PlanDetail>(`/api/actions/plans/${d.plan.id}/bookings${booking ? `/${booking.id}` : ''}`, {
      method: booking ? 'PUT' : 'POST',
      body: {
        taskId: booking ? undefined : f.taskId || null, kind: booking ? undefined : f.kind, title: f.title.trim() || null, description: f.description.trim() || null,
        durationMinutes: f.duration ? Number(f.duration) : null, start: !pickFree && f.start ? new Date(f.start).toISOString() : null, pickFirstFree: pickFree,
        installationId: f.inst || null, calendarId: f.calendarId || null,
        attendees: f.attendees.split(/[,;\s]+/).map((a) => a.trim()).filter(Boolean), reminderMinutes: Number(f.reminder), occurrences: Number(f.occurrences), notifyAttendees: f.notify,
      },
    }),
    onSuccess: (x) => { onSaved(x); toast.ok(scheduled ? 'Moved in Google Calendar.' : booking ? 'Event updated.' : 'Event proposed. It is booked when the plan is executed.'); onClose() },
    onError: (e) => { setErrors(fieldErrors(e)); if (!Object.keys(fieldErrors(e)).length) toast.error(errorText(e, 'Could not save.')) },
  })
  const err = (k: string) => errors[k]?.[0]
  return (
    <Dialog open onOpenChange={(o) => !o && onClose()} wide title={booking ? 'Edit calendar event' : 'Add calendar event'}
      description={scheduled ? 'This event exists in Google Calendar; saving moves it there right away.' : 'Proposed events are checked against free/busy now and booked when the plan is executed.'}>
      <form className="stack" onSubmit={(e) => { e.preventDefault(); setErrors({}); m.mutate() }}>
        {!booking && (
          <div className="form-row">
            <Field label="Kind" htmlFor="bk-k" error={err('kind')}><Select id="bk-k" value={f.kind} onChange={(e) => setF({ ...f, kind: e.target.value as 'focus' | 'checkpoint' })}><option value="focus">Focus time</option><option value="checkpoint">Checkpoint meeting</option></Select></Field>
            <Field label="For task (optional)" htmlFor="bk-t" error={err('taskId')}>
              <Select id="bk-t" value={f.taskId} onChange={(e) => setF({ ...f, taskId: e.target.value })}><option value="">The whole plan</option>{d.tasks.map((t) => <option key={t.id} value={t.id}>{t.title}</option>)}</Select>
            </Field>
          </div>
        )}
        <Field label="Title (optional)" htmlFor="bk-ti" error={err('title')}><Input id="bk-ti" value={f.title} onChange={(e) => setF({ ...f, title: e.target.value })} maxLength={250} placeholder={f.taskId ? 'Focus: <task>' : `Follow-up: ${d.plan.title}`} /></Field>
        <div className="form-row">
          <Field label="Duration (minutes)" htmlFor="bk-du" error={err('durationMinutes')} hint="Empty: task effort (focus) or 30 min"><Input id="bk-du" type="number" min={15} max={480} step={15} value={f.duration} onChange={(e) => setF({ ...f, duration: e.target.value })} /></Field>
          <Field label="Start" htmlFor="bk-s" hint="Your browser’s local time">
            <Input id="bk-s" type="datetime-local" value={f.start} disabled={pickFree} onChange={(e) => setF({ ...f, start: e.target.value })} />
          </Field>
        </div>
        <label className="check-inline"><input type="checkbox" checked={pickFree} onChange={(e) => setPickFree(e.target.checked)} />Pick the first free slot within working hours{f.taskId ? ' before the task is due' : ''}</label>
        <Field label="Calendar" htmlFor="bk-c" error={err('installationId') ?? err('calendarId')}>
          {targets.isPending ? <SkeletonRows rows={1} /> : targets.isError ? <ErrorState error={targets.error} onRetry={() => targets.refetch()} /> : writable.length === 0 ? (
            <Callout tone="warn">No Google Calendar is connected. <Link to="/app/calendar">Connect one</Link> first.</Callout>
          ) : (
            <div className="form-row">
              <Select id="bk-c" value={f.inst} disabled={scheduled} onChange={(e) => setF({ ...f, inst: e.target.value, calendarId: 'primary' })}>
                {writable.map((c) => <option key={c.installationId} value={c.installationId}>{c.name}{c.healthy ? '' : ' (not connected)'}</option>)}
              </Select>
              {cal && cal.calendars.length > 0 && (
                <Select aria-label="Calendar in the account" value={f.calendarId} disabled={scheduled} onChange={(e) => setF({ ...f, calendarId: e.target.value })}>
                  <option value="primary">Primary calendar</option>
                  {cal.calendars.filter((c) => !c.primary).map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
                </Select>
              )}
            </div>
          )}
        </Field>
        {cal && !cal.canWrite && <Callout tone="warn">{cal.name} can read availability but cannot create events yet. Grant scheduling access on the <Link to="/app/calendar">Calendar</Link> page before executing.</Callout>}
        <Field label="Attendees (optional)" htmlFor="bk-a" error={err('attendees')} hint="E-mail addresses; their free/busy is checked when visible."><Input id="bk-a" value={f.attendees} onChange={(e) => setF({ ...f, attendees: e.target.value })} /></Field>
        <div className="form-row">
          <Field label="Reminder (minutes before)" htmlFor="bk-r" error={err('reminderMinutes')}><Input id="bk-r" type="number" min={0} max={10080} value={f.reminder} onChange={(e) => setF({ ...f, reminder: e.target.value })} /></Field>
          <Field label="Repeat weekly (times)" htmlFor="bk-o" error={err('occurrences')}><Input id="bk-o" type="number" min={1} max={12} value={f.occurrences} onChange={(e) => setF({ ...f, occurrences: e.target.value })} /></Field>
        </div>
        <label className="check-inline"><input type="checkbox" checked={f.notify} onChange={(e) => setF({ ...f, notify: e.target.checked })} />Send invitations to attendees</label>
        <div className="stack-actions">
          <Button type="submit" variant="primary" loading={m.isPending} disabled={!f.inst}>{booking ? 'Save' : 'Propose event'}</Button>
          <Button type="button" variant="ghost" onClick={onClose}>Cancel</Button>
        </div>
      </form>
    </Dialog>
  )
}

const NOTE: Record<'approve' | 'return' | 'cancel', { title: string; label: string; required: boolean; button: string; path: string; ok: string; desc: string }> = {
  approve: { title: 'Approve plan', label: 'Note (optional)', required: false, button: 'Approve', path: '/approve', ok: 'Approved. It can be executed now.', desc: 'You approve exactly this version. Any later change returns it to draft.' },
  return: { title: 'Return to draft', label: 'What should change?', required: true, button: 'Return to draft', path: '/return', ok: 'Returned to draft.', desc: 'The submitter is notified with your note.' },
  cancel: { title: 'Cancel plan', label: 'Why cancel?', required: true, button: 'Cancel plan', path: '/cancel', ok: 'Plan cancelled.', desc: 'Proposed calendar events are dropped. Tasks already created in Jira or GitHub are not deleted.' },
}

function NoteDialog({ planId, action, selfSubmitted, onClose, onSaved }: { planId: string; action: 'approve' | 'return' | 'cancel'; selfSubmitted: boolean; onClose: () => void; onSaved: (x: PlanDetail | null) => void }) {
  const cfg = NOTE[action]
  const [note, setNote] = useState('')
  const [error, setError] = useState<string | undefined>()
  const m = useMutation({
    mutationFn: () => api<PlanDetail | { id: string }>(`/api/actions/plans/${planId}${cfg.path}`, { method: 'POST', body: { note: note.trim() || null } }),
    onSuccess: (x) => { onSaved('plan' in x ? x : null); toast.ok(cfg.ok); onClose() },
    onError: (e) => { const f = fieldErrors(e).note?.[0]; setError(f); if (!f) toast.error(errorText(e, 'That did not work.')) },
  })
  return (
    <Dialog open onOpenChange={(o) => !o && onClose()} title={cfg.title} description={cfg.desc}>
      <form className="stack" onSubmit={(e) => { e.preventDefault(); m.mutate() }}>
        {action === 'approve' && selfSubmitted && <Callout tone="warn">You submitted this plan yourself. The approval is allowed, but it is recorded and shown as a self-approval.</Callout>}
        <Field label={cfg.label} htmlFor="nt" error={error}><Textarea id="nt" rows={3} value={note} onChange={(e) => setNote(e.target.value)} maxLength={2000} required={cfg.required} /></Field>
        <div className="stack-actions">
          <Button type="submit" variant={action === 'cancel' ? 'danger' : 'primary'} loading={m.isPending}>{cfg.button}</Button>
          <Button type="button" variant="ghost" onClick={onClose}>Back</Button>
        </div>
      </form>
    </Dialog>
  )
}

function ExecuteDialog({ d, onClose, onDone }: { d: PlanDetail; onClose: () => void; onDone: (x: PlanDetail) => void }) {
  const pending = d.tasks.filter((t) => t.state === 'planned' || t.state === 'failed' || t.state === 'creating')
  const groups = new Map<string, number>()
  for (const t of pending) { const k = t.targetInstallationId ? `${CONNECTOR[t.targetConnector ?? ''] ?? t.targetConnector} · ${t.targetContainer}` : 'PRUDENCE only'; groups.set(k, (groups.get(k) ?? 0) + 1) }
  const events = d.bookings.filter((b) => b.booking.state === 'proposed' || b.booking.state === 'failed')
  const [result, setResult] = useState<ExecutionSummary | null>(null)
  const m = useMutation({
    mutationFn: () => api<{ summary: ExecutionSummary; plan: PlanDetail }>(`/api/actions/plans/${d.plan.id}/execute`, { method: 'POST' }),
    onSuccess: (r) => { onDone(r.plan); setResult(r.summary) },
    onError: (e) => toast.error(errorText(e, 'Execution failed.')),
  })
  return (
    <Dialog open onOpenChange={(o) => !o && !m.isPending && onClose()} title={result ? 'Execution finished' : 'Execute plan'}
      description={result ? undefined : `Executes version ${d.plan.approvedVersion ?? d.plan.version}${d.plan.approvedBy ? `, approved by ${d.plan.approvedBy}` : ''}. Every call is logged.`}>
      {result ? (
        <div className="stack">
          <ul className="plain-list">
            <li>{result.created} task(s) created{result.reused ? `, ${result.reused} found from an earlier attempt` : ''}</li>
            <li>{result.tracked} task(s) tracked in PRUDENCE only</li>
            <li>{result.events} calendar event(s) booked</li>
            {result.failed + result.eventsFailed > 0 && <li className="field-error">{result.failed} task(s) and {result.eventsFailed} event(s) failed: see the errors on the plan and retry.</li>}
          </ul>
          <div className="stack-actions"><Button variant="primary" onClick={onClose}>Close</Button></div>
        </div>
      ) : (
        <div className="stack">
          {pending.length > 0 && <div><div className="field-label">Tasks</div><ul className="plain-list">{[...groups].map(([k, n]) => <li key={k}>{n} in {k}</li>)}</ul></div>}
          {events.length > 0 && <div><div className="field-label">Calendar</div><ul className="plain-list"><li>{events.length} event(s) in Google Calendar</li></ul></div>}
          {pending.length === 0 && events.length === 0 && <p className="subtle">Nothing is waiting to be created.</p>}
          <Callout>Tasks are marked with a PRUDENCE label so a retry never creates duplicates. Afterwards, task status is read from Jira and GitHub; a calendar event never marks a task done.</Callout>
          <div className="stack-actions">
            <Button variant="primary" onClick={() => m.mutate()} loading={m.isPending}><Play />Execute now</Button>
            <Button variant="ghost" onClick={onClose} disabled={m.isPending}>Cancel</Button>
          </div>
        </div>
      )}
    </Dialog>
  )
}
