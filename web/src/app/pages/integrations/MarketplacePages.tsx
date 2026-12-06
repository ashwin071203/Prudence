import { useEffect, useMemo, useState } from 'react'
import { Link, useNavigate, useParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ArrowLeft, ArrowUpRight, Code2, ExternalLink, KeyRound, ListChecks, Lock, Plug, Search, ShieldCheck, Store, TriangleAlert } from 'lucide-react'
import { api, ApiError } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { toast } from '../../../lib/toast'
import { Permission, type ConnectionCheck, type ConnectorCard, type ConnectorDetail } from '../../../lib/types'
import { Badge, Button, Callout, EmptyState, ErrorState, Field, Input, PermissionDenied, Skeleton, SkeletonRows } from '../../../components/ui'
import { PageHeader } from '../OverviewPage'
import { CopyField } from '../admin/InviteForm'
import { AVAILABILITY_LABEL, CheckResult, DynamicFields, Monogram, StatusBadge, checkFromError, fieldSpecs, serverFieldErrors, splitValues, validateFields } from './shared'

const AUTH_LABEL: Record<string, string> = { bearer: 'Access token', api_key: 'API key', basic: 'Account + token', oauth2: 'OAuth', none: 'No credentials' }

function capabilityList(c: ConnectorCard['capabilities']) {
  return [c.discovery && 'Discovery', c.fullRefresh && 'Full sync', c.incremental && 'Incremental sync', c.webhooks && 'Webhooks', c.write && 'Approved actions'].filter(Boolean) as string[]
}

// ---------------- Marketplace ----------------
export function MarketplacePage() {
  const canRead = useCan(Permission.IntegrationsRead)
  const canManage = useCan(Permission.IntegrationsManage)
  const [query, setQuery] = useState('')
  const [category, setCategory] = useState<string | null>(null)
  const [show, setShow] = useState<'all' | 'available'>('all')
  useEffect(() => { document.title = 'Marketplace · PRUDENCE' }, [])
  const q = useQuery({ queryKey: ['marketplace'], queryFn: () => api<{ items: ConnectorCard[]; categories: string[] }>('/api/marketplace/connectors'), enabled: canRead })

  const items = useMemo(() => {
    const term = query.trim().toLowerCase()
    return (q.data?.items ?? []).filter((c) =>
      (!category || c.category === category) &&
      (show === 'all' || c.availability !== 'planned') &&
      (!term || `${c.name} ${c.summary} ${c.category}`.toLowerCase().includes(term)))
  }, [q.data, query, category, show])
  const ready = items.filter((c) => c.availability !== 'planned')
  const planned = items.filter((c) => c.availability === 'planned')

  return (
    <div className="page-inner">
      <PageHeader eyebrow="Connect" title="Marketplace"
        lede="Connectors PRUDENCE can install today, the ones that need server setup, and what is planned — each with its exact access and limits."
        actions={canManage ? <Link className="btn" to="/app/marketplace/developer"><Code2 />Developer</Link> : undefined} />
      {!canRead ? <div className="panel"><PermissionDenied what="Browsing integrations requires the integrations.read permission (Analyst role or above)." /></div> : (
        <>
          <div className="market-toolbar">
            <div className="search-inline"><Search size={15} aria-hidden /><input className="input" placeholder="Search connectors" value={query} onChange={(e) => setQuery(e.target.value)} aria-label="Search connectors" /></div>
            <div className="chip-row" role="group" aria-label="Filter by category">
              <button className={`chip ${category === null ? 'chip-on' : ''}`} aria-pressed={category === null} onClick={() => setCategory(null)}>All</button>
              {q.data?.categories.map((c) => <button key={c} className={`chip ${category === c ? 'chip-on' : ''}`} aria-pressed={category === c} onClick={() => setCategory(category === c ? null : c)}>{c}</button>)}
            </div>
            <label className="toggle-inline"><input type="checkbox" checked={show === 'available'} onChange={(e) => setShow(e.target.checked ? 'available' : 'all')} />Hide planned</label>
          </div>
          {q.isPending ? <div className="market-grid">{Array.from({ length: 6 }, (_, i) => <div key={i} className="panel market-card"><Skeleton h={40} w={40} /><Skeleton h={16} w="60%" /><Skeleton h={12} /></div>)}</div>
            : q.isError ? <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
            : items.length === 0 ? <div className="panel"><EmptyState icon={<Store />} title="No connectors match">Try another search or category.</EmptyState></div>
            : (
              <>
                {ready.length > 0 && <section aria-labelledby="ready-h"><h2 id="ready-h" className="section-label">Installable</h2><div className="market-grid">{ready.map((c) => <ConnectorTile key={c.key} c={c} />)}</div></section>}
                {planned.length > 0 && <section aria-labelledby="planned-h"><h2 id="planned-h" className="section-label">Not built yet <span className="subtle">· listed so you can see what PRUDENCE does not read natively; not installable</span></h2><div className="market-grid">{planned.map((c) => <ConnectorTile key={c.key} c={c} />)}</div></section>}
              </>
            )}
        </>
      )}
    </div>
  )
}

