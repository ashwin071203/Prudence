import { useEffect, useMemo, useState, useSyncExternalStore } from 'react'
import { Link, useNavigate, useSearchParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import * as Tabs from '@radix-ui/react-tabs'
import { Check, ChevronLeft, ChevronRight, Crosshair, ExternalLink, GitMerge, History, List, Loader2, Network, Plug, Search, Users, X } from 'lucide-react'
import { api } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { dateTime, relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import {
  Permission, type EdgeEvidence, type EntityListRow, type GraphData, type GraphEdge, type GraphNode, type IdentitySuggestion, type KnowledgeOverview, type Page, type PersonRow,
} from '../../../lib/types'
import { Badge, Button, Callout, EmptyState, ErrorState, Input, PermissionDenied, Select, SkeletonRows, Textarea } from '../../../components/ui'
import { PageHeader } from '../OverviewPage'
import { n } from '../ingestion/shared'
import { GraphCanvas } from './GraphView'
import { EntityFlags, EntityStatus, KindIcon, METHODS, errorText, kindInfo, period, relationLabel } from './shared'

const DEFAULT_HIDDEN = ['commit', 'record']

function useMedia(query: string) {
  return useSyncExternalStore(
    (cb) => { const m = window.matchMedia(query); m.addEventListener('change', cb); return () => m.removeEventListener('change', cb) },
    () => window.matchMedia(query).matches,
    () => false,
  )
}

export function useKnowledgeOverview() {
  return useQuery({ queryKey: ['knowledge', 'overview'], queryFn: () => api<KnowledgeOverview>('/api/knowledge/overview') })
}

export function OrganizationMapPage() {
  const canRead = useCan(Permission.DataRead)
  const [params, setParams] = useSearchParams()
  const tab = params.get('tab') ?? 'map'
  useEffect(() => { document.title = 'Organization Map · PRUDENCE' }, [])
  const setParam = (changes: Record<string, string | null>) => {
    const next = new URLSearchParams(params)
    for (const [k, v] of Object.entries(changes)) { if (v === null || v === '') next.delete(k); else next.set(k, v) }
    setParams(next, { replace: true })
  }

  return (
    <div className="page-inner">
      <PageHeader eyebrow="Understand" title="Organization Map"
        lede="People, work and documents from your connected applications, and how they relate — each link traceable to the record that asserted it and the period it held." />
      {!canRead ? <div className="panel"><PermissionDenied what="The organization map is built from synchronized data and requires the data.read permission." /></div> : (
        <MapBody tab={tab} params={params} setParam={setParam} />
      )}
    </div>
  )
}

function MapBody({ tab, params, setParam }: { tab: string; params: URLSearchParams; setParam: (c: Record<string, string | null>) => void }) {
  const overview = useKnowledgeOverview()
  if (overview.isPending) return <div className="panel"><SkeletonRows rows={6} /></div>
  if (overview.isError) return <div className="panel"><ErrorState error={overview.error} onRetry={() => overview.refetch()} /></div>
  const o = overview.data
  const entityTotal = Object.values(o.entities).reduce((a, b) => a + b, 0)

  if (o.normalization.records === 0) {
    return (
      <div className="panel">
        <EmptyState icon={<Network />} title="Nothing to map yet" action={<Link className="btn btn-primary" to="/app/integrations"><Plug />Connect an application</Link>}>
          The map is built only from data PRUDENCE has actually read. Connect an application, choose resources and run a sync — people, projects and work items appear here as records are normalized.
        </EmptyState>
      </div>
    )
  }
  if (entityTotal === 0) {
    return (
      <div className="panel">
        <EmptyState icon={o.normalization.pending > 0 ? <Loader2 className="spin" /> : <Network />} title={o.normalization.pending > 0 ? 'Building the map…' : 'No entities derived'}>
          {o.normalization.pending > 0
            ? `${n(o.normalization.pending)} of ${n(o.normalization.records)} records are waiting to be normalized. This page updates as they are processed.`
            : `${n(o.normalization.records)} records were read, but none described people, projects, work or documents that PRUDENCE can map.${o.normalization.failed ? ` ${n(o.normalization.failed)} failed to normalize — see the Data Explorer.` : ''}`}
        </EmptyState>
      </div>
    )
  }

  return (
    <>
      <MapStatus o={o} entityTotal={entityTotal} />
      <Tabs.Root value={tab} onValueChange={(v) => setParam({ tab: v === 'map' ? null : v })}>
        <Tabs.List className="tabs-list" aria-label="Organization map sections">
          <Tabs.Trigger value="map" className="tab">Map</Tabs.Trigger>
          <Tabs.Trigger value="entities" className="tab">Entities</Tabs.Trigger>
          <Tabs.Trigger value="people" className="tab">People{o.openSuggestions > 0 && <span className="tab-count">{o.openSuggestions}</span>}</Tabs.Trigger>
        </Tabs.List>
        <Tabs.Content value="map" className="tab-panel"><MapView o={o} params={params} setParam={setParam} /></Tabs.Content>
        <Tabs.Content value="entities" className="tab-panel"><EntitiesView o={o} params={params} setParam={setParam} /></Tabs.Content>
        <Tabs.Content value="people" className="tab-panel"><PeopleView /></Tabs.Content>
      </Tabs.Root>
    </>
  )
}

function MapStatus({ o, entityTotal }: { o: KnowledgeOverview; entityTotal: number }) {
  const people = o.entities.person ?? 0
  return (
    <section className="panel" aria-label="Map totals">
      <div className="panel-body">
        <div className="count-row count-row-5">
          <div><strong>{n(entityTotal - people)}</strong><span>entities</span></div>
          <div><strong>{n(people)}</strong><span>people · {n(o.identities)} accounts</span></div>
          <div><strong>{n(o.relationships.current)}</strong><span>current relationships</span></div>
          <div><strong>{n(o.relationships.historical)}</strong><span>historical relationships</span></div>
          <div>
            <strong title={dateTime(o.normalization.lastNormalizedAt)}>{o.normalization.pending > 0 ? n(o.normalization.pending) : relativeTime(o.normalization.lastNormalizedAt)}</strong>
            <span>{o.normalization.pending > 0 ? 'records waiting' : 'last normalized'}</span>
          </div>
        </div>
      </div>
      <div className="panel-foot">
        Measured from normalized records (pipeline v{o.normalization.pipeline}). Items only mentioned by other records ({n(o.stubs)}) are not counted.
        {o.normalization.failed > 0 && <> {n(o.normalization.failed)} record{o.normalization.failed === 1 ? '' : 's'} failed to normalize.</>}
        {o.relationships.rejected > 0 && <> {n(o.relationships.rejected)} relationship{o.relationships.rejected === 1 ? ' was' : 's were'} marked incorrect by curators.</>}
      </div>
    </section>
  )
}

// ---------------------------------------------------------------- Map

function MapView({ o, params, setParam }: { o: KnowledgeOverview; params: URLSearchParams; setParam: (c: Record<string, string | null>) => void }) {
  const focus = params.get('focus')
  const depth = params.get('depth') === '2' ? 2 : 1
  const historical = params.get('historical') === '1'
  const narrow = useMedia('(max-width: 760px)')
  const view = narrow ? 'list' : (params.get('view') ?? 'graph')
  const allKinds = useMemo(() => Array.from(new Set([...Object.keys(o.entities), 'person'])).sort((a, b) => kindInfo(a).plural.localeCompare(kindInfo(b).plural)), [o.entities])
  const kindsParam = params.get('kinds')
  const kinds = kindsParam !== null ? kindsParam.split(',').filter(Boolean) : allKinds.filter((k) => !DEFAULT_HIDDEN.includes(k))
  const [selectedNode, setSelectedNode] = useState<string | null>(null)
  const [selectedEdge, setSelectedEdge] = useState<GraphEdge | null>(null)

  const qs = new URLSearchParams({ depth: String(depth) })
  if (focus) qs.set('focus', focus)
  if (historical) qs.set('historical', 'true')
  qs.set('kinds', kinds.join(','))
  const graph = useQuery({ queryKey: ['knowledge', 'graph', qs.toString()], queryFn: () => api<GraphData>(`/api/knowledge/graph?${qs}`), placeholderData: (p) => p })
  useEffect(() => { setSelectedNode(null); setSelectedEdge(null) }, [focus, depth, historical, kindsParam])

  const toggleKind = (k: string) => {
    const next = kinds.includes(k) ? kinds.filter((x) => x !== k) : [...kinds, k]
    setParam({ kinds: next.join(',') || ',' })
  }
  const focusNode = graph.data?.nodes.find((x) => x.id === graph.data?.focus) ?? null
  const nodeById = useMemo(() => new Map((graph.data?.nodes ?? []).map((x) => [x.id, x])), [graph.data])

  return (
    <div className="map-layout">
      <section className="panel map-toolbar" aria-label="Map controls">
        <FocusPicker current={focusNode} onPick={(id) => setParam({ focus: id })} />
        <div className="map-controls">
          <label className="inline-field">Depth
            <Select value={String(depth)} onChange={(e) => setParam({ depth: e.target.value === '1' ? null : e.target.value })} aria-label="Depth">
              <option value="1">Direct links</option>
              <option value="2">Two steps</option>
            </Select>
          </label>
          <label className="inline-check"><input type="checkbox" checked={historical} onChange={(e) => setParam({ historical: e.target.checked ? '1' : null })} /> <History size={14} aria-hidden />Include ended relationships</label>
          {!narrow && (
            <div className="seg" role="group" aria-label="View">
              <button type="button" className={view === 'graph' ? 'seg-on' : ''} aria-pressed={view === 'graph'} onClick={() => setParam({ view: null })}><Network size={14} aria-hidden />Graph</button>
              <button type="button" className={view === 'list' ? 'seg-on' : ''} aria-pressed={view === 'list'} onClick={() => setParam({ view: 'list' })}><List size={14} aria-hidden />List</button>
            </div>
          )}
        </div>
        <div className="chip-row" role="group" aria-label="Kinds shown">
          {allKinds.map((k) => (
            <button key={k} type="button" className={`chip ${kinds.includes(k) ? 'chip-on' : ''}`} aria-pressed={kinds.includes(k)} onClick={() => toggleKind(k)}>
              <KindIcon kind={k} size={12} />{kindInfo(k).plural}{o.entities[k] ? <span className="subtle"> {n(o.entities[k])}</span> : null}
            </button>
          ))}
        </div>
      </section>

      {graph.isPending ? <div className="panel"><SkeletonRows rows={8} /></div>
        : graph.isError ? <div className="panel"><ErrorState error={graph.error} onRetry={() => graph.refetch()} /></div>
        : !graph.data.focus ? (
          <div className="panel"><EmptyState icon={<Network />} title="No relationships yet">Entities exist, but none are linked yet. Choose one above to see it on its own, or open the Entities tab.</EmptyState></div>
        ) : (
          <div className="map-stage">
            <div className="map-main">
              {graph.data.truncated && <Callout tone="warn">Showing the {graph.data.nodes.length} most recently updated connections. Narrow the kinds or focus on a smaller item to see the rest.</Callout>}
              {graph.data.nodes.length === 1 && <Callout>{focusNode?.title} has no {historical ? '' : 'current '}relationships with the kinds shown.</Callout>}
              {view === 'graph'
                ? <GraphCanvas data={graph.data} selectedNode={selectedNode} selectedEdge={selectedEdge?.id ?? null}
                    onSelectNode={(id) => { setSelectedNode(id); setSelectedEdge(null) }} onSelectEdge={(e) => { setSelectedEdge(e); setSelectedNode(null) }} />
                : <NeighbourList data={graph.data} nodeById={nodeById} onFocus={(id) => setParam({ focus: id })} onEvidence={setSelectedEdge} />}
              {graph.isFetching && <p className="subtle map-refreshing" aria-live="polite">Updating…</p>}
            </div>
            <aside className="panel map-side" aria-label="Details">
              {selectedEdge ? <EdgePanel edge={selectedEdge} nodeById={nodeById} onClose={() => setSelectedEdge(null)} />
                : selectedNode && nodeById.get(selectedNode) ? <NodePanel node={nodeById.get(selectedNode)!} isFocus={selectedNode === graph.data.focus} onFocus={() => setParam({ focus: selectedNode })} />
                : <MapLegend focus={focusNode} />}
            </aside>
          </div>
        )}
    </div>
  )
}

function FocusPicker({ current, onPick }: { current: GraphNode | null; onPick: (id: string) => void }) {
  const [q, setQ] = useState('')
  const [debounced, setDebounced] = useState('')
  const [open, setOpen] = useState(false)
  useEffect(() => { const t = setTimeout(() => setDebounced(q.trim()), 250); return () => clearTimeout(t) }, [q])
  const results = useQuery({
    queryKey: ['knowledge', 'entities', 'pick', debounced],
    queryFn: () => api<Page<EntityListRow>>(`/api/knowledge/entities?q=${encodeURIComponent(debounced)}&pageSize=8`),
    enabled: debounced.length >= 2,
  })
  return (
    <div className="focus-picker">
      <div className="focus-current">
        <span className="subtle">Centred on</span>
        {current ? <strong><KindIcon kind={current.kind} /> {current.title}</strong> : <strong>—</strong>}
      </div>
      <div className="search-inline focus-search">
        <Search size={15} aria-hidden />
        <Input value={q} placeholder="Centre on… (name, key, title)" aria-label="Find an entity to centre the map on"
          onChange={(e) => { setQ(e.target.value); setOpen(true) }} onFocus={() => setOpen(true)} onBlur={() => setTimeout(() => setOpen(false), 150)}
          onKeyDown={(e) => { if (e.key === 'Escape') setOpen(false) }} />
        {open && debounced.length >= 2 && (
          <div className="picker-pop" role="listbox" aria-label="Matching entities">
            {results.isPending ? <div className="picker-note">Searching…</div>
              : results.isError ? <div className="picker-note">Search failed.</div>
              : results.data.items.length === 0 ? <div className="picker-note">No entity matches “{debounced}”.</div>
              : results.data.items.map((r) => (
                <button key={r.entity.id} type="button" role="option" aria-selected={false} className="picker-item"
                  onMouseDown={(e) => e.preventDefault()} onClick={() => { onPick(r.entity.id); setQ(''); setOpen(false) }}>
                  <KindIcon kind={r.entity.kind} /><span>{r.entity.title}</span><span className="subtle">{kindInfo(r.entity.kind).label.toLowerCase()} · {r.connections} link{r.connections === 1 ? '' : 's'}</span>
                </button>
              ))}
          </div>
        )}
      </div>
    </div>
  )
}

function NeighbourList({ data, nodeById, onFocus, onEvidence }: { data: GraphData; nodeById: Map<string, GraphNode>; onFocus: (id: string) => void; onEvidence: (e: GraphEdge) => void }) {
  const focus = data.focus!
  const rows = data.edges.filter((e) => e.from === focus || e.to === focus)
    .map((e) => ({ e, other: nodeById.get(e.from === focus ? e.to : e.from)!, dir: (e.from === focus ? 'out' : 'in') as 'in' | 'out' }))
    .filter((r) => r.other)
    .sort((a, b) => Number(b.e.current) - Number(a.e.current) || a.e.type.localeCompare(b.e.type) || a.other.title.localeCompare(b.other.title))
  const second = data.nodes.filter((x) => x.depth === 2).length
  return (
    <div className="panel">
      <ul className="neighbour-list">
        {rows.map(({ e, other, dir }) => (
          <li key={e.id} className={e.current ? '' : 'is-past'}>
            <span className="rel-verb">{relationLabel(e.type, dir)}</span>
            <span className="entity-link"><KindIcon kind={other.kind} /><Link to={`/app/organization-map/entities/${other.id}`}>{other.title}</Link></span>
            <EntityStatus e={other} />
            {!e.current && <Badge>ended</Badge>}
            <span className="neighbour-actions">
              <Button size="sm" variant="ghost" onClick={() => onEvidence(e)}>Evidence ({e.evidence})</Button>
              <Button size="sm" variant="ghost" onClick={() => onFocus(other.id)} aria-label={`Centre on ${other.title}`}><Crosshair size={14} /></Button>
            </span>
          </li>
        ))}
      </ul>
      {second > 0 && <div className="panel-foot">{second} further item{second === 1 ? ' is' : 's are'} two steps away; the graph view shows how they connect.</div>}
    </div>
  )
}

function MapLegend({ focus }: { focus: GraphNode | null }) {
  return (
    <div className="map-legend">
      <h2 className="panel-title">Reading the map</h2>
      <p>{focus ? <>Centred on <strong>{focus.title}</strong>. </> : null}Select an item for its details, or a line for the records that assert it.</p>
      <ul className="legend-list">
        <li><span className="lg-line" /> current relationship</li>
        <li><span className="lg-line lg-past" /> ended relationship (with “include ended”)</li>
        <li><span className="lg-line lg-text" /> found only as a text reference</li>
        <li><span className="lg-node lg-muted" /> mentioned only, deleted at source or outdated</li>
      </ul>
      <p className="subtle">Every relationship comes from a synchronized record. Nothing on this map is inferred by AI.</p>
    </div>
  )
}

function NodePanel({ node, isFocus, onFocus }: { node: GraphNode; isFocus: boolean; onFocus: () => void }) {
  return (
    <div className="map-node-panel">
      <p className="eyebrow"><KindIcon kind={node.kind} /> {kindInfo(node.kind).label}</p>
      <h2 className="panel-title">{node.title}</h2>
      <div className="badge-row"><EntityStatus e={node} /><EntityFlags e={node} /></div>
      <div className="stack-actions">
        <Link className="btn btn-primary btn-sm" to={`/app/organization-map/entities/${node.id}`}>Open profile</Link>
        {!isFocus && <Button size="sm" onClick={onFocus}><Crosshair />Centre here</Button>}
      </div>
      {node.isStub && <p className="subtle">Another record mentions this item, but PRUDENCE has not read it itself — its title and status may be incomplete.</p>}
    </div>
  )
}

export function EdgePanel({ edge, nodeById, onClose }: { edge: GraphEdge; nodeById?: Map<string, GraphNode>; onClose: () => void }) {
  const q = useQuery({
    queryKey: ['knowledge', 'edge', edge.from, edge.to, edge.type],
    queryFn: () => api<EdgeEvidence>(`/api/knowledge/edges?from=${edge.from}&to=${edge.to}&type=${encodeURIComponent(edge.type)}`),
  })
  const from = q.data?.from?.title ?? nodeById?.get(edge.from)?.title ?? '…'
  const to = q.data?.to?.title ?? nodeById?.get(edge.to)?.title ?? '…'
  return (
    <div className="edge-panel">
      <div className="side-head">
        <p className="eyebrow">Relationship evidence</p>
        <Button variant="ghost" size="sm" icon aria-label="Close evidence" onClick={onClose}><X /></Button>
      </div>
      <h2 className="panel-title edge-sentence">{from} <em>{relationLabel(edge.type)}</em> {to}</h2>
      {q.isPending ? <SkeletonRows rows={3} /> : q.isError ? <ErrorState error={q.error} onRetry={() => q.refetch()} /> : (
        <ol className="evidence-list">
          {q.data.rows.map((r) => (
            <li key={r.id} className={r.rejected ? 'is-rejected' : ''}>
              <div className="badge-row">
                {r.rejected ? <Badge tone="danger">marked incorrect</Badge> : r.current ? <Badge tone="ok">current</Badge> : <Badge>ended</Badge>}
                <Badge title={METHODS[r.method]}>{r.method.replace(/_/g, ' ')}</Badge>
                <span className="subtle" title="How certain the normalizer is about this relationship">confidence {Math.round(r.confidence * 100)}%</span>
              </div>
              <p className="ev-period">{period(r.validFrom, r.validTo, r.explicitPeriod)}</p>
              <p className="subtle ev-method">{METHODS[r.method] ?? r.method}{!r.explicitPeriod && ' The start is when PRUDENCE first saw it, or the record’s last change — not necessarily when it began.'}</p>
              {r.record ? (
                <p className="ev-source">
                  From <Link to={`/app/data-explorer?record=${r.record.id}`}>{r.record.title ?? 'a record'}</Link>
                  <span className="subtle"> · {r.record.integration ?? 'integration'} · {r.record.stream} · v{r.record.version}{r.record.deleted ? ' · deleted at source' : ''}</span>
                  {r.record.sourceUrl && <> · <a href={r.record.sourceUrl} target="_blank" rel="noreferrer noopener">source<ExternalLink size={11} aria-hidden /></a></>}
                </p>
              ) : <p className="subtle ev-source">{r.method === 'directory' ? 'From PRUDENCE team membership.' : 'Source record no longer stored.'}</p>}
              {r.identity && <p className="subtle">Person matched through their {r.identity.system} account {r.identity.displayName ?? r.identity.handle}.</p>}
              {r.rejected && r.rejectedReason && <p className="subtle">Reason: {r.rejectedReason}</p>}
              <RejectControls id={r.id} rejected={r.rejected} />
            </li>
          ))}
        </ol>
      )}
    </div>
  )
}

/** Mark a relationship incorrect (it stays rejected through re-processing) or restore it. Curators only; audited. */
export function RejectControls({ id, rejected }: { id: string; rejected: boolean }) {
  const canCurate = useCan(Permission.KnowledgeCurate)
  const qc = useQueryClient()
  const [open, setOpen] = useState(false)
  const [reason, setReason] = useState('')
  const done = () => { qc.invalidateQueries({ queryKey: ['knowledge'] }); setOpen(false); setReason('') }
  const reject = useMutation({
    mutationFn: () => api(`/api/knowledge/relationships/${id}/reject`, { method: 'POST', body: { reason: reason.trim() || null } }),
    onSuccess: () => { toast.ok('Marked as incorrect. It stays hidden even when the source is reprocessed.'); done() },
    onError: (e) => toast.error(errorText(e, 'Could not update the relationship.')),
  })
  const restore = useMutation({
    mutationFn: () => api(`/api/knowledge/relationships/${id}/restore`, { method: 'POST' }),
    onSuccess: () => { toast.ok('Relationship restored.'); done() },
    onError: (e) => toast.error(errorText(e, 'Could not restore the relationship.')),
  })
  if (!canCurate) return null
  if (rejected) return <Button size="sm" variant="ghost" loading={restore.isPending} onClick={() => restore.mutate()}>Restore</Button>
  if (!open) return <Button size="sm" variant="ghost" onClick={() => setOpen(true)}>Mark incorrect…</Button>
  return (
    <form className="reject-form" onSubmit={(e) => { e.preventDefault(); reject.mutate() }}>
      <Textarea rows={2} maxLength={1000} value={reason} onChange={(e) => setReason(e.target.value)} placeholder="Why is this wrong? (optional, recorded in the audit log)" aria-label="Reason" />
      <div className="form-actions">
        <Button type="button" size="sm" variant="ghost" onClick={() => setOpen(false)}>Cancel</Button>
        <Button type="submit" size="sm" variant="danger" loading={reject.isPending}>Mark incorrect</Button>
      </div>
    </form>
  )
}

// ---------------------------------------------------------------- Entities

const STATUS_FILTERS = [['', 'Any status'], ['open', 'Open'], ['in_progress', 'In progress'], ['done', 'Done'], ['cancelled', 'Cancelled'], ['scheduled', 'Scheduled']] as const

function EntitiesView({ o, params, setParam }: { o: KnowledgeOverview; params: URLSearchParams; setParam: (c: Record<string, string | null>) => void }) {
  const kind = params.get('kind') ?? ''
  const status = params.get('status') ?? ''
  const stubs = params.get('stubs') === '1'
  const page = Number(params.get('page') ?? '1') || 1
  const [search, setSearch] = useState(params.get('q') ?? '')
  useEffect(() => {
    const t = setTimeout(() => { if ((params.get('q') ?? '') !== search) setParam({ q: search || null, page: null }) }, 300)
    return () => clearTimeout(t)
  }, [search, params, setParam])
  const qs = new URLSearchParams({ page: String(page), pageSize: '50' })
  if (kind) qs.set('kind', kind)
  if (status) qs.set('status', status)
  if (stubs) qs.set('includeStubs', 'true')
  if (params.get('q')) qs.set('q', params.get('q')!)
  const list = useQuery({ queryKey: ['knowledge', 'entities', qs.toString()], queryFn: () => api<Page<EntityListRow>>(`/api/knowledge/entities?${qs}`), placeholderData: (p) => p })
  const pages = list.data ? Math.max(1, Math.ceil(list.data.total / list.data.pageSize)) : 1

  return (
    <section className="panel" aria-label="Entities">
      <div className="panel-head filter-bar">
        <div className="search-inline">
          <Search size={15} aria-hidden />
          <Input value={search} onChange={(e) => setSearch(e.target.value)} placeholder="Search titles and keys" aria-label="Search entities" />
        </div>
        <Select value={kind} onChange={(e) => setParam({ kind: e.target.value || null, page: null })} aria-label="Filter by kind">
          <option value="">All kinds</option>
          {Object.keys(o.entities).map((k) => <option key={k} value={k}>{kindInfo(k).plural} ({n(o.entities[k])})</option>)}
        </Select>
        <Select value={status} onChange={(e) => setParam({ status: e.target.value || null, page: null })} aria-label="Filter by status">
          {STATUS_FILTERS.map(([v, l]) => <option key={v} value={v}>{l}</option>)}
        </Select>
        <label className="inline-check"><input type="checkbox" checked={stubs} onChange={(e) => setParam({ stubs: e.target.checked ? '1' : null, page: null })} /> Include mentioned-only</label>
      </div>
      {list.isPending ? <div className="panel-body"><SkeletonRows rows={8} /></div>
        : list.isError ? <div className="panel-body"><ErrorState error={list.error} onRetry={() => list.refetch()} /></div>
        : list.data.items.length === 0 ? <EmptyState icon={<Search />} title="No matching entities">Try another search, kind or status.</EmptyState>
        : (
          <>
            <div className="table-wrap">
              <table className="table">
                <thead><tr><th>Title</th><th>Kind</th><th>Status</th><th className="num">Links</th><th>Changed at source</th><th>Source</th></tr></thead>
                <tbody>
                  {list.data.items.map((r) => (
                    <tr key={r.entity.id}>
                      <td><Link to={`/app/organization-map/entities/${r.entity.id}`} className="strong-link">{r.entity.title}</Link> <EntityFlags e={r.entity} /></td>
                      <td><span className="entity-link"><KindIcon kind={r.entity.kind} />{kindInfo(r.entity.kind).label}</span></td>
                      <td><EntityStatus e={r.entity} /></td>
                      <td className="num">{r.connections}</td>
                      <td title={dateTime(r.sourceUpdatedAt ?? r.lastSeenAt)}>{relativeTime(r.sourceUpdatedAt ?? r.lastSeenAt)}</td>
                      <td>{r.entity.sourceUrl ? <a href={r.entity.sourceUrl} target="_blank" rel="noreferrer noopener" className="subtle">{r.entity.connectorKey}<ExternalLink size={11} aria-hidden /></a> : <span className="subtle">{r.entity.connectorKey ?? '—'}</span>}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
            <div className="panel-foot pager">
              <span>{n(list.data.total)} entit{list.data.total === 1 ? 'y' : 'ies'} · page {page} of {pages}</span>
              <span>
                <Button size="sm" variant="ghost" disabled={page <= 1} onClick={() => setParam({ page: String(page - 1) })} aria-label="Previous page"><ChevronLeft /></Button>
                <Button size="sm" variant="ghost" disabled={page >= pages} onClick={() => setParam({ page: String(page + 1) })} aria-label="Next page"><ChevronRight /></Button>
              </span>
            </div>
          </>
        )}
    </section>
  )
}

// ---------------------------------------------------------------- People

function PeopleView() {
  const [search, setSearch] = useState('')
  const [debounced, setDebounced] = useState('')
  const [page, setPage] = useState(1)
  useEffect(() => { const t = setTimeout(() => { setDebounced(search.trim()); setPage(1) }, 300); return () => clearTimeout(t) }, [search])
  const people = useQuery({
    queryKey: ['knowledge', 'people', debounced, page],
    queryFn: () => api<Page<PersonRow>>(`/api/knowledge/people?page=${page}${debounced ? `&q=${encodeURIComponent(debounced)}` : ''}`),
    placeholderData: (p) => p,
  })
  const pages = people.data ? Math.max(1, Math.ceil(people.data.total / people.data.pageSize)) : 1
  return (
    <div className="stack">
      <Callout icon={<Users aria-hidden />}>
        People are matched across applications by account id and identical e-mail address. Similar names are only <em>suggested</em> — a curator confirms them.
        PRUDENCE keeps no per-person activity feeds, message histories or productivity scores.
      </Callout>
      <SuggestionsPanel />
      <section className="panel" aria-label="People">
        <div className="panel-head filter-bar">
          <div className="search-inline">
            <Search size={15} aria-hidden />
            <Input value={search} onChange={(e) => setSearch(e.target.value)} placeholder="Name, e-mail or handle" aria-label="Search people" />
          </div>
        </div>
        {people.isPending ? <div className="panel-body"><SkeletonRows rows={6} /></div>
          : people.isError ? <div className="panel-body"><ErrorState error={people.error} onRetry={() => people.refetch()} /></div>
          : people.data.items.length === 0 ? <EmptyState icon={<Users />} title={debounced ? 'No one matches' : 'No people yet'}>{debounced ? 'Try another name, e-mail or handle.' : 'People appear when synchronized records name an author, assignee, owner or member.'}</EmptyState>
          : (
            <>
              <div className="table-wrap">
                <table className="table">
                  <thead><tr><th>Person</th><th>Accounts in</th><th className="num">Accounts</th></tr></thead>
                  <tbody>
                    {people.data.items.map((p) => (
                      <tr key={p.entity.id}>
                        <td>
                          <Link to={`/app/organization-map/entities/${p.entity.id}`} className="strong-link">{p.entity.title}</Link>{' '}
                          {p.member && <Badge tone="wine" title="Has a PRUDENCE account in this organization">member</Badge>}
                          {p.bot && <Badge>bot</Badge>}
                        </td>
                        <td>{p.systems.join(', ')}</td>
                        <td className="num">{p.identities}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
              <div className="panel-foot pager">
                <span>{n(people.data.total)} {people.data.total === 1 ? 'person' : 'people'}</span>
                <span>
                  <Button size="sm" variant="ghost" disabled={page <= 1} onClick={() => setPage(page - 1)} aria-label="Previous page"><ChevronLeft /></Button>
                  <Button size="sm" variant="ghost" disabled={page >= pages} onClick={() => setPage(page + 1)} aria-label="Next page"><ChevronRight /></Button>
                </span>
              </div>
            </>
          )}
      </section>
    </div>
  )
}

const SUGGESTION_REASON: Record<string, string> = {
  same_name: 'Same full name in different applications',
  handle_matches_email: 'Account handle matches an e-mail address',
}

function SuggestionsPanel() {
  const canCurate = useCan(Permission.KnowledgeCurate)
  const qc = useQueryClient()
  const navigate = useNavigate()
  const q = useQuery({ queryKey: ['knowledge', 'suggestions'], queryFn: () => api<IdentitySuggestion[]>('/api/knowledge/suggestions') })
  const accept = useMutation({
    mutationFn: (id: string) => api<{ personId: string }>(`/api/knowledge/suggestions/${id}/accept`, { method: 'POST' }),
    onSuccess: (r) => { toast.ok('Merged. Their accounts, relationships and history now belong to one person.'); qc.invalidateQueries({ queryKey: ['knowledge'] }); void r },
    onError: (e) => toast.error(errorText(e, 'Could not merge.')),
  })
  const reject = useMutation({
    mutationFn: (id: string) => api(`/api/knowledge/suggestions/${id}/reject`, { method: 'POST' }),
    onSuccess: () => { toast.ok('Kept separate. This pair will not be suggested again.'); qc.invalidateQueries({ queryKey: ['knowledge'] }) },
    onError: (e) => toast.error(errorText(e, 'Could not update the suggestion.')),
  })
  if (q.isPending) return <div className="panel"><SkeletonRows rows={2} /></div>
  if (q.isError) return <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
  if (q.data.length === 0) return null
  return (
    <section className="panel" aria-labelledby="sugg-h">
      <div className="panel-head"><h2 id="sugg-h" className="panel-title"><GitMerge size={16} aria-hidden /> Possible duplicates ({q.data.length})</h2></div>
      <ul className="suggestion-list">
        {q.data.map((s) => (
          <li key={s.id}>
            <div className="sugg-why"><Badge tone="info">{SUGGESTION_REASON[s.reason] ?? s.reason}</Badge>{s.detail && <span className="subtle">{s.detail}</span>}</div>
            <div className="sugg-pair">
              {[s.a, s.b].map((p, i) => (
                <div key={i} className="sugg-person">
                  <button type="button" className="link-button strong-link" onClick={() => navigate(`/app/organization-map/entities/${p.entity.id}`)}>{p.entity.title}</button>
                  <ul>{p.identities.map((x, j) => <li key={j} className="subtle">{x.system}: {[x.displayName, x.handle && `@${x.handle}`, x.email].filter(Boolean).join(' · ')}</li>)}</ul>
                </div>
              ))}
            </div>
            {canCurate ? (
              <div className="form-actions">
                <Button size="sm" variant="ghost" loading={reject.isPending && reject.variables === s.id} onClick={() => reject.mutate(s.id)}><X />Different people</Button>
                <Button size="sm" variant="primary" loading={accept.isPending && accept.variables === s.id} onClick={() => accept.mutate(s.id)}><Check />Same person — merge</Button>
              </div>
            ) : <p className="subtle">A manager, admin or owner can confirm or dismiss this.</p>}
          </li>
        ))}
      </ul>
    </section>
  )
}


