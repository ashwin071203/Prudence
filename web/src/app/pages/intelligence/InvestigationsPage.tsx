import { useEffect, useState } from 'react'
import { Link, useNavigate, useSearchParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import * as Tabs from '@radix-ui/react-tabs'
import { CalendarClock, ChevronLeft, ChevronRight, Microscope, Pause, Play, Plus, Search, Trash2 } from 'lucide-react'
import { api, ApiError } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { dateTime, relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import { Permission, type EntityListRow, type InvestigationRow, type InvestigationSchedule, type Page } from '../../../lib/types'
import { Badge, Button, Callout, Dialog, EmptyState, ErrorState, Field, Input, PermissionDenied, Select, SkeletonRows, Textarea } from '../../../components/ui'
import { PageHeader } from '../OverviewPage'
import { n } from '../ingestion/shared'
import { KindIcon, errorText, kindInfo } from '../knowledge/shared'
import { Confidence, InvestigationStatusBadge, TRIGGERS } from './shared'

export function InvestigationsPage() {
  const canRead = useCan(Permission.DataRead)
  const canRun = useCan(Permission.InvestigationsRun)
  const [params, setParams] = useSearchParams()
  const tab = params.get('tab') ?? 'all'
  const [creating, setCreating] = useState(params.get('new') === '1')
  useEffect(() => { document.title = 'Investigations · PRUDENCE' }, [])
  return (
    <div className="page-inner">
      <PageHeader eyebrow="Command" title="Investigations"
        lede="Ask why something is happening. Agents collect evidence from the graph, memory and events; findings say what was measured, what was inferred, and what the local model interpreted."
        actions={canRun && canRead ? <Button variant="primary" onClick={() => setCreating(true)}><Plus />New investigation</Button> : undefined} />
      {!canRead ? <div className="panel"><PermissionDenied what="Investigations read synchronized data and require the data.read permission." /></div> : (
        <Tabs.Root value={tab} onValueChange={(v) => setParams(v === 'all' ? {} : { tab: v }, { replace: true })}>
          <Tabs.List className="tabs-list" aria-label="Investigation sections">
            <Tabs.Trigger value="all" className="tab">Investigations</Tabs.Trigger>
            <Tabs.Trigger value="schedules" className="tab">Recurring reviews</Tabs.Trigger>
          </Tabs.List>
          <Tabs.Content value="all" className="tab-panel"><InvestigationList canRun={canRun} onNew={() => setCreating(true)} /></Tabs.Content>
          <Tabs.Content value="schedules" className="tab-panel"><Schedules /></Tabs.Content>
        </Tabs.Root>
      )}
      {creating && <NewInvestigationDialog onClose={() => setCreating(false)} />}
    </div>
  )
}

const STATUSES = ['', 'queued', 'running', 'completed', 'needs_review', 'failed', 'cancelled']

function InvestigationList({ canRun, onNew }: { canRun: boolean; onNew: () => void }) {
  const [status, setStatus] = useState('')
  const [page, setPage] = useState(1)
  const q = useQuery({
    queryKey: ['investigations', 'list', status, page],
    queryFn: () => api<Page<InvestigationRow>>(`/api/investigations?page=${page}${status ? `&status=${status}` : ''}`),
    placeholderData: (p) => p,
    refetchInterval: (query) => (query.state.data?.items.some((i) => i.status === 'queued' || i.status === 'running') ? 4000 : false),
  })
  if (q.isPending) return <div className="panel"><SkeletonRows rows={6} /></div>
  if (q.isError) return <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
  const pages = Math.max(1, Math.ceil(q.data.total / q.data.pageSize))
  return (
    <section className="panel" aria-label="Investigations">
      <div className="panel-head filter-bar">
        <Select value={status} onChange={(e) => { setStatus(e.target.value); setPage(1) }} aria-label="Filter by status">
          {STATUSES.map((s) => <option key={s} value={s}>{s ? s.replace('_', ' ') : 'Every status'}</option>)}
        </Select>
      </div>
      {q.data.items.length === 0 ? (
        status ? <EmptyState icon={<Microscope />} title="None with this status">Choose another status.</EmptyState> : (
          <EmptyState icon={<Microscope />} title="No investigations yet" action={canRun ? <Button variant="primary" onClick={onNew}><Plus />Ask a question</Button> : undefined}>
            Start one from a question (“Why is the checkout release late?”), from an item on the organization map, or from an event. Rules such as “Blocked work” also start them automatically.
          </EmptyState>
        )
      ) : (
        <>
          <div className="table-wrap">
            <table className="table">
              <thead><tr><th>Investigation</th><th>Status</th><th>Findings</th><th>Confidence</th><th>Started</th></tr></thead>
              <tbody>
                {q.data.items.map((i) => (
                  <tr key={i.id}>
                    <td>
                      <Link to={`/app/investigations/${i.id}`}>{i.title}</Link>
                      <div className="subtle">{TRIGGERS[i.trigger] ?? i.trigger}{i.requestedBy ? ` · ${i.requestedBy}` : ''}{i.aiUsed ? ' · AI interpretation' : ''}</div>
                    </td>
                    <td><InvestigationStatusBadge status={i.status} />{(i.status === 'running' || i.status === 'queued') && i.phase && <div className="subtle">{i.phase}</div>}</td>
                    <td className="num">{n(i.findings)}</td>
                    <td><Confidence value={i.confidence} /></td>
                    <td title={dateTime(i.createdAt)}>{relativeTime(i.createdAt)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          {pages > 1 && (
            <div className="panel-foot pager">
              <span>{n(q.data.total)} investigations · page {page} of {pages}</span>
              <span>
                <Button size="sm" variant="ghost" disabled={page <= 1} onClick={() => setPage(page - 1)} aria-label="Previous page"><ChevronLeft /></Button>
                <Button size="sm" variant="ghost" disabled={page >= pages} onClick={() => setPage(page + 1)} aria-label="Next page"><ChevronRight /></Button>
              </span>
            </div>
          )}
        </>
      )}
    </section>
  )
}

export function NewInvestigationDialog({ onClose, subject }: { onClose: () => void; subject?: { id: string; title: string; kind: string } }) {
  const qc = useQueryClient()
  const navigate = useNavigate()
  const [question, setQuestion] = useState('')
  const [picked, setPicked] = useState(subject ?? null)
  const [find, setFind] = useState('')
  const [error, setError] = useState<string | null>(null)
  const search = useQuery({
    queryKey: ['knowledge', 'entities', 'pick', find],
    queryFn: () => api<Page<EntityListRow>>(`/api/knowledge/entities?q=${encodeURIComponent(find)}&page=1`),
    enabled: !subject && find.trim().length >= 2,
  })
  const create = useMutation({
    mutationFn: () => api<{ id: string; duplicate: boolean }>('/api/investigations', { method: 'POST', body: { question: question.trim() || null, subjectId: picked?.id ?? null } }),
    onSuccess: (r) => {
      toast.ok(r.duplicate ? 'The same investigation is already under way — opening it.' : 'Investigation started.')
      qc.invalidateQueries({ queryKey: ['investigations'] })
      onClose()
      navigate(`/app/investigations/${r.id}`)
    },
    onError: (e) => setError(e instanceof ApiError ? (Object.values(e.fieldErrors)[0]?.[0] ?? e.detail ?? e.title) : 'Could not start the investigation.'),
  })
  const candidates = (search.data?.items ?? []).filter((r) => r.entity.kind !== 'person').slice(0, 8)
  return (
    <Dialog open onOpenChange={(o) => !o && onClose()} title="New investigation"
      description="Ask a question, pick an item to examine, or both. Agents only read data; nothing is changed.">
      <form className="stack" onSubmit={(e) => { e.preventDefault(); setError(null); create.mutate() }}>
        <Field label="Question" htmlFor="inv-q" hint="For example: Why is the payments release late? What is blocking checkout?">
          <Textarea id="inv-q" value={question} onChange={(e) => setQuestion(e.target.value)} maxLength={1000} rows={2} />
        </Field>
        <Field label="Item to examine (optional)" htmlFor="inv-s" hint="Projects, work items, repositories, documents, teams… People cannot be investigated.">
          {picked ? (
            <div className="picked"><KindIcon kind={picked.kind} /><span>{picked.title}</span><span className="subtle">{kindInfo(picked.kind).label.toLowerCase()}</span>
              {!subject && <Button type="button" size="sm" variant="ghost" onClick={() => setPicked(null)}>Change</Button>}</div>
          ) : (
            <>
              <div className="search-inline"><Search size={15} aria-hidden /><Input id="inv-s" value={find} onChange={(e) => setFind(e.target.value)} placeholder="Search the organization map" autoComplete="off" /></div>
              {find.trim().length >= 2 && (
                <ul className="pick-list" aria-label="Matching items">
                  {search.isPending ? <li className="subtle">Searching…</li> : candidates.length === 0 ? <li className="subtle">No matching items.</li>
                    : candidates.map((r) => (
                      <li key={r.entity.id}><button type="button" onClick={() => setPicked({ id: r.entity.id, title: r.entity.title, kind: r.entity.kind })}>
                        <KindIcon kind={r.entity.kind} />{r.entity.title}<span className="subtle">{kindInfo(r.entity.kind).label.toLowerCase()}</span></button></li>
                    ))}
                </ul>
              )}
            </>
          )}
        </Field>
        {error && <Callout tone="warn">{error}</Callout>}
        <div className="stack-actions">
          <Button type="submit" variant="primary" loading={create.isPending} disabled={!question.trim() && !picked}><Microscope />Start investigation</Button>
          <Button type="button" variant="ghost" onClick={onClose}>Cancel</Button>
        </div>
        <p className="subtle">Runs on this server. With the local language model it can take a few minutes on a CPU; you can leave this page.</p>
      </form>
    </Dialog>
  )
}

function Schedules() {
  const canManage = useCan(Permission.EventsManage)
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['investigations', 'schedules'], queryFn: () => api<InvestigationSchedule[]>('/api/investigations/schedules') })
  const [name, setName] = useState('')
  const [interval, setInterval] = useState<'daily' | 'weekly'>('weekly')
  const [startNow, setStartNow] = useState(true)
  const [error, setError] = useState<string | null>(null)
  const refresh = () => qc.invalidateQueries({ queryKey: ['investigations'] })
  const create = useMutation({
    mutationFn: () => api('/api/investigations/schedules', { method: 'POST', body: { name: name.trim(), interval, enabled: true, startNow } }),
    onSuccess: () => { toast.ok('Recurring review scheduled.'); setName(''); setError(null); refresh() },
    onError: (e) => setError(e instanceof ApiError ? (Object.values(e.fieldErrors)[0]?.[0] ?? e.detail ?? e.title) : 'Could not create the schedule.'),
  })
  const update = useMutation({
    mutationFn: (s: InvestigationSchedule) => api(`/api/investigations/schedules/${s.id}`, { method: 'PUT', body: { name: s.name, interval: s.interval, enabled: !s.enabled } }),
    onSuccess: refresh, onError: (e) => toast.error(errorText(e, 'Could not update the schedule.')),
  })
  const remove = useMutation({
    mutationFn: (id: string) => api(`/api/investigations/schedules/${id}`, { method: 'DELETE' }),
    onSuccess: () => { toast.ok('Schedule deleted.'); refresh() }, onError: (e) => toast.error(errorText(e, 'Could not delete the schedule.')),
  })
  if (q.isPending) return <div className="panel"><SkeletonRows rows={3} /></div>
  if (q.isError) return <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
  return (
    <div className="stack">
      <Callout>A recurring review looks at all open events, their history and how they relate, then summarises what needs attention. It reads data only.</Callout>
      <section className="panel" aria-label="Schedules">
        {q.data.length === 0 ? <EmptyState icon={<CalendarClock />} title="No recurring reviews">{canManage ? 'Create one below.' : 'Managers can schedule daily or weekly reviews.'}</EmptyState> : (
          <div className="table-wrap">
            <table className="table">
              <thead><tr><th>Name</th><th>Every</th><th>Next run</th><th>Last run</th><th><span className="sr-only">Actions</span></th></tr></thead>
              <tbody>
                {q.data.map((s) => (
                  <tr key={s.id}>
                    <td>{s.name} {!s.enabled && <Badge tone="warn">paused</Badge>}</td>
                    <td>{s.interval === 'daily' ? 'day' : 'week'}</td>
                    <td title={dateTime(s.nextRunAt)}>{s.enabled ? relativeTime(s.nextRunAt) : '—'}</td>
                    <td>{s.lastInvestigationId ? <Link to={`/app/investigations/${s.lastInvestigationId}`}>{relativeTime(s.lastRunAt)}</Link> : 'not yet'}</td>
                    <td className="row-actions">
                      {canManage && <>
                        <Button size="sm" variant="ghost" onClick={() => update.mutate(s)} aria-label={s.enabled ? `Pause ${s.name}` : `Resume ${s.name}`}>{s.enabled ? <Pause /> : <Play />}</Button>
                        <Button size="sm" variant="ghost" onClick={() => { if (confirm(`Delete the schedule “${s.name}”? Past investigations are kept.`)) remove.mutate(s.id) }} aria-label={`Delete ${s.name}`}><Trash2 /></Button>
                      </>}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </section>
      {canManage && (
        <form className="panel panel-body stack" onSubmit={(e) => { e.preventDefault(); create.mutate() }} aria-label="New recurring review">
          <div className="form-row">
            <Field label="Name" htmlFor="sch-name"><Input id="sch-name" value={name} onChange={(e) => setName(e.target.value)} maxLength={120} required placeholder="Weekly delivery review" /></Field>
            <Field label="Every" htmlFor="sch-int"><Select id="sch-int" value={interval} onChange={(e) => setInterval(e.target.value as 'daily' | 'weekly')}><option value="daily">Day</option><option value="weekly">Week</option></Select></Field>
          </div>
          <label className="inline-check"><input type="checkbox" checked={startNow} onChange={(e) => setStartNow(e.target.checked)} /> Run the first review now</label>
          {error && <Callout tone="warn">{error}</Callout>}
          <div><Button type="submit" variant="primary" loading={create.isPending} disabled={!name.trim()}><CalendarClock />Schedule review</Button></div>
        </form>
      )}
    </div>
  )
}
