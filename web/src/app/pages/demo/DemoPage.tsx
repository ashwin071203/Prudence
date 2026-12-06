import { useEffect, useState } from 'react'
import { Link, useNavigate } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ArrowRight, CheckCircle2, Circle, CircleDot, FlaskConical, Info, PlayCircle } from 'lucide-react'
import { api, refreshSession } from '../../../lib/api'
import { useAuth, useCan } from '../../../lib/auth'
import { toast } from '../../../lib/toast'
import { Permission, type DemoStatus } from '../../../lib/types'
import { Badge, Button, Callout, ErrorState, Select, SkeletonRows } from '../../../components/ui'
import { PageHeader } from '../OverviewPage'
import { errorText } from '../knowledge/shared'

/** Creates (or reopens) the caller's demo organization and switches into it. */
export function useStartDemo() {
  const qc = useQueryClient()
  const nav = useNavigate()
  const [busy, setBusy] = useState(false)
  const start = async () => {
    setBusy(true)
    try {
      const r = await api<{ organizationId: string; created: boolean }>('/api/demo', { method: 'POST' })
      await refreshSession(r.organizationId)
      qc.clear()
      toast.ok(r.created ? 'Demo organization created. Its data is fictional.' : 'Switched to your demo organization.')
      nav('/app/demo')
    } catch (e) {
      toast.error(errorText(e, 'Could not open the demo.'))
    } finally { setBusy(false) }
  }
  return { start, busy }
}

const STATE_ICON = { done: CheckCircle2, in_progress: CircleDot, todo: Circle }
const STATE_LABEL = { done: 'Done', in_progress: 'In progress', todo: 'Not yet' }

export function DemoPage() {
  const session = useAuth((s) => s.session)!
  const isDemo = session.organization.origin === 'Demo'
  useEffect(() => { document.title = 'Shopping App demo · PRUDENCE' }, [])
  return isDemo ? <DemoTour /> : <DemoIntro />
}

function DemoIntro() {
  const { start, busy } = useStartDemo()
  return (
    <div className="page-inner">
      <PageHeader eyebrow="Demo" title="The Shopping App demo"
        lede="Explore PRUDENCE with a fictional software company, Brightcart, whose payment integration is blocked. The demo runs in a separate organization, so nothing here is changed." />
      <section className="panel demo-intro">
        <ul className="bullet-list">
          <li>A fictional company with four teams, a Jira project, a GitHub repository, Slack channels, Google Drive documents and a team calendar.</li>
          <li>PRUDENCE processes that data with its normal pipeline: it correlates the work, detects the blocked payment integration, investigates it, estimates delivery risk and recommends what to do.</li>
          <li>When you approve a plan, its Jira tasks and calendar events are created in a demo sandbox inside PRUDENCE. No real application is contacted.</li>
        </ul>
        <Button onClick={start} loading={busy}><PlayCircle />Open the demo</Button>
      </section>
    </div>
  )
}

