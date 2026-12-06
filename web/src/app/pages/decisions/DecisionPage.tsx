import { useEffect, useState } from 'react'
import { Link, useNavigate, useParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import {
  ArrowLeft, Check, Clock, ExternalLink, ListChecks, MessageSquare, Microscope, Pencil, Plus, RotateCcw, Scale, ThumbsDown, ThumbsUp, Trash2, X,
} from 'lucide-react'
import { api, ApiError } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { dateTime, relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import { Permission, type ProposedTask, type RecommendationDetail } from '../../../lib/types'
import { Badge, Button, Callout, Dialog, EmptyState, ErrorState, Field, Input, PermissionDenied, Select, SkeletonRows, Textarea } from '../../../components/ui'
import { errorText } from '../knowledge/shared'
import { pct } from '../predictions/shared'
import { OutcomeBadge, PersonPicker, PlanStatusBadge, RecStatusBadge, SOURCES, UrgencyBadge, browserZone, dateOnly, hours, todayIso } from './shared'

type Mode = null | 'modify' | 'reject' | 'defer' | 'investigate' | 'reopen'

const ACTIVITY: Record<string, string> = {
  created: 'Created', reopened: 'Reopened', obsolete: 'No longer detected', accepted: 'Accepted', modified: 'Accepted with changes', rejected: 'Rejected',
  deferred: 'Deferred', investigation_requested: 'Investigation requested', investigation_completed: 'Investigation finished',
  plan_created: 'Action plan drafted', plan_cancelled: 'Action plan cancelled', completed: 'Completed', outcome: 'Outcome evaluated',
  comment: 'Comment', feedback_helpful: 'Marked helpful', feedback_not_helpful: 'Marked not helpful',
}

export function DecisionPage() {
  const { id = '' } = useParams()
  const canRead = useCan(Permission.DataRead)
  const qc = useQueryClient()
  const navigate = useNavigate()
  const [mode, setMode] = useState<Mode>(null)
  const q = useQuery({ queryKey: ['decisions', 'detail', id], queryFn: () => api<RecommendationDetail>(`/api/recommendations/${id}`), enabled: canRead })
  useEffect(() => { document.title = `${q.data?.recommendation.title ?? 'Recommendation'} · PRUDENCE` }, [q.data?.recommendation.title])

  const invalidate = () => { qc.invalidateQueries({ queryKey: ['decisions'] }); qc.invalidateQueries({ queryKey: ['overview'] }) }
  const accept = useMutation({
    mutationFn: () => api(`/api/recommendations/${id}/decision`, { method: 'POST', body: { action: 'accept' } }),
    onSuccess: () => { toast.ok('Accepted. Plan the actions next.'); invalidate() },
    onError: (e) => toast.error(errorText(e, 'Could not accept.')),
  })
  const plan = useMutation({
    mutationFn: () => api<{ id: string; notes: string[] }>(`/api/recommendations/${id}/plan`, { method: 'POST', body: { timeZone: browserZone() } }),
    onSuccess: (r) => {
      toast.ok('Action plan drafted. Review it, then submit it for approval.')
      invalidate(); qc.invalidateQueries({ queryKey: ['actions'] })
      navigate(`/app/action-center/${r.id}`)
    },
    onError: (e) => toast.error(errorText(e, 'Could not draft a plan.')),
  })

  if (!canRead) return <div className="page-inner"><div className="panel"><PermissionDenied what="Recommendations require the data.read permission." /></div></div>
  if (q.isPending) return <div className="page-inner"><div className="panel"><SkeletonRows rows={10} /></div></div>
  if (q.isError) {
    const notFound = q.error instanceof ApiError && q.error.status === 404
    return (
      <div className="page-inner"><div className="panel">{notFound
        ? <EmptyState icon={<Scale />} title="Recommendation not found" action={<Link className="btn" to="/app/decisions">All recommendations</Link>}>It may belong to another organization.</EmptyState>
        : <ErrorState error={q.error} onRetry={() => q.refetch()} />}</div></div>
    )
  }
  const { recommendation: r, activity, plans, related, can, trackRecord: track } = q.data
  const open = r.status === 'proposed' || r.status === 'deferred' || r.status === 'investigating'
  const livePlan = plans.find((p) => p.status !== 'cancelled')
  const estimate = r.source === 'prediction' || r.source === 'simulation'

  return (
    <div className="page-inner">
      <Link className="back-link" to="/app/decisions"><ArrowLeft size={14} aria-hidden />Decisions</Link>
      <header className="page-head">
        <div>
          <p className="eyebrow"><Scale aria-hidden />Recommendation · {SOURCES[r.source] ?? r.source}{r.groupTitle ? ` · ${r.groupTitle}` : ''}</p>
          <h1 className="display page-title">{r.title}</h1>
          <div className="badge-row">
            <RecStatusBadge status={r.status} />
            <UrgencyBadge urgency={r.urgency} />
            <Badge title="0–100: urgency, confidence and source factors">priority {r.priority}</Badge>
            {estimate && <span className="kind kind-estimated">Estimated</span>}
            <OutcomeBadge status={r.outcomeStatus} />
            <span className="subtle" title={dateTime(r.lastDetectedAt)}>detected {r.detections}× · last {relativeTime(r.lastDetectedAt)}</span>
          </div>
        </div>
        {can.decide && (
          <div className="page-actions">
            {open && <>
              <Button variant="primary" onClick={() => accept.mutate()} loading={accept.isPending}><Check />Accept</Button>
              <Button onClick={() => setMode('modify')}><Pencil />Accept with changes</Button>
              <Button onClick={() => setMode('defer')}><Clock />Defer</Button>
              {r.status !== 'investigating' && <Button onClick={() => setMode('investigate')}><Microscope />Investigate</Button>}
              <Button variant="danger" onClick={() => setMode('reject')}><X />Reject</Button>
            </>}
            {(r.status === 'rejected' || r.status === 'deferred' || r.status === 'obsolete') && <Button onClick={() => setMode('reopen')}><RotateCcw />Reopen</Button>}
            {r.status === 'accepted' && !livePlan && <Button variant="primary" onClick={() => plan.mutate()} loading={plan.isPending}><ListChecks />Plan actions</Button>}
          </div>
        )}
      </header>

      {!can.decide && open && <Callout>Deciding this recommendation requires the {r.approvalRole} role or higher.</Callout>}
      {r.status === 'investigating' && r.investigationId && (
        <Callout icon={<Microscope aria-hidden />}>An <Link to={`/app/investigations/${r.investigationId}`}>investigation</Link> is gathering more evidence. When it finishes, this recommendation returns to proposed with the new findings.</Callout>
      )}
      {r.status === 'obsolete' && <Callout tone="warn">The condition that produced this recommendation is no longer detected in the latest data. It reopens automatically if it comes back.</Callout>}
      {livePlan && (
        <Callout tone="ok" icon={<ListChecks aria-hidden />}>
          Action plan <Link to={`/app/action-center/${livePlan.id}`}>{livePlan.title}</Link> <PlanStatusBadge status={livePlan.status} />
        </Callout>
      )}

      <div className="grid-2 grid-2-wide" style={{ marginTop: 'var(--s-4)' }}>
        <div className="stack">
          <section className="panel">
            <div className="panel-head"><h2 className="panel-title">Problem</h2></div>
            <div className="panel-body stack">
              <p className="prose">{r.problem}</p>
              {r.rootCause && <div><div className="field-label">Likely cause</div><p className="prose">{r.rootCause}</p></div>}
              {(r.benefits.length > 0 || r.consequences.length > 0) && (
                <div className="grid-2">
                  {r.benefits.length > 0 && <div><div className="field-label">If acted on</div><ul className="plain-list">{r.benefits.map((b, i) => <li key={i}>{b}</li>)}</ul></div>}
                  {r.consequences.length > 0 && <div><div className="field-label">If ignored</div><ul className="plain-list">{r.consequences.map((b, i) => <li key={i}>{b}</li>)}</ul></div>}
                </div>
              )}
            </div>
          </section>

          <section className="panel">
            <div className="panel-head"><h2 className="panel-title">Evidence</h2><span className="subtle">{r.evidence?.length ?? 0} item(s)</span></div>
            <div className="panel-body">
              {!r.evidence?.length ? <p className="subtle">No linked evidence{r.source === 'manual' ? ': entered by a person.' : '.'}</p> : (
                <ul className="evidence-refs">
                  {r.evidence.map((e) => (
                    <li key={`${e.kind}-${e.id}`}>
                      <Badge>{e.kind}</Badge>
                      {e.url ? (e.url.startsWith('/') ? <Link to={e.url}>{e.label}</Link> : <a href={e.url} target="_blank" rel="noreferrer noopener">{e.label} <ExternalLink size={12} aria-hidden /></a>) : <span>{e.label}</span>}
                      {e.detail && <div className="subtle">{e.detail}</div>}
                    </li>
                  ))}
                </ul>
              )}
            </div>
          </section>

          <section className="panel">
            <div className="panel-head"><h2 className="panel-title">Proposed tasks</h2><span className="subtle">effort {hours(r.effortHours)}{r.effortBasis ? ` · ${r.effortBasis}` : ''}</span></div>
            <div className="panel-body">
              {!r.proposedTasks?.length ? <p className="subtle">No tasks proposed.</p> : (
                <ol className="task-proposals">
                  {r.proposedTasks.map((t, i) => (
                    <li key={i}>
                      <strong>{t.title}</strong> <span className="subtle">{hours(t.effortHours)}</span>
                      {t.description && <p className="subtle">{t.description}</p>}
                      {t.criteria && <p className="subtle">Done when: {t.criteria}</p>}
                    </li>
                  ))}
                </ol>
              )}
            </div>
          </section>

          {!!r.alternatives?.length && (
            <section className="panel">
              <div className="panel-head"><h2 className="panel-title">Alternatives</h2></div>
              <div className="panel-body"><ul className="plain-list">{r.alternatives.map((a, i) => <li key={i}><strong>{a.title}.</strong> {a.detail}</li>)}</ul></div>
            </section>
          )}

          <ActivityPanel id={id} activity={activity} canComment={can.comment} />
        </div>

        <div className="stack">
          <section className="panel">
            <div className="panel-head"><h2 className="panel-title">Why this priority</h2><strong>{r.priority}</strong></div>
            <div className="panel-body">
              {r.priorityFactors?.length ? (
                <table className="table table-compact">
                  <tbody>{r.priorityFactors.map((f, i) => <tr key={i}><td>{f.factor}</td><td className="num">+{f.points}</td></tr>)}</tbody>
                </table>
              ) : <p className="subtle">No factors recorded.</p>}
            </div>
          </section>
          <section className="panel">
            <div className="panel-head"><h2 className="panel-title">Facts</h2></div>
            <div className="panel-body">
              <dl className="kv kv-1">
                <div><dt>Confidence</dt><dd>{pct(r.confidence)}{r.confidenceBasis && <div className="subtle">{r.confidenceBasis}</div>}</dd></div>
                <div><dt>Suggested owner</dt><dd>{r.owner ? <>{r.owner.personId ? <Link to={`/app/organization-map/entities/${r.owner.personId}`}>{r.owner.name}</Link> : r.owner.name}<div className="subtle">{r.owner.basis}</div></> : <span className="subtle">No owner can be derived from the data.</span>}</dd></div>
                <div><dt>Proposed deadline</dt><dd>{dateOnly(r.proposedDeadline)}{r.deadlineBasis && <div className="subtle">{r.deadlineBasis}</div>}</dd></div>
                <div><dt>Who can decide</dt><dd>{r.approvalRole} or higher</dd></div>
                {r.expectedOutcome && <div><dt>Expected outcome</dt><dd>{r.expectedOutcome.statement}{r.outcomeNote && <div className="subtle">{r.outcomeNote}</div>}</dd></div>}
                {r.decidedAt && <div><dt>Decision</dt><dd>{r.decidedBy ?? 'Someone'} · {dateTime(r.decidedAt)}{r.decisionReason && <div className="subtle">“{r.decisionReason}”</div>}</dd></div>}
                {r.deferredUntil && <div><dt>Deferred until</dt><dd>{dateOnly(r.deferredUntil)}</dd></div>}
              </dl>
            </div>
          </section>
          {track && track.total > 1 && (
            <section className="panel" aria-labelledby="track-h">
              <div className="panel-head"><h2 id="track-h" className="panel-title">Track record of this kind</h2><span className="subtle">{track.total} recommendation(s)</span></div>
              <div className="panel-body">
                <dl className="kv kv-1">
                  <div><dt>Accepted</dt><dd>{track.acceptanceRate == null ? <span className="subtle">none decided yet</span> : <>{pct(track.acceptanceRate)} <span className="subtle">({track.accepted} accepted, {track.rejected} rejected)</span></>}</dd></div>
                  <div><dt>Expected outcome met</dt><dd>{track.outcomeMetRate == null ? <span className="subtle">no outcomes measured yet</span> : <>{pct(track.outcomeMetRate)} <span className="subtle">({track.met} met, {track.missed} missed)</span></>}</dd></div>
                  <div><dt>Feedback</dt><dd>{track.helpful} helpful · {track.notHelpful} not helpful</dd></div>
                  {track.medianHoursToDecision != null && <div><dt>Typical time to decide</dt><dd>{track.medianHoursToDecision < 48 ? `${Math.round(track.medianHoursToDecision)} h` : `${Math.round(track.medianHoursToDecision / 24)} days`}</dd></div>}
                </dl>
                <p className="subtle" style={{ margin: 'var(--s-3) 0 0', fontSize: 'var(--text-xs)' }}>Measured over every recommendation from the same rule. PRUDENCE reports this; it does not silently re-weight its rules.</p>
              </div>
            </section>
          )}
          {!!r.affected?.length && (
            <section className="panel">
              <div className="panel-head"><h2 className="panel-title">Affected</h2></div>
              <div className="panel-body"><ul className="plain-list">{r.affected.map((a) => <li key={a.id}><Link to={`/app/organization-map/entities/${a.id}`}>{a.title}</Link> <span className="subtle">{a.kind.replace(/_/g, ' ')}</span></li>)}</ul></div>
            </section>
          )}
          {!!r.dependencies?.length && (
            <section className="panel">
              <div className="panel-head"><h2 className="panel-title">Dependencies</h2></div>
              <div className="panel-body"><ul className="plain-list">{r.dependencies.map((d) => <li key={d.id}><Link to={`/app/organization-map/entities/${d.id}`}>{d.title}</Link>{d.status && <span className="subtle"> · {d.status}</span>}</li>)}</ul></div>
            </section>
          )}
          {related.length > 0 && (
            <section className="panel">
              <div className="panel-head"><h2 className="panel-title">Also open for {r.groupTitle ?? 'this project'}</h2></div>
              <div className="panel-body"><ul className="plain-list">{related.map((x) => <li key={x.id}><Link to={`/app/decisions/${x.id}`}>{x.title}</Link> <UrgencyBadge urgency={x.urgency} /></li>)}</ul></div>
            </section>
          )}
          {plans.length > 0 && (
            <section className="panel">
              <div className="panel-head"><h2 className="panel-title">Action plans</h2></div>
              <div className="panel-body"><ul className="plain-list">{plans.map((p) => <li key={p.id}><Link to={`/app/action-center/${p.id}`}>{p.title}</Link> <PlanStatusBadge status={p.status} /></li>)}</ul></div>
            </section>
          )}
        </div>
      </div>

      {mode === 'modify' && <ModifyDialog id={id} rec={r} onClose={() => setMode(null)} onDone={invalidate} />}
      {mode && mode !== 'modify' && <ReasonDialog id={id} mode={mode} onClose={() => setMode(null)} onDone={invalidate} />}
    </div>
  )
}

const REASON: Record<string, { title: string; label: string; required: boolean; button: string; hint?: string }> = {
  reject: { title: 'Reject recommendation', label: 'Why are you rejecting it?', required: true, button: 'Reject', hint: 'Recorded with the decision and in the audit log. It stays rejected even if detected again; you can reopen it later.' },
  defer: { title: 'Defer recommendation', label: 'Why defer it?', required: true, button: 'Defer' },
  investigate: { title: 'Investigate further', label: 'What should the investigation answer? (optional)', required: false, button: 'Start investigation', hint: 'Starts an investigation with the recommendation’s evidence. When it finishes, the recommendation returns to proposed.' },
  reopen: { title: 'Reopen recommendation', label: 'Note (optional)', required: false, button: 'Reopen' },
}

function ReasonDialog({ id, mode, onClose, onDone }: { id: string; mode: Exclude<Mode, null | 'modify'>; onClose: () => void; onDone: () => void }) {
  const [reason, setReason] = useState('')
  const [until, setUntil] = useState('')
  const [errors, setErrors] = useState<Record<string, string[]>>({})
  const navigate = useNavigate()
  const cfg = REASON[mode]
  const m = useMutation({
    mutationFn: () => api<{ id: string; status: string; investigationId: string | null }>(`/api/recommendations/${id}/decision`, {
      method: 'POST', body: { action: mode, reason: reason.trim() || null, deferUntil: mode === 'defer' ? until || null : null },
    }),
    onSuccess: (r) => {
      toast.ok(mode === 'investigate' ? 'Investigation started.' : mode === 'reject' ? 'Rejected.' : mode === 'defer' ? 'Deferred.' : 'Reopened.')
      onDone(); onClose()
      if (mode === 'investigate' && r.investigationId) navigate(`/app/investigations/${r.investigationId}`)
    },
    onError: (e) => { if (e instanceof ApiError && Object.keys(e.fieldErrors).length) setErrors(e.fieldErrors); else toast.error(errorText(e, 'That did not work.')) },
  })
  return (
    <Dialog open onOpenChange={(o) => !o && onClose()} title={cfg.title}>
      <form className="stack" onSubmit={(e) => { e.preventDefault(); setErrors({}); m.mutate() }}>
        {mode === 'defer' && (
          <Field label="Bring it back on" htmlFor="rd-u" error={errors.deferUntil?.[0]}>
            <Input id="rd-u" type="date" min={todayIso()} value={until} onChange={(e) => setUntil(e.target.value)} required />
          </Field>
        )}
        <Field label={cfg.label} htmlFor="rd-r" error={errors.reason?.[0]} hint={cfg.hint}>
          <Textarea id="rd-r" rows={3} value={reason} onChange={(e) => setReason(e.target.value)} maxLength={2000} required={cfg.required} />
        </Field>
        <div className="stack-actions">
          <Button type="submit" variant={mode === 'reject' ? 'danger' : 'primary'} loading={m.isPending}>{cfg.button}</Button>
          <Button type="button" variant="ghost" onClick={onClose}>Cancel</Button>
        </div>
      </form>
    </Dialog>
  )
}

interface EditTask { title: string; description: string; criteria: string; effortHours: string; containerId: string | null }

function ModifyDialog({ id, rec, onClose, onDone }: { id: string; rec: RecommendationDetail['recommendation']; onClose: () => void; onDone: () => void }) {
  const [title, setTitle] = useState(rec.title)
  const [urgency, setUrgency] = useState<string>(rec.urgency)
  const [deadline, setDeadline] = useState(rec.proposedDeadline ?? '')
  const [owner, setOwner] = useState<{ id: string; name: string } | null>(rec.owner?.personId ? { id: rec.owner.personId, name: rec.owner.name } : null)
  const [tasks, setTasks] = useState<EditTask[]>((rec.proposedTasks ?? []).map((t: ProposedTask) => ({ title: t.title, description: t.description, criteria: t.criteria, effortHours: String(t.effortHours), containerId: t.containerId })))
  const [reason, setReason] = useState('')
  const [errors, setErrors] = useState<Record<string, string[]>>({})
  const m = useMutation({
    mutationFn: () => api(`/api/recommendations/${id}/decision`, {
      method: 'POST',
      body: {
        action: 'modify', reason: reason.trim() || null,
        changes: {
          title: title.trim() !== rec.title ? title.trim() : null,
          urgency: urgency !== rec.urgency ? urgency : null,
          proposedDeadline: deadline && deadline !== rec.proposedDeadline ? deadline : null,
          ownerPersonId: owner && owner.id !== rec.owner?.personId ? owner.id : null,
          tasks: tasks.length ? tasks.map((t) => ({ title: t.title.trim(), description: t.description, criteria: t.criteria, effortHours: Number(t.effortHours) || null, containerId: t.containerId })) : null,
        },
      },
    }),
    onSuccess: () => { toast.ok('Accepted with your changes.'); onDone(); onClose() },
    onError: (e) => { if (e instanceof ApiError && Object.keys(e.fieldErrors).length) setErrors(e.fieldErrors); else toast.error(errorText(e, 'Could not save.')) },
  })
  const err = (k: string) => errors[`changes.${k}`]?.[0] ?? errors[k]?.[0]
  const upd = (i: number, patch: Partial<EditTask>) => setTasks(tasks.map((t, j) => (j === i ? { ...t, ...patch } : t)))
  return (
    <Dialog open onOpenChange={(o) => !o && onClose()} wide title="Accept with changes" description="Your changes are recorded next to the original values in the recommendation’s history.">
      <form className="stack" onSubmit={(e) => { e.preventDefault(); setErrors({}); m.mutate() }}>
        <Field label="Title" htmlFor="md-t" error={err('title')}><Input id="md-t" value={title} onChange={(e) => setTitle(e.target.value)} maxLength={300} /></Field>
        <div className="form-row">
          <Field label="Urgency" htmlFor="md-u" error={err('urgency')}><Select id="md-u" value={urgency} onChange={(e) => setUrgency(e.target.value)}>{['low', 'medium', 'high', 'critical'].map((u) => <option key={u}>{u}</option>)}</Select></Field>
          <Field label="Deadline" htmlFor="md-d" error={err('proposedDeadline')}><Input id="md-d" type="date" min={todayIso()} value={deadline} onChange={(e) => setDeadline(e.target.value)} /></Field>
        </div>
        <Field label="Owner" htmlFor="md-o" error={err('ownerPersonId')} hint={rec.owner ? `Suggested: ${rec.owner.name} (${rec.owner.basis})` : 'No owner could be derived from the data.'}>
          <PersonPicker id="md-o" value={owner} onChange={setOwner} />
        </Field>
        <fieldset className="task-fieldset">
          <legend className="field-label">Tasks</legend>
          {tasks.map((t, i) => (
            <div key={i} className="task-edit-card">
              <div className="task-draft-row">
                <Input aria-label={`Task ${i + 1} title`} value={t.title} onChange={(e) => upd(i, { title: e.target.value })} invalid={!!err(`tasks[${i}].title`)} />
                <Input aria-label={`Task ${i + 1} effort in hours`} type="number" min={0.5} max={400} step={0.5} value={t.effortHours} onChange={(e) => upd(i, { effortHours: e.target.value })} />
                <Button type="button" variant="ghost" icon size="sm" aria-label={`Remove task ${i + 1}`} disabled={tasks.length === 1} onClick={() => setTasks(tasks.filter((_, j) => j !== i))}><Trash2 /></Button>
              </div>
              <Input aria-label={`Task ${i + 1} completion criteria`} placeholder="Done when…" value={t.criteria} onChange={(e) => upd(i, { criteria: e.target.value })} />
              {err(`tasks[${i}].title`) && <span className="field-error">{err(`tasks[${i}].title`)}</span>}
            </div>
          ))}
          {err('tasks') && <span className="field-error">{err('tasks')}</span>}
          <Button type="button" size="sm" disabled={tasks.length >= 20} onClick={() => setTasks([...tasks, { title: '', description: '', criteria: '', effortHours: '2', containerId: null }])}><Plus />Add task</Button>
        </fieldset>
        <Field label="Note (optional)" htmlFor="md-r"><Textarea id="md-r" rows={2} value={reason} onChange={(e) => setReason(e.target.value)} maxLength={2000} /></Field>
        <div className="stack-actions">
          <Button type="submit" variant="primary" loading={m.isPending}><Check />Accept with changes</Button>
          <Button type="button" variant="ghost" onClick={onClose}>Cancel</Button>
        </div>
      </form>
    </Dialog>
  )
}

function ActivityPanel({ id, activity, canComment }: { id: string; activity: RecommendationDetail['activity']; canComment: boolean }) {
  const qc = useQueryClient()
  const [text, setText] = useState('')
  const post = useMutation({
    mutationFn: (kind: 'comment' | 'helpful' | 'not_helpful') => api(`/api/recommendations/${id}/comments`, { method: 'POST', body: { kind, text: kind === 'comment' ? text.trim() : null } }),
    onSuccess: (_, kind) => { if (kind === 'comment') setText(''); toast.ok(kind === 'comment' ? 'Comment added.' : 'Thanks — feedback recorded.'); qc.invalidateQueries({ queryKey: ['decisions', 'detail', id] }) },
    onError: (e) => toast.error(errorText(e, 'Could not save.')),
  })
  return (
    <section className="panel">
      <div className="panel-head"><h2 className="panel-title">History and discussion</h2></div>
      <div className="panel-body stack">
        {canComment && (
          <form className="stack" onSubmit={(e) => { e.preventDefault(); if (text.trim()) post.mutate('comment') }}>
            <Textarea aria-label="Comment" rows={2} placeholder="Add context for whoever decides…" value={text} onChange={(e) => setText(e.target.value)} maxLength={4000} />
            <div className="stack-actions">
              <Button type="submit" size="sm" disabled={!text.trim()} loading={post.isPending && post.variables === 'comment'}><MessageSquare />Comment</Button>
              <span className="subtle">Was this recommendation useful?</span>
              <Button type="button" size="sm" variant="ghost" onClick={() => post.mutate('helpful')} aria-label="Helpful"><ThumbsUp /></Button>
              <Button type="button" size="sm" variant="ghost" onClick={() => post.mutate('not_helpful')} aria-label="Not helpful"><ThumbsDown /></Button>
            </div>
          </form>
        )}
        {activity.length === 0 ? <p className="subtle">No activity yet.</p> : (
          <ol className="activity-list">
            {activity.map((a) => (
              <li key={a.id}>
                <div><strong>{ACTIVITY[a.kind] ?? a.kind.replace(/_/g, ' ')}</strong>{a.user && <span className="subtle"> · {a.user}</span>} <span className="subtle" title={dateTime(a.at)}>· {relativeTime(a.at)}</span></div>
                {a.note && <p className="prose">{a.note}</p>}
                {a.changes && Object.keys(a.changes).length > 0 && <ChangeList changes={a.changes} />}
              </li>
            ))}
          </ol>
        )}
      </div>
    </section>
  )
}

function ChangeList({ changes }: { changes: Record<string, unknown> }) {
  const rows = Object.entries(changes).filter(([, v]) => v && typeof v === 'object' && 'to' in (v as object)) as [string, { from: unknown; to: unknown }][]
  if (rows.length === 0) return null
  return <ul className="plain-list subtle">{rows.map(([k, v]) => <li key={k}>{k}: {String(v.from ?? '—')} → {String(v.to ?? '—')}</li>)}</ul>
}
