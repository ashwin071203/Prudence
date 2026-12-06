import { useEffect, useMemo, useState } from 'react'
import { Link, useSearchParams } from 'react-router'
import { useQuery } from '@tanstack/react-query'
import * as Tabs from '@radix-ui/react-tabs'
import { ChevronLeft, ChevronRight, Database, ExternalLink, History, Plug, Search, ShieldAlert } from 'lucide-react'
import { api } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { dateTime, relativeTime } from '../../../lib/format'
import { Permission, type DataOverview, type Lineage, type Page, type RecordDetail, type RecordRow, type SyncJob } from '../../../lib/types'
import { Badge, Button, Callout, Dialog, EmptyState, ErrorState, PermissionDenied, Select, SkeletonRows } from '../../../components/ui'
import { PageHeader } from '../OverviewPage'
import { Monogram } from '../integrations/shared'
import { JobList } from './SyncTab'
import { n } from './shared'

const PAGE_SIZE = 50

export function DataExplorerPage() {
  const canRead = useCan(Permission.DataRead)
  const canSeeJobs = useCan(Permission.IntegrationsRead)
  const [params, setParams] = useSearchParams()
  const tab = params.get('tab') ?? 'records'
  useEffect(() => { document.title = 'Data Explorer · PRUDENCE' }, [])

  const setParam = (changes: Record<string, string | null>) => {
    const next = new URLSearchParams(params)
    for (const [k, v] of Object.entries(changes)) { if (v === null || v === '') next.delete(k); else next.set(k, v) }
    setParams(next, { replace: true })
  }

  return (
    <div className="page-inner">
      <PageHeader eyebrow="Connect" title="Data Explorer"
        lede="Every record PRUDENCE has read, exactly as the provider returned it — with where it came from, when, and how it changed." />
      {!canRead ? <div className="panel"><PermissionDenied what="Viewing synchronized data requires the data.read permission." /></div> : (
        <Tabs.Root value={tab} onValueChange={(v) => setParam({ tab: v === 'records' ? null : v })}>
          <Tabs.List className="tabs-list" aria-label="Data Explorer sections">
            <Tabs.Trigger value="records" className="tab">Records</Tabs.Trigger>
            <Tabs.Trigger value="activity" className="tab">Sync activity</Tabs.Trigger>
          </Tabs.List>
          <Tabs.Content value="records" className="tab-panel"><RecordsView params={params} setParam={setParam} /></Tabs.Content>
          <Tabs.Content value="activity" className="tab-panel">
            {canSeeJobs ? <ActivityView /> : <div className="panel"><PermissionDenied what="Sync runs are part of integration management and require the integrations.read permission (Analyst role or above)." /></div>}
          </Tabs.Content>
        </Tabs.Root>
      )}
    </div>
  )
}