function DemoTour() {
  const qc = useQueryClient()
  const canChange = useCan(Permission.IntegrationsManage)
  const q = useQuery({
    queryKey: ['demo', 'status'],
    queryFn: () => api<DemoStatus>('/api/demo/status'),
    refetchInterval: (query) => (query.state.data?.phase ? 3_000 : 15_000),
  })
  const change = useMutation({
    mutationFn: ({ key, status }: { key: string; status: string }) =>
      api<{ key: string; from: string; to: string }>(`/api/demo/jira/${encodeURIComponent(key)}/status`, { method: 'POST', body: { status } }),
    onSuccess: (r) => {
      toast.ok(`Demo Jira: ${r.key} moved from ${r.from} to ${r.to}. PRUDENCE picks the change up like a sync.`)
      qc.invalidateQueries()
    },
    onError: (e) => toast.error(errorText(e, 'Could not change the demo issue.')),
  })

  if (q.isPending) return <div className="page-inner"><SkeletonRows rows={8} /></div>
  if (q.isError) return <div className="page-inner"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
  const d = q.data
  const done = d.steps.filter((s) => s.state === 'done').length
  const jiraItems = d.sandbox.filter((i) => i.kind === 'jira_issue')
  const calendarItems = d.sandbox.filter((i) => i.kind === 'calendar_event')

  return (
    <div className="page-inner">
      <PageHeader eyebrow="Demo · fictional data" title="Shopping App demo"
        lede={<>Brightcart is about to release Checkout v2. Its {d.story.provider} payment integration ({d.story.integration}) is blocked because sandbox credentials ({d.story.credentials}) have not arrived, and saved cards ({d.story.savedCards}) depend on it. Follow the steps to see how PRUDENCE handles it.</>}
        actions={<Badge tone="demo">Demo data</Badge>} />

      {d.phase && <Callout icon={<Info />}>Preparing the demo: {d.phase}… This takes a minute; the steps below update by themselves.</Callout>}

      <section className="panel" aria-labelledby="demo-steps-h">
        <div className="panel-head">
          <h2 id="demo-steps-h" className="panel-title">Walkthrough</h2>
          <span className="subtle">{done} of {d.steps.length} done</span>
        </div>
        <ol className="demo-steps">
          {d.steps.map((s, i) => {
            const Icon = STATE_ICON[s.state]
            return (
              <li key={s.key} className={`demo-step is-${s.state}`}>
                <Icon className="demo-step-icon" aria-hidden />
                <div className="demo-step-body">
                  <div className="demo-step-title"><span className="mono subtle">{i + 1}.</span> {s.title} <span className="sr-only">({STATE_LABEL[s.state]})</span></div>
                  <p className="subtle">{s.detail}</p>
                </div>
                {s.link && <Link className="btn btn-ghost btn-sm" to={s.link}>Open<ArrowRight /></Link>}
              </li>
            )
          })}
        </ol>
      </section>

      <section className="panel" aria-labelledby="demo-sim-h">
        <div className="panel-head">
          <h2 id="demo-sim-h" className="panel-title">Simulate a change in the demo Jira</h2>
        </div>
        <p className="subtle" style={{ marginTop: 0 }}>
          In a real organization, people update Jira and PRUDENCE reads the change on its next sync. Here you play the team: a change is stored as a demo sync, then processed normally.
          {!canChange && ' Your role cannot make changes here.'}
        </p>
        <div className="table-wrap">
          <table className="table">
            <thead><tr><th>Issue</th><th>Where</th><th>Status</th><th>Change status</th></tr></thead>
            <tbody>
              {d.story.issues.map((i) => (
                <IssueRow key={i.key} issueKey={i.key} title={i.title.replace(/^[A-Z]+-\d+\s*/, '')} status={i.status ?? '—'} where="Scenario"
                  statuses={d.statuses} disabled={!canChange || change.isPending} onChange={(status) => change.mutate({ key: i.key, status })} />
              ))}
              {jiraItems.map((i) => (
                <IssueRow key={i.id} issueKey={i.key} title={i.title ?? ''} status={i.status ?? '—'} where="Created by your plan"
                  statuses={d.statuses} disabled={!canChange || change.isPending} onChange={(status) => change.mutate({ key: i.key, status })} />
              ))}
            </tbody>
          </table>
        </div>
        {jiraItems.length === 0 && <p className="subtle">Issues created by an approved plan will appear here too.</p>}
      </section>

      <section className="panel" aria-labelledby="demo-sandbox-h">
        <div className="panel-head"><h2 id="demo-sandbox-h" className="panel-title">Demo sandbox</h2><span className="subtle">{d.sandbox.length} item(s)</span></div>
        {d.sandbox.length === 0 ? (
          <p className="subtle" style={{ margin: 0 }}>Nothing yet. When an approved plan runs, the real Jira and Google Calendar connector code creates its tasks and events here instead of in a real application.</p>
        ) : (
          <ul className="bullet-list">
            {jiraItems.map((i) => <li key={i.id}><span className="mono">{i.key}</span> {i.title} — <Badge>{i.status}</Badge></li>)}
            {calendarItems.map((i) => <li key={i.id}><FlaskConical size={14} aria-hidden /> Calendar event: {i.title} — <Badge>{i.status}</Badge></li>)}
          </ul>
        )}
      </section>

      <Callout icon={<Info />}>
        Everything in this organization is fictional: the company, people, records and links (they end in <span className="mono">.demo.invalid</span> and lead nowhere).
        Predictions are trained on the scenario's generated history, so their accuracy says nothing about real data.
      </Callout>
    </div>
  )
}

function IssueRow({ issueKey, title, status, where, statuses, disabled, onChange }: {
  issueKey: string; title: string; status: string; where: string; statuses: string[]; disabled: boolean; onChange: (s: string) => void
}) {
  return (
    <tr>
      <td><span className="mono">{issueKey}</span> {title}</td>
      <td className="subtle">{where}</td>
      <td><Badge tone={status === 'Done' ? 'ok' : status === 'Blocked' ? 'danger' : undefined}>{status}</Badge></td>
      <td>
        <Select aria-label={`New status for ${issueKey}`} value="" disabled={disabled} onChange={(e) => e.target.value && onChange(e.target.value)}>
          <option value="">Move to…</option>
          {statuses.filter((s) => s !== status).map((s) => <option key={s} value={s}>{s}</option>)}
        </Select>
      </td>
    </tr>
  )
}
