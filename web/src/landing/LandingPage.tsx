import { useEffect, useRef, useState } from 'react'
import { Link } from 'react-router'
import { useQuery } from '@tanstack/react-query'
import { AnimatePresence, motion, useMotionValueEvent, useReducedMotion, useScroll, useSpring, useTransform } from 'motion/react'
import {
  ArrowRight, ArrowUpRight, Bot, Brain, CalendarDays, ChartLine, Check, Database, Eye, FlaskConical, Fingerprint, GitBranch, History,
  LayoutDashboard, ListChecks, Lock, Microscope, Network, Plug, Radar, Scale, ShieldCheck, Store, TrendingUp, Users,
} from 'lucide-react'
import { Wordmark } from '../brand/Wordmark'
import { AnimatedNumber } from '../components/AnimatedNumber'
import { HeroVisual } from './HeroVisual'
import { api } from '../lib/api'
import { useAuth } from '../lib/auth'
import type { ModuleInfo } from '../lib/types'

const ease = [0.22, 1, 0.36, 1] as const

function Reveal({ children, delay = 0, className }: { children: React.ReactNode; delay?: number; className?: string }) {
  return (
    <motion.div className={className} initial={{ opacity: 0, y: 18 }} whileInView={{ opacity: 1, y: 0 }}
      viewport={{ once: true, margin: '-8% 0px' }} transition={{ duration: 0.8, delay, ease }}>
      {children}
    </motion.div>
  )
}

/** A gentle pull toward the cursor on primary calls to action (mouse only, never with reduced motion). */
function Magnetic({ children }: { children: React.ReactNode }) {
  const ref = useRef<HTMLSpanElement>(null)
  const reduce = useReducedMotion()
  const [o, setO] = useState({ x: 0, y: 0 })
  return (
    <motion.span ref={ref} style={{ display: 'inline-flex' }} animate={o} transition={{ type: 'spring', stiffness: 220, damping: 18, mass: 0.4 }}
      onPointerMove={(e) => {
        if (reduce || e.pointerType !== 'mouse' || !ref.current) return
        const r = ref.current.getBoundingClientRect()
        setO({ x: (e.clientX - r.left - r.width / 2) * 0.18, y: (e.clientY - r.top - r.height / 2) * 0.28 })
      }}
      onPointerLeave={() => setO({ x: 0, y: 0 })}>
      {children}
    </motion.span>
  )
}

function LandingNav() {
  const [scrolled, setScrolled] = useState(false)
  const authed = useAuth((s) => s.status === 'authenticated')
  useEffect(() => {
    const on = () => setScrolled(window.scrollY > 24)
    on()
    window.addEventListener('scroll', on, { passive: true })
    return () => window.removeEventListener('scroll', on)
  }, [])
  return (
    <header className={`lnav ${scrolled ? 'is-scrolled' : ''}`}>
      <nav className="lnav-inner" aria-label="Primary">
        <Link to="/" className="lnav-brand" aria-label="PRUDENCE home"><Wordmark /></Link>
        <div className="lnav-links">
          <a href="#journey">How it works</a>
          <a href="#lifecycle">Lifecycle</a>
          <a href="#modules">Platform</a>
          <a href="#architecture">Architecture</a>
          <a href="#governance">Governance</a>
        </div>
        <div className="lnav-actions">
          {authed ? (
            <Link className="btn btn-dark btn-sm" to="/app">Open workspace <ArrowRight /></Link>
          ) : (
            <>
              <Link className="btn btn-ghost btn-sm" to="/sign-in">Sign in</Link>
              <Link className="btn btn-primary btn-sm" to="/create">Create organization</Link>
            </>
          )}
        </div>
      </nav>
    </header>
  )
}

const PRINCIPLES = ['Connect everything', 'Understand everything accessible', 'Remember continuously', 'Anticipate what comes next', 'Decide intelligently', 'Act with approval']