function ConnectorTile({ c }: { c: ConnectorCard }) {
  const planned = c.availability === 'planned'
  return (
    <Link to={`/app/marketplace/${encodeURIComponent(c.key)}`} className={`panel market-card ${planned ? 'market-card-planned' : ''}`} aria-label={`${c.name}: ${AVAILABILITY_LABEL[c.availability]}`}>
      <div className="market-card-head">
        <Monogram name={c.name} />
        {c.availability === 'available' ? (c.installed > 0 ? <Badge tone="ok">{c.installed} installed</Badge> : <Badge tone="info">Available</Badge>)
          : c.availability === 'requires_configuration' ? <Badge tone="warn">Needs server setup</Badge>
          : <Badge>{c.plannedMilestone ? `Milestone ${c.plannedMilestone}` : 'Not built'}</Badge>}
      </div>
      <div>
        <div className="market-card-name">{c.name}{c.custom && <Badge tone="wine">Custom</Badge>}</div>
        <div className="subtle market-card-meta">{c.category} · {AUTH_LABEL[c.authKind] ?? c.authKind}{!planned && <> · v{c.version}</>}</div>
      </div>
      <p className="muted market-card-summary">{c.summary}</p>
      {!planned && <div className="cap-row">{capabilityList(c.capabilities).slice(0, 3).map((x) => <span key={x} className="cap">{x}</span>)}</div>}
    </Link>
  )
}

