import { useEffect, useState } from 'react'
import { Link, useNavigate } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { FlaskConical, Plus } from 'lucide-react'
import { api, ApiError } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { dateTime, relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import { Permission, type SimulationContainer, type SimulationRow } from '../../../lib/types'
import { Badge, Button, Callout, Dialog, EmptyState, ErrorState, Field, Input, PermissionDenied, Select, SkeletonRows } from '../../../components/ui'
import { PageHeader } from '../OverviewPage'
import { n } from '../ingestion/shared'
import { pct, shortDate } from './shared'

export function SimulationsPage() {
  const canRead = useCan(Permission.DataRead)
  const canRun = useCan(Permission.SimulationsRun)
  const [creating, setCreating] = useState(false)
  useEffect(() => { document.title = 'Simulations · PRUDENCE' }, [])
  const q = useQuery({ queryKey: ['simulations', 'list'], queryFn: () => api<SimulationRow[]>('/api/simulations'), enabled: canRead })
  return (
    <div className="page-inner">
      <PageHeader eyebrow="Anticipate" title="Decision Simulation Lab"
        lede="Compare decisions before making them: change capacity, scope, priorities, dependencies or start dates and see how the estimated delivery dates move against the current plan."
        actions={canRun && canRead ? <Button variant="primary" onClick={() => setCreating(true)}><Plus />New simulation</Button> : undefined} />
      {!canRead ? <div className="panel"><PermissionDenied what="Simulations read synchronized data and require the data.read permission." /></div> : (
        <>
          <Callout>Every result is an <strong>estimate</strong> from thousands of replays of the project’s measured weekly delivery pace. It shows a range of likely outcomes, not a promise, and lists its assumptions.</Callout>
          {q.isPending ? <div className="panel"><SkeletonRows rows={5} /></div> : q.isError ? <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div> : (
            <section className="panel" aria-label="Simulations">
              {q.data.length === 0 ? (
                <EmptyState icon={<FlaskConical />} title="No simulations yet" action={canRun ? <Button variant="primary" onClick={() => setCreating(true)}><Plus />Simulate a project</Button> : undefined}>
                  Pick a project or repository with open work items. PRUDENCE builds a baseline from its current plan; then add alternatives such as “add 20% capacity” or “drop the refund flow”.
                </EmptyState>
              ) : (
                <div className="table-wrap">
                  <table className="table">
                    <thead><tr><th>Simulation</th><th>Project</th><th className="num">Scenarios</th><th>Baseline: 85% done by</th><th>On time</th><th>Updated</th></tr></thead>
                    <tbody>
                      {q.data.map((s) => (
                        <tr key={s.id}>
                          <td><Link to={`/app/simulations/${s.id}`}>{s.name}</Link>{s.clonedFromId && <div className="subtle">cloned</div>}</td>
                          <td>{s.container?.title ?? '—'}</td>
                          <td className="num">{n(s.scenarios)}</td>
                          <td>{s.baseline?.status === 'ok' ? shortDate(s.baseline.p85Date) : <Badge tone="warn">needs an assumption</Badge>}</td>
                          <td>{s.baseline?.onTimeProbability != null ? `${pct(s.baseline.onTimeProbability)} by ${shortDate(s.baseline.deadline)}` : '—'}</td>
                          <td title={dateTime(s.updatedAt)}>{relativeTime(s.updatedAt)}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              )}
            </section>
          )}
        </>
      )}
      {creating && <NewSimulationDialog onClose={() => setCreating(false)} />}
    </div>
  )
}

function NewSimulationDialog({ onClose }: { onClose: () => void }) {
  const qc = useQueryClient()
  const navigate = useNavigate()
  const containers = useQuery({ queryKey: ['simulations', 'containers'], queryFn: () => api<SimulationContainer[]>('/api/simulations/containers') })
  const [containerId, setContainerId] = useState('')
  const [name, setName] = useState('')
  const [deadline, setDeadline] = useState('')
  const [error, setError] = useState<string | null>(null)
  const create = useMutation({
    mutationFn: () => api<{ id: string }>('/api/simulations', { method: 'POST', body: { containerId, name: name.trim() || null, deadline: deadline || null } }),
    onSuccess: (r) => { toast.ok('Simulation created with a baseline.'); qc.invalidateQueries({ queryKey: ['simulations'] }); onClose(); navigate(`/app/simulations/${r.id}`) },
    onError: (e) => setError(e instanceof ApiError ? (Object.values(e.fieldErrors)[0]?.[0] ?? e.detail ?? e.title) : 'Could not create the simulation.'),
  })
  const picked = containers.data?.find((c) => c.id === containerId)
  return (
    <Dialog open onOpenChange={(o) => !o && onClose()} title="New simulation" description="The baseline replays the project’s open work at its measured pace. You add alternatives next.">
      <form className="stack" onSubmit={(e) => { e.preventDefault(); setError(null); create.mutate() }}>
        <Field label="Project or repository" htmlFor="sim-c">
          {containers.isPending ? <SkeletonRows rows={1} /> : containers.isError ? <ErrorState error={containers.error} onRetry={() => containers.refetch()} /> : containers.data.length === 0 ? (
            <Callout tone="warn">No project or repository has open work items yet. Sync Jira or GitHub first.</Callout>
          ) : (
            <Select id="sim-c" value={containerId} onChange={(e) => setContainerId(e.target.value)} required>
              <option value="">Choose…</option>
              {containers.data.map((c) => <option key={c.id} value={c.id}>{c.title} — {c.open} open</option>)}
            </Select>
          )}
        </Field>
        {picked && picked.completedLast12Weeks === 0 && (
          <Callout tone="warn">Nothing in {picked.title} was completed in the last 12 weeks, so there is no measured pace. You will need to enter an assumed weekly throughput.</Callout>
        )}
        <Field label="Name (optional)" htmlFor="sim-n"><Input id="sim-n" value={name} onChange={(e) => setName(e.target.value)} maxLength={120} placeholder={picked ? `${picked.title} delivery` : ''} /></Field>
        <Field label="Target date (optional)" htmlFor="sim-d" hint="Used to estimate the chance of finishing all open work on time."><Input id="sim-d" type="date" value={deadline} onChange={(e) => setDeadline(e.target.value)} /></Field>
        {error && <Callout tone="warn">{error}</Callout>}
        <div className="stack-actions">
          <Button type="submit" variant="primary" loading={create.isPending} disabled={!containerId}><FlaskConical />Create simulation</Button>
          <Button type="button" variant="ghost" onClick={onClose}>Cancel</Button>
        </div>
      </form>
    </Dialog>
  )
}
