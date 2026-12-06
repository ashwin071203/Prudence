import { useEffect } from 'react'
import { Link, useSearchParams } from 'react-router'
import { useQuery } from '@tanstack/react-query'
import * as Tabs from '@radix-ui/react-tabs'
import { motion } from 'motion/react'
import { ArrowRight, Check, CircleDashed, History, Lock, Plug, RefreshCw, Sparkles } from 'lucide-react'
import { api } from '../../lib/api'
import { useAuth, useCan } from '../../lib/auth'
import { greeting, humanizeAction, relativeTime, dateTime } from '../../lib/format'
import { Permission, type DependencyStatus, type Overview } from '../../lib/types'
import { MetricTile } from '../../components/MetricTile'
import { Badge, Button, Callout, EmptyState, ErrorState, Skeleton } from '../../components/ui'
import { useModules } from '../AppShell'

export function PageHeader({ eyebrow, title, lede, actions }: { eyebrow?: string; title: React.ReactNode; lede?: React.ReactNode; actions?: React.ReactNode }) {
  return (
    <div className="page-head">
      <div>
        {eyebrow && <p className="eyebrow">{eyebrow}</p>}
        <h1 className="display page-title">{title}</h1>
        {lede && <p className="page-lede">{lede}</p>}
      </div>
      {actions && <div className="page-actions">{actions}</div>}
    </div>
  )
}

const STATUS_TONE: Record<DependencyStatus['status'], { dot: string; label: string }> = {
  healthy: { dot: 'dot-ok', label: 'Healthy' },
  degraded: { dot: 'dot-warn', label: 'Degraded' },
  unavailable: { dot: 'dot-danger', label: 'Unavailable' },
  not_configured: { dot: 'dot-idle', label: 'Not configured' },
}

export function DependencyList() {
  const q = useQuery({ queryKey: ['platform-status'], queryFn: () => api<{ checkedAt: string; dependencies: DependencyStatus[] }>('/api/platform/status'), refetchInterval: 60_000 })
  if (q.isPending) return <div style={{ padding: 20, display: 'grid', gap: 14 }}>{[1, 2, 3, 4].map((i) => <Skeleton key={i} h={20} />)}</div>
  if (q.isError) return <ErrorState error={q.error} onRetry={() => q.refetch()} />
  return (
    <>
      <ul className="deps">
        {q.data.dependencies.map((d) => (
          <li key={d.key} className="dep">
            <span className={`dot ${STATUS_TONE[d.status].dot}`} />
            <div className="dep-main">
              <div className="dep-name">{d.name}</div>
              <div className="dep-role">{d.role}</div>
            </div>
            <div className="dep-detail">{d.detail}</div>
            <div className="dep-status">
              <span>{STATUS_TONE[d.status].label}</span>
              {d.latencyMs !== null && <span className="mono subtle">{d.latencyMs} ms</span>}
            </div>
          </li>
        ))}
      </ul>
      <div className="panel-foot" style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
        <span>Probed live by the API · {dateTime(q.data.checkedAt)}</span>
        <Button size="sm" variant="ghost" onClick={() => q.refetch()} loading={q.isFetching}><RefreshCw />Re-check</Button>
      </div>
    </>
  )
}

function ModuleReadiness() {
  const { data } = useModules()
  if (!data) return <div style={{ padding: 20 }}><Skeleton h={60} /></div>
  const available = data.modules.filter((m) => m.status === 'available').length
  return (
    <div className="readiness">
      <div className="readiness-bar" role="img" aria-label={`${available} of ${data.modules.length} modules available`}>
        {data.modules.map((m) => <span key={m.key} className={m.status === 'available' ? 'is-on' : ''} title={`${m.name} · ${m.status === 'available' ? 'available' : `milestone ${m.milestone}`}`} />)}
      </div>
      <div className="readiness-legend">
        <span><b className="tabular">{available}</b> of {data.modules.length} modules available</span>
        <span className="mono subtle">current milestone · {data.currentMilestone}</span>
      </div>
    </div>
  )
}

