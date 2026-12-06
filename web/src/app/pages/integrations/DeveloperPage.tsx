import { useEffect, useState } from 'react'
import { Link } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ArrowLeft, CircleCheck, CircleAlert, Code2, FilePlus2, FlaskConical, Rocket, Save, Trash2 } from 'lucide-react'
import { api, ApiError } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import { Permission, type ConnectionCheck, type ConnectorManifest, type CustomConnector, type FieldSchema, type SpecIssue } from '../../../lib/types'
import { Badge, Button, Callout, EmptyState, ErrorState, PermissionDenied, SkeletonRows, Textarea } from '../../../components/ui'
import { PageHeader } from '../OverviewPage'
import { AccessBadge, CheckResult, DynamicFields, fieldSpecs, splitValues } from './shared'

interface Sdk { template: string; rules: string[]; authKinds: string[]; protocols: string[]; paginationTypes: string[] }
interface Validation { valid: boolean; issues: SpecIssue[]; manifest: ConnectorManifest | null }
interface TestResult {
  valid: boolean; issues: SpecIssue[]; check: ConnectionCheck | null
  discovery: { resources: { key: string; name: string; access: 'available' | 'limited' | 'unavailable'; estimatedCount: number | null; limitationReason: string | null }[]; limitations: string[]; schemas: Record<string, FieldSchema[]> | null } | null
  discoveryFailure: ConnectionCheck | null
}

const issuesOf = (e: unknown): SpecIssue[] | null => (e instanceof ApiError && Array.isArray(e.problem.issues) ? (e.problem.issues as SpecIssue[]) : null)