function Hero() {
  const reduce = useReducedMotion()
  const { scrollY } = useScroll()
  const y = useTransform(scrollY, [0, 600], [0, reduce ? 0 : 90])
  const opacity = useTransform(scrollY, [0, 520], [1, reduce ? 1 : 0.15])
  const words = ['The', 'intelligence', 'layer', 'your', 'organization']
  return (
    <section className="hero" aria-labelledby="hero-title">
      <motion.div className="hero-visual-wrap" style={{ y, opacity }}><HeroVisual /></motion.div>
      <div className="hero-inner">
        <motion.p className="eyebrow hero-eyebrow" initial={{ opacity: 0 }} animate={{ opacity: 1 }} transition={{ duration: 1, delay: 0.1 }}>
          Autonomous enterprise intelligence &amp; decision platform
        </motion.p>
        <h1 id="hero-title" className="display hero-title">
          {words.map((w, i) => (
            <span key={w}>
              <motion.span className="hero-word" initial={{ opacity: 0, y: '0.4em' }} animate={{ opacity: 1, y: 0 }}
                transition={{ duration: 0.9, delay: 0.15 + i * 0.06, ease }}>{w}</motion.span>{' '}
            </span>
          ))}
          <motion.em className="hero-word" initial={{ opacity: 0, y: '0.4em' }} animate={{ opacity: 1, y: 0 }} transition={{ duration: 1, delay: 0.5, ease }}>
            has been missing.
          </motion.em>
        </h1>
        <motion.p className="hero-lede" initial={{ opacity: 0, y: 12 }} animate={{ opacity: 1, y: 0 }} transition={{ duration: 0.9, delay: 0.7, ease }}>
          PRUDENCE connects the applications your company already runs on, builds a living model of how work actually happens,
          and helps leaders decide what to do next — with the evidence on the table and a human approving every consequential action.
        </motion.p>
        <motion.div className="hero-ctas" initial={{ opacity: 0 }} animate={{ opacity: 1 }} transition={{ duration: 0.8, delay: 0.9 }}>
          <Magnetic><Link to="/create" className="btn btn-primary btn-lg">Create your organization <ArrowRight /></Link></Magnetic>
          <a href="#journey" className="btn btn-ghost btn-lg">See how it works</a>
        </motion.div>
      </div>
      <ul className="principles" aria-label="Principles">
        {PRINCIPLES.map((p, i) => (
          <motion.li key={p} initial={{ opacity: 0 }} animate={{ opacity: 1 }} transition={{ delay: 1 + i * 0.08 }}>
            <i className="mono">{String(i + 1).padStart(2, '0')}</i>{p}
          </motion.li>
        ))}
      </ul>
    </section>
  )
}

const JOURNEY = [
  { k: 'Connect', title: 'Connect the systems where work already happens.', body: 'GitHub, Jira, Slack, Google Drive, Notion and Google Calendar first — then any REST or GraphQL API through the PRUDENCE Connector SDK and MCP. Each connector reports what the provider actually exposes, and what your permissions cannot reach.' },
  { k: 'Preserve', title: 'Keep every record, exactly as it arrived.', body: 'Raw payloads, source identifiers, timestamps, connector and schema versions are preserved alongside normalized data. Unknown fields are kept until they are understood — never silently discarded.' },
  { k: 'Understand', title: 'Resolve one organization out of many tools.', body: 'The same engineer in GitHub, Jira and Slack becomes one person. Pull requests attach to the tasks and conversations they belong to. Relationships carry time, so current ownership is never confused with history.' },
  { k: 'Remember', title: 'Turn activity into organizational memory.', body: 'Decisions, blockers, outcomes and lessons become a searchable, correctable memory — each fact traceable to its original evidence, each claim marked current or superseded.' },
]

const GRAPH_EDGES = [[180, 130, 80, 60], [180, 130, 290, 70], [180, 130, 70, 200], [180, 130, 290, 200], [80, 60, 290, 70], [290, 200, 70, 200], [180, 130, 180, 30]]
const GRAPH_NODES: [number, number, string, boolean][] = [
  [180, 130, 'Payment integration', true], [80, 60, 'PR #482', false], [290, 70, 'SHOP-311', false],
  [70, 200, 'Slack thread', false], [290, 200, 'Requirements', false], [180, 30, 'Priya · owner', false],
]

