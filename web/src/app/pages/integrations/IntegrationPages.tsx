import { useEffect, useState } from 'react'
import { Link, useNavigate, useParams, useSearchParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import * as Tabs from '@radix-ui/react-tabs'
import {
  ArrowLeft, ArrowUpRight, ChevronLeft, ChevronRight, CircleAlert, Clock, ExternalLink, History, Plug, Power, Radar, RefreshCw,
  KeyRound, Search, Store, Trash2, TriangleAlert, Upload,
} from 'lucide-react'
import { api, ApiError } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { dateTime, humanizeAction, relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import { Permission, type ConnectionCheck, type Installation, type InstallationDetail, type ResourceAccess, type ResourcePage, type SyncOverview } from '../../../lib/types'
import { Badge, Button, Callout, Dialog, EmptyState, ErrorState, Field, Input, PermissionDenied, Select, SkeletonRows } from '../../../components/ui'
import { PageHeader } from '../OverviewPage'
import { SyncTab } from '../ingestion/SyncTab'
import { SyncStatusBadge, intervalLabel, n } from '../ingestion/shared'
import {
  AccessBadge, CHECK_LABEL, CheckResult, DynamicFields, Monogram, StatusBadge, checkFromError, fieldSpecs, serverFieldErrors, splitValues, validateFields,
} from './shared'

const invalidateAll = (qc: ReturnType<typeof useQueryClient>, id?: string) => {
  qc.invalidateQueries({ queryKey: ['integrations'] })
  qc.invalidateQueries({ queryKey: ['marketplace'] })
  qc.invalidateQueries({ queryKey: ['overview'] })
  if (id) qc.invalidateQueries({ queryKey: ['integration', id] })
}

const errorText = (e: unknown, fallback: string) => (e instanceof ApiError ? (e.detail ?? e.title) : fallback)

// ---------------- List ----------------
export function IntegrationsPage() {
  const canRead = useCan(Permission.IntegrationsRead)
  useEffect(() => { document.title = 'Integrations · PRUDENCE' }, [])
  const q = useQuery({ queryKey: ['integrations'], queryFn: () => api<Installation[]>('/api/integrations'), enabled: canRead })

  return (
    <div className="page-inner">
      <PageHeader eyebrow="Connect" title="Integrations"
        lede="Every connection PRUDENCE holds: who it acts as, what it was granted, whether it still works, and what it can see."
        actions={<Link className="btn btn-primary" to="/app/marketplace"><Store />Browse marketplace</Link>} />
      {!canRead ? <div className="panel"><PermissionDenied what="Viewing integrations requires the integrations.read permission (Analyst role or above)." /></div>
        : q.isPending ? <div className="panel"><SkeletonRows rows={4} /></div>
        : q.isError ? <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
        : q.data.length === 0 ? (
          <div className="panel">
            <EmptyState icon={<Plug />} title="No applications connected yet"
              action={<Link className="btn btn-primary" to="/app/marketplace"><Store />Browse marketplace</Link>}>
              Connect GitHub, Jira, Slack, Notion, Google Drive, Google Calendar, an MCP server or your own API. PRUDENCE reads nothing until you authorize it.
            </EmptyState>
          </div>
        ) : (
          <section className="panel" aria-label="Installed integrations">
            <div className="table-wrap">
              <table className="table">
                <thead><tr><th>Integration</th><th>Status</th><th>Connected as</th><th>Last check</th><th>Resources</th><th>Sync</th></tr></thead>
                <tbody>
                  {q.data.map((i) => (
                    <tr key={i.id}>
                      <td>
                        <Link to={`/app/integrations/${i.id}`} className="cell-person row-link">
                          <Monogram name={i.connectorName} size={32} />
                          <div><div style={{ fontWeight: 550 }}>{i.displayName}{i.isDemo && <> <Badge tone="demo">Demo</Badge></>}</div><div className="subtle" style={{ fontSize: 12 }}>{i.connectorName} · v{i.connectorVersion}{i.custom && ' · custom'}</div></div>
                        </Link>
                      </td>
                      <td><StatusBadge status={i.status} />{i.status === 'error' && i.health.status && <div className="subtle" style={{ fontSize: 12, marginTop: 4 }}>{CHECK_LABEL[i.health.status]}</div>}</td>
                      <td>{i.identity ?? <span className="subtle">—</span>}</td>
                      <td title={dateTime(i.health.checkedAt)}>{i.health.checkedAt ? relativeTime(i.health.checkedAt) : <span className="subtle">Never</span>}</td>
                      <td>{i.lastDiscoveredAt ? <>{i.resources.total}{i.resources.selected > 0 && <span className="subtle"> · {i.resources.selected} selected</span>}</> : <span className="subtle">Not discovered</span>}</td>
                      <td>{!i.sync.syncable ? <span className="subtle">Not applicable</span> : i.sync.lastStatus ? <><SyncStatusBadge status={i.sync.lastStatus} /><div className="subtle" style={{ fontSize: 12, marginTop: 4 }} title={dateTime(i.sync.lastSyncAt)}>{relativeTime(i.sync.lastSyncAt)} · {intervalLabel(i.sync.intervalMinutes).toLowerCase()}</div></> : <span className="subtle">Never</span>}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
            <div className="panel-foot">Health is re-checked automatically every 30 minutes; changes notify everyone who manages integrations.</div>
          </section>
        )}
    </div>
  )
}

// ---------------- Detail ----------------
export function IntegrationDetailPage() {
  const { id = '' } = useParams()
  const canRead = useCan(Permission.IntegrationsRead)
  const canManage = useCan(Permission.IntegrationsManage)
  const [params, setParams] = useSearchParams()
  const [tab, setTab] = useState(() => params.get('tab') ?? 'overview')
  const [lastCheck, setLastCheck] = useState<ConnectionCheck | null>(null)
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['integration', id], queryFn: () => api<InstallationDetail>(`/api/integrations/${id}`), enabled: canRead })
  useEffect(() => { document.title = `${q.data?.installation.displayName ?? 'Integration'} · PRUDENCE` }, [q.data])

  // Results of the OAuth round-trip arrive as query parameters on the redirect back.
  const oauth = params.get('oauth')
  const reason = params.get('reason')
  useEffect(() => {
    if (oauth === 'connected') { toast.ok('Authorization complete. The connection works.'); invalidateAll(qc, id) }
    if (params.get('installed')) setTab('overview')
    if (oauth === 'connected' || params.get('installed')) setParams({}, { replace: true })
  }, [oauth, params, setParams, qc, id])

  const check = useMutation({
    mutationFn: () => api<{ check: ConnectionCheck; installation: InstallationDetail }>(`/api/integrations/${id}/check`, { method: 'POST' }),
    onSuccess: (r) => { setLastCheck(r.check); qc.setQueryData(['integration', id], r.installation); invalidateAll(qc) },
    onError: (e) => toast.error(errorText(e, 'The check could not run.')),
  })
  const discover = useMutation({
    mutationFn: () => api<{ found: number; added: number; missing: number; truncated: boolean; installation: InstallationDetail }>(`/api/integrations/${id}/discover`, { method: 'POST' }),
    onSuccess: (r) => {
      toast.ok(`Found ${r.found} resource${r.found === 1 ? '' : 's'}${r.added ? ` (${r.added} new)` : ''}${r.missing ? `; ${r.missing} no longer visible` : ''}.`)
      qc.setQueryData(['integration', id], r.installation)
      qc.invalidateQueries({ queryKey: ['resources', id] })
      invalidateAll(qc)
      setTab('resources')
    },
    onError: (e) => { const c = checkFromError(e); if (c) setLastCheck(c); toast.error(errorText(e, 'Discovery failed.')) },
  })
  const reconnect = useMutation({
    mutationFn: () => api<{ authorizationUrl: string }>(`/api/integrations/${id}/oauth/start`, { method: 'POST' }),
    onSuccess: (r) => window.location.assign(r.authorizationUrl),
    onError: (e) => toast.error(errorText(e, 'Could not start authorization.')),
  })
  const upgrade = useMutation({
    mutationFn: () => api<{ check: ConnectionCheck | null; installation: InstallationDetail }>(`/api/integrations/${id}/upgrade`, { method: 'POST' }),
    onSuccess: (r) => { qc.setQueryData(['integration', id], r.installation); setLastCheck(r.check); invalidateAll(qc); toast.ok(`Upgraded to ${r.installation.installation.connectorVersion}.`) },
    onError: (e) => toast.error(errorText(e, 'Upgrade failed.')),
  })

  if (!canRead) return <div className="page-inner"><div className="panel"><PermissionDenied /></div></div>
  if (q.isPending) return <div className="page-inner"><div className="panel"><SkeletonRows rows={6} /></div></div>
  if (q.isError) return <div className="page-inner"><BackLink /><div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div></div>

  const { installation: i, manifest } = q.data
  const oauthBased = i.authKind === 'oauth2'
  const disabled = i.status === 'disabled'

  return (
    <div className="page-inner">
      <BackLink />
      <header className="connector-hero">
        <Monogram name={i.connectorName} size={56} />
        <div style={{ flex: 1 }}>
          <p className="eyebrow">{i.connectorName} · v{i.connectorVersion}{i.custom && ' · custom connector'}</p>
          <h1 className="page-title">{i.displayName}</h1>
          <div className="hero-meta"><StatusBadge status={i.status} />{i.isDemo && <Badge tone="demo">Demo sandbox</Badge>}{i.identity && <span className="muted">Connected as <strong>{i.identity}</strong></span>}</div>
        </div>
        {canManage && (
          <div className="page-actions">
            {!disabled && i.status !== 'pending_authorization' && <Button onClick={() => check.mutate()} loading={check.isPending}><RefreshCw />Test connection</Button>}
            {i.status === 'connected' && !i.isDemo && <Button variant="primary" onClick={() => discover.mutate()} loading={discover.isPending}><Radar />Discover resources</Button>}
            {oauthBased && !disabled && !i.isDemo && <Button variant={i.status === 'pending_authorization' ? 'primary' : 'default'} onClick={() => reconnect.mutate()} loading={reconnect.isPending}>{i.status === 'pending_authorization' ? 'Authorize' : 'Reconnect'}<ArrowUpRight /></Button>}
          </div>
        )}
      </header>

      {oauth === 'error' && (
        <Callout tone="warn" icon={<CircleAlert aria-hidden />}>
          <strong>Authorization did not complete</strong> ({reason ?? 'unknown reason'}). {reason === 'access_denied' ? 'Consent was declined on the provider’s screen.' : 'Try again; if it keeps failing, check the OAuth client configuration.'}
          <Button size="sm" variant="ghost" onClick={() => setParams({}, { replace: true })}>Dismiss</Button>
        </Callout>
      )}
      {i.latestVersion && i.latestVersion !== i.connectorVersion && canManage && (
        <Callout tone="wine" icon={<Upload aria-hidden />}>
          Version <strong>{i.latestVersion}</strong> of this connector is published. This integration stays on {i.connectorVersion} until you upgrade.
          <Button size="sm" onClick={() => upgrade.mutate()} loading={upgrade.isPending}>Upgrade</Button>
        </Callout>
      )}
      {i.isDemo && (
        <Callout tone="warn">
          <strong>Demo integration.</strong> Its records come from the fictional Shopping App scenario and it never contacts {i.connectorName}.
          It cannot be discovered, synced or given credentials. Approved writes go to the PRUDENCE demo sandbox; see the <Link to="/app/demo">demo walkthrough</Link>.
        </Callout>
      )}
      {lastCheck && <CheckResult check={lastCheck} />}
      {!manifest && <Callout tone="warn">The connector version this integration uses is no longer available. Remove it or reinstall from the marketplace.</Callout>}

      <Tabs.Root value={tab} onValueChange={setTab}>
        <Tabs.List className="tabs-list" aria-label="Integration sections">
          <Tabs.Trigger value="overview" className="tab">Overview</Tabs.Trigger>
          <Tabs.Trigger value="resources" className="tab">Resources{i.resources.total > 0 && <span className="tab-count">{i.resources.total}</span>}</Tabs.Trigger>
          {i.sync.syncable && <Tabs.Trigger value="sync" className="tab">Sync{i.sync.lastStatus === 'failed' && <span className="tab-count tab-count-danger" aria-label="last run failed">!</span>}</Tabs.Trigger>}
          <Tabs.Trigger value="settings" className="tab">Settings</Tabs.Trigger>
          <Tabs.Trigger value="activity" className="tab">Activity</Tabs.Trigger>
        </Tabs.List>
        <Tabs.Content value="overview" className="tab-panel"><OverviewTab detail={q.data} onDiscover={canManage && i.status === 'connected' && !i.isDemo ? () => discover.mutate() : undefined} onOpenSync={() => setTab('sync')} /></Tabs.Content>
        <Tabs.Content value="resources" className="tab-panel"><ResourcesTab detail={q.data} canManage={canManage} /></Tabs.Content>
        {i.sync.syncable && <Tabs.Content value="sync" className="tab-panel"><SyncTab installationId={i.id} canManage={canManage} connected={i.status === 'connected'} /></Tabs.Content>}
        <Tabs.Content value="settings" className="tab-panel">{i.isDemo
          ? <section className="panel"><div className="panel-body"><p className="muted" style={{ margin: 0 }}>Demo integrations have fixed settings and no credentials. The placeholder values the connector code receives are never sent anywhere.</p></div></section>
          : <SettingsTab detail={q.data} canManage={canManage} />}</Tabs.Content>
        <Tabs.Content value="activity" className="tab-panel"><ActivityTab detail={q.data} /></Tabs.Content>
      </Tabs.Root>
    </div>
  )
}

const CALENDAR_EVENTS_SCOPE = 'https://www.googleapis.com/auth/calendar.events'

function BackLink() {
  return <Link to="/app/integrations" className="back-link"><ArrowLeft size={15} aria-hidden />Integrations</Link>
}

function OverviewTab({ detail, onDiscover, onOpenSync }: { detail: InstallationDetail; onDiscover?: () => void; onOpenSync: () => void }) {
  const canManage = useCan(Permission.IntegrationsManage)
  const scheduling = useMutation({
    mutationFn: () => api<{ authorizationUrl: string }>(`/api/integrations/${detail.installation.id}/oauth/start`, { method: 'POST', body: { access: 'scheduling' } }),
    onSuccess: (r) => window.location.assign(r.authorizationUrl),
    onError: (e) => toast.error(errorText(e, 'Could not start authorization.')),
  })
  const i = detail.installation
  return (
    <div className="grid-2">
      <section className="panel" aria-labelledby="health-h">
        <div className="panel-head"><h2 id="health-h" className="panel-title">Health</h2>{i.health.status && <Badge tone={i.health.status === 'ok' ? 'ok' : 'danger'}>{CHECK_LABEL[i.health.status]}</Badge>}</div>
        <div className="panel-body">
          <dl className="kv">
            <div><dt>Last check</dt><dd title={dateTime(i.health.checkedAt)}>{i.health.checkedAt ? relativeTime(i.health.checkedAt) : 'Never'}</dd></div>
            <div><dt>Last success</dt><dd title={dateTime(i.health.lastSuccessAt)}>{i.health.lastSuccessAt ? relativeTime(i.health.lastSuccessAt) : 'Never'}</dd></div>
            {i.health.consecutiveFailures > 0 && <div><dt>Consecutive failures</dt><dd>{i.health.consecutiveFailures}</dd></div>}
            {i.credentialsExpireAt && <div><dt>Access token expires</dt><dd title={dateTime(i.credentialsExpireAt)}>{relativeTime(i.credentialsExpireAt)} <span className="subtle">(refreshed automatically)</span></dd></div>}
          </dl>
          {i.health.message && <p className="muted" style={{ marginTop: 14 }}>{i.health.message}</p>}
          {i.warnings.map((w) => <Callout key={w} tone="warn" icon={<TriangleAlert aria-hidden />}>{w}</Callout>)}
        </div>
        <div className="panel-foot">Checked automatically every 30 minutes while connected.</div>
      </section>

      <section className="panel" aria-labelledby="access-h">
        <div className="panel-head"><h2 id="access-h" className="panel-title">Access</h2></div>
        <div className="panel-body">
          <dl className="kv">
            <div><dt>Acting as</dt><dd>{i.identity ?? '—'}</dd></div>
            <div><dt>Installed</dt><dd title={dateTime(i.createdAt)}>{relativeTime(i.createdAt)}{i.createdBy && <> by {i.createdBy}</>}</dd></div>
          </dl>
          <div style={{ marginTop: 14 }}>
            <div className="subtle" style={{ fontSize: 12, marginBottom: 6 }}>Granted by the provider</div>
            {i.grantedScopes.length ? <div className="cap-row">{i.grantedScopes.map((s) => <span key={s} className="cap mono">{s}</span>)}</div>
              : <span className="muted" style={{ fontSize: 13 }}>The provider did not report scopes for this credential type.</span>}
          </div>
          {i.connectorKey === 'google-calendar' && i.status === 'connected' && !i.grantedScopes.some((s) => s === CALENDAR_EVENTS_SCOPE || s === 'https://www.googleapis.com/auth/calendar') && (
            <div style={{ marginTop: 14 }} className="stack">
              <span className="muted" style={{ fontSize: 13 }}>Read-only: PRUDENCE can read availability but cannot book events. Booking approved action-plan events needs a separate grant of <code>{CALENDAR_EVENTS_SCOPE}</code>.</span>
              {canManage && <div><Button size="sm" onClick={() => scheduling.mutate()} loading={scheduling.isPending}><KeyRound />Grant scheduling access</Button></div>}
            </div>
          )}
        </div>
      </section>

      <section className="panel" aria-labelledby="disc-h">
        <div className="panel-head"><h2 id="disc-h" className="panel-title">Discovery</h2>{i.lastDiscoveredAt && <span className="subtle" style={{ fontSize: 12 }} title={dateTime(i.lastDiscoveredAt)}>{relativeTime(i.lastDiscoveredAt)}</span>}</div>
        {i.lastDiscoveredAt ? (
          <div className="panel-body">
            <div className="count-row">
              <div><strong>{i.resources.available}</strong><span>readable</span></div>
              <div><strong>{i.resources.limited}</strong><span>limited</span></div>
              <div><strong>{i.resources.unavailable}</strong><span>unavailable</span></div>
              <div><strong>{i.resources.selected}</strong><span>selected</span></div>
            </div>
            {i.discoveryLimitations.length > 0 && <ul className="bullet-list" style={{ padding: '14px 0 0' }}>{i.discoveryLimitations.map((l) => <li key={l}>{l}</li>)}</ul>}
          </div>
        ) : (
          <EmptyState icon={<Radar />} title="Not discovered yet" action={onDiscover && <Button variant="primary" onClick={onDiscover}><Radar />Discover resources</Button>}>
            Discovery lists what these credentials can reach — and what they cannot — without copying any data.
          </EmptyState>
        )}
      </section>

      <section className="panel" aria-labelledby="sync-h">
        <div className="panel-head"><h2 id="sync-h" className="panel-title">Synchronization</h2>{i.sync.lastStatus && <SyncStatusBadge status={i.sync.lastStatus} />}</div>
        {!i.sync.syncable ? (
          <div className="panel-body"><p className="muted" style={{ margin: 0 }}>{i.isDemo
            ? <>Demo integration: its records were loaded from the fictional scenario{i.sync.lastSuccessAt && <> {relativeTime(i.sync.lastSuccessAt)}</>}. Changes you simulate on the demo walkthrough arrive as demo syncs; there is no provider to sync from.</>
            : 'This connector describes tools and resources but holds no records to synchronize.'}</p></div>
        ) : (
          <div className="panel-body">
            <dl className="kv">
              <div><dt>Data as of</dt><dd title={dateTime(i.sync.lastSuccessAt)}>{i.sync.lastSuccessAt ? relativeTime(i.sync.lastSuccessAt) : 'Never synchronized'}</dd></div>
              <div><dt>Schedule</dt><dd><Clock size={13} aria-hidden style={{ verticalAlign: '-2px' }} /> {intervalLabel(i.sync.intervalMinutes)}</dd></div>
            </dl>
            <div className="form-actions" style={{ marginTop: 14, justifyContent: 'flex-start' }}><Button size="sm" onClick={onOpenSync}>Open sync</Button></div>
          </div>
        )}
      </section>
    </div>
  )
}

const PAGE_SIZE = 50

function ResourcesTab({ detail, canManage }: { detail: InstallationDetail; canManage: boolean }) {
  const id = detail.installation.id
  const qc = useQueryClient()
  const [search, setSearch] = useState('')
  const [type, setType] = useState('')
  const [access, setAccess] = useState<'' | ResourceAccess>('')
  const [page, setPage] = useState(1)
  const [debounced, setDebounced] = useState('')
  useEffect(() => { const t = setTimeout(() => { setDebounced(search); setPage(1) }, 250); return () => clearTimeout(t) }, [search])
  const params = new URLSearchParams({ page: String(page), pageSize: String(PAGE_SIZE) })
  if (debounced) params.set('q', debounced)
  if (type) params.set('type', type)
  if (access) params.set('access', access)
  const q = useQuery({ queryKey: ['resources', id, params.toString()], queryFn: () => api<ResourcePage>(`/api/integrations/${id}/resources?${params}`), placeholderData: (p) => p })
  const select = useMutation({
    mutationFn: ({ keys, selected }: { keys: string[]; selected: boolean }) => api<{ changed: number; refused: number }>(`/api/integrations/${id}/resources/selection`, { method: 'PUT', body: { keys, selected } }),
    // Optimistic: the checkbox reflects the choice immediately; the server's answer reconciles it (and rolls back on error).
    onMutate: async ({ keys, selected }) => {
      await qc.cancelQueries({ queryKey: ['resources', id] })
      const previous = qc.getQueriesData<ResourcePage>({ queryKey: ['resources', id] })
      const set = new Set(keys)
      qc.setQueriesData<ResourcePage>({ queryKey: ['resources', id] }, (page) => page && ({
        ...page, items: page.items.map((r) => set.has(r.key) && r.present && r.access !== 'unavailable' ? { ...r, selected } : r),
      }))
      return { previous }
    },
    onSettled: (_d, error, _v, context) => {
      if (error) context?.previous.forEach(([key, data]) => qc.setQueryData(key, data))
    },
    onSuccess: (r) => {
      if (r.refused) toast.info(`${r.refused} unavailable resource${r.refused === 1 ? '' : 's'} cannot be selected.`)
      qc.invalidateQueries({ queryKey: ['resources', id] })
      qc.invalidateQueries({ queryKey: ['integration', id] })
    },
    onError: (e) => toast.error(errorText(e, 'Could not update the selection.')),
  })

  if (!detail.installation.lastDiscoveredAt) {
    return <div className="panel"><EmptyState icon={<Radar />} title="No resources yet">Run discovery from the top of this page once the connection works.</EmptyState></div>
  }
  const schemas = Object.entries(detail.schemas ?? {})
  const pageRows = q.data?.items ?? []
  const selectable = pageRows.filter((r) => r.present && r.access !== 'unavailable')
  const allSelected = selectable.length > 0 && selectable.every((r) => r.selected)

  return (
    <>
      <Callout>Selected resources are what the Sync tab reads. Deselecting a resource stops future syncs; records already stored stay until you remove the integration.</Callout>
      <section className="panel" aria-label="Discovered resources">
        <div className="panel-head resource-filters">
          <div className="search-inline"><Search size={15} aria-hidden /><input className="input" placeholder="Filter by name" value={search} onChange={(e) => setSearch(e.target.value)} aria-label="Filter resources by name" /></div>
          <Select aria-label="Resource type" value={type} onChange={(e) => { setType(e.target.value); setPage(1) }} style={{ width: 180 }}>
            <option value="">All types</option>
            {q.data?.types.map((t) => <option key={t} value={t}>{t.replace(/_/g, ' ')}</option>)}
          </Select>
          <Select aria-label="Access" value={access} onChange={(e) => { setAccess(e.target.value as ResourceAccess | ''); setPage(1) }} style={{ width: 160 }}>
            <option value="">Any access</option><option value="available">Readable</option><option value="limited">Limited</option><option value="unavailable">Unavailable</option>
          </Select>
        </div>
        {q.isPending ? <SkeletonRows rows={6} /> : q.isError ? <ErrorState error={q.error} onRetry={() => q.refetch()} />
          : pageRows.length === 0 ? <EmptyState icon={<Search />} title="Nothing matches">Change the filters to see more.</EmptyState> : (
            <div className="table-wrap">
              <table className="table">
                <thead><tr>
                  {canManage && <th style={{ width: 40 }}><input type="checkbox" aria-label="Select all on this page" checked={allSelected} disabled={!selectable.length || select.isPending}
                    onChange={() => select.mutate({ keys: selectable.map((r) => r.key), selected: !allSelected })} /></th>}
                  <th>Resource</th><th>Type</th><th>Access</th><th>Size</th><th>Seen</th>
                </tr></thead>
                <tbody>
                  {pageRows.map((r) => (
                    <tr key={r.id} className={r.present ? '' : 'row-muted'}>
                      {canManage && <td><input type="checkbox" aria-label={`Select ${r.name}`} checked={r.selected} disabled={!r.present || r.access === 'unavailable' || select.isPending}
                        onChange={() => select.mutate({ keys: [r.key], selected: !r.selected })} /></td>}
                      <td>
                        <div style={{ fontWeight: 550 }}>{r.url ? <a href={r.url} target="_blank" rel="noreferrer noopener">{r.name}<ExternalLink size={11} aria-hidden /></a> : r.name}</div>
                        {r.limitationReason && <div className="subtle resource-note">{r.limitationReason}</div>}
                        {!r.present && <div className="resource-note"><Badge tone="warn">No longer visible</Badge></div>}
                        {r.fields && r.fields.length > 0 && <details className="fields"><summary>{r.fields.length} field{r.fields.length === 1 ? '' : 's'}</summary><FieldList fields={r.fields} /></details>}
                      </td>
                      <td className="subtle">{r.type.replace(/_/g, ' ')}</td>
                      <td><AccessBadge access={r.access} /></td>
                      <td className="mono subtle" style={{ fontSize: 12 }}>{r.estimatedCount ?? '—'}</td>
                      <td className="subtle" title={`First seen ${dateTime(r.firstSeenAt)}`}>{relativeTime(r.lastSeenAt)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        {q.data && q.data.total > PAGE_SIZE && (
          <div className="panel-foot pager">
            <span>{(page - 1) * PAGE_SIZE + 1}–{Math.min(page * PAGE_SIZE, q.data.total)} of {q.data.total}</span>
            <div style={{ display: 'flex', gap: 6 }}>
              <Button size="sm" variant="ghost" disabled={page === 1} onClick={() => setPage((p) => p - 1)}><ChevronLeft />Previous</Button>
              <Button size="sm" variant="ghost" disabled={page * PAGE_SIZE >= q.data.total} onClick={() => setPage((p) => p + 1)}>Next<ChevronRight /></Button>
            </div>
          </div>
        )}
        {q.data && q.data.total <= PAGE_SIZE && <div className="panel-foot">“Size” is the provider’s own count where it reports one (open issues, members, records) — not data PRUDENCE has copied.</div>}
      </section>

      {schemas.length > 0 && (
        <section className="panel" aria-labelledby="schema-h">
          <div className="panel-head"><h2 id="schema-h" className="panel-title">Inferred schemas</h2><span className="subtle" style={{ fontSize: 12 }}>From a sample of up to 25 records per type</span></div>
          <div className="panel-body schema-grid">
            {schemas.map(([name, fields]) => (
              <div key={name}><div className="schema-name">{name.replace(/_/g, ' ')}</div><FieldList fields={fields} /></div>
            ))}
          </div>
        </section>
      )}
    </>
  )
}

function FieldList({ fields }: { fields: { name: string; type: string; nullable: boolean }[] }) {
  return (
    <ul className="field-list">
      {fields.map((f) => <li key={f.name}><span className="mono">{f.name}</span><span className="subtle mono">{f.type}{f.nullable ? '?' : ''}</span></li>)}
    </ul>
  )
}

function SettingsTab({ detail, canManage }: { detail: InstallationDetail; canManage: boolean }) {
  const i = detail.installation
  const m = detail.manifest
  const navigate = useNavigate()
  const qc = useQueryClient()
  const [name, setName] = useState(i.displayName)
  const [config, setConfig] = useState<Record<string, string>>(() => Object.fromEntries(Object.entries(i.config).map(([k, v]) => [`config.${k}`, String(v)])))
  const [creds, setCreds] = useState<Record<string, string>>({})
  const [errors, setErrors] = useState<Record<string, string>>({})
  const [credErrors, setCredErrors] = useState<Record<string, string>>({})
  const [rotateCheck, setRotateCheck] = useState<ConnectionCheck | null>(null)
  const [removing, setRemoving] = useState(false)
  const stored = useQuery({
    queryKey: ['sync', i.id],
    queryFn: () => api<SyncOverview>(`/api/integrations/${i.id}/sync`),
    enabled: removing && i.sync.syncable,
  })
  const oauthBased = i.authKind === 'oauth2'
  const configFields = fieldSpecs(m?.config ?? [], [])
  const credFields = fieldSpecs([], m?.auth.fields ?? [])

  const save = useMutation({
    mutationFn: () => api<{ installation: InstallationDetail; check: ConnectionCheck | null }>(`/api/integrations/${i.id}`, { method: 'PUT', body: { displayName: name, config: splitValues(config).config } }),
    onSuccess: (r) => { qc.setQueryData(['integration', i.id], r.installation); invalidateAll(qc); toast.ok(r.check ? `Saved. ${r.check.message}` : 'Saved.') },
    onError: (e) => { setErrors(serverFieldErrors(e)); if (!Object.keys(serverFieldErrors(e)).length) toast.error(errorText(e, 'Could not save.')) },
  })
  const rotate = useMutation({
    mutationFn: () => api<{ check: ConnectionCheck; installation: InstallationDetail }>(`/api/integrations/${i.id}/credentials`, { method: 'PUT', body: { credentials: splitValues(creds).credentials } }),
    onSuccess: (r) => { qc.setQueryData(['integration', i.id], r.installation); invalidateAll(qc); setCreds({}); setRotateCheck(r.check); toast.ok('Credentials replaced.') },
    onError: (e) => { setCredErrors(serverFieldErrors(e)); setRotateCheck(checkFromError(e)) },
  })
  const toggle = useMutation({
    mutationFn: () => api<InstallationDetail>(`/api/integrations/${i.id}/${i.status === 'disabled' ? 'enable' : 'disable'}`, { method: 'POST' }),
    onSuccess: (r) => { qc.setQueryData(['integration', i.id], r); invalidateAll(qc); toast.ok(r.installation.status === 'disabled' ? 'Integration disabled.' : 'Integration enabled.') },
    onError: (e) => toast.error(errorText(e, 'Could not change the state.')),
  })
  const remove = useMutation({
    mutationFn: () => api<{ resourcesDeleted: number; recordsDeleted: number; providerTokenRevoked: boolean | null }>(`/api/integrations/${i.id}`, { method: 'DELETE' }),
    onSuccess: (r) => {
      invalidateAll(qc)
      toast.ok(`${i.displayName} removed${r.recordsDeleted ? ` with ${n(r.recordsDeleted)} stored records` : ''}.${r.providerTokenRevoked === false ? ' The provider did not confirm token revocation — revoke it there too.' : ''}`)
      navigate('/app/integrations')
    },
    onError: (e) => toast.error(errorText(e, 'Could not remove.')),
  })

  if (!canManage) {
    return <div className="panel"><div className="panel-body"><Callout>Changing settings requires the <span className="mono">integrations.manage</span> permission.</Callout></div></div>
  }

  return (
    <div className="grid-2">
      <section className="panel" aria-labelledby="general-h">
        <div className="panel-head"><h2 id="general-h" className="panel-title">General</h2></div>
        <form className="panel-body form-grid" noValidate onSubmit={(e) => {
          e.preventDefault()
          const v = validateFields(configFields, config)
          if (!name.trim()) v.displayName = 'A name is required.'
          setErrors(v)
          if (!Object.keys(v).length) save.mutate()
        }}>
          <Field label="Name" htmlFor="set-name" error={errors.displayName}><Input id="set-name" value={name} invalid={!!errors.displayName} onChange={(e) => setName(e.target.value)} /></Field>
          <DynamicFields idPrefix="set" fields={configFields} values={config} errors={errors} onChange={(n, v) => setConfig((s) => ({ ...s, [n]: v }))} />
          {configFields.length > 0 && <p className="subtle" style={{ fontSize: 12, margin: 0 }}>Changing settings re-tests the connection.</p>}
          <div className="form-actions"><Button type="submit" variant="primary" loading={save.isPending}>Save</Button></div>
        </form>
      </section>

      <section className="panel" aria-labelledby="cred-h">
        <div className="panel-head"><h2 id="cred-h" className="panel-title">Credentials</h2>{i.credentialsUpdatedAt && <span className="subtle" style={{ fontSize: 12 }}>Updated {relativeTime(i.credentialsUpdatedAt)}</span>}</div>
        <div className="panel-body form-grid">
          {Object.keys(i.credentialHints).length > 0 && (
            <dl className="kv">{Object.entries(i.credentialHints).map(([k, v]) => <div key={k}><dt>{m?.auth.fields.find((f) => f.key === k)?.label ?? k}</dt><dd className="mono">{v}</dd></div>)}</dl>
          )}
          {oauthBased ? (
            <p className="muted" style={{ margin: 0 }}>Authorized through OAuth. Use <strong>Reconnect</strong> at the top of the page to grant access again, for example after revoking it at the provider.</p>
          ) : credFields.length === 0 ? <p className="muted" style={{ margin: 0 }}>This connector needs no credentials.</p> : (
            <form className="form-grid" noValidate onSubmit={(e) => {
              e.preventDefault()
              setRotateCheck(null)
              const v = validateFields(credFields, creds)
              setCredErrors(v)
              if (!Object.keys(v).length) rotate.mutate()
            }}>
              <DynamicFields idPrefix="rot" fields={credFields} values={creds} errors={credErrors} onChange={(n, v) => setCreds((s) => ({ ...s, [n]: v }))} />
              {rotateCheck && <CheckResult check={rotateCheck} />}
              <div className="form-actions"><Button type="submit" loading={rotate.isPending}><RefreshCw />Test & replace</Button></div>
              <p className="subtle" style={{ fontSize: 12, margin: 0 }}>The new credentials are tested first. If they fail, the current ones stay in place.</p>
            </form>
          )}
        </div>
      </section>

      <section className="panel danger-zone" aria-labelledby="danger-h">
        <div className="panel-head"><h2 id="danger-h" className="panel-title">Disable or remove</h2></div>
        <div className="panel-body form-grid">
          <div className="danger-row">
            <div><strong>{i.status === 'disabled' ? 'Enable' : 'Disable'}</strong><p className="muted">{i.status === 'disabled' ? 'Turns health checks back on and re-tests the connection.' : 'Stops all activity against the provider. Credentials and discovered resources are kept.'}</p></div>
            <Button onClick={() => toggle.mutate()} loading={toggle.isPending}><Power />{i.status === 'disabled' ? 'Enable' : 'Disable'}</Button>
          </div>
          <div className="danger-row">
            <div><strong>Remove</strong><p className="muted">Deletes the stored credentials, discovered resources and synchronized records{oauthBased ? ' and asks the provider to revoke the token' : ''}. The audit history is kept.</p></div>
            <Button variant="danger" onClick={() => setRemoving(true)}><Trash2 />Remove</Button>
          </div>
        </div>
      </section>

      <Dialog open={removing} onOpenChange={setRemoving} title={`Remove ${i.displayName}?`}>
        <div className="form-grid">
          <p className="muted">PRUDENCE will delete the encrypted credentials, {i.resources.total + i.resources.missing} discovered resource(s){i.sync.syncable && <> and <strong>{stored.data ? n(stored.data.records) : '…'} stored record(s)</strong> with {stored.data ? n(stored.data.versions) : '…'} earlier version(s)</>}. {oauthBased ? 'The OAuth token will be revoked at the provider where supported.' : 'Also revoke the token at the provider if it is no longer needed.'}</p>
          <div className="form-actions"><Button variant="ghost" onClick={() => setRemoving(false)}>Cancel</Button><Button variant="danger" onClick={() => remove.mutate()} loading={remove.isPending}>Remove integration</Button></div>
        </div>
      </Dialog>
    </div>
  )
}

function ActivityTab({ detail }: { detail: InstallationDetail }) {
  const canAudit = useCan(Permission.AuditRead)
  if (!canAudit) return <div className="panel"><PermissionDenied what="The activity history comes from the audit log, which requires the audit.read permission." /></div>
  if (detail.activity.length === 0) return <div className="panel"><EmptyState icon={<History />} title="No activity yet" /></div>
  return (
    <section className="panel" aria-label="Activity">
      <ul className="activity">
        {detail.activity.map((a, n) => (
          <li key={`${a.at}-${n}`}>
            <span className="activity-dot" aria-hidden />
            <div><div className="activity-summary">{a.summary ?? humanizeAction(a.action)}</div>
              <div className="activity-meta">{a.actor ?? 'System'} · <span title={dateTime(a.at)}>{relativeTime(a.at)}</span> · <span className="mono">{a.action}</span></div></div>
          </li>
        ))}
      </ul>
    </section>
  )
}