export function DeveloperPage() {
  const canRead = useCan(Permission.IntegrationsRead)
  const canManage = useCan(Permission.IntegrationsManage)
  const qc = useQueryClient()
  const [spec, setSpec] = useState('')
  const [editing, setEditing] = useState<CustomConnector | null>(null)
  const [validation, setValidation] = useState<Validation | null>(null)
  const [issues, setIssues] = useState<SpecIssue[]>([])
  const [creds, setCreds] = useState<Record<string, string>>({})
  const [test, setTest] = useState<TestResult | null>(null)
  useEffect(() => { document.title = 'Developer · Marketplace · PRUDENCE' }, [])

  const sdk = useQuery({ queryKey: ['developer', 'sdk'], queryFn: () => api<Sdk>('/api/developer/sdk'), enabled: canRead })
  const list = useQuery({ queryKey: ['developer', 'connectors'], queryFn: () => api<CustomConnector[]>('/api/developer/connectors'), enabled: canRead })
  useEffect(() => { if (sdk.data && !spec && !editing) setSpec(sdk.data.template) }, [sdk.data, spec, editing])

  const refresh = (c?: CustomConnector) => {
    qc.invalidateQueries({ queryKey: ['developer', 'connectors'] })
    qc.invalidateQueries({ queryKey: ['marketplace'] })
    if (c) setEditing(c)
  }
  const resetResults = () => { setValidation(null); setIssues([]); setTest(null) }

  const validate = useMutation({
    mutationFn: () => api<Validation>('/api/developer/validate', { method: 'POST', body: { spec } }),
    onSuccess: (r) => { setValidation(r); setIssues(r.issues) },
    onError: (e) => toast.error(e instanceof ApiError ? (e.detail ?? e.title) : 'Validation failed.'),
  })
  const runTest = useMutation({
    mutationFn: () => api<TestResult>('/api/developer/test', { method: 'POST', body: { spec, credentials: splitValues(creds).credentials, discover: true } }),
    onSuccess: (r) => { setTest(r); setIssues(r.issues) },
    onError: (e) => toast.error(e instanceof ApiError ? (e.detail ?? e.title) : 'The test could not run.'),
  })
  const save = useMutation({
    mutationFn: () => editing
      ? api<CustomConnector>(`/api/developer/connectors/${editing.id}/draft`, { method: 'PUT', body: { spec } })
      : api<CustomConnector>('/api/developer/connectors', { method: 'POST', body: { spec } }),
    onSuccess: (c) => { toast.ok(`Saved draft ${c.draft?.version ?? ''} of ${c.name}.`); setIssues([]); refresh(c) },
    onError: (e) => { const i = issuesOf(e); if (i) setIssues(i); toast.error(e instanceof ApiError ? (e.detail ?? e.title) : 'Could not save.') },
  })
  const publish = useMutation({
    mutationFn: (c: CustomConnector) => api<CustomConnector>(`/api/developer/connectors/${c.id}/publish`, { method: 'POST' }),
    onSuccess: (c) => { toast.ok(`${c.name} ${c.publishedVersion} is now in your organization's marketplace.`); refresh(c) },
    onError: (e) => { const i = issuesOf(e); if (i) setIssues(i); toast.error(e instanceof ApiError ? (e.detail ?? e.title) : 'Could not publish.') },
  })
  const remove = useMutation({
    mutationFn: (c: CustomConnector) => api(`/api/developer/connectors/${c.id}`, { method: 'DELETE' }),
    onSuccess: () => { toast.ok('Custom connector deleted.'); setEditing(null); setSpec(sdk.data?.template ?? ''); resetResults(); refresh() },
    onError: (e) => toast.error(e instanceof ApiError ? (e.detail ?? e.title) : 'Could not delete.'),
  })

  const open = async (c: CustomConnector) => {
    try {
      const detail = await api<{ connector: CustomConnector; specs: Record<string, string> }>(`/api/developer/connectors/${c.id}`)
      const version = detail.connector.draft ?? detail.connector.versions.find((v) => v.status === 'published') ?? detail.connector.versions[0]
      setEditing(detail.connector)
      setSpec(detail.specs[version.id] ?? '')
      resetResults()
    } catch (e) { toast.error(e instanceof ApiError ? (e.detail ?? e.title) : 'Could not open the connector.') }
  }

  if (!canRead) return <div className="page-inner"><div className="panel"><PermissionDenied /></div></div>
  const manifest = validation?.manifest ?? null
  const credentialFields = fieldSpecs([], manifest?.auth.fields ?? [])

  return (
    <div className="page-inner">
      <Link to="/app/marketplace" className="back-link"><ArrowLeft size={15} aria-hidden />Marketplace</Link>
      <PageHeader eyebrow="Connect · Developer" title="Custom connectors"
        lede="Describe a REST or GraphQL API as data. PRUDENCE runs it with the same retries, rate-limit handling, network guard and encryption as built-in connectors." />

      <div className="grid-2 grid-2-wide">
        <div style={{ display: 'grid', gap: 20 }}>
          <section className="panel" aria-labelledby="editor-h">
            <div className="panel-head">
              <h2 id="editor-h" className="panel-title"><Code2 size={16} aria-hidden /> {editing ? <>{editing.name} <span className="subtle mono" style={{ fontSize: 12 }}>{editing.key}</span></> : 'New definition'}</h2>
              {editing && <Button size="sm" variant="ghost" onClick={() => { setEditing(null); setSpec(sdk.data?.template ?? ''); resetResults() }}><FilePlus2 />New</Button>}
            </div>
            <div className="panel-body form-grid">
              {sdk.isPending ? <SkeletonRows rows={8} /> : (
                <Textarea className="code-editor" aria-label="Connector definition (JSON)" spellCheck={false} value={spec} rows={24}
                  readOnly={!canManage} onChange={(e) => { setSpec(e.target.value); setValidation(null); setTest(null) }} />
              )}
              {issues.length > 0 && (
                <div className="issues" role="alert">
                  <strong><CircleAlert size={15} aria-hidden /> {issues.length} problem{issues.length === 1 ? '' : 's'}</strong>
                  <ul>{issues.map((i) => <li key={`${i.path}${i.message}`}><span className="mono">{i.path}</span> {i.message}</li>)}</ul>
                </div>
              )}
              {validation?.valid && issues.length === 0 && <div className="check-result check-result-ok" role="status"><CircleCheck aria-hidden /><div><strong>Valid definition</strong><p>{validation.manifest?.name} {validation.manifest?.version} · {validation.manifest?.resources.length} resource(s) · auth: {validation.manifest?.auth.kind}</p></div></div>}
              {canManage ? (
                <div className="form-actions" style={{ justifyContent: 'flex-start', flexWrap: 'wrap' }}>
                  <Button onClick={() => validate.mutate()} loading={validate.isPending}><CircleCheck />Validate</Button>
                  <Button onClick={() => save.mutate()} loading={save.isPending}><Save />{editing ? 'Save draft' : 'Create connector'}</Button>
                  {editing?.draft && <Button variant="primary" onClick={() => publish.mutate(editing)} loading={publish.isPending}><Rocket />Publish {editing.draft.version}</Button>}
                </div>
              ) : <Callout>Authoring connectors requires the <span className="mono">integrations.manage</span> permission.</Callout>}
            </div>
          </section>

          {canManage && (
            <section className="panel" aria-labelledby="test-h">
              <div className="panel-head"><h2 id="test-h" className="panel-title"><FlaskConical size={16} aria-hidden /> Dry run</h2><span className="subtle" style={{ fontSize: 12 }}>Nothing is stored</span></div>
              <div className="panel-body form-grid">
                {!manifest ? <p className="muted" style={{ margin: 0 }}>Validate the definition to enter test credentials.</p> : (
                  <form className="form-grid" noValidate onSubmit={(e) => { e.preventDefault(); runTest.mutate() }}>
                    <DynamicFields idPrefix="dev" fields={credentialFields} values={creds} errors={{}} onChange={(n, v) => setCreds((s) => ({ ...s, [n]: v }))} />
                    <div className="form-actions" style={{ justifyContent: 'flex-start' }}><Button type="submit" variant="primary" loading={runTest.isPending}><FlaskConical />Run check & discovery</Button></div>
                  </form>
                )}
                {test?.check && <CheckResult check={test.check} />}
                {test?.discoveryFailure && <CheckResult check={test.discoveryFailure} />}
                {test?.discovery && (
                  <div className="table-wrap"><table className="table">
                    <thead><tr><th>Resource</th><th>Access</th><th>Count</th><th>Note</th></tr></thead>
                    <tbody>{test.discovery.resources.map((r) => (
                      <tr key={r.key}><td style={{ fontWeight: 550 }}>{r.name}</td><td><AccessBadge access={r.access} /></td><td className="mono subtle">{r.estimatedCount ?? '—'}</td><td className="muted" style={{ fontSize: 13 }}>{r.limitationReason ?? (test.discovery?.schemas?.[r.key] ? `${test.discovery.schemas[r.key].length} fields inferred` : '')}</td></tr>
                    ))}</tbody>
                  </table></div>
                )}
              </div>
            </section>
          )}
        </div>

        <div style={{ display: 'grid', gap: 20 }}>
          <section className="panel" aria-labelledby="mine-h">
            <div className="panel-head"><h2 id="mine-h" className="panel-title">Your connectors</h2></div>
            {list.isPending ? <SkeletonRows rows={3} /> : list.isError ? <ErrorState error={list.error} onRetry={() => list.refetch()} />
              : list.data.length === 0 ? <EmptyState icon={<Code2 />} title="None yet">Start from the template on the left, validate it, test it with real credentials, then create and publish it.</EmptyState> : (
                <ul className="plain-list">
                  {list.data.map((c) => (
                    <li key={c.id} className={editing?.id === c.id ? 'is-current' : ''}>
                      <button className="link-button" onClick={() => open(c)}>
                        <span style={{ fontWeight: 550 }}>{c.name}</span>
                        <span className="subtle" style={{ fontSize: 12 }}>{c.publishedVersion ? `v${c.publishedVersion} published` : 'not published'}{c.draft && ` · draft ${c.draft.version}`} · {c.installations} installed · updated {relativeTime(c.updatedAt)}</span>
                      </button>
                      <div style={{ display: 'flex', gap: 6, alignItems: 'center' }}>
                        {c.publishedVersion ? <Badge tone="ok">Live</Badge> : <Badge>Draft</Badge>}
                        {canManage && c.installations === 0 && <Button size="sm" variant="ghost" icon aria-label={`Delete ${c.name}`} onClick={() => remove.mutate(c)}><Trash2 /></Button>}
                      </div>
                    </li>
                  ))}
                </ul>
              )}
            {editing && editing.versions.length > 0 && (
              <div className="panel-foot">Versions: {editing.versions.map((v) => `${v.version} (${v.status})`).join(' · ')}</div>
            )}
          </section>

          <section className="panel" aria-labelledby="rules-h">
            <div className="panel-head"><h2 id="rules-h" className="panel-title">Rules</h2></div>
            <ul className="bullet-list">{sdk.data?.rules.map((r) => <li key={r}>{r}</li>)}</ul>
            {sdk.data && (
              <div className="panel-foot">
                protocol: <span className="mono">{sdk.data.protocols.join(' | ')}</span> · auth.kind: <span className="mono">{sdk.data.authKinds.join(' | ')}</span> · pagination.type: <span className="mono">{sdk.data.paginationTypes.join(' | ')}</span>
              </div>
            )}
          </section>
        </div>
      </div>
    </div>
  )
}