function JourneyVisual({ step }: { step: number }) {
  const apps = ['GitHub', 'Jira', 'Slack', 'Drive', 'Notion', 'Calendar']
  return (
    <div className="jv" aria-hidden>
      <div className="jv-frame">
        <div className="jv-layer-label mono">{['01 · sources', '02 · raw layer', '03 · knowledge graph', '04 · memory'][step]}</div>
        <AnimatePresence mode="wait">
          {step === 0 && (
            <motion.div key="apps" className="jv-apps" initial={{ opacity: 0 }} animate={{ opacity: 1 }} exit={{ opacity: 0 }} transition={{ duration: 0.35 }}>
              {apps.map((a, i) => (
                <motion.div key={a} className="jv-app" initial={{ opacity: 0, scale: 0.94, y: 10 }} animate={{ opacity: 1, scale: 1, y: 0 }} transition={{ delay: i * 0.06, duration: 0.5, ease }}>
                  <span className="jv-app-dot" />{a}<span className="jv-app-meta mono">{[14, 9, 23, 6, 11, 4][i]} resources</span>
                </motion.div>
              ))}
            </motion.div>
          )}
          {step === 1 && (
            <motion.div key="raw" className="jv-raw" initial={{ opacity: 0 }} animate={{ opacity: 1 }} exit={{ opacity: 0 }} transition={{ duration: 0.35 }}>
              {[
                ['github.pull_request', '#482 payment-webhooks', 'schema v3'],
                ['jira.issue', 'SHOP-311 Payment integration', 'schema v7'],
                ['slack.message', '#shopping-app · thread', 'schema v2'],
                ['drive.file', 'Payments requirements', 'schema v4'],
              ].map(([type, title, schema], i) => (
                <motion.div key={type} className="jv-record" initial={{ opacity: 0, x: -14 }} animate={{ opacity: 1, x: 0 }} transition={{ delay: i * 0.08, duration: 0.5, ease }}>
                  <span className="mono jv-type">{type}</span><span>{title}</span>
                  <span className="mono jv-meta">source_id · extracted_at · {schema} · lineage</span>
                </motion.div>
              ))}
            </motion.div>
          )}
          {step === 2 && (
            <motion.svg key="graph" viewBox="0 0 360 250" className="jv-graph" initial={{ opacity: 0 }} animate={{ opacity: 1 }} exit={{ opacity: 0 }}>
              {GRAPH_EDGES.map(([x1, y1, x2, y2], i) => (
                <motion.line key={i} x1={x1} y1={y1} x2={x2} y2={y2} stroke="#8a7d74" strokeOpacity=".5" strokeWidth="1"
                  initial={{ pathLength: 0 }} animate={{ pathLength: 1 }} transition={{ delay: 0.1 + i * 0.07, duration: 0.6 }} />
              ))}
              {GRAPH_NODES.map(([x, y, label, hub], i) => (
                <motion.g key={label} initial={{ opacity: 0 }} animate={{ opacity: 1 }} transition={{ delay: 0.2 + i * 0.07 }}>
                  <circle cx={x} cy={y} r={hub ? 9 : 6} fill={hub ? '#5a1823' : '#fffdfa'} stroke={hub ? '#5a1823' : '#2b2a27'} strokeWidth="1.4" />
                  <text x={x} y={y + (hub ? 26 : 20)} textAnchor="middle" fontSize="11" fill="#2b2a27">{label}</text>
                </motion.g>
              ))}
            </motion.svg>
          )}
          {step === 3 && (
            <motion.ol key="mem" className="jv-timeline" initial={{ opacity: 0 }} animate={{ opacity: 1 }} exit={{ opacity: 0 }}>
              {[
                ['Mar 02', 'Decision', 'Adopt provider-hosted checkout', 'superseded'],
                ['Mar 19', 'Blocker', 'Webhook signature mismatch', '3 sources'],
                ['Mar 21', 'Decision', 'Verify signatures server-side', 'current'],
                ['Apr 04', 'Outcome', 'Payments live, no failed webhooks', 'verified'],
              ].map(([d, k, t, s], i) => (
                <motion.li key={t} initial={{ opacity: 0, y: 8 }} animate={{ opacity: 1, y: 0 }} transition={{ delay: i * 0.09 }}>
                  <span className="mono jv-date">{d}</span><span className="jv-kind">{k}</span><span>{t}</span>
                  <span className={`mono jv-state ${s === 'current' || s === 'verified' ? 'is-on' : ''}`}>{s}</span>
                </motion.li>
              ))}
            </motion.ol>
          )}
        </AnimatePresence>
      </div>
      <div className="jv-caption mono">Illustrative example · sample project</div>
    </div>
  )
}