function Checklist({ items }: { items: Overview['checklist'] }) {
  const done = items.filter((i) => i.done).length
  return (
    <section className="panel" aria-labelledby="checklist-title">
      <div className="panel-head">
        <h2 id="checklist-title" className="panel-title">Bring your organization into focus</h2>
        <span className="mono subtle" style={{ fontSize: 12 }}>{done}/{items.length}</span>
      </div>
      <ol className="checklist">
        {items.map((i) => (
          <li key={i.key} className={`check ${i.done ? 'is-done' : ''} ${!i.available ? 'is-locked' : ''}`}>
            <span className="check-mark" aria-hidden>{i.done ? <Check size={13} /> : i.available ? <CircleDashed size={14} /> : <Lock size={12} />}</span>
            <span className="check-label">{i.label}{!i.available && i.note && <span className="check-note">{i.note}</span>}</span>
            {i.available && !i.done && i.link && <Link to={i.link} className="btn btn-sm">Start <ArrowRight /></Link>}
            {i.done && <span className="sr-only">done</span>}
          </li>
        ))}
      </ol>
    </section>
  )
}

function Activity({ data }: { data: Overview }) {
  if (!data.recentActivityAvailable) {
    return <EmptyState icon={<Lock />} title="Activity is restricted">The audit trail is visible to owners and admins.</EmptyState>
  }
  if (!data.recentActivity?.length) return <EmptyState icon={<History />} title="No activity yet">Changes to members, teams and settings will appear here.</EmptyState>
  return (
    <ol className="activity">
      {data.recentActivity.map((a) => (
        <li key={a.id}>
          <span className="activity-dot" />
          <div>
            <div className="activity-summary">{a.summary ?? humanizeAction(a.action)}</div>
            <div className="activity-meta"><span className="mono">{a.action}</span> · {a.actorName ?? 'System'} · <time dateTime={a.occurredAt} title={dateTime(a.occurredAt)}>{relativeTime(a.occurredAt)}</time></div>
          </div>
        </li>
      ))}
    </ol>
  )
}

