import { useEffect, useState } from 'react'
import { Link, useNavigate, useParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ArrowLeft, CircleSlash, ExternalLink, Loader2, Microscope, RotateCcw, ShieldAlert, ThumbsDown, ThumbsUp } from 'lucide-react'
import { api, ApiError } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { dateTime, relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import { Permission, type EvidenceItem, type Finding, type InvestigationDetail } from '../../../lib/types'
import { Badge, Button, Callout, EmptyState, ErrorState, PermissionDenied, SkeletonRows } from '../../../components/ui'
import { EntityLink, errorText } from '../knowledge/shared'
import { BasisTag, Confidence, InvestigationStatusBadge, SeverityBadge, TRIGGERS, ms } from './shared'
import { RUN_TONE, RunDialog } from './RunDialog'

const GROUPS: { kinds: string[]; title: string; help: string }[] = [
  { kinds: ['finding', 'impact', 'contradiction'], title: 'What the data shows', help: 'Measured or rule-derived. Each statement cites the evidence below.' },
  { kinds: ['root_cause'], title: 'Likely root causes', help: 'Hypotheses. Confidence reflects supporting evidence, not certainty.' },
  { kinds: ['alternative'], title: 'Alternative explanations', help: 'Other ways to read the same evidence.' },
  { kinds: ['question', 'follow_up'], title: 'Open questions and follow-ups', help: 'What a person should check next. Nothing is done automatically.' },
]

export function InvestigationPage() {
  const { id = '' } = useParams()
  const canRead = useCan(Permission.DataRead)
  const canRun = useCan(Permission.InvestigationsRun)
  const qc = useQueryClient()
  const navigate = useNavigate()
  const [runId, setRunId] = useState<string | null>(null)
  const q = useQuery({
    queryKey: ['investigation', id],
    queryFn: () => api<InvestigationDetail>(`/api/investigations/${id}`),
    enabled: canRead,
    refetchInterval: (query) => (query.state.data && (query.state.data.status === 'queued' || query.state.data.status === 'running') ? 3000 : false),
  })
  useEffect(() => { document.title = `${q.data?.title ?? 'Investigation'} · PRUDENCE` }, [q.data?.title])
  const cancel = useMutation({
    mutationFn: () => api(`/api/investigations/${id}/cancel`, { method: 'POST' }),
    onSuccess: () => { toast.ok('Cancellation requested.'); qc.invalidateQueries({ queryKey: ['investigation', id] }) },
    onError: (e) => toast.error(errorText(e, 'Could not cancel.')),
  })
  const rerun = useMutation({
    mutationFn: () => api<{ id: string; duplicate: boolean }>(`/api/investigations/${id}/rerun`, { method: 'POST' }),
    onSuccess: (r) => { toast.ok(r.duplicate ? 'Already running — opening it.' : 'Running again with current data.'); qc.invalidateQueries({ queryKey: ['investigations'] }); navigate(`/app/investigations/${r.id}`) },
    onError: (e) => toast.error(errorText(e, 'Could not run again.')),
  })

  if (!canRead) return <div className="page-inner"><div className="panel"><PermissionDenied what="Investigations require the data.read permission." /></div></div>
  if (q.isPending) return <div className="page-inner"><div className="panel"><SkeletonRows rows={10} /></div></div>
  if (q.isError) {
    const notFound = q.error instanceof ApiError && q.error.status === 404
    return (
      <div className="page-inner">
        <div className="panel">{notFound
          ? <EmptyState icon={<Microscope />} title="Investigation not found" action={<Link className="btn" to="/app/investigations">All investigations</Link>}>It may belong to another organization or have been removed.</EmptyState>
          : <ErrorState error={q.error} onRetry={() => q.refetch()} />}</div>
      </div>
    )
  }
  const inv = q.data
  const active = inv.status === 'queued' || inv.status === 'running'
  const conclusion = inv.findings.find((f) => f.kind === 'conclusion')
  const evidenceByRef = new Map(inv.evidence.map((e) => [e.ref, e]))

  return (
    <div className="page-inner inv-page">
      <Link className="back-link" to="/app/investigations"><ArrowLeft size={14} aria-hidden />Investigations</Link>
      <header className="page-head">
        <div>
          <p className="eyebrow"><Microscope aria-hidden />Investigation · {TRIGGERS[inv.trigger] ?? inv.trigger}{inv.requestedBy ? ` by ${inv.requestedBy}` : ''}</p>
          <h1 className="display page-title">{inv.title}</h1>
          <div className="badge-row">
            <InvestigationStatusBadge status={inv.status} />
            {inv.subject && <span>About <EntityLink e={inv.subject} showKind /></span>}
            {inv.event && <span className="inline-field">From event <SeverityBadge severity={inv.event.severity} /> <Link to={`/app/intelligence?event=${inv.event.id}&status=all`}>{inv.event.title}</Link></span>}
            <span className="subtle" title={dateTime(inv.createdAt)}>started {relativeTime(inv.createdAt)}</span>
          </div>
        </div>
        {canRun && (
          <div className="page-actions">
            {active ? <Button onClick={() => cancel.mutate()} loading={cancel.isPending} disabled={inv.cancelRequested}><CircleSlash />{inv.cancelRequested ? 'Cancelling…' : 'Cancel'}</Button>
              : <Button onClick={() => rerun.mutate()} loading={rerun.isPending}><RotateCcw />Run again</Button>}
          </div>
        )}
      </header>

      {active && (
        <div className="panel panel-body inv-progress" role="status" aria-live="polite">
          <Loader2 className="spin" aria-hidden /><div><strong>{inv.status === 'queued' ? 'Waiting to start' : inv.phase ?? 'Working'}</strong>
            <p className="subtle">Investigations run one at a time on this server. With the local model a run can take a few minutes on a CPU. This page updates by itself.</p></div>
        </div>
      )}
      {inv.status === 'failed' && <Callout tone="warn">The investigation failed: {inv.error ?? 'unknown error'}. Findings collected before the failure are shown below.</Callout>}
      {inv.status === 'needs_review' && <Callout tone="warn">{inv.phase ?? 'Needs a person to review.'} Treat the conclusion as a starting point.</Callout>}

      <div className="inv-layout">
        <div className="stack">
          {conclusion && (
            <section className="panel conclusion" aria-labelledby="concl-h">
              <div className="panel-head"><h2 id="concl-h" className="panel-title">Conclusion</h2><span className="badge-row"><BasisTag basis={conclusion.basis} /><Confidence value={inv.confidence} /></span></div>
              <div className="panel-body stack">
                <p className="conclusion-text">{conclusion.statement}</p>
                <Refs refs={conclusion.evidence} byRef={evidenceByRef} />
                {inv.aiNote && <p className="subtle">{inv.aiNote}</p>}
              </div>
            </section>
          )}
          {inv.question && <p className="question-line"><strong>Question:</strong> {inv.question}</p>}

          {GROUPS.map((g) => {
            const items = inv.findings.filter((f) => g.kinds.includes(f.kind))
            if (items.length === 0) return null
            return (
              <section key={g.title} className="panel" aria-label={g.title}>
                <div className="panel-head"><h2 className="panel-title">{g.title}</h2><span className="subtle">{g.help}</span></div>
                <ul className="finding-list">{items.map((f) => <FindingItem key={f.id} f={f} byRef={evidenceByRef} canRate={canRun} investigationId={inv.id} />)}</ul>
              </section>
            )
          })}
          {!active && inv.findings.length === 0 && <div className="panel"><EmptyState icon={<Microscope />} title="No findings">The agents found nothing to report. Check that the relevant applications are connected and synchronized.</EmptyState></div>}

          <section className="panel" aria-labelledby="ev-h">
            <div className="panel-head"><h2 id="ev-h" className="panel-title">Evidence ({inv.evidence.length})</h2><span className="subtle">Collected by agents through read-only tools</span></div>
            <Callout icon={<ShieldAlert aria-hidden />}>{inv.notice}</Callout>
            {inv.evidence.length === 0 ? <p className="panel-body subtle">{active ? 'Collecting…' : 'No evidence was found.'}</p>
              : <ol className="evidence-items">{inv.evidence.map((e) => <EvidenceRow key={e.id} e={e} />)}</ol>}
          </section>
        </div>

        <aside className="stack">
          <section className="panel" aria-labelledby="plan-h">
            <div className="panel-head"><h2 id="plan-h" className="panel-title">Plan</h2></div>
            <ol className="plan-list">
              {inv.plan.map((p, i) => (
                <li key={i} className={`plan-step plan-${p.status}`}>
                  <span className="plan-dot" aria-hidden />
                  <div><strong>{p.agent.replace('_', ' ')}</strong> <Badge tone={RUN_TONE[p.status]}>{p.status.replace('_', ' ')}</Badge><p className="subtle">{p.purpose}</p>
                    {p.runId && <button type="button" className="link-button" onClick={() => setRunId(p.runId)}>Show steps</button>}</div>
                </li>
              ))}
            </ol>
          </section>
          {inv.impact && Object.keys(inv.impact).length > 0 && (
            <section className="panel" aria-labelledby="impact-h">
              <div className="panel-head"><h2 id="impact-h" className="panel-title">Impact</h2><span className="kind kind-measured">Measured</span></div>
              <div className="panel-body">
                <dl className="kv kv-1">
                  <div><dt>Blocked directly</dt><dd>{String(inv.impact.blockedDirectly ?? 0)}</dd></div>
                  <div><dt>Blocked further downstream</dt><dd>{String(inv.impact.blockedIndirectly ?? 0)}</dd></div>
                  <div><dt>Part of</dt><dd>{(inv.impact.containers as string[] | undefined)?.join(', ') || '—'}</dd></div>
                  <div><dt>People involved</dt><dd>{String(inv.impact.peopleInvolved ?? 0)}</dd></div>
                </dl>
                <p className="subtle">{String(inv.impact.note ?? '')}</p>
              </div>
            </section>
          )}
          <section className="panel" aria-labelledby="tl-h">
            <div className="panel-head"><h2 id="tl-h" className="panel-title">Timeline</h2></div>
            {inv.timeline.length === 0 ? <p className="panel-body subtle">No dated evidence.</p> : (
              <ol className="inv-timeline">
                {inv.timeline.map((t, i) => <li key={i}><time dateTime={t.at}>{dateTime(t.at)}</time><a href={`#ev-${t.ref}`}>{t.ref}</a> {t.title}</li>)}
              </ol>
            )}
          </section>
          <section className="panel" aria-labelledby="runs-h">
            <div className="panel-head"><h2 id="runs-h" className="panel-title">Agent runs</h2></div>
            <ul className="run-list">
              {inv.runs.map((r) => (
                <li key={r.id}>
                  <button type="button" className="link-button" onClick={() => setRunId(r.id)}>{r.agent?.name ?? 'Agent'}</button>
                  <Badge tone={RUN_TONE[r.status]}>{r.status.replace('_', ' ')}</Badge>
                  <span className="subtle">{ms(r.durationMs)} · {r.toolCalls} tool{r.toolCalls === 1 ? '' : 's'}{r.llmCalls ? ` · ${r.model}` : ''}</span>
                </li>
              ))}
            </ul>
            <div className="panel-foot">Agents only read. They cannot change data or contact anyone.</div>
          </section>
        </aside>
      </div>
      <RunDialog id={runId} onClose={() => setRunId(null)} />
    </div>
  )
}

function Refs({ refs, byRef }: { refs: string[]; byRef: Map<string, EvidenceItem> }) {
  if (refs.length === 0) return null
  return (
    <span className="refs">
      Evidence:{' '}
      {refs.map((r) => <a key={r} href={`#ev-${r}`} className="ref" title={byRef.get(r)?.title}>{r}</a>)}
    </span>
  )
}

function FindingItem({ f, byRef, canRate, investigationId }: { f: Finding; byRef: Map<string, EvidenceItem>; canRate: boolean; investigationId: string }) {
  const qc = useQueryClient()
  const rate = useMutation({
    mutationFn: (verdict: 'helpful' | 'wrong' | null) => api(`/api/investigations/findings/${f.id}/feedback`, { method: 'POST', body: { verdict, note: null } }),
    onSuccess: () => { toast.ok('Thanks — feedback is used to evaluate the agents.'); qc.invalidateQueries({ queryKey: ['investigation', investigationId] }); qc.invalidateQueries({ queryKey: ['agents'] }) },
    onError: (e) => toast.error(errorText(e, 'Could not save feedback.')),
  })
  const scored = f.kind !== 'question' && f.kind !== 'follow_up'
  return (
    <li className="finding">
      <div className="finding-head">
        <p className="finding-statement">{f.kind === 'contradiction' && <Badge tone="warn">contradiction</Badge>} {f.statement}</p>
        <div className="badge-row"><BasisTag basis={f.basis} />{scored && <Confidence value={f.confidence} />}{f.agent && <span className="subtle">{f.agent}</span>}</div>
      </div>
      <Refs refs={f.evidence} byRef={byRef} />
      {(f.assumptions.length > 0 || f.missingEvidence.length > 0) && (
        <dl className="finding-notes">
          {f.assumptions.length > 0 && <div><dt>Assumes</dt><dd>{f.assumptions.join(' · ')}</dd></div>}
          {f.missingEvidence.length > 0 && <div><dt>Missing evidence</dt><dd>{f.missingEvidence.join(' · ')}</dd></div>}
        </dl>
      )}
      {canRate && (
        <div className="finding-rate">
          <Button size="sm" variant="ghost" aria-pressed={f.feedback === 'helpful'} className={f.feedback === 'helpful' ? 'is-on' : ''} onClick={() => rate.mutate(f.feedback === 'helpful' ? null : 'helpful')} aria-label="Mark as helpful"><ThumbsUp /></Button>
          <Button size="sm" variant="ghost" aria-pressed={f.feedback === 'wrong'} className={f.feedback === 'wrong' ? 'is-on' : ''} onClick={() => rate.mutate(f.feedback === 'wrong' ? null : 'wrong')} aria-label="Mark as wrong"><ThumbsDown /></Button>
        </div>
      )}
    </li>
  )
}

function EvidenceRow({ e }: { e: EvidenceItem }) {
  return (
    <li id={`ev-${e.ref}`} className="evidence-item">
      <span className="ref ref-lg">{e.ref}</span>
      <div className="evidence-main">
        <div className="badge-row"><Badge>{e.kind}</Badge>{e.system && <span className="subtle">{e.system}</span>}{e.sourceTimestamp && <span className="subtle" title={dateTime(e.sourceTimestamp)}>{relativeTime(e.sourceTimestamp)}</span>}{e.collectedBy && <span className="subtle">· {e.collectedBy}</span>}</div>
        <strong>{e.kind === 'entity' && e.targetId ? <Link to={`/app/organization-map/entities/${e.targetId}`}>{e.title}</Link> : e.title}</strong>
        {e.excerpt && <blockquote className="passage-text">{e.excerpt}</blockquote>}
        {e.note && <p className="subtle">{e.note}</p>}
        <div className="hit-cite">
          {e.recordId && <Link to={`/app/data-explorer?record=${e.recordId}`}>source record</Link>}
          {e.sourceUrl && <a href={e.sourceUrl} target="_blank" rel="noreferrer noopener">open at source<ExternalLink size={11} aria-hidden /></a>}
        </div>
      </div>
    </li>
  )
}