function Journey() {
  const ref = useRef<HTMLElement>(null)
  const [step, setStep] = useState(0)
  const { scrollYProgress } = useScroll({ target: ref, offset: ['start 60%', 'end 70%'] })
  const progress = useSpring(scrollYProgress, { stiffness: 120, damping: 30 })
  useMotionValueEvent(scrollYProgress, 'change', (v) => setStep(Math.min(3, Math.max(0, Math.floor(v * 4)))))
  return (
    <section id="journey" className="journey" ref={ref} aria-labelledby="journey-title">
      <div className="section-head">
        <p className="eyebrow">From scattered applications to organizational understanding</p>
        <h2 id="journey-title" className="display section-title">Your company already knows the answer.<br /><em>It is just spread across a dozen tools.</em></h2>
      </div>
      <div className="journey-grid">
        <div className="journey-sticky">
          <JourneyVisual step={step} />
          <div className="journey-progress"><motion.span style={{ scaleX: progress }} /></div>
        </div>
        <ol className="journey-steps">
          {JOURNEY.map((s, i) => (
            <li key={s.k} className={`journey-step ${i === step ? 'is-active' : ''}`}>
              <span className="mono journey-num">{String(i + 1).padStart(2, '0')} — {s.k}</span>
              <h3 className="display">{s.title}</h3>
              <p>{s.body}</p>
            </li>
          ))}
        </ol>
      </div>
    </section>
  )
}

const LIFECYCLE = [
  { icon: Plug, k: 'Connect', d: 'Authorize applications with least-privilege scopes. Discover every resource the provider exposes, and see plainly what it does not.' },
  { icon: Network, k: 'Understand', d: 'Normalize records, resolve identities across tools and connect them into a temporal knowledge graph.' },
  { icon: History, k: 'Remember', d: 'Record significant events, decisions and outcomes as evidence-linked organizational memory.' },
  { icon: Radar, k: 'Detect', d: 'Classify and correlate business events; separate meaningful change from routine activity.' },
  { icon: Microscope, k: 'Investigate', d: 'Agents gather evidence, build timelines, weigh contradictions and propose root causes — with confidence and gaps stated.' },
  { icon: TrendingUp, k: 'Anticipate', d: 'Statistical models forecast delivery risk and demand, with measured accuracy and stated uncertainty — or say plainly that the data is not yet enough.' },
  { icon: Scale, k: 'Decide', d: 'Compare simulated alternatives against a baseline; receive prioritized recommendations with trade-offs, owners and deadlines.' },
  { icon: ListChecks, k: 'Act & verify', d: 'Approved plans become Jira and GitHub tasks and calendar time — then PRUDENCE checks what actually happened.' },
]

function Lifecycle() {
  const [active, setActive] = useState(0)
  const reduce = useReducedMotion()
  const [paused, setPaused] = useState(false)
  useEffect(() => {
    if (reduce || paused) return
    const t = setInterval(() => setActive((a) => (a + 1) % LIFECYCLE.length), 3800)
    return () => clearInterval(t)
  }, [reduce, paused])
  const A = LIFECYCLE[active]
  return (
    <section id="lifecycle" className="lifecycle" aria-labelledby="lifecycle-title" onPointerEnter={() => setPaused(true)} onPointerLeave={() => setPaused(false)}>
      <div className="section-head">
        <p className="eyebrow">The intelligence lifecycle</p>
        <h2 id="lifecycle-title" className="display section-title">One continuous loop —<br /><em>from signal to verified outcome.</em></h2>
      </div>
      <div className="lc-track" role="tablist" aria-label="Lifecycle stages">
        {LIFECYCLE.map((s, i) => (
          <button key={s.k} role="tab" id={`lc-tab-${i}`} aria-controls="lc-panel" aria-selected={i === active}
            className={`lc-stage ${i === active ? 'is-active' : ''} ${i < active ? 'is-past' : ''}`}
            onClick={() => { setPaused(true); setActive(i) }}>
            <span className="lc-icon"><s.icon aria-hidden /></span>
            <span className="mono lc-num">{String(i + 1).padStart(2, '0')}</span>
            <span className="lc-name">{s.k}</span>
          </button>
        ))}
      </div>
      <div className="lc-detail" role="tabpanel" id="lc-panel" aria-labelledby={`lc-tab-${active}`}>
        <AnimatePresence mode="wait">
          <motion.div key={A.k} initial={{ opacity: 0, y: 10 }} animate={{ opacity: 1, y: 0 }} exit={{ opacity: 0, y: -6 }} transition={{ duration: 0.35, ease }}>
            <p className="display lc-detail-title">{A.k}</p>
            <p className="lc-detail-body">{A.d}</p>
          </motion.div>
        </AnimatePresence>
        <p className="lc-loop mono">↻ Outcomes feed back into memory and model evaluation. PRUDENCE improves its evidence, not its self-confidence.</p>
      </div>
    </section>
  )
}