export function OverviewPage() {
  const session = useAuth((s) => s.session)!
  const canManageOrg = useCan(Permission.OrganizationManage)
  const [params, setParams] = useSearchParams()
  const view = params.get('view') ?? 'executive'
  const q = useQuery({ queryKey: ['overview'], queryFn: () => api<Overview>('/api/overview') })
  useEffect(() => { document.title = 'Overview · PRUDENCE' }, [])

  const first = session.user.displayName.split(' ')[0]
  return (
    <div className="page-inner">
      <PageHeader
        eyebrow={new Intl.DateTimeFormat('en', { weekday: 'long', month: 'long', day: 'numeric' }).format(new Date())}
        title={<>{greeting()}, <em>{first}.</em></>}
        lede={<>Here is what PRUDENCE can see about <b>{session.organization.name}</b> right now — and, just as plainly, what it cannot see yet.</>}
        actions={<div className="legend" aria-label="Value types"><span className="kind kind-measured">Measured</span><span className="kind kind-estimated">Estimated</span><span className="kind kind-interpreted">AI interpretation</span></div>}
      />

      {canManageOrg && !session.organization.onboardingCompletedAt && (
        <Callout tone="wine" icon={<Sparkles aria-hidden />}>
          <span style={{ display: 'flex', gap: 12, alignItems: 'center', flexWrap: 'wrap' }}>
            Setup is not finished. Tell PRUDENCE how your organization works so it can focus on what matters.
            <Link to="/app/onboarding" className="btn btn-sm btn-primary">Continue setup <ArrowRight /></Link>
          </span>
        </Callout>
      )}
      {session.organization.origin !== 'Demo' && !session.organization.onboardingCompletedAt && (
        <Callout icon={<Sparkles aria-hidden />}>
          <span style={{ display: 'flex', gap: 12, alignItems: 'center', flexWrap: 'wrap' }}>
            Want to see PRUDENCE at work first? A demo organization with a fictional software company shows the full lifecycle without touching your data.
            <Link to="/app/demo" className="btn btn-sm">Explore the demo <ArrowRight /></Link>
          </span>
        </Callout>
      )}

      <Tabs.Root value={view} onValueChange={(v) => setParams(v === 'executive' ? {} : { view: v }, { replace: true })}>
        <Tabs.List className="tabs-list" aria-label="Overview perspective">
          <Tabs.Trigger value="executive" className="tab">Executive</Tabs.Trigger>
          <Tabs.Trigger value="operational" className="tab">Operational</Tabs.Trigger>
          <Tabs.Trigger value="technical" className="tab">Technical</Tabs.Trigger>
        </Tabs.List>

        {q.isError && <div className="panel" style={{ marginTop: 24 }}><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>}

        <Tabs.Content value="executive" className="tab-panel">
          <div className="metric-grid">
            {q.isPending ? Array.from({ length: 5 }, (_, i) => <div key={i} className="metric"><Skeleton w="50%" /><Skeleton h={40} w="40%" /><Skeleton w="70%" /></div>)
              : q.data?.metrics.map((m, i) => (
                <motion.div key={m.key} initial={{ opacity: 0, y: 8 }} animate={{ opacity: 1, y: 0 }} transition={{ delay: i * 0.04 }}>
                  <MetricTile metric={m} />
                </motion.div>
              ))}
          </div>
          <div className="grid-2">
            {q.data ? <Checklist items={q.data.checklist} /> : <div className="panel"><Skeleton h={220} /></div>}
            <section className="panel" aria-labelledby="sees-title">
              <div className="panel-head"><h2 id="sees-title" className="panel-title">What PRUDENCE can see today</h2></div>
              <div className="panel-body sees">
                <div className="sees-row"><Badge tone="ok">Visible</Badge><span>Your organization's structure — members, roles, teams, invitations and the audit trail.</span></div>
                <div className="sees-row"><Badge tone="info">Metadata</Badge><span>For connected applications: who PRUDENCE acts as, granted scopes, health, and the resources those credentials can reach.</span></div>
                <div className="sees-row"><Badge tone="info">Raw data</Badge><span>The content of resources you select and synchronize — issues, pull requests, messages, pages, file metadata, events — stored exactly as received, with source and history, in the <Link to="/app/data-explorer">Data Explorer</Link>.</span></div>
                <div className="sees-row"><Badge>Not yet</Badge><span>Meaning drawn from that data — the organization map and memory (Milestone 4), then events, investigations, forecasts and recommendations.</span></div>
                <div className="sees-cta">
                  <Plug size={16} aria-hidden />
                  <span>Connect GitHub, Jira, Slack, Notion, Google Drive, Google Calendar, MCP servers or your own API from the <Link to="/app/marketplace">Marketplace</Link>, choose resources, then sync them from the integration’s Sync tab.</span>
                </div>
              </div>
            </section>
          </div>
        </Tabs.Content>

        <Tabs.Content value="operational" className="tab-panel">
          <div className="grid-2">
            <section className="panel" aria-labelledby="act-title">
              <div className="panel-head"><h2 id="act-title" className="panel-title">Recent organizational activity</h2>
                {q.data?.recentActivityAvailable && <Link to="/app/administration/audit" className="btn btn-sm btn-ghost">Full audit log <ArrowRight /></Link>}</div>
              {q.isPending ? <div style={{ padding: 20 }}><Skeleton h={160} /></div> : q.data && <Activity data={q.data} />}
            </section>
            <section className="panel" aria-labelledby="ops-title">
              <div className="panel-head"><h2 id="ops-title" className="panel-title">Operational signals</h2></div>
              <EmptyState icon={<Plug />} title="No operational sources connected">
                Bottlenecks, deadlines, blockers and workload signals appear once task, code and communication tools are connected and synchronized.
              </EmptyState>
            </section>
          </div>
        </Tabs.Content>

        <Tabs.Content value="technical" className="tab-panel">
          <section className="panel" aria-labelledby="deps-title">
            <div className="panel-head"><h2 id="deps-title" className="panel-title">Platform dependencies</h2></div>
            <DependencyList />
          </section>
          <section className="panel" aria-labelledby="ready-title" style={{ marginTop: 20 }}>
            <div className="panel-head"><h2 id="ready-title" className="panel-title">Module readiness</h2><Link to="/app/administration/platform" className="btn btn-sm btn-ghost">Platform health <ArrowRight /></Link></div>
            <ModuleReadiness />
          </section>
        </Tabs.Content>
      </Tabs.Root>
      {q.data && <p className="page-foot mono">Generated {dateTime(q.data.generatedAt)} · all values on this page are measured directly from PRUDENCE records</p>}
    </div>
  )
}
