import { useEffect, useMemo, useState } from 'react'
import { Link, useNavigate, useParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { AlertTriangle, ArrowLeft, ArrowRight, Copy, Download, FlaskConical, Pencil, Plus, RefreshCw, Trash2 } from 'lucide-react'
import { api, ApiError } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { dateTime, relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import { Permission, type ScenarioParameters, type SimulationDetail, type SimulationResult, type SimulationScenario } from '../../../lib/types'
import { Badge, Button, Callout, Dialog, EmptyState, ErrorState, Field, Input, PermissionDenied, Select, SkeletonRows } from '../../../components/ui'
import { ColumnChart, LineChart, ProbabilityMeter, RangeRows } from '../../../components/charts'
import { PageHeader } from '../OverviewPage'
import { errorText } from '../knowledge/shared'
import { pct, shortDate } from './shared'

const weeksText = (w: number) => (w === 1 ? '1 week' : `${w} weeks`)
const addWeeks = (start: string, w: number) => { const d = new Date(start); d.setUTCDate(d.getUTCDate() + w * 7); return d.toISOString() }
const deadlineWeeks = (r: SimulationResult) => (r.deadline && r.start ? (new Date(r.deadline).getTime() + 86400000 - new Date(r.start).getTime()) / (7 * 86400000) : null)

export function SimulationPage() {
  const { id = '' } = useParams()
  const canRead = useCan(Permission.DataRead)
  const canRun = useCan(Permission.SimulationsRun)
  const qc = useQueryClient()
  const navigate = useNavigate()
  const q = useQuery({ queryKey: ['simulations', id], queryFn: () => api<SimulationDetail>(`/api/simulations/${id}`), enabled: canRead })
  const [editing, setEditing] = useState<SimulationScenario | 'new' | null>(null)
  const [selected, setSelected] = useState<string | null>(null)
  useEffect(() => { document.title = `${q.data?.name ?? 'Simulation'} · PRUDENCE` }, [q.data?.name])
  const refresh = () => qc.invalidateQueries({ queryKey: ['simulations'] })

  const recompute = useMutation({ mutationFn: () => api(`/api/simulations/${id}/recompute`, { method: 'POST' }), onSuccess: () => { toast.ok('Recomputed with current data.'); refresh() }, onError: (e) => toast.error(errorText(e, 'Could not recompute.')) })
  const clone = useMutation({
    mutationFn: () => api<{ id: string }>(`/api/simulations/${id}/clone`, { method: 'POST', body: {} }),
    onSuccess: (r) => { toast.ok('Cloned with all scenarios.'); refresh(); navigate(`/app/simulations/${r.id}`) },
    onError: (e) => toast.error(errorText(e, 'Could not clone.')),
  })
  const remove = useMutation({
    mutationFn: () => api(`/api/simulations/${id}`, { method: 'DELETE' }),
    onSuccess: () => { toast.ok('Simulation deleted.'); refresh(); navigate('/app/simulations') }, onError: (e) => toast.error(errorText(e, 'Could not delete.')),
  })
  const removeScenario = useMutation({
    mutationFn: (sid: string) => api(`/api/simulations/${id}/scenarios/${sid}`, { method: 'DELETE' }),
    onSuccess: () => { toast.ok('Scenario removed.'); setSelected(null); refresh() }, onError: (e) => toast.error(errorText(e, 'Could not remove the scenario.')),
  })
  const download = async () => {
    try {
      const md = await api<string>(`/api/simulations/${id}/report`, { text: true })
      const url = URL.createObjectURL(new Blob([md], { type: 'text/markdown' }))
      const a = document.createElement('a')
      a.href = url
      a.download = `${(q.data?.name ?? 'simulation').replace(/[^\w-]+/g, '-')}-comparison.md`
      a.click()
      URL.revokeObjectURL(url)
    } catch (e) { toast.error(errorText(e, 'Could not build the report.')) }
  }

  if (!canRead) return <div className="page-inner"><div className="panel"><PermissionDenied what="Simulations read synchronized data and require the data.read permission." /></div></div>
  if (q.isPending) return <div className="page-inner"><div className="panel"><SkeletonRows rows={8} /></div></div>
  if (q.isError) return <div className="page-inner"><div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div></div>
  const sim = q.data
  const baseline = sim.scenarios.find((s) => s.isBaseline)!
  const current = sim.scenarios.find((s) => s.id === selected) ?? baseline
  const stale = sim.scenarios.some((s) => s.stale)
  const ok = sim.scenarios.filter((s) => s.result.status === 'ok')
  const dl = deadlineWeeks(baseline.result)

  return (
    <div className="page-inner">
      <p><Link to="/app/simulations" className="back-link"><ArrowLeft size={14} aria-hidden />All simulations</Link></p>
      <PageHeader eyebrow="Decision Simulation Lab" title={sim.name}
        lede={<>Open work of {sim.container ? <Link to={`/app/organization-map/entities/${sim.container.id}`}>{sim.container.title}</Link> : 'a project that no longer exists'} · {sim.items.length} open items · updated {relativeTime(sim.updatedAt)}</>}
        actions={<>
          <Button variant="ghost" onClick={download}><Download />Comparison report</Button>
          {canRun && <>
            <Button variant="ghost" onClick={() => clone.mutate()} loading={clone.isPending}><Copy />Clone</Button>
            <Button variant="ghost" onClick={() => { if (confirm(`Delete “${sim.name}” and its scenarios?`)) remove.mutate() }} aria-label="Delete simulation"><Trash2 /></Button>
            <Button variant="primary" onClick={() => setEditing('new')} disabled={sim.scenarios.length >= 12}><Plus />Add scenario</Button>
          </>}
        </>} />
      <Callout icon={<AlertTriangle size={16} />}>Estimates, not commitments. Each scenario replays measured weekly throughput {baseline.result.runs ?? 2000} times; all scenarios share the same random draws, so differences come from the decisions, not chance.</Callout>
      {stale && (
        <Callout tone="warn">The project’s data changed since some scenarios were computed.{canRun && <> <Button size="sm" variant="ghost" onClick={() => recompute.mutate()} loading={recompute.isPending}><RefreshCw />Recompute all</Button></>}</Callout>
      )}

      {ok.length > 0 && baseline.result.start && (
        <section className="panel panel-body" aria-label="Comparison">
          <RangeRows title="When will all open work be done? (weeks from now)" format={(w) => `${weeksText(w)} · ${shortDate(addWeeks(baseline.result.start!, w))}`}
            deadline={dl != null ? { value: dl, label: `target ${shortDate(baseline.result.deadline)}` } : null}
            rows={ok.map((s) => ({ name: s.name, p50: s.result.p50Weeks!, p85: s.result.p85Weeks!, p95: s.result.p95Weeks!, detail: s.result.onTimeProbability != null ? `${pct(s.result.onTimeProbability)} chance on time` : undefined }))} />
        </section>
      )}

      <div className="scenario-grid" role="list" aria-label="Scenarios">
        {sim.scenarios.map((s) => (
          <ScenarioCard key={s.id} s={s} baseline={baseline} items={sim.items} selected={current.id === s.id} canRun={canRun}
            onSelect={() => setSelected(s.id)} onEdit={() => setEditing(s)} onRemove={() => { if (confirm(`Remove the scenario “${s.name}”?`)) removeScenario.mutate(s.id) }} />
        ))}
      </div>

      <ScenarioDetail s={current} baseline={baseline} />

      {editing && <ScenarioDialog simId={id} scenario={editing === 'new' ? null : editing} items={sim.items} defaultDeadline={baseline.parameters.deadline ?? null}
        onClose={() => setEditing(null)} onSaved={(sid) => { setSelected(sid); refresh() }} />}
    </div>
  )
}

function describeParams(p: ScenarioParameters, items: SimulationDetail['items']): string[] {
  const t = (ids: string[] | undefined) => (ids ?? []).map((i) => items.find((x) => x.id === i)?.title ?? 'an item that has since finished').join(', ')
  const out: string[] = []
  if (p.deadline) out.push(`Target date ${shortDate(p.deadline)}`)
  if (p.capacityChangePct) out.push(`Capacity ${p.capacityChangePct > 0 ? '+' : ''}${p.capacityChangePct}%`)
  if (p.removeItems?.length) out.push(`Descoped: ${t(p.removeItems)}`)
  if (p.addItems) out.push(`${p.addItems} item(s) of added scope`)
  if (p.resolveDependencies?.length) out.push(`Unblocked now: ${t(p.resolveDependencies)}`)
  if (p.prioritize?.length) out.push(`Done first: ${t(p.prioritize)}`)
  if (p.delayWeeks) out.push(`Start delayed ${weeksText(p.delayWeeks)}`)
  if (p.assumedThroughput) out.push(`Assumed pace ${p.assumedThroughput} items/week`)
  if (p.externalBlockerWeeks != null && p.externalBlockerWeeks !== 2) out.push(`Outside blockers clear after ${weeksText(p.externalBlockerWeeks)}`)
  return out
}

function Delta({ weeks }: { weeks: number }) {
  if (weeks === 0) return <span className="subtle">same as baseline</span>
  return <span className={weeks < 0 ? 'delta-better' : 'delta-worse'}>{weeks < 0 ? '' : '+'}{weeksText(weeks)} vs baseline</span>
}

function ScenarioCard({ s, baseline, items, selected, canRun, onSelect, onEdit, onRemove }: {
  s: SimulationScenario; baseline: SimulationScenario; items: SimulationDetail['items']; selected: boolean; canRun: boolean; onSelect: () => void; onEdit: () => void; onRemove: () => void
}) {
  const r = s.result
  const params = describeParams(s.parameters, items)
  return (
    <article className={`scenario-card${s.isBaseline ? ' is-baseline' : ''}`} role="listitem" aria-current={selected || undefined}>
      <header>
        <div><h3>{s.name}</h3>{s.isBaseline ? <Badge>current plan</Badge> : <Badge tone="wine">alternative</Badge>} {s.stale && <Badge tone="warn">data changed</Badge>}</div>
        {canRun && <span className="row-actions">
          <Button size="sm" variant="ghost" onClick={onEdit} aria-label={`Edit ${s.name}`}><Pencil /></Button>
          {!s.isBaseline && <Button size="sm" variant="ghost" onClick={onRemove} aria-label={`Remove ${s.name}`}><Trash2 /></Button>}
        </span>}
      </header>
      {r.status !== 'ok' ? <Callout tone="warn">{r.reason}</Callout> : (
        <>
          <div className="scenario-figures">
            <div><span className="lbl">Likely</span><span className="val">{shortDate(r.p50Date)}</span></div>
            <div><span className="lbl">Safe (85%)</span><span className="val">{shortDate(r.p85Date)}</span></div>
            <div><span className="lbl">Worst case</span><span className="val">{shortDate(r.p95Date)}</span></div>
          </div>
          {r.onTimeProbability != null && <div><ProbabilityMeter goodWhenHigh value={r.onTimeProbability} label={`Chance of finishing by ${shortDate(r.deadline)}`} /><div className="subtle">chance of finishing by {shortDate(r.deadline)}</div></div>}
          {!s.isBaseline && baseline.result.status === 'ok' && <Delta weeks={r.p85Weeks! - baseline.result.p85Weeks!} />}
          <div className="subtle">{r.scope?.total} items · pace {r.throughput.source === 'assumed' ? `${r.throughput.assumed}/week (assumed)` : `${r.throughput.mean}/week measured`}{r.capacityFactor && r.capacityFactor !== 1 ? ` × ${r.capacityFactor.toFixed(2)}` : ''}</div>
        </>
      )}
      {params.length > 0 ? <ul className="param-list">{params.map((p) => <li key={p}>{p}</li>)}</ul> : <p className="subtle">No changes: the current plan.</p>}
      <Button size="sm" variant={selected ? 'primary' : 'ghost'} onClick={onSelect} aria-pressed={selected}>{selected ? 'Showing details' : 'Show details'}</Button>
      {s.computedAt && <span className="subtle" title={dateTime(s.computedAt)}>computed {relativeTime(s.computedAt)}</span>}
    </article>
  )
}

function ScenarioDetail({ s, baseline }: { s: SimulationScenario; baseline: SimulationScenario }) {
  const r = s.result
  const before = useMemo(() => new Map((baseline.result.items ?? []).filter((i) => i.id).map((i) => [i.id!, i])), [baseline])
  if (r.status !== 'ok' || !r.items) return null
  const dl = deadlineWeeks(r)
  const titleOf = new Map(r.graph?.nodes.map((n) => [n.id, n]) ?? [])
  const edgesByTarget = new Map<string, string[]>()
  r.graph?.edges.forEach((e) => edgesByTarget.set(e.to, [...(edgesByTarget.get(e.to) ?? []), e.from]))
  return (
    <section className="panel" aria-label={`Details of ${s.name}`}>
      <div className="panel-head"><div><h2 className="panel-title">{s.name}: details</h2><p className="subtle">{r.runs} simulated futures · seed {r.seed} · from the week of {shortDate(r.start)}</p></div></div>
      <div className="panel-body stack">
        <div className="grid-2 forecast-grid">
          <LineChart title="Open items remaining (median, with 15–85% range)" x={r.burndown!.map((b) => shortDate(b.date))}
            references={dl != null && dl <= r.burndown!.length ? [{ index: Math.max(0, Math.min(r.burndown!.length - 1, Math.floor(dl))), label: 'target' }] : []}
            series={[{ key: 'b', name: 'Remaining open items', tone: 'estimate', values: r.burndown!.map((b) => b.p50), band: r.burndown!.map((b) => [b.p15, b.p85] as [number, number]) }]} />
          <ColumnChart title="When the last item finishes (share of simulated futures)" labels={r.histogram!.map((h) => `wk ${h.week}`)} values={r.histogram!.map((h) => (h.runs / r.runs!) * 100)}
            format={(v) => `${Math.round(v)}%`} valueName="of futures" highlight={(i) => shortDate(addWeeks(r.start!, r.histogram![i].week))} />
        </div>
        <div className="grid-2 forecast-grid">
          <LineChart title="Sensitivity: safe (85%) finish vs capacity change" x={r.sensitivity!.map((p) => `${p.capacityChangePct > 0 ? '+' : ''}${p.capacityChangePct}%`)}
            format={(v) => `${Math.round(v)} wk`} xLabelEvery={1}
            series={[{ key: 's', name: 'Weeks to 85% confidence', tone: 'estimate', values: r.sensitivity!.map((p) => p.p85Weeks) }]} />
          <div className="stack">
            <h3 className="panel-title">Assumptions</h3>
            <ul className="assumption-list">{r.assumptions!.map((a) => <li key={a}>{a}</li>)}</ul>
            <p className="subtle">Measured weekly completions used: {r.throughput.samples.join(', ')} (oldest → newest).</p>
          </div>
        </div>

        {edgesByTarget.size > 0 && (
          <div className="dep-graph" aria-label="Dependency impact">
            <h3 className="panel-title">Dependencies</h3>
            <p className="subtle">An item is never finished before what blocks it. Dashed: outside this project.</p>
            {[...edgesByTarget.entries()].map(([to, froms]) => (
              <div className="dep-row" key={to}>
                {froms.map((f) => <span key={f} className={`dep-node${titleOf.get(f)?.external ? ' is-external' : ''}`}>{titleOf.get(f)?.title ?? 'Unknown'}</span>)}
                <ArrowRight size={14} aria-label="blocks" />
                <span className="dep-node">{titleOf.get(to)?.title ?? 'Unknown'}</span>
              </div>
            ))}
          </div>
        )}

        <h3 className="panel-title">Affected items</h3>
        <div className="table-wrap"><table className="table">
          <thead><tr><th className="num">Order</th><th>Item</th><th>Likely done</th><th>Safe (85%)</th><th>Change vs baseline</th><th>Own due date</th></tr></thead>
          <tbody>{r.items.map((i) => {
            const b = i.id ? before.get(i.id) : undefined
            return (
              <tr key={`${i.id ?? i.title}`}>
                <td className="num">{i.queuePosition}</td>
                <td>{i.id ? <Link to={`/app/organization-map/entities/${i.id}`}>{i.title}</Link> : <span className="subtle">{i.title}</span>}
                  {i.prioritized && <> <Badge tone="wine">first</Badge></>}{i.blockedBy.length + i.externalBlockers.length > 0 && <> <Badge tone="warn">waits on {i.blockedBy.length + i.externalBlockers.length}</Badge></>}</td>
                <td>{shortDate(i.p50Date)}</td>
                <td>{shortDate(i.p85Date)}</td>
                <td>{s.isBaseline ? '—' : b ? <Delta weeks={i.p85Week - b.p85Week} /> : <span className="subtle">{i.added ? 'added scope' : 'new'}</span>}</td>
                <td>{i.due ? <>{shortDate(i.due)}{i.onTimeProbability != null && <div className="subtle">{pct(i.onTimeProbability)} chance on time</div>}</> : '—'}</td>
              </tr>
            )
          })}</tbody>
        </table></div>
        {s.isBaseline || r.items.length > 0 ? null : <EmptyState icon={<FlaskConical />} title="No items in scope">This scenario removes all open items.</EmptyState>}
      </div>
    </section>
  )
}

function ItemPicker({ label, items, value, onChange }: { label: string; items: SimulationDetail['items']; value: string[]; onChange: (v: string[]) => void }) {
  return (
    <fieldset className="stack" style={{ gap: 4 }}>
      <legend className="field-label">{label}</legend>
      <div className="item-picker">
        {items.map((i) => (
          <label key={i.id}><input type="checkbox" checked={value.includes(i.id)} onChange={(e) => onChange(e.target.checked ? [...value, i.id] : value.filter((x) => x !== i.id))} />
            {i.title}{i.blockedBy > 0 && <span className="subtle"> · blocked</span>}</label>
        ))}
      </div>
    </fieldset>
  )
}

function ScenarioDialog({ simId, scenario, items, defaultDeadline, onClose, onSaved }: {
  simId: string; scenario: SimulationScenario | null; items: SimulationDetail['items']; defaultDeadline: string | null; onClose: () => void; onSaved: (id: string) => void
}) {
  const baseline = scenario?.isBaseline ?? false
  const p0 = scenario?.parameters ?? { deadline: defaultDeadline }
  const [name, setName] = useState(scenario?.name ?? '')
  const [deadline, setDeadline] = useState(p0.deadline ?? '')
  const [capacity, setCapacity] = useState(p0.capacityChangePct ?? 0)
  const [delay, setDelay] = useState(p0.delayWeeks ?? 0)
  const [add, setAdd] = useState(p0.addItems ?? 0)
  const [assumed, setAssumed] = useState(p0.assumedThroughput?.toString() ?? '')
  const [external, setExternal] = useState(p0.externalBlockerWeeks ?? 2)
  const [remove, setRemove] = useState<string[]>(p0.removeItems ?? [])
  const [resolve, setResolve] = useState<string[]>(p0.resolveDependencies ?? [])
  const [prioritize, setPrioritize] = useState<string[]>(p0.prioritize ?? [])
  const [error, setError] = useState<string | null>(null)
  const save = useMutation({
    mutationFn: () => {
      const parameters: ScenarioParameters = baseline
        ? { deadline: deadline || null, assumedThroughput: assumed ? Number(assumed) : null, externalBlockerWeeks: external }
        : { deadline: deadline || null, capacityChangePct: capacity, delayWeeks: delay, addItems: add, assumedThroughput: assumed ? Number(assumed) : null,
            externalBlockerWeeks: external, removeItems: remove, resolveDependencies: resolve, prioritize }
      const body = { name: name.trim(), parameters }
      return scenario
        ? api<SimulationScenario>(`/api/simulations/${simId}/scenarios/${scenario.id}`, { method: 'PUT', body })
        : api<SimulationScenario>(`/api/simulations/${simId}/scenarios`, { method: 'POST', body })
    },
    onSuccess: (s) => { toast.ok(scenario ? 'Scenario recomputed.' : 'Scenario added.'); onSaved(s.id); onClose() },
    onError: (e) => setError(e instanceof ApiError ? (Object.values(e.fieldErrors)[0]?.[0] ?? e.detail ?? e.title) : 'Could not save the scenario.'),
  })
  const blocked = items.filter((i) => i.blockedBy > 0)
  return (
    <Dialog open wide onOpenChange={(o) => !o && onClose()} title={scenario ? `Edit ${scenario.name}` : 'Add a scenario'}
      description={baseline ? 'The baseline is the current plan. Only the target date and explicit assumptions can change here.' : 'Describe a decision. Everything you do not change stays as in the current plan.'}>
      <form className="stack" onSubmit={(e) => { e.preventDefault(); setError(null); save.mutate() }}>
        <div className="form-row">
          <Field label="Name" htmlFor="sc-name"><Input id="sc-name" value={name} onChange={(e) => setName(e.target.value)} maxLength={120} required placeholder="Add two engineers" /></Field>
          <Field label="Target date" htmlFor="sc-dl"><Input id="sc-dl" type="date" value={deadline} onChange={(e) => setDeadline(e.target.value)} /></Field>
        </div>
        {!baseline && (
          <>
            <Field label={`Capacity change: ${capacity > 0 ? '+' : ''}${capacity}%`} htmlFor="sc-cap" hint="Scales the measured weekly pace. More people rarely help immediately; treat large increases with care.">
              <div className="range-input"><input id="sc-cap" type="range" min={-80} max={200} step={5} value={capacity} onChange={(e) => setCapacity(Number(e.target.value))} />
                <Button type="button" size="sm" variant="ghost" onClick={() => setCapacity(0)}>Reset</Button></div>
            </Field>
            <div className="form-row">
              <Field label="Delay start (weeks)" htmlFor="sc-delay" hint="E.g. a release freeze or a delayed kickoff."><Input id="sc-delay" type="number" min={0} max={104} value={delay} onChange={(e) => setDelay(Number(e.target.value))} /></Field>
              <Field label="Add scope (items)" htmlFor="sc-add" hint="Typical-size items worked last."><Input id="sc-add" type="number" min={0} max={500} value={add} onChange={(e) => setAdd(Number(e.target.value))} /></Field>
            </div>
            <ItemPicker label="Remove from scope" items={items} value={remove} onChange={setRemove} />
            <ItemPicker label="Do first (in the order ticked)" items={items.filter((i) => !remove.includes(i.id))} value={prioritize} onChange={setPrioritize} />
            {blocked.length > 0 && <ItemPicker label="Resolve dependencies now" items={blocked} value={resolve} onChange={setResolve} />}
          </>
        )}
        <div className="form-row">
          <Field label="Assumed pace (items/week, optional)" htmlFor="sc-tp" hint="Replaces the measured pace. Labelled as an assumption in results.">
            <Input id="sc-tp" type="number" min={0.1} max={1000} step={0.1} value={assumed} onChange={(e) => setAssumed(e.target.value)} />
          </Field>
          <Field label="Outside blockers clear after (weeks)" htmlFor="sc-ext"><Select id="sc-ext" value={external} onChange={(e) => setExternal(Number(e.target.value))}>
            {[0, 1, 2, 3, 4, 6, 8, 12].map((w) => <option key={w} value={w}>{w}</option>)}</Select></Field>
        </div>
        {error && <Callout tone="warn">{error}</Callout>}
        <div className="stack-actions">
          <Button type="submit" variant="primary" loading={save.isPending} disabled={!name.trim()}><FlaskConical />{scenario ? 'Recompute' : 'Simulate'}</Button>
          <Button type="button" variant="ghost" onClick={onClose}>Cancel</Button>
        </div>
      </form>
    </Dialog>
  )
}
