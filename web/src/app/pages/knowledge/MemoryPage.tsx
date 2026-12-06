import { useEffect, useState } from 'react'
import { Link, useSearchParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import * as Tabs from '@radix-ui/react-tabs'
import { Brain, ChevronLeft, ChevronRight, Clock, ExternalLink, Plug, Search, ShieldAlert, Undo2 } from 'lucide-react'
import { api } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { dateTime, relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import { Permission, type MemoryHit, type MemorySearchResponse, type MemoryStatus, type Page, type TimelineEvent } from '../../../lib/types'
import { Badge, Button, Callout, EmptyState, ErrorState, Input, PermissionDenied, Select, SkeletonRows } from '../../../components/ui'
import { PageHeader } from '../OverviewPage'
import { n } from '../ingestion/shared'
import { TimelineList } from './EntityPage'
import { EntityLink, errorText } from './shared'

const EMBEDDING_STATE: Record<string, { label: string; tone?: 'ok' | 'warn' | 'danger' | 'info' }> = {
  idle: { label: 'up to date', tone: 'ok' },
  working: { label: 'embedding new passages', tone: 'info' },
  starting: { label: 'starting' },
  unavailable: { label: 'unavailable', tone: 'warn' },
  error: { label: 'error', tone: 'danger' },
  disabled: { label: 'off' },
}

export function MemoryPage() {
  const canRead = useCan(Permission.DataRead)
  const [params, setParams] = useSearchParams()
  const tab = params.get('tab') ?? 'search'
  useEffect(() => { document.title = 'Memory · PRUDENCE' }, [])
  const setParam = (changes: Record<string, string | null>) => {
    const next = new URLSearchParams(params)
    for (const [k, v] of Object.entries(changes)) { if (v === null || v === '') next.delete(k); else next.set(k, v) }
    setParams(next, { replace: true })
  }
  return (
    <div className="page-inner">
      <PageHeader eyebrow="Understand" title="Memory"
        lede="Search what your organization has written down — issue descriptions, comments, messages, pages — and see exactly where each passage came from." />
      {!canRead ? <div className="panel"><PermissionDenied what="Memory is built from synchronized data and requires the data.read permission." /></div> : (
        <Tabs.Root value={tab} onValueChange={(v) => setParam({ tab: v === 'search' ? null : v })}>
          <Tabs.List className="tabs-list" aria-label="Memory sections">
            <Tabs.Trigger value="search" className="tab">Search</Tabs.Trigger>
            <Tabs.Trigger value="timeline" className="tab">Timeline</Tabs.Trigger>
          </Tabs.List>
          <Tabs.Content value="search" className="tab-panel"><SearchView params={params} setParam={setParam} /></Tabs.Content>
          <Tabs.Content value="timeline" className="tab-panel"><OrgTimeline /></Tabs.Content>
        </Tabs.Root>
      )}
    </div>
  )
}

function useMemoryStatus() {
  return useQuery({
    queryKey: ['memory', 'status'],
    queryFn: () => api<MemoryStatus>('/api/memory/status'),
    refetchInterval: (q) => (q.state.data && (q.state.data.embeddings.state === 'working' || q.state.data.embeddings.state === 'starting') ? 5000 : false),
  })
}

function SearchView({ params, setParam }: { params: URLSearchParams; setParam: (c: Record<string, string | null>) => void }) {
  const status = useMemoryStatus()
  const q = params.get('q') ?? ''
  const [text, setText] = useState(q)
  useEffect(() => setText(q), [q])
  const kind = params.get('kind') ?? ''
  const tag = params.get('tag') ?? ''
  const from = params.get('from') ?? ''
  const to = params.get('to') ?? ''
  const outdated = params.get('outdated') === '1'

  const qs = new URLSearchParams({ q })
  if (kind) qs.set('kind', kind)
  if (tag) qs.set('tag', tag)
  if (from) qs.set('from', new Date(from).toISOString())
  if (to) qs.set('to', new Date(new Date(to).getTime() + 86400000).toISOString())
  if (outdated) qs.set('includeOutdated', 'true')
  const search = useQuery({
    queryKey: ['memory', 'search', qs.toString()],
    queryFn: () => api<MemorySearchResponse>(`/api/memory/search?${qs}`),
    enabled: q.trim().length >= 2,
    placeholderData: (p) => p,
  })

  if (status.isPending) return <div className="panel"><SkeletonRows rows={5} /></div>
  if (status.isError) return <div className="panel"><ErrorState error={status.error} onRetry={() => status.refetch()} /></div>
  const s = status.data
  if (s.passages === 0) {
    return (
      <div className="panel">
        <EmptyState icon={<Brain />} title="Nothing remembered yet" action={<Link className="btn btn-primary" to="/app/integrations"><Plug />Connect an application</Link>}>
          Memory holds text from synchronized records: issue descriptions and comments, Slack messages, Notion pages, commit messages. Sync an application that has some, and passages appear here once normalized.
        </EmptyState>
      </div>
    )
  }

  const submit = (e: React.FormEvent) => { e.preventDefault(); setParam({ q: text.trim() || null }) }
  const tooShort = text.trim().length > 0 && text.trim().length < 2

  return (
    <div className="memory-layout">
      <div className="stack">
        <form className="panel memory-search" onSubmit={submit} role="search">
          <div className="memory-search-row">
            <div className="search-inline memory-q">
              <Search size={15} aria-hidden />
              <Input value={text} onChange={(e) => setText(e.target.value)} maxLength={500} placeholder="Ask about a decision, blocker, system or project…" aria-label="Search memory" aria-invalid={tooShort || undefined} />
            </div>
            <Button type="submit" variant="primary" disabled={text.trim().length < 2}>Search</Button>
          </div>
          {tooShort && <p className="field-error">Enter at least two characters.</p>}
          <div className="memory-filters">
            <Select value={kind} onChange={(e) => setParam({ kind: e.target.value || null })} aria-label="Passage kind">
              <option value="">All kinds</option>
              {Object.entries(s.kinds).map(([k, c]) => <option key={k} value={k}>{k.replace(/_/g, ' ')} ({n(c)})</option>)}
            </Select>
            <Select value={tag} onChange={(e) => setParam({ tag: e.target.value || null })} aria-label="Keyword signal">
              <option value="">Any signal</option>
              {Object.entries(s.signals).map(([k, c]) => <option key={k} value={k}>{k} ({n(c)})</option>)}
            </Select>
            <label className="inline-field">From <Input type="date" value={from} onChange={(e) => setParam({ from: e.target.value || null })} aria-label="From date" /></label>
            <label className="inline-field">To <Input type="date" value={to} onChange={(e) => setParam({ to: e.target.value || null })} aria-label="To date" /></label>
            <label className="inline-check"><input type="checkbox" checked={outdated} onChange={(e) => setParam({ outdated: e.target.checked ? '1' : null })} /> Include outdated</label>
          </div>
        </form>

        {q.trim().length < 2 ? (
          <div className="panel"><EmptyState icon={<Search />} title={`Search ${n(s.passages)} passages`}>
            Try a system name, an issue key, or a question like “why did we pick Postgres”. Results combine exact wording with meaning{s.embeddings.state === 'idle' || s.embeddings.state === 'working' ? '' : ' (meaning-based search is currently unavailable, so matching is by keyword)'}.
          </EmptyState></div>
        ) : search.isPending ? <div className="panel"><SkeletonRows rows={6} /></div>
          : search.isError ? <div className="panel"><ErrorState error={search.error} onRetry={() => search.refetch()} /></div>
          : <Results r={search.data} fetching={search.isFetching} />}
      </div>
      <StatusPanel s={s} />
    </div>
  )
}

function Results({ r, fetching }: { r: MemorySearchResponse; fetching: boolean }) {
  return (
    <div className="stack" aria-busy={fetching || undefined}>
      <div className={`mode-line ${r.mode === 'hybrid' ? 'mode-hybrid' : 'mode-keyword'}`}>
        <Badge tone={r.mode === 'hybrid' ? 'ok' : 'warn'}>{r.mode === 'hybrid' ? 'keyword + meaning' : 'keyword only'}</Badge>
        <span>{r.modeReason ?? (r.mode === 'hybrid' ? 'Matched by wording and by meaning.' : 'Matched by wording.')}</span>
      </div>
      <Callout icon={<ShieldAlert aria-hidden />}>{r.notice}</Callout>
      {r.items.length === 0 ? (
        <div className="panel"><EmptyState icon={<Search />} title="No passages found">Nothing in synchronized text matches “{r.query}” with these filters. Try different words, remove filters, or include outdated passages.</EmptyState></div>
      ) : (
        <ol className="hit-list" aria-label="Results">
          {r.items.map((h, i) => <Hit key={h.id} h={h} rank={i + 1} />)}
        </ol>
      )}
      <p className="subtle ranking-note">{r.ranking}</p>
    </div>
  )
}

function Hit({ h, rank }: { h: MemoryHit; rank: number }) {
  const canCurate = useCan(Permission.KnowledgeCurate)
  const qc = useQueryClient()
  const [expanded, setExpanded] = useState(false)
  const long = h.text.length > 600
  const toggle = useMutation({
    mutationFn: () => h.outdated
      ? api(`/api/memory/items/${h.id}/outdated`, { method: 'DELETE' })
      : api(`/api/memory/items/${h.id}/outdated`, { method: 'POST', body: { reason: null } }),
    onSuccess: () => { toast.ok(h.outdated ? 'Marked as current.' : 'Marked as outdated. It is left out of search unless you include outdated passages.'); qc.invalidateQueries({ queryKey: ['memory'] }) },
    onError: (e) => toast.error(errorText(e, 'Could not update the passage.')),
  })
  const newer = h.source && h.source.currentVersion !== h.source.recordVersion
  return (
    <li className={`panel hit ${h.outdated ? 'is-outdated' : ''}`}>
      <div className="hit-head">
        <span className="hit-rank" aria-label={`Result ${rank}`}>{rank}</span>
        <div className="hit-title">
          <strong>{h.title ?? 'Untitled passage'}</strong>
          <div className="badge-row">
            <Badge>{h.kind}</Badge>
            {h.tags.map((t) => <Badge key={t} tone="info" title="Keyword match, not a verified conclusion">{t} (keyword)</Badge>)}
            {h.outdated && <Badge tone="warn" title={h.outdatedNote ?? undefined}>outdated</Badge>}
            {h.source?.deletedAtSource && <Badge tone="warn">deleted at source</Badge>}
          </div>
        </div>
        <details className="score">
          <summary title="How this result was ranked">relevance {h.score.total.toFixed(1)}</summary>
          <dl>
            <div><dt>Keyword rank</dt><dd>{h.score.keywordRank ?? 'no keyword match'}</dd></div>
            <div><dt>Meaning similarity</dt><dd>{h.score.similarity !== null ? h.score.similarity.toFixed(3) : 'not used'}</dd></div>
            <div><dt>Recency factor</dt><dd>×{h.score.recency.toFixed(2)}</dd></div>
          </dl>
          <p className="score-note">Relevance = (1/(60 + keyword rank) + 1/(60 + meaning rank)) × recency × 1000. It orders results; it is not a probability.</p>
        </details>
      </div>
      <blockquote className={`passage-text ${long && !expanded ? 'is-clipped' : ''}`}>{h.text}</blockquote>
      {long && <button type="button" className="link-button" onClick={() => setExpanded(!expanded)}>{expanded ? 'Show less' : 'Show the whole passage'}</button>}
      <div className="hit-cite">
        {h.entity && <span>About <EntityLink e={h.entity} /></span>}
        {h.author && <span>by <EntityLink e={h.author} /></span>}
        {h.occurredAt && <span title={dateTime(h.occurredAt)}>{relativeTime(h.occurredAt)}</span>}
        {h.source && (
          <span>
            <Link to={`/app/data-explorer?record=${h.source.recordId}`}>{h.source.integration ?? h.source.connector} · {h.source.stream} · v{h.source.recordVersion}</Link>
            {newer && <span className="subtle"> (record now at v{h.source.currentVersion})</span>}
          </span>
        )}
        {h.sourceUrl && <a href={h.sourceUrl} target="_blank" rel="noreferrer noopener">open at source<ExternalLink size={11} aria-hidden /></a>}
        {canCurate && (
          <Button size="sm" variant="ghost" loading={toggle.isPending} onClick={() => toggle.mutate()}>
            {h.outdated ? <><Undo2 />Mark current</> : <><Clock />Mark outdated</>}
          </Button>
        )}
      </div>
    </li>
  )
}

function StatusPanel({ s }: { s: MemoryStatus }) {
  const state = EMBEDDING_STATE[s.embeddings.state] ?? { label: s.embeddings.state }
  const pct = s.passages ? Math.round((s.embedded / s.passages) * 100) : 0
  return (
    <aside className="panel memory-status" aria-labelledby="mem-status-h">
      <div className="panel-head"><h2 id="mem-status-h" className="panel-title">Memory status</h2></div>
      <div className="panel-body stack">
        <dl className="kv">
          <div><dt>Passages</dt><dd>{n(s.passages)}</dd></div>
          <div><dt>Searchable by meaning</dt><dd>{n(s.embedded)} ({pct}%)</dd></div>
          <div><dt>Embeddings</dt><dd><Badge tone={state.tone}>{state.label}</Badge><div className="subtle">{s.embeddings.enabled ? `${s.embeddings.model} · ${s.embeddings.dimensions} dimensions · local (Ollama)` : 'turned off'}</div></dd></div>
          {s.embeddings.lastSuccessAt && <div><dt>Last embedded</dt><dd title={dateTime(s.embeddings.lastSuccessAt)}>{relativeTime(s.embeddings.lastSuccessAt)}</dd></div>}
        </dl>
        {s.embeddings.message && <Callout tone={state.tone === 'ok' ? undefined : 'warn'}>{s.embeddings.message}</Callout>}
        {s.passages > 0 && <div className="meter" role="img" aria-label={`${pct}% of passages embedded`}><span style={{ width: `${pct}%` }} /></div>}
        <p className="subtle">{s.signalNote}</p>
      </div>
      <div className="panel-foot">Measured. Text never leaves this server: embeddings are computed by the local Ollama instance.</div>
    </aside>
  )
}

const EVENT_KINDS = ['', 'created', 'status_changed', 'assigned', 'changed', 'modified', 'closed', 'merged', 'committed', 'meeting', 'meeting_cancelled', 'deleted_at_source']

function OrgTimeline() {
  const [kind, setKind] = useState('')
  const [page, setPage] = useState(1)
  const q = useQuery({
    queryKey: ['knowledge', 'timeline', 'org', kind, page],
    queryFn: () => api<Page<TimelineEvent>>(`/api/knowledge/timeline?page=${page}${kind ? `&kind=${kind}` : ''}`),
    placeholderData: (p) => p,
  })
  const pages = q.data ? Math.max(1, Math.ceil(q.data.total / q.data.pageSize)) : 1
  return (
    <section className="panel" aria-label="Organization timeline">
      <div className="panel-head filter-bar">
        <Select value={kind} onChange={(e) => { setKind(e.target.value); setPage(1) }} aria-label="Event kind">
          {EVENT_KINDS.map((k) => <option key={k} value={k}>{k ? k.replace(/_/g, ' ') : 'All events'}</option>)}
        </Select>
        <span className="subtle">Changes to work and documents, from source timestamps and change histories. People have no activity feed.</span>
      </div>
      {q.isPending ? <div className="panel-body"><SkeletonRows rows={8} /></div>
        : q.isError ? <div className="panel-body"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
        : q.data.total === 0 ? <EmptyState icon={<Clock />} title="No events">{kind ? 'No events of this kind.' : 'Events appear as records with timestamps or change histories are normalized.'}</EmptyState>
        : (
          <>
            <div className="panel-body"><TimelineList items={q.data.items} showEntity /></div>
            <div className="panel-foot pager">
              <span>{n(q.data.total)} event{q.data.total === 1 ? '' : 's'} · page {page} of {pages}</span>
              <span>
                <Button size="sm" variant="ghost" disabled={page <= 1} onClick={() => setPage(page - 1)} aria-label="Previous page"><ChevronLeft /></Button>
                <Button size="sm" variant="ghost" disabled={page >= pages} onClick={() => setPage(page + 1)} aria-label="Next page"><ChevronRight /></Button>
              </span>
            </div>
          </>
        )}
    </section>
  )
}
