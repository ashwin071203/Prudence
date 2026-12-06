import { useQuery } from '@tanstack/react-query'
import { Bot, CircleAlert, GitBranch, ListChecks, Sparkles, Wrench } from 'lucide-react'
import { api } from '../../../lib/api'
import { dateTime } from '../../../lib/format'
import type { AgentRunDetail } from '../../../lib/types'
import { Badge, Dialog, ErrorState, SkeletonRows } from '../../../components/ui'
import { Confidence, ms } from './shared'

const STEP_ICON: Record<string, typeof Bot> = { plan: ListChecks, tool: Wrench, llm: Sparkles, delegate: GitBranch, finding: Bot, error: CircleAlert }

export const RUN_TONE: Record<string, 'ok' | 'warn' | 'danger' | 'info' | undefined> = {
  succeeded: 'ok', done: 'ok', running: 'info', queued: 'info', pending: undefined, failed: 'danger', timed_out: 'danger', escalated: 'warn', skipped: undefined, cancelled: undefined,
}

/** Every step an agent took: plan, tool calls with arguments and evidence, the exact model prompt and output. */
export function RunDialog({ id, onClose }: { id: string | null; onClose: () => void }) {
  return (
    <Dialog open={!!id} onOpenChange={(o) => !o && onClose()} title="Agent run" wide>
      {id && <RunDetail id={id} />}
    </Dialog>
  )
}

function RunDetail({ id }: { id: string }) {
  const q = useQuery({ queryKey: ['agents', 'run', id], queryFn: () => api<AgentRunDetail>(`/api/agents/runs/${id}`) })
  if (q.isPending) return <SkeletonRows rows={6} />
  if (q.isError) return <ErrorState error={q.error} onRetry={() => q.refetch()} />
  const r = q.data
  return (
    <div className="stack">
      <div>
        <div className="badge-row"><Badge tone={RUN_TONE[r.status]}>{r.status.replace('_', ' ')}</Badge>{r.model && <Badge tone="wine">{r.model}</Badge>}{r.attempts > 1 && <Badge tone="warn">{r.attempts} attempts</Badge>}</div>
        <h2 className="event-detail-title">{r.agent?.name}</h2>
        <p>{r.task}</p>
      </div>
      <dl className="kv">
        <div><dt>Started</dt><dd>{dateTime(r.startedAt ?? r.createdAt)}</dd></div>
        <div><dt>Duration</dt><dd>{ms(r.durationMs)}</dd></div>
        <div><dt>Tool calls</dt><dd>{r.toolCalls}</dd></div>
        <div><dt>Model calls</dt><dd>{r.llmCalls}{r.llmCalls > 0 ? ` · ${ms(r.llmMs)}` : ''}</dd></div>
        <div><dt>Tokens (prompt / output)</dt><dd>{r.promptTokens} / {r.completionTokens}</dd></div>
        <div><dt>Cost</dt><dd>No charge — runs on this server. Measured as CPU time and tokens above.</dd></div>
        <div><dt>Confidence</dt><dd><Confidence value={r.confidence} /></dd></div>
      </dl>
      {r.error && <div className="callout callout-warn"><CircleAlert aria-hidden /><div>{r.error}</div></div>}
      <ol className="step-list" aria-label="Steps">
        {r.steps.map((s) => {
          const Icon = STEP_ICON[s.kind] ?? Bot
          const detail = Object.keys(s.detail ?? {}).length > 0
          return (
            <li key={s.index} className={`step step-${s.kind}`}>
              <Icon size={14} aria-hidden />
              <div className="step-main">
                <div className="step-title"><span>{s.title}</span>{s.durationMs > 0 && <span className="subtle">{ms(s.durationMs)}</span>}</div>
                {detail && (
                  <details>
                    <summary>{s.kind === 'llm' ? 'Prompt, output and validation' : 'Details'}</summary>
                    {s.kind === 'llm' ? (
                      <div className="stack">
                        {typeof s.detail.validation === 'string' && <p><strong>Validation:</strong> {s.detail.validation}</p>}
                        <h4 className="section-h">Prompt</h4><pre className="code-block">{String(s.detail.prompt ?? '')}</pre>
                        <h4 className="section-h">Model output</h4><pre className="code-block">{pretty(s.detail.output)}</pre>
                      </div>
                    ) : <pre className="code-block">{JSON.stringify(s.detail, null, 2)}</pre>}
                  </details>
                )}
              </div>
            </li>
          )
        })}
      </ol>
    </div>
  )
}

function pretty(v: unknown) {
  if (typeof v !== 'string') return JSON.stringify(v, null, 2)
  try { return JSON.stringify(JSON.parse(v), null, 2) } catch { return v }
}