// ---------------- Connector detail & installation ----------------
export function ConnectorPage() {
  const { key = '' } = useParams()
  const canRead = useCan(Permission.IntegrationsRead)
  const q = useQuery({ queryKey: ['marketplace', key], queryFn: () => api<ConnectorDetail>(`/api/marketplace/connectors/${encodeURIComponent(key)}`), enabled: canRead })
  useEffect(() => { document.title = `${q.data?.manifest.name ?? 'Connector'} · Marketplace · PRUDENCE` }, [q.data])

  if (!canRead) return <div className="page-inner"><div className="panel"><PermissionDenied /></div></div>
  if (q.isPending) return <div className="page-inner"><div className="panel"><SkeletonRows rows={6} /></div></div>
  if (q.isError) return <div className="page-inner"><BackLink /><div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div></div>
  const { manifest: m, card } = q.data

  return (
    <div className="page-inner">
      <BackLink />
      <header className="connector-hero">
        <Monogram name={m.name} size={56} />
        <div>
          <p className="eyebrow">{m.category} · {m.publisher}{card.custom && ' · private to your organization'}</p>
          <h1 className="page-title">{m.name}</h1>
          <p className="page-lede">{m.summary}</p>
        </div>
      </header>

      <div className="grid-2 grid-2-wide">
        <div style={{ display: 'grid', gap: 20 }}>
          <section className="panel"><div className="panel-body prose">
            <p>{m.description}</p>
            <dl className="kv" style={{ marginTop: 16 }}>
              <div><dt>Version</dt><dd className="mono">{card.availability === 'planned' ? '—' : m.version}</dd></div>
              <div><dt>Authentication</dt><dd>{AUTH_LABEL[m.auth.kind] ?? m.auth.kind}</dd></div>
              <div><dt>Capabilities</dt><dd>{capabilityList(m.capabilities).join(', ') || '—'}</dd></div>
              {m.documentationUrl && <div><dt>Provider documentation</dt><dd><a href={m.documentationUrl} target="_blank" rel="noreferrer noopener">Open<ExternalLink size={12} aria-hidden /></a></dd></div>}
            </dl>
          </div></section>

          {m.permissions.length > 0 && (
            <section className="panel" aria-labelledby="perm-h">
              <div className="panel-head"><h2 id="perm-h" className="panel-title"><ShieldCheck size={16} aria-hidden /> What you are granting</h2></div>
              <ul className="bullet-list">{m.permissions.map((p) => <li key={p}>{p}</li>)}</ul>
              {m.auth.scopes.length > 0 && <div className="panel-foot">Requested scopes: <span className="mono">{m.auth.scopes.join(' · ')}</span></div>}
            </section>
          )}

          {m.resources.length > 0 && (
            <section className="panel" aria-labelledby="res-h">
              <div className="panel-head"><h2 id="res-h" className="panel-title">Resources</h2><span className="subtle" style={{ fontSize: 12 }}>Synchronization begins in Milestone 3</span></div>
              <div className="table-wrap"><table className="table">
                <thead><tr><th>Resource</th><th>Sync modes</th><th>Description</th></tr></thead>
                <tbody>{m.resources.map((r) => (
                  <tr key={r.key}><td style={{ fontWeight: 550 }}>{r.name}</td><td className="mono subtle" style={{ fontSize: 12 }}>{r.syncModes.join(', ')}{r.cursorField && <> · cursor {r.cursorField}</>}</td><td className="muted">{r.description}</td></tr>
                ))}</tbody>
              </table></div>
            </section>
          )}

          {m.limitations.length > 0 && (
            <section className="panel" aria-labelledby="lim-h">
              <div className="panel-head"><h2 id="lim-h" className="panel-title"><TriangleAlert size={16} aria-hidden /> Known limitations</h2></div>
              <ul className="bullet-list">{m.limitations.map((l) => <li key={l}>{l}</li>)}</ul>
            </section>
          )}
        </div>

        <div style={{ display: 'grid', gap: 20 }}>
          <InstallPanel detail={q.data} />
          {q.data.installations.length > 0 && (
            <section className="panel" aria-labelledby="inst-h">
              <div className="panel-head"><h2 id="inst-h" className="panel-title">Installed in this organization</h2></div>
              <ul className="plain-list">{q.data.installations.map((i) => (
                <li key={i.id}><Link to={`/app/integrations/${i.id}`}><span style={{ fontWeight: 550 }}>{i.displayName}</span>{i.identity && <span className="subtle"> · {i.identity}</span>}</Link><StatusBadge status={i.status} /></li>
              ))}</ul>
            </section>
          )}
        </div>
      </div>
    </div>
  )
}

function BackLink() {
  return <Link to="/app/marketplace" className="back-link"><ArrowLeft size={15} aria-hidden />Marketplace</Link>
}