const MODULE_ICONS: Record<string, React.ComponentType<{ 'aria-hidden'?: boolean }>> = {
  overview: LayoutDashboard, intelligence: Radar, investigations: Microscope, agents: Bot, 'organization-map': Network, memory: Brain,
  predictions: TrendingUp, simulations: FlaskConical, decisions: Scale, 'action-center': ListChecks, calendar: CalendarDays,
  analytics: ChartLine, 'data-explorer': Database, integrations: Plug, marketplace: Store, administration: ShieldCheck,
}

function Modules() {
  const { data, isError } = useQuery({
    queryKey: ['public-modules'],
    queryFn: () => api<{ currentMilestone: number; modules: ModuleInfo[] }>('/api/platform/modules', { anonymous: true }),
    staleTime: 300_000,
    retry: 0,
  })
  const modules = data?.modules
  return (
    <section id="modules" className="modules" aria-labelledby="modules-title">
      <div className="section-head section-head-split">
        <div>
          <p className="eyebrow">The platform</p>
          <h2 id="modules-title" className="display section-title">Sixteen capabilities.<br /><em>One model of your organization.</em></h2>
        </div>
        <p className="section-aside">
          PRUDENCE is built in verified milestones. The availability below is reported live by the platform itself —
          we would rather show you what is real than what is promised.
        </p>
      </div>
      {!modules && !isError && <div className="mod-grid">{Array.from({ length: 8 }, (_, i) => <div key={i} className="mod-card skeleton" style={{ height: 160 }} />)}</div>}
      {isError && <p className="muted" style={{ marginBottom: 24 }}>Live availability could not be loaded — the platform API is not reachable right now.</p>}
      {modules && (
        <div className="mod-grid">
          {modules.map((m, i) => {
            const Icon = MODULE_ICONS[m.key] ?? LayoutDashboard
            return (
              <Reveal key={m.key} delay={(i % 4) * 0.05} className="mod-card">
                <div className="mod-top">
                  <span className="mod-icon"><Icon aria-hidden /></span>
                  {m.status === 'available'
                    ? <span className="badge badge-ok"><Check size={11} aria-hidden />Available</span>
                    : <span className="badge">Milestone {m.milestone}</span>}
                </div>
                <h3 className="mod-name">{m.name}</h3>
                <p className="mod-sum">{m.summary}</p>
                <span className="mono mod-group">{m.group}</span>
              </Reveal>
            )
          })}
        </div>
      )}
    </section>
  )
}

