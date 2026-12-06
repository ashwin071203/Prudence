import { useEffect } from 'react'
import { Link, useSearchParams } from 'react-router'
import { useQuery } from '@tanstack/react-query'
import { ListChecks } from 'lucide-react'
import { api } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { dateTime, relativeTime } from '../../../lib/format'
import { Permission, type PlanList, type PlanStatus } from '../../../lib/types'
import { Badge, Callout, EmptyState, ErrorState, PermissionDenied, SkeletonRows } from '../../../components/ui'
import { PageHeader } from '../OverviewPage'
import { PLAN_STATUS, PlanStatusBadge, dateOnly } from '../decisions/shared'

const VIEWS: { key: string; label: string; statuses: PlanStatus[] | null }[] = [
  { key: 'open', label: 'Open', statuses: ['draft', 'pending_approval', 'approved', 'executing', 'active', 'attention'] },
  { key: 'pending_approval', label: 'Awaiting approval', statuses: ['pending_approval'] },
  { key: 'attention', label: 'Needs attention', statuses: ['attention'] },
  { key: 'completed', label: 'Completed', statuses: ['completed'] },
  { key: 'all', label: 'All', statuses: null },
]

export function ActionCenterPage() {
  const canRead = useCan(Permission.DataRead)
  const [params, setParams] = useSearchParams()
  const view = params.get('status') ?? 'open'
  useEffect(() => { document.title = 'Action Center · PRUDENCE' }, [])
  const q = useQuery({ queryKey: ['actions', 'plans', view], queryFn: () => api<PlanList>(`/api/actions/plans?status=${view}`), enabled: canRead })
  const counts = q.data?.counts ?? {}
  const countFor = (v: (typeof VIEWS)[number]) => (v.statuses ?? (Object.keys(counts) as PlanStatus[])).reduce((a, s) => a + (counts[s] ?? 0), 0)

  return (
    <div className="page-inner">
      <PageHeader eyebrow="Act" title="Action Center"
        lede="Action plans for accepted recommendations: tasks with owners, dependencies and deadlines, and calendar time. A plan is approved before anything is created in Jira, GitHub or Google Calendar; afterwards those systems are the source of truth for task status." />
      {!canRead ? <div className="panel"><PermissionDenied what="Action plans require the data.read permission." /></div> : (
        <>
          <div className="filter-bar" style={{ marginBottom: 'var(--s-4)' }}>
            <div className="seg" role="group" aria-label="Status">
              {VIEWS.map((v) => (
                <button key={v.key} type="button" className={view === v.key ? 'seg-on' : ''} aria-pressed={view === v.key}
                  onClick={() => setParams(v.key === 'open' ? {} : { status: v.key }, { replace: true })}>
                  {v.label}{q.data && <span className="subtle"> {countFor(v)}</span>}
                </button>
              ))}
            </div>
          </div>
          {q.isPending ? <div className="panel"><SkeletonRows rows={5} /></div> : q.isError ? <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div> : (
            <section className="panel" aria-label="Action plans">
              {q.data.items.length === 0 ? (
                <EmptyState icon={<ListChecks />} title={view === 'open' ? 'No open action plans' : 'No plans in this view'}
                  action={<Link className="btn" to="/app/decisions">Go to Decisions</Link>}>
                  Accept a recommendation in Decisions and choose “Plan actions” to draft a plan from its proposed tasks.
                </EmptyState>
              ) : (
                <div className="table-wrap">
                  <table className="table">
                    <thead><tr><th>Plan</th><th>Status</th><th>Progress</th><th>Deadline</th><th>Updated</th></tr></thead>
                    <tbody>
                      {q.data.items.map((p) => (
                        <tr key={p.id}>
                          <td><Link to={`/app/action-center/${p.id}`}>{p.title}</Link>{p.recommendationId && <div><Link className="subtle" to={`/app/decisions/${p.recommendationId}`}>recommendation</Link></div>}</td>
                          <td><PlanStatusBadge status={p.status} /></td>
                          <td>
                            <span className="progress-text">{p.done}/{p.tasks} done</span>
                            <div className="progress" role="progressbar" aria-valuemin={0} aria-valuemax={p.tasks} aria-valuenow={p.done} aria-label={`${p.done} of ${p.tasks} tasks done`}><div className="progress-bar" style={{ width: `${p.tasks ? (p.done / p.tasks) * 100 : 0}%` }} /></div>
                            <div className="badge-row">
                              {p.overdue > 0 && <Badge tone="danger">{p.overdue} overdue</Badge>}
                              {p.failed > 0 && <Badge tone="warn">{p.failed} failed</Badge>}
                            </div>
                          </td>
                          <td>{dateOnly(p.deadline)}</td>
                          <td title={dateTime(p.updatedAt)}>{relativeTime(p.updatedAt)}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              )}
            </section>
          )}
          <Callout>Progress counts tasks verified done: Jira status category “Done”, a GitHub issue closed as completed, or (for tasks tracked only in PRUDENCE) a person marking it done. Statuses: {Object.values(PLAN_STATUS).map((s) => s.label.toLowerCase()).join(', ')}.</Callout>
        </>
      )}
    </div>
  )
}