function InstallPanel({ detail }: { detail: ConnectorDetail }) {
  const { manifest: m, card } = detail
  const canManage = useCan(Permission.IntegrationsManage)
  const navigate = useNavigate()
  const qc = useQueryClient()
  const [values, setValues] = useState<Record<string, string>>({ displayName: m.name })
  const [errors, setErrors] = useState<Record<string, string>>({})
  const [check, setCheck] = useState<ConnectionCheck | null>(null)
  const oauth = m.auth.kind === 'oauth2'
  const fields = fieldSpecs(m.config, oauth ? [] : m.auth.fields)

  const install = useMutation({
    mutationFn: () => {
      const { config, credentials } = splitValues(values)
      return api<{ installationId: string; check: ConnectionCheck | null; authorizationUrl: string | null }>('/api/integrations', {
        method: 'POST', body: { connectorKey: m.key, displayName: values.displayName, config, credentials },
      })
    },
    onSuccess: (res) => {
      qc.invalidateQueries({ queryKey: ['integrations'] })
      qc.invalidateQueries({ queryKey: ['marketplace'] })
      qc.invalidateQueries({ queryKey: ['overview'] })
      if (res.authorizationUrl) { window.location.assign(res.authorizationUrl); return }
      toast.ok(`${m.name} connected${res.check?.identity ? ` as ${res.check.identity}` : ''}.`)
      navigate(`/app/integrations/${res.installationId}?installed=1`)
    },
    onError: (e) => {
      setErrors(serverFieldErrors(e))
      setCheck(checkFromError(e))
      if (!checkFromError(e) && !Object.keys(serverFieldErrors(e)).length) toast.error(e instanceof ApiError ? (e.detail ?? e.title) : 'Installation failed.')
    },
  })

  if (card.availability === 'planned') {
    return <section className="panel"><div className="panel-body"><Callout icon={<Lock aria-hidden />}><strong>Not built.</strong> {card.availabilityNote}</Callout></div></section>
  }
  if (card.availability === 'requires_configuration') {
    return (
      <section className="panel" aria-labelledby="setup-h">
        <div className="panel-head"><h2 id="setup-h" className="panel-title"><KeyRound size={16} aria-hidden /> Server setup required</h2></div>
        <div className="panel-body form-grid">
          <Callout tone="warn">{card.availabilityNote}</Callout>
          {detail.oAuthRedirectUri && (
            <div className="field">
              <span className="field-label">Authorized redirect URI to register</span>
              <CopyField value={detail.oAuthRedirectUri} label="Authorized redirect URI" />
              <span className="field-hint">Add exactly this URI to the OAuth client.</span>
            </div>
          )}
          <ol className="step-list">{m.setupSteps.map((s) => <li key={s}>{s}</li>)}</ol>
        </div>
      </section>
    )
  }
  if (!canManage) {
    return <section className="panel"><div className="panel-body"><Callout>Installing integrations requires the <span className="mono">integrations.manage</span> permission. Ask an owner or admin.</Callout></div></section>
  }

  const submit = (e: React.FormEvent) => {
    e.preventDefault()
    setCheck(null)
    const v = validateFields(fields, values)
    if (!values.displayName?.trim()) v.displayName = 'Give this integration a name.'
    setErrors(v)
    if (Object.keys(v).length === 0) install.mutate()
  }

  return (
    <section className="panel" aria-labelledby="install-h">
      <div className="panel-head"><h2 id="install-h" className="panel-title"><Plug size={16} aria-hidden /> Install</h2></div>
      <form className="panel-body form-grid" onSubmit={submit} noValidate>
        {m.setupSteps.length > 0 && (
          <details className="setup-steps" open={!oauth}>
            <summary><ListChecks size={15} aria-hidden /> Before you start</summary>
            <ol className="step-list">{m.setupSteps.map((s) => <li key={s}>{s}</li>)}</ol>
          </details>
        )}
        <Field label="Name in PRUDENCE" htmlFor="inst-name" error={errors.displayName} hint="Useful when you connect more than one account.">
          <Input id="inst-name" value={values.displayName ?? ''} invalid={!!errors.displayName} onChange={(e) => setValues((s) => ({ ...s, displayName: e.target.value }))} />
        </Field>
        <DynamicFields idPrefix="inst" fields={fields} values={values} errors={errors} onChange={(name, v) => setValues((s) => ({ ...s, [name]: v }))} />
        {check && <CheckResult check={check} />}
        <div className="form-actions">
          <Button type="submit" variant="primary" loading={install.isPending}>
            {oauth ? <>Continue to {m.auth.oAuth?.provider === 'google' ? 'Google' : 'provider'}<ArrowUpRight /></> : 'Test connection & install'}
          </Button>
        </div>
        <p className="subtle" style={{ fontSize: 12, margin: 0 }}>
          {oauth ? 'You will approve the listed read-only scopes on the provider’s own consent screen.'
            : 'PRUDENCE verifies the credentials with the provider first. Nothing is stored if the check fails.'}
        </p>
      </form>
    </section>
  )
}