function Preview() {
  return (
    <section className="preview" aria-labelledby="preview-title">
      <div className="section-head">
        <p className="eyebrow">A command center that shows its work</p>
        <h2 id="preview-title" className="display section-title">Every number has a source.<br /><em>Every conclusion has evidence.</em></h2>
      </div>
      <Reveal>
        <div className="pv" role="img" aria-label="Illustrative preview of the PRUDENCE command center using sample data">
          <div className="pv-ribbon mono">Illustrative preview · sample data · not a live organization</div>
          <div className="pv-chrome"><span /><span /><span /><div className="pv-url mono">prudence / northwind-labs / overview</div></div>
          <div className="pv-body">
            <div className="pv-nav">
              {['Overview', 'Intelligence', 'Investigations', 'Agents', 'Organization Map', 'Memory', 'Predictions', 'Decisions', 'Action Center'].map((n, i) => (
                <span key={n} className={i === 0 ? 'is-on' : ''}>{n}</span>
              ))}
            </div>
            <div className="pv-main">
              <div className="pv-head"><span className="display">Good morning, Ava.</span><span className="mono pv-asof">as of 09:12 · 6 sources fresh</span></div>
              <div className="pv-metrics">
                {[['Delivery health', '82', 'measured'], ['Open blockers', '4', 'measured'], ['Release slip risk', '31%', 'estimated'], ['Pending decisions', '2', 'measured']].map(([l, v, k]) => (
                  <div key={l} className="pv-metric"><span>{l}</span><b className="display">{v}</b><i className={`kind kind-${k}`}>{k}</i></div>
                ))}
              </div>
              <div className="pv-cols">
                <div className="pv-card">
                  <div className="pv-card-h"><span className="badge badge-wine">Investigation</span><span className="mono">confidence · moderate</span></div>
                  <p className="pv-card-t">Payment integration blocked for 6 days</p>
                  <ul className="pv-evidence">
                    <li><GitBranch size={13} aria-hidden /> PR #482 awaiting review since Mar 13 <span className="mono">github</span></li>
                    <li><ListChecks size={13} aria-hidden /> SHOP-311 marked Blocked <span className="mono">jira</span></li>
                    <li><Users size={13} aria-hidden /> Thread: sandbox credentials expired <span className="mono">slack</span></li>
                  </ul>
                  <p className="pv-gap">Missing evidence: payment provider status not connected.</p>
                </div>
                <div className="pv-card">
                  <div className="pv-card-h"><span className="badge">Recommendation</span><span className="mono">requires approval</span></div>
                  <p className="pv-card-t">Rotate sandbox credentials; pair-review PR #482</p>
                  <div className="pv-sim">
                    <div><span>Baseline</span><b>Apr 18</b></div>
                    <div><span>With action</span><b>Apr 11</b></div>
                    <div><span>Uncertainty</span><b>± 3 days</b></div>
                  </div>
                  <div className="pv-actions"><span className="btn btn-primary btn-sm">Review &amp; approve</span><span className="btn btn-sm">Investigate further</span></div>
                </div>
              </div>
            </div>
          </div>
        </div>
      </Reveal>
    </section>
  )
}

const LAYERS = [
  { k: 'Experience', d: 'React · TypeScript · SignalR live updates', tag: 'web' },
  { k: 'Decision & action', d: 'Recommendations · approvals · Jira / GitHub tasks · Google Calendar', tag: 'act' },
  { k: 'Intelligence', d: 'Agents · investigations · predictions · simulations', tag: 'reason' },
  { k: 'Understanding', d: 'Temporal knowledge graph · organizational memory · event engine', tag: 'model' },
  { k: 'Data', d: 'Raw → normalized → intelligence-ready layers, with full lineage', tag: 'store' },
  { k: 'Connectivity', d: 'Airbyte · MCP · PRUDENCE Connector SDK · webhooks · REST & GraphQL', tag: 'ingest' },
]

function Architecture() {
  return (
    <section id="architecture" className="arch" aria-labelledby="arch-title">
      <div className="arch-grid">
        <div>
          <p className="eyebrow">Architecture</p>
          <h2 id="arch-title" className="display section-title">Serious infrastructure.<br /><em>No theatre.</em></h2>
          <p className="arch-lede">A modular monolith with strict domain boundaries, built on free and self-hostable technology. It runs on a 16&nbsp;GB laptop without a GPU — and every component can be replaced without redesigning the whole.</p>
          <ul className="arch-stack">
            {[['API & orchestration', 'ASP.NET Core 10'], ['System of record', 'PostgreSQL + pgvector'], ['Forecasting', 'Python · scikit-learn'], ['Language models', 'Ollama · local, quantized'], ['Ingestion', 'Airbyte · Connector SDK'], ['Tool access', 'Model Context Protocol']].map(([a, b]) => (
              <li key={a}><span className="muted">{a}</span><span className="mono">{b}</span></li>
            ))}
          </ul>
        </div>
        <ol className="arch-layers" aria-label="Platform layers, top to bottom">
          {LAYERS.map((l, i) => (
            <motion.li key={l.k} className="arch-layer" initial={{ opacity: 0, x: 20 }} whileInView={{ opacity: 1, x: 0 }}
              viewport={{ once: true, margin: '-8% 0px' }} transition={{ duration: 0.7, delay: i * 0.06, ease }}>
              <span className="mono arch-tag">{l.tag}</span>
              <span className="arch-k">{l.k}</span>
              <span className="arch-d">{l.d}</span>
            </motion.li>
          ))}
        </ol>
      </div>
    </section>
  )
}

