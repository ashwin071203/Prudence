import { lazy, Suspense, useEffect, useRef, useState } from 'react'
import { useReducedMotion } from 'motion/react'

const ConstellationScene = lazy(() => import('./ConstellationScene'))

/** Static SVG fallback for small screens, no-WebGL devices and while the 3D chunk loads. */
function StaticConstellation() {
  const pts = Array.from({ length: 48 }, (_, i) => {
    const a = i * 2.399963
    const r = 18 + Math.sqrt(i) * 19
    return { x: 200 + Math.cos(a) * r, y: 200 + Math.sin(a) * r, hub: i % 9 === 0, sig: i % 13 === 5 }
  })
  return (
    <svg viewBox="0 0 400 400" className="hero-static" aria-hidden>
      {pts.map((p, i) => pts.slice(i + 1).filter((q) => Math.hypot(p.x - q.x, p.y - q.y) < 52).map((q, j) => (
        <line key={`${i}-${j}`} x1={p.x} y1={p.y} x2={q.x} y2={q.y} stroke="#6f6259" strokeOpacity=".16" />
      )))}
      {pts.map((p, i) => <circle key={i} cx={p.x} cy={p.y} r={p.hub ? 4.5 : p.sig ? 3.6 : 2} fill={p.hub ? '#2b2a27' : p.sig ? '#8e2c3e' : '#9a948c'} />)}
    </svg>
  )
}

function webglAvailable() {
  try {
    const c = document.createElement('canvas')
    return !!(c.getContext('webgl2') || c.getContext('webgl'))
  } catch { return false }
}

export function HeroVisual() {
  const ref = useRef<HTMLDivElement>(null)
  const reduce = useReducedMotion() ?? false
  const [inView, setInView] = useState(true)
  const [use3d, setUse3d] = useState(false)

  useEffect(() => {
    const mq = window.matchMedia('(min-width: 760px)')
    const decide = () => setUse3d(mq.matches && webglAvailable())
    decide()
    mq.addEventListener('change', decide)
    return () => mq.removeEventListener('change', decide)
  }, [])

  // Stop rendering entirely when the hero scrolls away, so 3D never taxes the rest of the page.
  useEffect(() => {
    const el = ref.current
    if (!el) return
    const io = new IntersectionObserver(([e]) => setInView(e.isIntersecting), { threshold: 0 })
    io.observe(el)
    return () => io.disconnect()
  }, [])

  return (
    <div className="hero-visual" ref={ref}>
      {use3d ? (
        <Suspense fallback={<StaticConstellation />}>
          <ConstellationScene active={inView} reduceMotion={reduce} />
        </Suspense>
      ) : <StaticConstellation />}
      <div className="hero-visual-legend" aria-hidden>
        <span><i className="lg-hub" />Teams & systems</span>
        <span><i className="lg-node" />People, work, documents</span>
        <span><i className="lg-sig" />Emerging signals</span>
      </div>
    </div>
  )
}
