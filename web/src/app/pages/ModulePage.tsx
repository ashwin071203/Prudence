import { useEffect } from 'react'
import { Link, useLocation } from 'react-router'
import { ArrowLeft, ArrowRight, Compass, Hourglass } from 'lucide-react'
import { useModules } from '../AppShell'
import { MODULE_DETAILS, NAV } from '../navigation'
import { Badge, EmptyState, Skeleton } from '../../components/ui'
import { PageHeader } from './OverviewPage'

/**
 * Honest page for a module that is not built yet. It explains what the module will do and what it depends on,
 * and offers only controls that work — never inert buttons or invented data.
 */
export function ModulePage({ moduleKey }: { moduleKey: string }) {
  const { data, isPending } = useModules()
  const item = NAV.find((n) => n.key === moduleKey)!
  const info = data?.modules.find((m) => m.key === moduleKey)
  const details = MODULE_DETAILS[moduleKey]
  useEffect(() => { document.title = `${item.label} · PRUDENCE` }, [item.label])

  if (isPending) return <div className="page-inner"><Skeleton h={48} w="40%" /><Skeleton h={200} style={{ marginTop: 24 }} /></div>
  return (
    <div className="page-inner">
      <PageHeader eyebrow={item.group} title={item.label} lede={info?.summary}
        actions={info && <Badge tone={info.status === 'available' ? 'ok' : undefined}>{info.status === 'available' ? 'Available' : `Arrives in Milestone ${info.milestone}`}</Badge>} />
      <div className="module-pending">
        <section className="panel module-hero">
          <div className="module-hero-icon"><item.icon aria-hidden /></div>
          <div>
            <h2 className="display" style={{ fontSize: 'var(--text-xl)' }}>Not available yet — by design.</h2>
            <p className="muted" style={{ marginTop: 8, maxWidth: '60ch' }}>
              PRUDENCE ships each capability only once it works end-to-end on real data. {item.label} is scheduled for
              Milestone {info?.milestone ?? '—'}; the platform is currently at Milestone {data?.currentMilestone ?? '—'}.
            </p>
          </div>
        </section>
        {details && (
          <div className="grid-2">
            <section className="panel">
              <div className="panel-head"><h3 className="panel-title">What it will do</h3></div>
              <ul className="bullet-list">{details.capabilities.map((c) => <li key={c}>{c}</li>)}</ul>
            </section>
            <section className="panel">
              <div className="panel-head"><h3 className="panel-title">What it depends on</h3></div>
              <ul className="bullet-list">{details.dependsOn.map((c) => <li key={c}><Hourglass size={13} aria-hidden />{c}</li>)}</ul>
            </section>
          </div>
        )}
        <div className="module-links">
          <Link to="/app" className="btn"><ArrowLeft />Back to overview</Link>
          <Link to="/app/administration/platform" className="btn btn-ghost">See platform readiness <ArrowRight /></Link>
        </div>
      </div>
    </div>
  )
}

export function NotFoundPage() {
  const loc = useLocation()
  return (
    <div className="page-inner">
      <EmptyState icon={<Compass />} title="This page does not exist" action={<Link to="/app" className="btn">Go to overview</Link>}>
        Nothing lives at <span className="mono">{loc.pathname}</span>.
      </EmptyState>
    </div>
  )
}