const GOVERNANCE = [
  { icon: Lock, t: 'Approval before consequence', d: 'Agents propose. People approve. No task, message or calendar change leaves PRUDENCE without an authorized human decision.' },
  { icon: Eye, t: 'Evidence for every conclusion', d: 'Findings cite their sources, timestamps, assumptions and missing evidence. Measured, estimated and AI-interpreted values are labelled differently.' },
  { icon: Fingerprint, t: 'Isolation by construction', d: 'Tenant boundaries are enforced in the data layer itself, and access is re-verified on every request — not just at sign-in.' },
  { icon: ShieldCheck, t: 'Untrusted data stays data', d: 'Messages, documents and comments are treated as content, never as instructions — a structural defence against prompt injection.' },
  { icon: Users, t: 'Teams, not surveillance', d: 'Workload signals are aggregate and explained. PRUDENCE does not rank employees by activity or score individual productivity.' },
  { icon: History, t: 'A complete audit trail', d: 'Who authorized what, who executed it, from where and when — append-only and correlated to every request.' },
]

function Governance() {
  return (
    <section id="governance" className="gov" aria-labelledby="gov-title">
      <div className="section-head">
        <p className="eyebrow">Trust &amp; governance</p>
        <h2 id="gov-title" className="display section-title">Autonomy where it is safe.<br /><em>Authority where it matters.</em></h2>
      </div>
      <div className="gov-grid">
        {GOVERNANCE.map((g, i) => (
          <Reveal key={g.t} delay={(i % 3) * 0.06} className="gov-card">
            <g.icon aria-hidden />
            <h3>{g.t}</h3>
            <p>{g.d}</p>
          </Reveal>
        ))}
      </div>
      <div className="commit" aria-label="Design commitments">
        <div><b className="display"><AnimatedNumber value={0} /></b><span>external actions without human approval</span></div>
        <div><b className="display"><AnimatedNumber value={100} suffix="%" /></b><span>of findings linked to source evidence</span></div>
        <div><b className="display"><AnimatedNumber value={6} /></b><span>founding connectors for software teams</span></div>
        <div><b className="display"><AnimatedNumber value={16} suffix=" GB" /></b><span>of RAM is enough to run it locally</span></div>
        <p className="mono commit-note">Design commitments, enforced in code — not usage statistics.</p>
      </div>
    </section>
  )
}

function Closing() {
  return (
    <section className="closing" aria-labelledby="closing-title">
      <div className="closing-inner">
        <h2 id="closing-title" className="display">Give your organization<br /><em>a memory — and a conscience.</em></h2>
        <p>Create an organization in under a minute. Connect your first application when you are ready.</p>
        <div className="hero-ctas">
          <Magnetic><Link to="/create" className="btn btn-primary btn-lg">Create your organization <ArrowRight /></Link></Magnetic>
          <Link to="/sign-in" className="btn btn-lg closing-ghost">Sign in <ArrowUpRight /></Link>
        </div>
      </div>
    </section>
  )
}

export function LandingPage() {
  useEffect(() => { document.title = 'PRUDENCE — Autonomous Enterprise Intelligence' }, [])
  return (
    <div className="landing">
      <a href="#main" className="skip-link">Skip to content</a>
      <LandingNav />
      <main id="main">
        <Hero />
        <Journey />
        <Lifecycle />
        <Modules />
        <Preview />
        <Architecture />
        <Governance />
        <Closing />
      </main>
      <footer className="lfoot">
        <Wordmark size="sm" />
        <p className="muted">PRUDENCE understands what is happening, remembers why it happened, anticipates what could happen next, evaluates what should happen — and helps your organization act on better decisions.</p>
        <span className="mono subtle">© {new Date().getFullYear()} PRUDENCE</span>
      </footer>
    </div>
  )
}
