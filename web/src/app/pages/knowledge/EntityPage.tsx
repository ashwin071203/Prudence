import { useEffect, useMemo, useState } from 'react'
import { Link, useNavigate, useParams, useSearchParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import * as Tabs from '@radix-ui/react-tabs'
import { ArrowLeft, ChevronLeft, ChevronRight, Clock, Database, ExternalLink, GitMerge, Network, RefreshCw, Scissors, ShieldAlert, ShieldCheck, Undo2 } from 'lucide-react'
import { ApiError, api } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { dateTime, relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import { Permission, type EntityDetail, type EntityMemoryItem, type GraphEdge, type Page, type PersonRow, type RelationRow, type TimelineEvent } from '../../../lib/types'
import { Badge, Button, Callout, Dialog, EmptyState, ErrorState, Input, PermissionDenied, SkeletonRows, Textarea } from '../../../components/ui'
import { n } from '../ingestion/shared'
import { EdgePanel, RejectControls } from './OrganizationMapPage'
import { EntityPredictionsTab, PREDICTABLE_KINDS } from '../predictions/EntityPredictions'
import { EntityFlags, EntityLink, EntityStatus, KindIcon, METHODS, errorText, kindInfo, period, relationLabel } from './shared'

export function EntityPage() {
  const { id = '' } = useParams()
  const canRead = useCan(Permission.DataRead)
  const q = useQuery({ queryKey: ['knowledge', 'entity', id], queryFn: () => api<EntityDetail>(`/api/knowledge/entities/${id}`), enabled: canRead })
  const [params, setParams] = useSearchParams()
  const tab = params.get('tab') ?? 'overview'
  useEffect(() => { document.title = `${q.data?.entity.title ?? 'Entity'} · Organization Map · PRUDENCE` }, [q.data])

  const back = <Link to="/app/organization-map" className="back-link"><ArrowLeft size={14} aria-hidden />Organization Map</Link>
  if (!canRead) return <div className="page-inner">{back}<div className="panel"><PermissionDenied what="Entity profiles are built from synchronized data and require the data.read permission." /></div></div>
  if (q.isPending) return <div className="page-inner">{back}<div className="panel"><SkeletonRows rows={8} /></div></div>
  if (q.isError) {
    const notFound = q.error instanceof ApiError && q.error.isNotFound
    return (
      <div className="page-inner">{back}
        <div className="panel">{notFound
          ? <EmptyState icon={<Network />} title="Entity not found">It may have been merged into another entity or removed when its integration was deleted.</EmptyState>
          : <ErrorState error={q.error} onRetry={() => q.refetch()} />}</div>
      </div>
    )
  }
  const d = q.data
  const e = d.entity
  const isPerson = e.kind === 'person'
  const setTab = (v: string) => { const p = new URLSearchParams(params); if (v === 'overview') p.delete('tab'); else p.set('tab', v); setParams(p, { replace: true }) }

  return (
    <div className="page-inner">
      {back}
      <div className="page-head">
        <div>
          <p className="eyebrow"><KindIcon kind={e.kind} /> {kindInfo(e.kind).label}{d.source?.integration ? ` · ${d.source.integration}` : ''}</p>
          <h1 className="display page-title">{e.title}</h1>
          <div className="badge-row"><EntityStatus e={e} /><EntityFlags e={e} /></div>
        </div>
        <div className="page-actions">
          {e.sourceUrl && <a className="btn" href={e.sourceUrl} target="_blank" rel="noreferrer noopener"><ExternalLink />Open at source</a>}
          <Link className="btn" to={`/app/organization-map?focus=${e.id}`}><Network />Show on map</Link>
          <CurateActions d={d} />
        </div>
      </div>

      {d.mergedInto && <Callout tone="warn">This entity was merged into <Link to={`/app/organization-map/entities/${d.mergedInto.id}`}>{d.mergedInto.title}</Link>.</Callout>}
      {d.outdatedAt && <Callout tone="warn" icon={<Clock aria-hidden />}>Marked outdated {relativeTime(d.outdatedAt)}{d.outdatedNote ? `: “${d.outdatedNote}”` : '.'} Its memory passages are left out of search unless you include outdated items.</Callout>}
      {d.deletedAtSource && <Callout tone="warn">The provider stopped returning this item {relativeTime(d.deletedAtSource)}. Its relationships and history are kept as they were.</Callout>}
      {e.isStub && <Callout>Another record mentions this item, but PRUDENCE has not read it — the title may be just a reference key. It fills in if the item is synchronized.</Callout>}
      {d.personPolicy && <Callout icon={<ShieldCheck aria-hidden />}>{d.personPolicy}</Callout>}

      <Tabs.Root value={tab} onValueChange={setTab}>
        <Tabs.List className="tabs-list" aria-label="Entity sections">
          <Tabs.Trigger value="overview" className="tab">Overview</Tabs.Trigger>
          <Tabs.Trigger value="relationships" className="tab">Relationships <span className="tab-count">{d.relationships.filter((r) => r.current && !r.rejected).length}</span></Tabs.Trigger>
          {!isPerson && <Tabs.Trigger value="timeline" className="tab">Timeline <span className="tab-count">{d.timelineEvents}</span></Tabs.Trigger>}
          {!isPerson && <Tabs.Trigger value="memory" className="tab">Memory <span className="tab-count">{d.memoryPassages}</span></Tabs.Trigger>}
          {PREDICTABLE_KINDS.includes(e.kind) && <Tabs.Trigger value="predictions" className="tab">Predictions</Tabs.Trigger>}
        </Tabs.List>
        <Tabs.Content value="overview" className="tab-panel"><OverviewTab d={d} /></Tabs.Content>
        <Tabs.Content value="relationships" className="tab-panel"><RelationshipsTab d={d} /></Tabs.Content>
        {!isPerson && <Tabs.Content value="timeline" className="tab-panel"><TimelineTab id={e.id} /></Tabs.Content>}
        {!isPerson && <Tabs.Content value="memory" className="tab-panel"><MemoryTab id={e.id} /></Tabs.Content>}
        {PREDICTABLE_KINDS.includes(e.kind) && <Tabs.Content value="predictions" className="tab-panel"><EntityPredictionsTab id={e.id} kind={e.kind} /></Tabs.Content>}
      </Tabs.Root>
    </div>
  )
}

function CurateActions({ d }: { d: EntityDetail }) {
  const canCurate = useCan(Permission.KnowledgeCurate)
  const qc = useQueryClient()
  const [outdatedOpen, setOutdatedOpen] = useState(false)
  const [mergeOpen, setMergeOpen] = useState(false)
  const [note, setNote] = useState('')
  const refresh = () => qc.invalidateQueries({ queryKey: ['knowledge'] })
  const reprocess = useMutation({
    mutationFn: () => api<{ records: number }>('/api/knowledge/reprocess', { method: 'POST', body: { entityId: d.entity.id } }),
    onSuccess: (r) => { toast.ok(`Reprocessing ${r.records} source record${r.records === 1 ? '' : 's'} from stored data. Nothing is re-fetched from the provider.`); refresh() },
    onError: (e) => toast.error(errorText(e, 'Could not request reprocessing.')),
  })
  const markOutdated = useMutation({
    mutationFn: () => api(`/api/knowledge/entities/${d.entity.id}/outdated`, { method: 'POST', body: { reason: note.trim() || null } }),
    onSuccess: () => { toast.ok('Marked as outdated.'); setOutdatedOpen(false); setNote(''); refresh(); qc.invalidateQueries({ queryKey: ['memory'] }) },
    onError: (e) => toast.error(errorText(e, 'Could not mark as outdated.')),
  })
  const clearOutdated = useMutation({
    mutationFn: () => api(`/api/knowledge/entities/${d.entity.id}/outdated`, { method: 'DELETE' }),
    onSuccess: () => { toast.ok('Marked as current.'); refresh(); qc.invalidateQueries({ queryKey: ['memory'] }) },
    onError: (e) => toast.error(errorText(e, 'Could not update.')),
  })
  if (!canCurate) return null
  const isPerson = d.entity.kind === 'person'
  return (
    <>
      {!isPerson && <Button loading={reprocess.isPending} onClick={() => reprocess.mutate()} title="Re-derive this item from the raw records PRUDENCE already stores"><RefreshCw />Reprocess</Button>}
      {isPerson && <Button onClick={() => setMergeOpen(true)}><GitMerge />Merge into…</Button>}
      {!isPerson && (d.outdatedAt
        ? <Button loading={clearOutdated.isPending} onClick={() => clearOutdated.mutate()}><Undo2 />Mark current</Button>
        : <Button onClick={() => setOutdatedOpen(true)}><Clock />Mark outdated…</Button>)}
      <Dialog open={outdatedOpen} onOpenChange={setOutdatedOpen} title="Mark as outdated"
        description="Outdated items stay visible and keep their history, but their memory passages are left out of search by default. Recorded in the audit log.">
        <form onSubmit={(e) => { e.preventDefault(); markOutdated.mutate() }} className="stack">
          <Textarea rows={3} maxLength={1000} value={note} onChange={(e) => setNote(e.target.value)} placeholder="What changed? (optional)" aria-label="Note" />
          <div className="form-actions">
            <Button type="button" variant="ghost" onClick={() => setOutdatedOpen(false)}>Cancel</Button>
            <Button type="submit" variant="primary" loading={markOutdated.isPending}>Mark outdated</Button>
          </div>
        </form>
      </Dialog>
      {isPerson && <MergeDialog open={mergeOpen} onOpenChange={setMergeOpen} person={d} />}
    </>
  )
}

function MergeDialog({ open, onOpenChange, person }: { open: boolean; onOpenChange: (o: boolean) => void; person: EntityDetail }) {
  const qc = useQueryClient()
  const navigate = useNavigate()
  const [q, setQ] = useState('')
  const [debounced, setDebounced] = useState('')
  const [target, setTarget] = useState<PersonRow | null>(null)
  useEffect(() => { const t = setTimeout(() => setDebounced(q.trim()), 250); return () => clearTimeout(t) }, [q])
  useEffect(() => { if (!open) { setQ(''); setTarget(null) } }, [open])
  const results = useQuery({
    queryKey: ['knowledge', 'people', 'merge-pick', debounced],
    queryFn: () => api<Page<PersonRow>>(`/api/knowledge/people?q=${encodeURIComponent(debounced)}`),
    enabled: open && debounced.length >= 2,
  })
  const merge = useMutation({
    mutationFn: () => api<{ personId: string }>(`/api/knowledge/people/${person.entity.id}/merge`, { method: 'POST', body: { intoId: target!.entity.id } }),
    onSuccess: (r) => { toast.ok('Merged.'); qc.invalidateQueries({ queryKey: ['knowledge'] }); onOpenChange(false); navigate(`/app/organization-map/entities/${r.personId}`) },
    onError: (e) => toast.error(errorText(e, 'Could not merge.')),
  })
  const candidates = (results.data?.items ?? []).filter((p) => p.entity.id !== person.entity.id)
  return (
    <Dialog open={open} onOpenChange={onOpenChange} title={`Merge ${person.entity.title} into another person`}
      description="All accounts, relationships and history move to the person you choose. You can separate an account again later. Recorded in the audit log.">
      <div className="stack">
        <Input value={q} onChange={(e) => { setQ(e.target.value); setTarget(null) }} placeholder="Search people by name, e-mail or handle" aria-label="Search people" autoFocus />
        {debounced.length >= 2 && (results.isPending ? <SkeletonRows rows={2} /> : results.isError ? <ErrorState error={results.error} /> : candidates.length === 0
          ? <p className="subtle">No one else matches “{debounced}”.</p>
          : (
            <ul className="pick-list" role="listbox" aria-label="People">
              {candidates.map((p) => (
                <li key={p.entity.id}>
                  <button type="button" role="option" aria-selected={target?.entity.id === p.entity.id} className={`picker-item ${target?.entity.id === p.entity.id ? 'is-on' : ''}`} onClick={() => setTarget(p)}>
                    <span>{p.entity.title}</span><span className="subtle">{p.systems.join(', ')}</span>{p.member && <Badge tone="wine">member</Badge>}
                  </button>
                </li>
              ))}
            </ul>
          ))}
        <div className="form-actions">
          <Button variant="ghost" onClick={() => onOpenChange(false)}>Cancel</Button>
          <Button variant="primary" disabled={!target} loading={merge.isPending} onClick={() => merge.mutate()}>{target ? `Merge into ${target.entity.title}` : 'Choose a person'}</Button>
        </div>
      </div>
    </Dialog>
  )
}

function OverviewTab({ d }: { d: EntityDetail }) {
  const attrs = Object.entries(d.attributes ?? {}).filter(([, v]) => v !== null && v !== '' && typeof v !== 'object')
  return (
    <div className="grid-2 grid-2-wide">
      <div className="stack">
        {d.entity.kind === 'person' && <IdentitiesPanel d={d} />}
        {attrs.length > 0 && (
          <section className="panel" aria-labelledby="attr-h">
            <div className="panel-head"><h2 id="attr-h" className="panel-title">Details from the source</h2></div>
            <div className="panel-body">
              <dl className="kv kv-2">{attrs.map(([k, v]) => <div key={k}><dt>{k.replace(/_/g, ' ')}</dt><dd>{String(v)}</dd></div>)}</dl>
            </div>
            <div className="panel-foot">Copied from the source record by the {d.normalizerVersion ?? ''} normalizer; not edited by PRUDENCE.</div>
          </section>
        )}
        <section className="panel" aria-labelledby="rel-sum-h">
          <div className="panel-head"><h2 id="rel-sum-h" className="panel-title">Current relationships</h2></div>
          <RelationSummary rows={d.relationships.filter((r) => r.current && !r.rejected)} />
        </section>
      </div>
      <section className="panel" aria-labelledby="prov-h">
        <div className="panel-head"><h2 id="prov-h" className="panel-title">Provenance</h2></div>
        <div className="panel-body">
          <dl className="kv">
            {d.source ? (
              <div><dt>Defined by</dt><dd><Link to={`/app/data-explorer?record=${d.source.id}`}><Database size={12} aria-hidden /> {d.source.title ?? 'source record'}</Link><br /><span className="subtle">{d.source.integration} · {d.source.stream} · v{d.source.version}{d.source.deleted ? ' · deleted at source' : ''}</span></dd></div>
            ) : <div><dt>Defined by</dt><dd className="subtle">{d.entity.isStub ? 'Not read yet — only mentioned' : d.entity.kind === 'person' ? 'Accounts below' : 'PRUDENCE directory'}</dd></div>}
            <div><dt>Created at source</dt><dd>{d.sourceCreatedAt ? dateTime(d.sourceCreatedAt) : '—'}</dd></div>
            <div><dt>Changed at source</dt><dd>{d.sourceUpdatedAt ? dateTime(d.sourceUpdatedAt) : '—'}</dd></div>
            <div><dt>First seen by PRUDENCE</dt><dd title={dateTime(d.firstSeenAt)}>{relativeTime(d.firstSeenAt)}</dd></div>
            <div><dt>Last confirmed</dt><dd title={dateTime(d.lastSeenAt)}>{relativeTime(d.lastSeenAt)}</dd></div>
            <div><dt>Records with evidence</dt><dd>{n(d.evidenceRecords)}</dd></div>
            <div><dt>Key</dt><dd className="mono">{d.key}</dd></div>
            {d.refKey && <div><dt>Referred to as</dt><dd className="mono">{d.refKey}</dd></div>}
          </dl>
        </div>
      </section>
    </div>
  )
}

function RelationSummary({ rows }: { rows: RelationRow[] }) {
  const groups = useMemo(() => {
    const m = new Map<string, RelationRow[]>()
    for (const r of rows) { const k = `${r.type}|${r.direction}`; m.set(k, [...(m.get(k) ?? []), r]) }
    return [...m.entries()].sort((a, b) => b[1].length - a[1].length)
  }, [rows])
  if (rows.length === 0) return <div className="panel-body"><p className="subtle">No current relationships.</p></div>
  return (
    <div className="panel-body">
      <dl className="rel-summary">
        {groups.map(([k, list]) => {
          const [type, dir] = k.split('|') as [string, 'in' | 'out']
          // Deduplicate: the same pair may be asserted by several records.
          const others = [...new Map(list.map((r) => [r.other.id, r.other])).values()]
          return (
            <div key={k}>
              <dt>{relationLabel(type, dir)}</dt>
              <dd>{others.slice(0, 12).map((o) => <EntityLink key={o.id} e={o} />)}{others.length > 12 && <span className="subtle">and {others.length - 12} more</span>}</dd>
            </div>
          )
        })}
      </dl>
    </div>
  )
}

function IdentitiesPanel({ d }: { d: EntityDetail }) {
  const canCurate = useCan(Permission.KnowledgeCurate)
  const qc = useQueryClient()
  const navigate = useNavigate()
  const split = useMutation({
    mutationFn: (id: string) => api<{ personId: string }>(`/api/knowledge/identities/${id}/split`, { method: 'POST' }),
    onSuccess: (r) => {
      toast.ok('Separated into its own person. Records that named this account are being reprocessed.')
      qc.invalidateQueries({ queryKey: ['knowledge'] })
      navigate(`/app/organization-map/entities/${r.personId}`)
    },
    onError: (e) => toast.error(errorText(e, 'Could not separate the account.')),
  })
  return (
    <section className="panel" aria-labelledby="ids-h">
      <div className="panel-head"><h2 id="ids-h" className="panel-title">Accounts</h2></div>
      <div className="table-wrap">
        <table className="table">
          <thead><tr><th>Application</th><th>Account</th><th>How it was matched</th><th>Seen</th>{canCurate && d.identities.length > 1 && <th><span className="sr-only">Actions</span></th>}</tr></thead>
          <tbody>
            {d.identities.map((i) => (
              <tr key={i.id}>
                <td>{i.system}{i.isBot && <> <Badge>bot</Badge></>}</td>
                <td>{i.displayName ?? '—'}{i.handle && <span className="subtle"> @{i.handle}</span>}{i.email && <div className="subtle">{i.email}</div>}</td>
                <td className="subtle">{d.identityMethods[i.method] ?? i.method}</td>
                <td title={`First ${dateTime(i.firstSeenAt)} · last ${dateTime(i.lastSeenAt)}`}>{relativeTime(i.lastSeenAt)}</td>
                {canCurate && d.identities.length > 1 && (
                  <td><Button size="sm" variant="ghost" loading={split.isPending && split.variables === i.id} onClick={() => split.mutate(i.id)} title="This account belongs to someone else"><Scissors />Separate</Button></td>
                )}
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      <div className="panel-foot">Accounts are joined automatically only on matching account ids or identical e-mail addresses. Everything else is a suggestion for a person to confirm.</div>
    </section>
  )
}

function RelationshipsTab({ d }: { d: EntityDetail }) {
  const [explain, setExplain] = useState<RelationRow | null>(null)
  const current = d.relationships.filter((r) => r.current && !r.rejected)
  const past = d.relationships.filter((r) => !r.current && !r.rejected)
  const rejected = d.relationships.filter((r) => r.rejected)
  const edge: GraphEdge | null = explain ? {
    id: explain.id, type: explain.type, from: explain.direction === 'out' ? d.entity.id : explain.other.id, to: explain.direction === 'out' ? explain.other.id : d.entity.id,
    current: explain.current, validFrom: explain.validFrom, validTo: explain.validTo, evidence: 1, methods: [explain.method], confidence: explain.confidence,
  } : null
  if (d.relationships.length === 0) return <div className="panel"><EmptyState icon={<Network />} title="No relationships">No synchronized record links this {kindInfo(d.entity.kind).label.toLowerCase()} to anything else yet.</EmptyState></div>
  return (
    <div className="stack">
      <RelationTable title="Current" rows={current} onExplain={setExplain} empty="No current relationships." />
      {past.length > 0 && <RelationTable title="History" rows={past} onExplain={setExplain} empty="" />}
      {rejected.length > 0 && <RelationTable title="Marked incorrect" rows={rejected} onExplain={setExplain} empty="" />}
      <Dialog open={!!edge} onOpenChange={(o) => { if (!o) setExplain(null) }} title="Why PRUDENCE shows this" wide>
        {edge && <EdgePanel edge={edge} onClose={() => setExplain(null)} />}
      </Dialog>
    </div>
  )
}

function RelationTable({ title, rows, onExplain, empty }: { title: string; rows: RelationRow[]; onExplain: (r: RelationRow) => void; empty: string }) {
  return (
    <section className="panel" aria-label={title}>
      <div className="panel-head"><h2 className="panel-title">{title} <span className="subtle">({rows.length})</span></h2></div>
      {rows.length === 0 ? <div className="panel-body"><p className="subtle">{empty}</p></div> : (
        <div className="table-wrap">
          <table className="table">
            <thead><tr><th>Relationship</th><th>With</th><th>Period</th><th>Basis</th><th><span className="sr-only">Actions</span></th></tr></thead>
            <tbody>
              {rows.map((r) => (
                <tr key={r.id} className={r.rejected ? 'is-rejected' : ''}>
                  <td>{relationLabel(r.type, r.direction)}</td>
                  <td><EntityLink e={r.other} showKind /> <EntityFlags e={r.other} /></td>
                  <td className="subtle">{period(r.validFrom, r.validTo, r.explicitPeriod)}</td>
                  <td><Badge title={METHODS[r.method]}>{r.method.replace(/_/g, ' ')}</Badge>{r.rejectedReason && <div className="subtle">{r.rejectedReason}</div>}</td>
                  <td className="row-actions">
                    <Button size="sm" variant="ghost" onClick={() => onExplain(r)}>Explain</Button>
                    <RejectControls id={r.id} rejected={r.rejected} />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </section>
  )
}

export function TimelineList({ items, showEntity }: { items: TimelineEvent[]; showEntity?: boolean }) {
  return (
    <ol className="timeline">
      {items.map((t) => (
        <li key={t.id}>
          <time dateTime={t.occurredAt} title={dateTime(t.occurredAt)}>{dateTime(t.occurredAt)}</time>
          <div className="tl-body">
            <Badge>{t.kind.replace(/_/g, ' ')}</Badge>
            <span>{t.summary}</span>
            {showEntity && <EntityLink e={t.entity} />}
            {t.actor && <span className="subtle">by <EntityLink e={t.actor} /></span>}
            {t.sourceRecordId && <Link className="subtle tl-src" to={`/app/data-explorer?record=${t.sourceRecordId}`}>source</Link>}
          </div>
        </li>
      ))}
    </ol>
  )
}

function TimelineTab({ id }: { id: string }) {
  const [page, setPage] = useState(1)
  const q = useQuery({ queryKey: ['knowledge', 'timeline', id, page], queryFn: () => api<Page<TimelineEvent>>(`/api/knowledge/timeline?entityId=${id}&page=${page}`), placeholderData: (p) => p })
  if (q.isPending) return <div className="panel"><SkeletonRows rows={6} /></div>
  if (q.isError) return <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
  if (q.data.total === 0) return <div className="panel"><EmptyState icon={<Clock />} title="No recorded events">Events come from timestamps and change histories in the source records — creation, status changes, assignments, merges.</EmptyState></div>
  const pages = Math.max(1, Math.ceil(q.data.total / q.data.pageSize))
  return (
    <section className="panel">
      <div className="panel-body"><TimelineList items={q.data.items} /></div>
      <div className="panel-foot pager">
        <span>{n(q.data.total)} event{q.data.total === 1 ? '' : 's'}, newest first. Times are as reported by the provider.</span>
        <span>
          <Button size="sm" variant="ghost" disabled={page <= 1} onClick={() => setPage(page - 1)} aria-label="Previous page"><ChevronLeft /></Button>
          <Button size="sm" variant="ghost" disabled={page >= pages} onClick={() => setPage(page + 1)} aria-label="Next page"><ChevronRight /></Button>
        </span>
      </div>
    </section>
  )
}

function MemoryTab({ id }: { id: string }) {
  const [page, setPage] = useState(1)
  const q = useQuery({
    queryKey: ['memory', 'entity', id, page],
    queryFn: () => api<Page<EntityMemoryItem> & { notice: string }>(`/api/memory/items?entityId=${id}&page=${page}`),
    placeholderData: (p) => p,
  })
  if (q.isPending) return <div className="panel"><SkeletonRows rows={6} /></div>
  if (q.isError) return <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
  if (q.data.total === 0) return <div className="panel"><EmptyState icon={<Database />} title="No memory passages">This item’s source records contained no text to remember (descriptions, comments, messages or page content).</EmptyState></div>
  const pages = Math.max(1, Math.ceil(q.data.total / q.data.pageSize))
  return (
    <div className="stack">
      <Callout icon={<ShieldAlert aria-hidden />}>{q.data.notice}</Callout>
      <section className="panel">
        <ul className="passage-list">
          {q.data.items.map((m) => (
            <li key={m.id} className={m.outdated ? 'is-outdated' : ''}>
              <div className="badge-row">
                <Badge>{m.kind}</Badge>
                {m.tags.map((t) => <Badge key={t} tone="info" title="Keyword match, not a verified conclusion">{t} (keyword)</Badge>)}
                {m.outdated && <Badge tone="warn">outdated</Badge>}
                {!m.embedded && <Badge title="Not yet embedded; found by keyword search only">keyword only</Badge>}
                <span className="subtle">{m.occurredAt ? dateTime(m.occurredAt) : ''}</span>
              </div>
              {m.title && <p className="passage-title">{m.title}</p>}
              <blockquote className="passage-text">{m.text}</blockquote>
              <p className="subtle passage-cite"><Link to={`/app/data-explorer?record=${m.rawRecordId}`}>Source record v{m.recordVersion}</Link>{m.sourceUrl && <> · <a href={m.sourceUrl} target="_blank" rel="noreferrer noopener">open at source<ExternalLink size={11} aria-hidden /></a></>}</p>
            </li>
          ))}
        </ul>
        <div className="panel-foot pager">
          <span>{n(q.data.total)} passage{q.data.total === 1 ? '' : 's'}</span>
          <span>
            <Button size="sm" variant="ghost" disabled={page <= 1} onClick={() => setPage(page - 1)} aria-label="Previous page"><ChevronLeft /></Button>
            <Button size="sm" variant="ghost" disabled={page >= pages} onClick={() => setPage(page + 1)} aria-label="Next page"><ChevronRight /></Button>
          </span>
        </div>
      </section>
    </div>
  )
}
