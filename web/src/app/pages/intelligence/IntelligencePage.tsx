import { useEffect, useState } from 'react'
import { Link, useNavigate, useSearchParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import * as Tabs from '@radix-ui/react-tabs'
import { Bell, BellOff, Check, ChevronLeft, ChevronRight, CircleCheck, Microscope, Plug, Radar, RefreshCw, RotateCcw, Settings2, X } from 'lucide-react'
import { api, ApiError } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { dateTime, relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import { Permission, type BusinessEvent, type EventDetail, type EventPage, type EventRule, type EventSeverity } from '../../../lib/types'
import { Badge, Button, Callout, Dialog, EmptyState, ErrorState, Field, Input, PermissionDenied, Select, SkeletonRows, Textarea } from '../../../components/ui'
import { PageHeader } from '../OverviewPage'
import { n } from '../ingestion/shared'
import { EntityLink, errorText, relationLabel } from '../knowledge/shared'
import { CertaintyBadges, SEVERITIES, SeverityBadge } from './shared'

export function IntelligencePage() {
  const canRead = useCan(Permission.DataRead)
  const [params, setParams] = useSearchParams()
  const tab = params.get('tab') ?? 'events'
  useEffect(() => { document.title = 'Intelligence · PRUDENCE' }, [])
  const setParam = (changes: Record<string, string | null>) => {
    const next = new URLSearchParams(params)
    for (const [k, v] of Object.entries(changes)) { if (v === null || v === '') next.delete(k); else next.set(k, v) }
    setParams(next, { replace: true })
  }
  return (
    <div className="page-inner">
      <PageHeader eyebrow="Command" title="Intelligence"
        lede="Business events PRUDENCE detects in your synchronized data — blocked work, stale reviews, deadline risk, failing syncs — each scored, deduplicated and traced to its evidence."
        actions={<div className="legend" aria-label="Event types"><span className="kind kind-measured">Reported</span><span className="kind kind-estimated">Inferred</span></div>} />
      {!canRead ? <div className="panel"><PermissionDenied what="Events are derived from synchronized data and require the data.read permission." /></div> : (
        <Tabs.Root value={tab} onValueChange={(v) => setParam({ tab: v === 'events' ? null : v })}>
          <Tabs.List className="tabs-list" aria-label="Intelligence sections">
            <Tabs.Trigger value="events" className="tab">Events</Tabs.Trigger>
            <Tabs.Trigger value="rules" className="tab">Rules &amp; routing</Tabs.Trigger>
          </Tabs.List>
          <Tabs.Content value="events" className="tab-panel"><EventsView params={params} setParam={setParam} /></Tabs.Content>
          <Tabs.Content value="rules" className="tab-panel"><RulesView /></Tabs.Content>
        </Tabs.Root>
      )}
    </div>
  )
}

const STATUS_FILTERS = [
  { value: 'active', label: 'Active' }, { value: 'open', label: 'Open' }, { value: 'acknowledged', label: 'Acknowledged' },
  { value: 'resolved', label: 'Resolved' }, { value: 'dismissed', label: 'Dismissed' }, { value: 'all', label: 'All, including cleared' },
]

function EventsView({ params, setParam }: { params: URLSearchParams; setParam: (c: Record<string, string | null>) => void }) {
  const canManage = useCan(Permission.EventsManage)
  const qc = useQueryClient()
  const status = params.get('status') ?? 'active'
  const severity = params.get('severity') ?? ''
  const certainty = params.get('certainty') ?? ''
  const rule = params.get('rule') ?? ''
  const open = params.get('event')
  const [page, setPage] = useState(1)
  const qs = new URLSearchParams({ status, page: String(page) })
  if (severity) qs.set('severity', severity)
  if (certainty) qs.set('certainty', certainty)
  if (rule) qs.set('rule', rule)
  const q = useQuery({ queryKey: ['events', 'list', qs.toString()], queryFn: () => api<EventPage>(`/api/events?${qs}`), placeholderData: (p) => p })
  const rules = useQuery({ queryKey: ['events', 'rules'], queryFn: () => api<EventRule[]>('/api/events/rules') })
  const scan = useMutation({
    mutationFn: () => api('/api/events/scan', { method: 'POST' }),
    onSuccess: () => { toast.ok('Rules ran against the current data.'); qc.invalidateQueries({ queryKey: ['events'] }) },
    onError: (e) => toast.error(errorText(e, 'Could not run the rules.')),
  })

  if (q.isPending) return <div className="panel"><SkeletonRows rows={6} /></div>
  if (q.isError) return <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
  const d = q.data
  const filtered = status !== 'active' || severity || certainty || rule
  const pages = Math.max(1, Math.ceil(d.total / d.pageSize))
  const counts = d.activeBySeverity

  return (
    <div className="stack">
      <div className="sev-summary" role="group" aria-label="Active events by severity — select one to filter">
        {SEVERITIES.filter((s) => s !== 'info').map((s) => (
          <button key={s} type="button" className={`sev-tile sev-${s} ${severity === s ? 'is-on' : ''}`}
            onClick={() => { setParam({ severity: severity === s ? null : s, status: null }); setPage(1) }} aria-pressed={severity === s}>
            <span className="sev-tile-n">{n(counts[s] ?? 0)}</span><span className="sev-tile-l">{s}</span>
          </button>
        ))}
        <div className="sev-meta">
          <span className="subtle">Measured · active events{d.lastDetectedAt ? <> · last detection <span title={dateTime(d.lastDetectedAt)}>{relativeTime(d.lastDetectedAt)}</span></> : ''}</span>
          {canManage && <Button size="sm" loading={scan.isPending} onClick={() => scan.mutate()}><RefreshCw />Run rules now</Button>}
        </div>
      </div>

      <section className="panel" aria-label="Events">
        <div className="panel-head filter-bar">
          <Select value={status} onChange={(e) => { setParam({ status: e.target.value === 'active' ? null : e.target.value }); setPage(1) }} aria-label="Filter by status">
            {STATUS_FILTERS.map((s) => <option key={s.value} value={s.value}>{s.label}</option>)}
          </Select>
          <Select value={severity} onChange={(e) => { setParam({ severity: e.target.value || null }); setPage(1) }} aria-label="Filter by severity">
            <option value="">Any severity</option>
            {SEVERITIES.map((s) => <option key={s} value={s}>{s}</option>)}
          </Select>
          <Select value={certainty} onChange={(e) => { setParam({ certainty: e.target.value || null }); setPage(1) }} aria-label="Filter by certainty">
            <option value="">Confirmed and potential</option>
            <option value="confirmed">Confirmed only</option>
            <option value="potential">Potential only</option>
          </Select>
          <Select value={rule} onChange={(e) => { setParam({ rule: e.target.value || null }); setPage(1) }} aria-label="Filter by rule">
            <option value="">Every rule</option>
            {rules.data?.map((r) => <option key={r.key} value={r.key}>{r.name}</option>)}
          </Select>
        </div>
        {d.items.length === 0 ? (
          filtered ? <EmptyState icon={<Radar />} title="No events match">Change or clear the filters to see more.</EmptyState>
            : <NoEvents canManage={canManage} />
        ) : (
          <>
            <ul className="event-list" aria-busy={q.isFetching || undefined}>
              {d.items.map((e) => <EventRow key={e.id} e={e} onOpen={() => setParam({ event: e.id })} />)}
            </ul>
            {pages > 1 && (
              <div className="panel-foot pager">
                <span>{n(d.total)} events · page {page} of {pages}</span>
                <span>
                  <Button size="sm" variant="ghost" disabled={page <= 1} onClick={() => setPage(page - 1)} aria-label="Previous page"><ChevronLeft /></Button>
                  <Button size="sm" variant="ghost" disabled={page >= pages} onClick={() => setPage(page + 1)} aria-label="Next page"><ChevronRight /></Button>
                </span>
              </div>
            )}
          </>
        )}
      </section>
      <EventDialog id={open} onClose={() => setParam({ event: null })} />
    </div>
  )
}

function NoEvents({ canManage }: { canManage: boolean }) {
  return (
    <EmptyState icon={<CircleCheck />} title="No active events"
      action={<Link className="btn" to="/app/integrations"><Plug />Connected applications</Link>}>
      PRUDENCE checks synchronized data after every sync and every few minutes. Nothing currently meets a rule's conditions.
      {canManage ? ' You can adjust thresholds under Rules & routing.' : ''} An empty list only covers the applications you have connected.
    </EmptyState>
  )
}

function EventRow({ e, onOpen }: { e: BusinessEvent; onOpen: () => void }) {
  return (
    <li className={`event-row ${e.active ? '' : 'is-cleared'}`}>
      <SeverityBadge severity={e.severity} score={e.score} />
      <div className="event-main">
        <button type="button" className="event-title" onClick={onOpen}>{e.title}</button>
        <p className="event-summary">{e.summary}</p>
        <div className="badge-row">
          <Badge>{e.ruleName}</Badge>
          <CertaintyBadges kind={e.kind} certainty={e.certainty} />
          {e.status !== 'open' && <Badge tone={e.status === 'acknowledged' ? 'info' : undefined}>{e.status}</Badge>}
          {!e.active && <Badge title={e.clearedAt ? `Condition stopped holding ${dateTime(e.clearedAt)}` : undefined}>condition cleared</Badge>}
          {e.escalatedAt && <Badge tone="warn" title={`Escalated ${dateTime(e.escalatedAt)}`}>escalated</Badge>}
          {e.investigationId && <Link className="badge badge-wine" to={`/app/investigations/${e.investigationId}`}><Microscope size={11} aria-hidden />investigation</Link>}
          {e.detections > 1 && <span className="subtle" title="Detected again on later scans; kept as one event.">seen {e.detections}×</span>}
        </div>
      </div>
      <span className="event-when subtle" title={`First detected ${dateTime(e.firstDetectedAt)}`}>{relativeTime(e.firstDetectedAt)}</span>
    </li>
  )
}

function EventDialog({ id, onClose }: { id: string | null; onClose: () => void }) {
  return (
    <Dialog open={!!id} onOpenChange={(o) => !o && onClose()} title="Event" wide>
      {id && <EventDetailView id={id} onClose={onClose} />}
    </Dialog>
  )
}

function EventDetailView({ id, onClose }: { id: string; onClose: () => void }) {
  const canManage = useCan(Permission.EventsManage)
  const canInvestigate = useCan(Permission.InvestigationsRun)
  const qc = useQueryClient()
  const navigate = useNavigate()
  const q = useQuery({ queryKey: ['events', 'detail', id], queryFn: () => api<EventDetail>(`/api/events/${id}`) })
  const [closing, setClosing] = useState<null | 'resolve' | 'dismiss'>(null)
  const [note, setNote] = useState('')
  const done = (msg: string) => { toast.ok(msg); qc.invalidateQueries({ queryKey: ['events'] }); setClosing(null); setNote('') }
  const act = useMutation({
    mutationFn: (action: 'acknowledge' | 'reopen' | 'resolve' | 'dismiss') => api(`/api/events/${id}/${action}`, { method: 'POST', body: action === 'resolve' || action === 'dismiss' ? { note: note.trim() || null } : undefined }),
    onSuccess: (_, a) => done(a === 'acknowledge' ? 'Acknowledged.' : a === 'reopen' ? 'Reopened.' : a === 'resolve' ? 'Marked as resolved.' : 'Dismissed. It will not be raised again while the condition stays the same.'),
    onError: (e) => toast.error(errorText(e, 'Could not update the event.')),
  })
  const investigate = useMutation({
    mutationFn: () => api<{ id: string; duplicate: boolean }>(`/api/events/${id}/investigate`, { method: 'POST' }),
    onSuccess: (r) => { toast.ok(r.duplicate ? 'An investigation of this event is already under way.' : 'Investigation started.'); qc.invalidateQueries({ queryKey: ['investigations'] }); onClose(); navigate(`/app/investigations/${r.id}`) },
    onError: (e) => toast.error(errorText(e, 'Could not start an investigation.')),
  })

  if (q.isPending) return <SkeletonRows rows={6} />
  if (q.isError) return <ErrorState error={q.error} onRetry={() => q.refetch()} />
  const { event: e, factors, evidence, related, history, explanation, rule } = q.data
  const open = e.status === 'open' || e.status === 'acknowledged'

  return (
    <div className="stack event-detail">
      <div>
        <div className="badge-row"><SeverityBadge severity={e.severity} score={e.score} /><CertaintyBadges kind={e.kind} certainty={e.certainty} /><Badge>{e.status}</Badge>{!e.active && <Badge>condition cleared</Badge>}</div>
        <h2 className="event-detail-title">{e.title}</h2>
        <p>{e.summary}</p>
        {e.subject && <p className="subtle">About <EntityLink e={e.subject} showKind /></p>}
      </div>

      <div className="event-actions">
        {canInvestigate && (e.investigationId
          ? <Link className="btn btn-primary" to={`/app/investigations/${e.investigationId}`} onClick={onClose}><Microscope />Open investigation</Link>
          : <Button variant="primary" loading={investigate.isPending} onClick={() => investigate.mutate()}><Microscope />Investigate</Button>)}
        {canManage && e.status === 'open' && <Button loading={act.isPending && act.variables === 'acknowledge'} onClick={() => act.mutate('acknowledge')}><Check />Acknowledge</Button>}
        {canManage && open && <Button onClick={() => setClosing('resolve')}><CircleCheck />Resolve</Button>}
        {canManage && open && <Button variant="ghost" onClick={() => setClosing('dismiss')}><X />Not a real issue</Button>}
        {canManage && !open && e.active && <Button onClick={() => act.mutate('reopen')} loading={act.isPending}><RotateCcw />Reopen</Button>}
      </div>
      {closing && (
        <form className="panel panel-body stack" onSubmit={(ev) => { ev.preventDefault(); act.mutate(closing) }}>
          <Field label={closing === 'dismiss' ? 'Why is this not a real issue?' : 'Resolution note (optional)'} htmlFor="event-note"
            hint={closing === 'dismiss' ? 'Required. Recorded in the audit log and shown on the event.' : 'Recorded in the audit log.'}>
            <Textarea id="event-note" value={note} onChange={(ev) => setNote(ev.target.value)} maxLength={1000} rows={2} required={closing === 'dismiss'} />
          </Field>
          <div className="stack-actions">
            <Button type="submit" variant="primary" loading={act.isPending} disabled={closing === 'dismiss' && !note.trim()}>{closing === 'dismiss' ? 'Dismiss event' : 'Mark resolved'}</Button>
            <Button type="button" variant="ghost" onClick={() => setClosing(null)}>Cancel</Button>
          </div>
        </form>
      )}
      {e.resolutionNote && <Callout>Note: {e.resolutionNote}</Callout>}

      <section aria-labelledby="ev-score-h">
        <h3 id="ev-score-h" className="section-h">Why severity “{e.severity}”</h3>
        <table className="table table-compact factor-table">
          <tbody>
            {factors.map((f, i) => <tr key={i}><td>{f.factor}</td><td className="num">+{f.points}</td></tr>)}
            <tr className="factor-total"><td>Score (capped at 100)</td><td className="num">{e.score}</td></tr>
          </tbody>
        </table>
        <p className="subtle">{explanation.severity}</p>
      </section>

      <section aria-labelledby="ev-evidence-h">
        <h3 id="ev-evidence-h" className="section-h">Evidence</h3>
        <ul className="evidence-list">
          {evidence.map((v) => (
            <li key={`${v.kind}-${v.id}`}>
              <Badge>{v.kind}</Badge>
              {v.entity ? <EntityLink e={v.entity} /> : <span>{v.relationship ? `${v.label} (${relationLabel(v.relationship.type)})` : v.label}</span>}
              {v.excerpt && <blockquote className="passage-text">{v.excerpt}</blockquote>}
              {v.recordId && <Link className="subtle" to={`/app/data-explorer?record=${v.recordId}`}>source record</Link>}
            </li>
          ))}
        </ul>
        <dl className="kv">
          <div><dt>Type</dt><dd>{explanation.kind}</dd></div>
          <div><dt>Certainty</dt><dd>{explanation.certainty}</dd></div>
          {rule && <div><dt>Rule</dt><dd>{rule.name} — {rule.basis}</dd></div>}
          <div><dt>First detected</dt><dd>{dateTime(e.firstDetectedAt)}</dd></div>
          <div><dt>Last confirmed</dt><dd>{dateTime(e.lastDetectedAt)} ({e.detections} scan{e.detections === 1 ? '' : 's'})</dd></div>
          {e.occurredAt && <div><dt>Source time</dt><dd>{dateTime(e.occurredAt)}</dd></div>}
        </dl>
      </section>

      {related.length > 0 && (
        <section aria-labelledby="ev-related-h">
          <h3 id="ev-related-h" className="section-h">Correlated events</h3>
          <p className="subtle">Other active events about the same item or items directly linked to it.</p>
          <ul className="mini-events">{related.map((r) => <li key={r.id}><SeverityBadge severity={r.severity} /> {r.title}</li>)}</ul>
        </section>
      )}
      <section aria-labelledby="ev-history-h">
        <h3 id="ev-history-h" className="section-h">History</h3>
        {history.length === 0 ? <p className="subtle">No earlier occurrences for this {e.subject ? 'item' : 'condition'}.</p>
          : <ul className="mini-events">{history.map((r) => <li key={r.id}><SeverityBadge severity={r.severity} /> {r.title} <span className="subtle">· {dateTime(r.firstDetectedAt)} → {r.clearedAt ? dateTime(r.clearedAt) : r.status}</span></li>)}</ul>}
      </section>
    </div>
  )
}

const ROLES = ['Owner', 'Admin', 'Manager', 'Analyst', 'Viewer']

function RulesView() {
  const canManage = useCan(Permission.EventsManage)
  const q = useQuery({ queryKey: ['events', 'rules'], queryFn: () => api<EventRule[]>('/api/events/rules') })
  const [editing, setEditing] = useState<EventRule | null>(null)
  if (q.isPending) return <div className="panel"><SkeletonRows rows={6} /></div>
  if (q.isError) return <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
  return (
    <div className="stack">
      <Callout>Rules are deterministic: they read the graph and memory and never call a language model. Notifications go to the chosen role and above; your own subscription can add or mute a rule for you.</Callout>
      <div className="rule-grid">
        {q.data.map((r) => <RuleCard key={r.key} r={r} canManage={canManage} onEdit={() => setEditing(r)} />)}
      </div>
      {editing && <RuleDialog rule={editing} onClose={() => setEditing(null)} />}
    </div>
  )
}

function RuleCard({ r, canManage, onEdit }: { r: EventRule; canManage: boolean; onEdit: () => void }) {
  const qc = useQueryClient()
  const sub = useMutation({
    mutationFn: (mode: string) => api(`/api/events/rules/${r.key}/subscription`, { method: 'PUT', body: { mode } }),
    onSuccess: () => { toast.ok('Subscription updated.'); qc.invalidateQueries({ queryKey: ['events', 'rules'] }) },
    onError: (e) => toast.error(errorText(e, 'Could not update the subscription.')),
  })
  return (
    <article className={`panel rule-card ${r.enabled ? '' : 'is-off'}`} aria-labelledby={`rule-${r.key}`}>
      <div className="panel-body stack">
        <div>
          <div className="badge-row"><Badge>{r.category}</Badge>{!r.enabled && <Badge tone="warn">off</Badge>}{r.customized && <Badge tone="info">customized</Badge>}<span className="subtle">{n(r.activeEvents)} active</span></div>
          <h3 id={`rule-${r.key}`} className="rule-name">{r.name}</h3>
          <p className="subtle">{r.description}</p>
        </div>
        <dl className="kv kv-2">
          {r.parameters.map((p) => <div key={p.key}><dt>{p.label}</dt><dd>{p.value}{p.unit ? ` ${p.unit}` : ''}</dd></div>)}
          <div><dt>Notify</dt><dd>{r.notifySeverity}+ → {r.notifyRole}+</dd></div>
          <div><dt>Auto-investigate</dt><dd>{r.autoInvestigate ? `at ${r.autoInvestigateSeverity}+` : 'no'}</dd></div>
          <div><dt>Escalate unacknowledged</dt><dd>{r.escalateAfterHours ? `after ${r.escalateAfterHours} h` : 'never'}</dd></div>
          <div><dt>Basis</dt><dd>{r.basis}</dd></div>
        </dl>
      </div>
      <div className="panel-foot rule-foot">
        <label className="inline-field">
          {r.subscription === 'muted' ? <BellOff size={13} aria-hidden /> : <Bell size={13} aria-hidden />} My notifications
          <Select value={r.subscription} onChange={(e) => sub.mutate(e.target.value)} aria-label={`My notifications for ${r.name}`} disabled={sub.isPending}>
            <option value="default">Default for my role</option>
            <option value="all">Every new event</option>
            <option value="muted">Muted</option>
          </Select>
        </label>
        {canManage && <Button size="sm" onClick={onEdit}><Settings2 />Configure</Button>}
      </div>
    </article>
  )
}

function RuleDialog({ rule, onClose }: { rule: EventRule; onClose: () => void }) {
  const qc = useQueryClient()
  const [enabled, setEnabled] = useState(rule.enabled)
  const [values, setValues] = useState<Record<string, string>>(Object.fromEntries(rule.parameters.map((p) => [p.key, String(p.value)])))
  const [notifySeverity, setNotifySeverity] = useState<EventSeverity>(rule.notifySeverity)
  const [notifyRole, setNotifyRole] = useState(rule.notifyRole)
  const [autoInvestigate, setAuto] = useState(rule.autoInvestigate)
  const [autoSeverity, setAutoSeverity] = useState<EventSeverity>(rule.autoInvestigateSeverity)
  const [escalate, setEscalate] = useState(rule.escalateAfterHours === null ? '' : String(rule.escalateAfterHours))
  const [errors, setErrors] = useState<Record<string, string>>({})
  const save = useMutation({
    mutationFn: () => api(`/api/events/rules/${rule.key}`, {
      method: 'PUT',
      body: {
        enabled, thresholds: Object.fromEntries(Object.entries(values).map(([k, v]) => [k, Number(v)])), notifySeverity, notifyRole,
        autoInvestigate, autoInvestigateSeverity: autoSeverity, escalateAfterHours: escalate === '' ? null : Number(escalate),
      },
    }),
    onSuccess: () => { toast.ok('Rule saved. Events are re-evaluated now.'); qc.invalidateQueries({ queryKey: ['events'] }); onClose() },
    onError: (e) => {
      if (e instanceof ApiError) setErrors(Object.fromEntries(Object.entries(e.fieldErrors).map(([k, v]) => [k, v[0]])))
      toast.error(errorText(e, 'Could not save the rule.'))
    },
  })
  return (
    <Dialog open onOpenChange={(o) => !o && onClose()} title={`Configure “${rule.name}”`} description={rule.description}>
      <form className="stack" onSubmit={(e) => { e.preventDefault(); save.mutate() }}>
        <label className="inline-check"><input type="checkbox" checked={enabled} onChange={(e) => setEnabled(e.target.checked)} /> Rule enabled</label>
        {rule.parameters.map((p) => (
          <Field key={p.key} label={p.label} htmlFor={`p-${p.key}`} hint={`${p.min}–${p.max}${p.unit ? ` ${p.unit}` : ''} · default ${p.default}`} error={errors[`thresholds.${p.key}`]}>
            <Input id={`p-${p.key}`} type="number" step="any" min={p.min} max={p.max} value={values[p.key]} onChange={(e) => setValues({ ...values, [p.key]: e.target.value })} required />
          </Field>
        ))}
        <div className="form-row">
          <Field label="Notify at severity" htmlFor="r-ns"><Select id="r-ns" value={notifySeverity} onChange={(e) => setNotifySeverity(e.target.value as EventSeverity)}>{SEVERITIES.map((s) => <option key={s} value={s}>{s} and above</option>)}</Select></Field>
          <Field label="Notify role" htmlFor="r-nr"><Select id="r-nr" value={notifyRole} onChange={(e) => setNotifyRole(e.target.value)}>{ROLES.map((r) => <option key={r} value={r}>{r} and above</option>)}</Select></Field>
        </div>
        <label className="inline-check"><input type="checkbox" checked={autoInvestigate} onChange={(e) => setAuto(e.target.checked)} /> Start an investigation automatically</label>
        {autoInvestigate && (
          <Field label="Investigate at severity" htmlFor="r-as"><Select id="r-as" value={autoSeverity} onChange={(e) => setAutoSeverity(e.target.value as EventSeverity)}>{SEVERITIES.map((s) => <option key={s} value={s}>{s} and above</option>)}</Select></Field>
        )}
        <Field label="Escalate to Admins if not acknowledged after (hours)" htmlFor="r-esc" hint="1–720, or empty for never." error={errors.escalateAfterHours}>
          <Input id="r-esc" type="number" min={1} max={720} value={escalate} onChange={(e) => setEscalate(e.target.value)} />
        </Field>
        <div className="stack-actions">
          <Button type="submit" variant="primary" loading={save.isPending}>Save rule</Button>
          <Button type="button" variant="ghost" onClick={onClose}>Cancel</Button>
        </div>
      </form>
    </Dialog>
  )
}
