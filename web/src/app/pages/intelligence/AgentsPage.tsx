import { useEffect, useState } from 'react'
import { Link } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Bot, Cpu, History, Lock, Settings2, ShieldCheck, Wrench } from 'lucide-react'
import { api, ApiError } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { dateTime, relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import { Permission, type AgentInfo, type AgentRunRow, type AgentsResponse, type Page } from '../../../lib/types'
import { Badge, Button, Callout, Dialog, EmptyState, ErrorState, Field, Input, PermissionDenied, SkeletonRows, Textarea } from '../../../components/ui'
import { PageHeader } from '../OverviewPage'
import { n } from '../ingestion/shared'
import { kindInfo } from '../knowledge/shared'
import { Confidence, ms } from './shared'
import { RUN_TONE, RunDialog } from './RunDialog'

export function AgentsPage() {
  const canRead = useCan(Permission.DataRead)
  const canConfigure = useCan(Permission.AgentsConfigure)
  const q = useQuery({ queryKey: ['agents'], queryFn: () => api<AgentsResponse>('/api/agents'), enabled: canRead })
  const [editing, setEditing] = useState<AgentInfo | null>(null)
  const [history, setHistory] = useState<AgentInfo | null>(null)
  useEffect(() => { document.title = 'Agents · PRUDENCE' }, [])
  return (
    <div className="page-inner">
      <PageHeader eyebrow="Command" title="Agents"
        lede="Specialised agents with fixed, read-only tools. Each run is recorded step by step, with its tool calls, model use and outcome." />
      {!canRead ? <div className="panel"><PermissionDenied what="Agents work on synchronized data and require the data.read permission." /></div>
        : q.isPending ? <div className="panel"><SkeletonRows rows={8} /></div>
        : q.isError ? <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
        : (
          <div className="stack">
            <ModelPanel m={q.data.model} />
            <Callout icon={<ShieldCheck aria-hidden />}>{q.data.policy}</Callout>
            <div className="agent-grid">
              {q.data.agents.map((a) => <AgentCard key={a.key} a={a} canConfigure={canConfigure} onEdit={() => setEditing(a)} onHistory={() => setHistory(a)} />)}
            </div>
            <section className="panel" aria-labelledby="tools-h">
              <div className="panel-head"><h2 id="tools-h" className="panel-title"><Wrench aria-hidden />Tools</h2><span className="subtle">Also available to MCP clients at <code>/mcp</code> with your sign-in</span></div>
              <ul className="tool-list">{q.data.tools.map((t) => <li key={t.name}><code>{t.name}</code><span>{t.description}</span></li>)}</ul>
            </section>
          </div>
        )}
      {editing && <AgentDialog a={editing} onClose={() => setEditing(null)} />}
      {history && <HistoryDialog a={history} onClose={() => setHistory(null)} />}
    </div>
  )
}

function ModelPanel({ m }: { m: AgentsResponse['model'] }) {
  const ok = m.enabled && m.reachable && m.installed
  return (
    <section className={`panel model-panel ${ok ? '' : 'is-warn'}`} aria-labelledby="model-h">
      <div className="panel-body model-row">
        <Cpu aria-hidden />
        <div>
          <h2 id="model-h" className="panel-title">Local language model: {m.model}</h2>
          <p className="subtle">{m.message} {ok ? 'Investigations use it to interpret evidence; everything else is deterministic.' : 'Investigations still run and report measured findings; AI interpretation is skipped and says so.'}</p>
        </div>
        <Badge tone={ok ? 'ok' : 'warn'}>{!m.enabled ? 'off' : !m.reachable ? 'Ollama unreachable' : !m.installed ? 'not installed' : 'ready'}</Badge>
      </div>
    </section>
  )
}

function AgentCard({ a, canConfigure, onEdit, onHistory }: { a: AgentInfo; canConfigure: boolean; onEdit: () => void; onHistory: () => void }) {
  const e = a.evaluation
  const later = a.availableFromMilestone !== null
  const successRate = e.runs ? Math.round((e.succeeded / e.runs) * 100) : null
  return (
    <article className={`panel agent-card ${later ? 'is-later' : ''} ${!a.enabled && !later ? 'is-off' : ''}`} aria-labelledby={`agent-${a.key}`}>
      <div className="panel-body stack">
        <div className="agent-head">
          <span className="agent-icon" aria-hidden>{later ? <Lock size={16} /> : <Bot size={16} />}</span>
          <div>
            <h3 id={`agent-${a.key}`} className="agent-name">{a.name}</h3>
            <div className="badge-row">
              {later ? <Badge>arrives in Milestone {a.availableFromMilestone}</Badge> : a.enabled ? <Badge tone="ok">enabled</Badge> : <Badge tone="warn">disabled</Badge>}
              {a.model && <Badge tone="wine" title="Uses the local language model">{a.model}</Badge>}
            </div>
          </div>
        </div>
        <p>{a.responsibility}</p>
        {!later && (
          <>
            {a.tools.length > 0 && <div className="chip-row" aria-label="Tools">{a.tools.map((t) => <code key={t} className="tool-chip">{t}</code>)}</div>}
            {a.scope.length > 0 && <p className="subtle">Covers {a.scope.map((k) => kindInfo(k).plural.toLowerCase()).join(', ')}{a.coverage !== null ? ` — ${n(a.coverage)} in your graph` : ''}.</p>}
            <dl className="kv kv-2 agent-eval">
              <div><dt>Runs</dt><dd>{n(e.runs)}{successRate !== null ? ` · ${successRate}% succeeded` : ''}</dd></div>
              <div><dt>Average time</dt><dd>{ms(e.averageMs)}</dd></div>
              <div><dt>Average confidence</dt><dd><Confidence value={e.averageConfidence} /></dd></div>
              <div><dt>Reviewer feedback</dt><dd>{e.helpful + e.wrong === 0 ? 'none yet' : `${e.helpful} helpful · ${e.wrong} wrong`}</dd></div>
              {e.llmCalls > 0 && <div><dt>Model use</dt><dd>{e.llmCalls} calls · {e.llmSeconds.toFixed(0)} s · {n(e.tokens)} tokens</dd></div>}
              {e.lastRunAt && <div><dt>Last run</dt><dd title={dateTime(e.lastRunAt)}>{relativeTime(e.lastRunAt)}</dd></div>}
            </dl>
          </>
        )}
      </div>
      {!later && (
        <div className="panel-foot rule-foot">
          <span>Timeout {a.timeoutSeconds} s · up to {a.maxToolCalls} tool calls</span>
          <span className="row-actions">
            <Button size="sm" variant="ghost" onClick={onHistory} disabled={e.runs === 0}><History />Runs</Button>
            {canConfigure && <Button size="sm" onClick={onEdit}><Settings2 />Configure</Button>}
          </span>
        </div>
      )}
    </article>
  )
}

function AgentDialog({ a, onClose }: { a: AgentInfo; onClose: () => void }) {
  const qc = useQueryClient()
  const [enabled, setEnabled] = useState(a.enabled)
  const [instructions, setInstructions] = useState(a.instructions)
  const [model, setModel] = useState(a.maxLlmCalls > 0 ? (a.model ?? '') : '')
  const [timeout, setTimeoutS] = useState(String(a.timeoutSeconds))
  const [maxTools, setMaxTools] = useState(String(a.maxToolCalls))
  const [errors, setErrors] = useState<Record<string, string>>({})
  const save = useMutation({
    mutationFn: () => api(`/api/agents/${a.key}`, { method: 'PUT', body: { enabled, instructions, model: model.trim() || null, timeoutSeconds: Number(timeout), maxToolCalls: Number(maxTools) } }),
    onSuccess: () => { toast.ok(`${a.name} saved.`); qc.invalidateQueries({ queryKey: ['agents'] }); onClose() },
    onError: (e) => { if (e instanceof ApiError) setErrors(Object.fromEntries(Object.entries(e.fieldErrors).map(([k, v]) => [k, v[0]]))); toast.error('Could not save the agent.') },
  })
  return (
    <Dialog open onOpenChange={(o) => !o && onClose()} title={`Configure ${a.name}`} description={a.objectives}>
      <form className="stack" onSubmit={(e) => { e.preventDefault(); save.mutate() }}>
        <label className="inline-check"><input type="checkbox" checked={enabled} onChange={(e) => setEnabled(e.target.checked)} /> Enabled — when off, investigations skip this agent and say so</label>
        <Field label="Organization guidance" htmlFor="ag-ins" hint="Context the agent should know, such as naming conventions. It cannot grant tools or permissions." error={errors.instructions}>
          <Textarea id="ag-ins" value={instructions} onChange={(e) => setInstructions(e.target.value)} maxLength={4000} rows={3} />
        </Field>
        {a.maxLlmCalls > 0 && (
          <Field label="Ollama model" htmlFor="ag-model" hint="Leave empty for the instance default. Pull it first, e.g. ollama pull qwen2.5:3b." error={errors.model}>
            <Input id="ag-model" value={model} onChange={(e) => setModel(e.target.value)} maxLength={120} placeholder="qwen2.5:3b" />
          </Field>
        )}
        <div className="form-row">
          <Field label="Timeout (seconds)" htmlFor="ag-to" hint="10–1800" error={errors.timeoutSeconds}><Input id="ag-to" type="number" min={10} max={1800} value={timeout} onChange={(e) => setTimeoutS(e.target.value)} required /></Field>
          <Field label="Maximum tool calls per run" htmlFor="ag-mt" hint="1–50" error={errors.maxToolCalls}><Input id="ag-mt" type="number" min={1} max={50} value={maxTools} onChange={(e) => setMaxTools(e.target.value)} required /></Field>
        </div>
        <p className="subtle">Tools are fixed in code: {a.tools.join(', ') || 'none'}. Changes are audited.</p>
        <div className="stack-actions">
          <Button type="submit" variant="primary" loading={save.isPending}>Save</Button>
          <Button type="button" variant="ghost" onClick={onClose}>Cancel</Button>
        </div>
      </form>
    </Dialog>
  )
}

function HistoryDialog({ a, onClose }: { a: AgentInfo; onClose: () => void }) {
  const [page, setPage] = useState(1)
  const [runId, setRunId] = useState<string | null>(null)
  const q = useQuery({ queryKey: ['agents', 'runs', a.key, page], queryFn: () => api<Page<AgentRunRow>>(`/api/agents/${a.key}/runs?page=${page}`), placeholderData: (p) => p })
  const pages = q.data ? Math.max(1, Math.ceil(q.data.total / q.data.pageSize)) : 1
  return (
    <>
      <Dialog open={!runId} onOpenChange={(o) => !o && onClose()} title={`${a.name} — runs`} wide>
        {q.isPending ? <SkeletonRows rows={5} /> : q.isError ? <ErrorState error={q.error} onRetry={() => q.refetch()} />
          : q.data.items.length === 0 ? <EmptyState icon={<History />} title="No runs yet">Runs appear when investigations use this agent.</EmptyState> : (
            <div className="stack">
              <div className="table-wrap">
                <table className="table table-compact">
                  <thead><tr><th>Task</th><th>Status</th><th>Time</th><th>Tools</th><th>Confidence</th><th>When</th></tr></thead>
                  <tbody>
                    {q.data.items.map((r) => (
                      <tr key={r.id}>
                        <td><button type="button" className="link-button" onClick={() => setRunId(r.id)}>{r.task}</button>
                          {r.investigationId && <div><Link className="subtle" to={`/app/investigations/${r.investigationId}`} onClick={onClose}>investigation</Link></div>}
                          {r.error && <div className="field-error">{r.error}</div>}</td>
                        <td><Badge tone={RUN_TONE[r.status]}>{r.status.replace('_', ' ')}</Badge></td>
                        <td>{ms(r.durationMs)}</td>
                        <td className="num">{r.toolCalls}{r.llmCalls ? ` + ${r.llmCalls} model` : ''}</td>
                        <td><Confidence value={r.confidence} /></td>
                        <td title={dateTime(r.createdAt)}>{relativeTime(r.createdAt)}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
              {pages > 1 && <div className="stack-actions"><Button size="sm" disabled={page <= 1} onClick={() => setPage(page - 1)}>Newer</Button><Button size="sm" disabled={page >= pages} onClick={() => setPage(page + 1)}>Older</Button></div>}
            </div>
          )}
      </Dialog>
      <RunDialog id={runId} onClose={() => setRunId(null)} />
    </>
  )
}