function RecordsView({ params, setParam }: { params: URLSearchParams; setParam: (c: Record<string, string | null>) => void }) {
  const installationId = params.get('installationId') ?? ''
  const resourceKey = params.get('resourceKey') ?? ''
  const stream = params.get('stream') ?? ''
  const deleted = params.get('deleted') ?? ''
  const page = Number(params.get('page') ?? '1') || 1
  const [search, setSearch] = useState(params.get('q') ?? '')
  const openId = params.get('record')
  const setOpenId = (id: string | null) => setParam({ record: id })
  useEffect(() => {
    const t = setTimeout(() => { if ((params.get('q') ?? '') !== search) setParam({ q: search || null, page: null }) }, 300)
    return () => clearTimeout(t)
  }, [search, params, setParam])

  const overview = useQuery({ queryKey: ['data', 'overview'], queryFn: () => api<DataOverview>('/api/data/overview') })
  const query = useMemo(() => {
    const p = new URLSearchParams({ page: String(page), pageSize: String(PAGE_SIZE) })
    for (const k of ['installationId', 'resourceKey', 'stream', 'q', 'deleted']) { const v = params.get(k); if (v) p.set(k, v) }
    return p.toString()
  }, [params, page])
  const records = useQuery({ queryKey: ['data', 'records', query], queryFn: () => api<Page<RecordRow>>(`/api/data/records?${query}`), placeholderData: (p) => p })

  if (overview.isPending) return <div className="panel"><SkeletonRows rows={6} /></div>
  if (overview.isError) return <div className="panel"><ErrorState error={overview.error} onRetry={() => overview.refetch()} /></div>
  const o = overview.data
  if (o.records === 0) {
    return (
      <div className="panel">
        <EmptyState icon={<Database />} title="No records yet" action={<Link className="btn btn-primary" to="/app/integrations"><Plug />Go to integrations</Link>}>
          Connect an application, select the resources to read on its Resources tab, then run a sync. Records appear here exactly as the provider sent them.
        </EmptyState>
      </div>
    )
  }

  const filtered = !!(installationId || resourceKey || stream)
  const activeStream = o.streamList.find((s) => s.installationId === installationId && s.resourceKey === resourceKey && s.stream === stream)

  return (
    <>
      <section className="panel" aria-label="Totals">
        <div className="panel-body">
          <div className="count-row count-row-5">
            <div><strong>{n(o.records - o.deleted)}</strong><span>records stored</span></div>
            <div><strong>{n(o.deleted)}</strong><span>deleted at source</span></div>
            <div><strong>{n(o.versions)}</strong><span>earlier versions</span></div>
            <div><strong>{n(o.streams)}</strong><span>streams · {o.integrations} integration{o.integrations === 1 ? '' : 's'}</span></div>
            <div><strong title={dateTime(o.lastRetrievedAt)}>{relativeTime(o.lastRetrievedAt)}</strong><span>last retrieved</span></div>
          </div>
        </div>
        <div className="panel-foot">Measured from stored records. Counts exclude nothing silently: records the provider no longer returns are kept and counted as deleted at source.</div>
      </section>

      <div className="explorer">
        <nav className="panel explorer-streams" aria-label="Streams">
          <div className="panel-head"><h2 className="panel-title">Streams</h2>{filtered && <Button size="sm" variant="ghost" onClick={() => setParam({ installationId: null, resourceKey: null, stream: null, page: null })}>All</Button>}</div>
          <ul className="stream-nav">
            {o.streamList.map((s) => {
              const current = s === activeStream
              return (
                <li key={`${s.installationId}|${s.resourceKey}|${s.stream}`}>
                  <button type="button" className={`stream-nav-item ${current ? 'is-current' : ''}`} aria-current={current ? 'true' : undefined}
                    onClick={() => setParam({ installationId: s.installationId, resourceKey: s.resourceKey, stream: s.stream, page: null })}>
                    <Monogram name={s.connectorKey} size={24} />
                    <span className="stream-nav-text">
                      <span>{s.resourceName} · {s.stream.replace(/_/g, ' ')}</span>
                      <span className="subtle">{s.installationName}</span>
                    </span>
                    <span className="mono subtle">{n(s.records - s.deleted)}</span>
                  </button>
                </li>
              )
            })}
          </ul>
        </nav>

        <section className="panel explorer-records" aria-label="Records">
          <div className="panel-head resource-filters">
            <div className="search-inline"><Search size={15} aria-hidden /><input className="input" placeholder="Search titles and text" value={search} onChange={(e) => setSearch(e.target.value)} aria-label="Search records" /></div>
            <Select aria-label="Deleted records" value={deleted} onChange={(e) => setParam({ deleted: e.target.value || null, page: null })} style={{ width: 200 }}>
              <option value="">Current records</option>
              <option value="include">Include deleted at source</option>
              <option value="only">Only deleted at source</option>
            </Select>
          </div>
          {records.isPending ? <SkeletonRows rows={8} /> : records.isError ? <ErrorState error={records.error} onRetry={() => records.refetch()} />
            : records.data.items.length === 0 ? <EmptyState icon={<Search />} title="Nothing matches">Change the search or choose another stream.</EmptyState> : (
              <div className="table-wrap">
                <table className="table">
                  <thead><tr><th>Record</th><th>Stream</th><th>Version</th><th>Changed at source</th><th>Retrieved</th></tr></thead>
                  <tbody>
                    {records.data.items.map((r) => (
                      <tr key={r.id} className={r.deleted ? 'row-muted' : ''}>
                        <td>
                          <button type="button" className="link-button" onClick={() => setOpenId(r.id)}>
                            <span style={{ fontWeight: 550 }}>{r.title || r.externalId}</span>
                            <span className="subtle mono" style={{ fontSize: 11 }}>{r.externalId}</span>
                          </button>
                          {r.deleted && <div className="resource-note"><Badge tone="warn">Deleted at source</Badge></div>}
                        </td>
                        <td className="subtle">{r.stream.replace(/_/g, ' ')}<div style={{ fontSize: 12 }}>{r.installationName}</div></td>
                        <td className="mono">v{r.version}</td>
                        <td className="subtle" title={r.providerUpdatedAt ?? undefined}>{r.providerUpdatedAt ? relativeTime(r.providerUpdatedAt) : '—'}</td>
                        <td className="subtle" title={dateTime(r.retrievedAt)}>{relativeTime(r.retrievedAt)}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          {records.data && records.data.total > 0 && (
            <div className="panel-foot pager">
              <span>{(page - 1) * PAGE_SIZE + 1}–{Math.min(page * PAGE_SIZE, records.data.total)} of {n(records.data.total)}</span>
              <div style={{ display: 'flex', gap: 6 }}>
                <Button size="sm" variant="ghost" disabled={page === 1} onClick={() => setParam({ page: String(page - 1) })}><ChevronLeft />Previous</Button>
                <Button size="sm" variant="ghost" disabled={page * PAGE_SIZE >= records.data.total} onClick={() => setParam({ page: String(page + 1) })}>Next<ChevronRight /></Button>
              </div>
            </div>
          )}
        </section>
      </div>

      <RecordDrawer id={openId} onClose={() => setOpenId(null)} />
    </>
  )
}

function RecordDrawer({ id, onClose }: { id: string | null; onClose: () => void }) {
  const q = useQuery({ queryKey: ['data', 'record', id], queryFn: () => api<RecordDetail>(`/api/data/records/${id}`), enabled: !!id })
  const [version, setVersion] = useState<number | null>(null)
  useEffect(() => setVersion(null), [id])
  const shown = q.data && version !== null ? q.data.versions.find((v) => v.version === version) : null

  return (
    <Dialog open={!!id} onOpenChange={(o) => { if (!o) onClose() }} title={q.data?.title ?? 'Record'} wide>
      {q.isPending ? <SkeletonRows rows={6} /> : q.isError ? <ErrorState error={q.error} onRetry={() => q.refetch()} /> : (
        <div className="record-detail">
          <Callout icon={<ShieldAlert aria-hidden />}>{q.data.notice}</Callout>
          {q.data.deleted && <Callout tone="warn">The provider stopped returning this record {q.data.deletedAt ? relativeTime(q.data.deletedAt) : ''}. It is kept here for history.</Callout>}
          <dl className="kv kv-2">
            <div><dt>Source</dt><dd>{q.data.provenance.installationName} <span className="subtle">({q.data.provenance.connectorKey} v{q.data.provenance.connectorVersion})</span></dd></div>
            <div><dt>Resource</dt><dd>{q.data.provenance.resourceName ?? q.data.provenance.resourceKey} · {q.data.provenance.stream}</dd></div>
            <div><dt>Provider id</dt><dd className="mono">{q.data.provenance.externalId}</dd></div>
            <div><dt>Open at source</dt><dd>{q.data.provenance.sourceUrl ? <a href={q.data.provenance.sourceUrl} target="_blank" rel="noreferrer noopener">Provider page<ExternalLink size={11} aria-hidden /></a> : '—'}</dd></div>
            <div><dt>Changed at source</dt><dd>{q.data.provenance.providerUpdatedAt ?? '—'}</dd></div>
            <div><dt>First seen</dt><dd title={dateTime(q.data.provenance.firstSeenAt)}>{relativeTime(q.data.provenance.firstSeenAt)}</dd></div>
            <div><dt>Last retrieved</dt><dd title={dateTime(q.data.provenance.retrievedAt)}>{relativeTime(q.data.provenance.retrievedAt)}</dd></div>
            <div><dt>Content hash</dt><dd className="mono" title={q.data.provenance.contentHash}>{q.data.provenance.contentHash.slice(0, 16)}…</dd></div>
          </dl>

          <div className="version-bar" role="group" aria-label="Versions">
            <span className="subtle">Version</span>
            <button type="button" className={`chip ${version === null ? 'chip-on' : ''}`} onClick={() => setVersion(null)}>v{q.data.version} · current</button>
            {q.data.versions.map((v) => (
              <button key={v.version} type="button" className={`chip ${version === v.version ? 'chip-on' : ''}`} onClick={() => setVersion(v.version)}
                title={`Retrieved ${dateTime(v.retrievedAt)}`}>v{v.version}{v.deleted ? ' · deleted' : ''}</button>
            ))}
          </div>
          {shown && <p className="subtle" style={{ margin: 0, fontSize: 12 }}>Version {shown.version} as retrieved {dateTime(shown.retrievedAt)}; replaced {relativeTime(shown.archivedAt)}.</p>}
          <RecordLineage id={q.data.id} />
          <pre className="json-view" tabIndex={0} aria-label="Record content as JSON">{JSON.stringify(shown ? shown.data : q.data.data, null, 2)}</pre>
        </div>
      )}
    </Dialog>
  )
}

function RecordLineage({ id }: { id: string }) {
  const q = useQuery({ queryKey: ['data', 'lineage', id], queryFn: () => api<Lineage>(`/api/knowledge/lineage/${id}`) })
  if (q.isPending) return <SkeletonRows rows={2} />
  if (q.isError) return null
  const l = q.data
  return (
    <section className="lineage" aria-label="What this record became">
      <div className="lineage-head">
        <strong>What PRUDENCE derived from it</strong>
        <Badge tone={l.state === 'normalized' ? 'ok' : l.state === 'failed' ? 'danger' : undefined}>{l.state === 'normalized' ? 'normalized' : l.state === 'failed' ? 'normalization failed' : 'waiting to be normalized'}</Badge>
        <span className="subtle">{l.normalizer}{l.normalizedAt ? ` · ${relativeTime(l.normalizedAt)}` : ''}</span>
      </div>
      {l.error && <Callout tone="warn">{l.error}</Callout>}
      {l.state !== 'pending' && (
        <p className="lineage-body">
          {l.entities.length > 0 ? <>Defines {l.entities.map((e, i) => <span key={e.id}>{i > 0 && ', '}<Link to={`/app/organization-map/entities/${e.id}`}>{e.title}</Link></span>)}. </> : 'Defines no entity of its own. '}
          Asserts {n(l.relationships)} relationship{l.relationships === 1 ? '' : 's'}, {n(l.events)} timeline event{l.events === 1 ? '' : 's'} and {n(l.memoryPassages)} memory passage{l.memoryPassages === 1 ? '' : 's'}.
          {l.unresolvedReferences.length > 0 && <> Mentions {l.unresolvedReferences.length} item{l.unresolvedReferences.length === 1 ? '' : 's'} PRUDENCE has not read yet ({l.unresolvedReferences.slice(0, 5).join(', ')}{l.unresolvedReferences.length > 5 ? '…' : ''}); they link up when synchronized.</>}
        </p>
      )}
    </section>
  )
}

function ActivityView() {
  const [status, setStatus] = useState('')
  const [page, setPage] = useState(1)
  const q = useQuery({
    queryKey: ['sync-jobs', status, page],
    queryFn: () => api<Page<SyncJob>>(`/api/sync/jobs?page=${page}&pageSize=25${status ? `&status=${status}` : ''}`),
    placeholderData: (p) => p,
  })
  return (
    <section className="panel" aria-label="Sync runs">
      <div className="panel-head">
        <h2 className="panel-title"><History size={16} aria-hidden />Sync runs</h2>
        <Select aria-label="Status" value={status} onChange={(e) => { setStatus(e.target.value); setPage(1) }} style={{ width: 180 }}>
          <option value="">All statuses</option><option value="running">Running</option><option value="succeeded">Succeeded</option>
          <option value="partial">Partly completed</option><option value="failed">Failed</option><option value="cancelled">Cancelled</option>
        </Select>
      </div>
      {q.isPending ? <SkeletonRows rows={6} /> : q.isError ? <ErrorState error={q.error} onRetry={() => q.refetch()} />
        : q.data.items.length === 0 ? <EmptyState icon={<History />} title={status ? 'No runs with this status' : 'No sync runs yet'}>Runs start from an integration’s Sync tab or on its schedule.</EmptyState>
        : <JobList jobs={q.data.items} showIntegration />}
      {q.data && q.data.total > 25 && (
        <div className="panel-foot pager">
          <span>{(page - 1) * 25 + 1}–{Math.min(page * 25, q.data.total)} of {q.data.total}</span>
          <div style={{ display: 'flex', gap: 6 }}>
            <Button size="sm" variant="ghost" disabled={page === 1} onClick={() => setPage((p) => p - 1)}><ChevronLeft />Previous</Button>
            <Button size="sm" variant="ghost" disabled={page * 25 >= q.data.total} onClick={() => setPage((p) => p + 1)}>Next<ChevronRight /></Button>
          </div>
        </div>
      )}
    </section>
  )
}
