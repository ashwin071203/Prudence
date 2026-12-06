import { useId, useLayoutEffect, useRef, useState, type KeyboardEvent, type ReactNode } from 'react'

/**
 * Minimal SVG charts for PRUDENCE. Two validated series colours (see styles/predictions.css):
 * --series-actual (blue, measured) and --series-estimate (burgundy, estimates). Text always uses text tokens.
 * Every chart has a hover/keyboard readout and a table view, so no value is reachable only by hovering.
 */

export type SeriesTone = 'actual' | 'estimate'
export interface Series {
  key: string
  name: string
  tone: SeriesTone
  values: (number | null)[]
  /** Optional uncertainty band aligned with values ([lower, upper] or null). */
  band?: ([number, number] | null)[]
}

function useWidth<T extends HTMLElement>() {
  const ref = useRef<T>(null)
  const [w, setW] = useState(600)
  useLayoutEffect(() => {
    const el = ref.current
    if (!el) return
    setW(el.clientWidth || 600)
    const ro = new ResizeObserver(([e]) => setW(Math.max(240, Math.floor(e.contentRect.width))))
    ro.observe(el)
    return () => ro.disconnect()
  }, [])
  return [ref, w] as const
}

export function niceTicks(max: number, count = 4): number[] {
  if (!(max > 0)) return [0, 1]
  const raw = max / count
  const mag = 10 ** Math.floor(Math.log10(raw))
  const step = [1, 2, 2.5, 5, 10].map((m) => m * mag).find((s) => s >= raw) ?? raw
  const ticks: number[] = []
  for (let v = 0; v <= max + step * 0.001; v += step) ticks.push(Number(v.toFixed(6)))
  if (ticks[ticks.length - 1] < max) ticks.push(Number((ticks[ticks.length - 1] + step).toFixed(6)))
  return ticks
}

const fmtDefault = (v: number) => (Math.abs(v) >= 100 ? Math.round(v).toLocaleString() : (Math.round(v * 10) / 10).toLocaleString())

function TableView({ caption, head, rows }: { caption: string; head: string[]; rows: ReactNode[][] }) {
  return (
    <details className="chart-table">
      <summary>Show as table</summary>
      {/* Scrollable, so it must be reachable by keyboard. */}
      <div className="table-wrap" tabIndex={0} role="region" aria-label={`${caption} (table)`}>
        <table className="table">
          <caption className="sr-only">{caption}</caption>
          <thead><tr>{head.map((h) => <th key={h}>{h}</th>)}</tr></thead>
          <tbody>{rows.map((r, i) => <tr key={i}>{r.map((c, j) => <td key={j} className={j > 0 ? 'num' : undefined}>{c}</td>)}</tr>)}</tbody>
        </table>
      </div>
    </details>
  )
}

export function Legend({ items }: { items: { name: string; tone: SeriesTone; band?: boolean; shape?: 'line' | 'rect' | 'dot' | 'tick' }[] }) {
  return (
    <ul className="chart-legend" aria-label="Legend">
      {items.map((i) => (
        <li key={i.name}>
          <span className={`key key-${i.shape ?? 'line'} tone-${i.tone}`} aria-hidden />{i.name}
          {i.band && <span className="band-note"><span className={`key key-band tone-${i.tone}`} aria-hidden />80% range</span>}
        </li>
      ))}
    </ul>
  )
}

/** Line chart over ordered categories (weeks, capacity steps…), with optional bands, reference lines and a crosshair readout. */
export function LineChart({ title, x, series, format = fmtDefault, height = 220, yLabel, references = [], xLabelEvery, onSelect, selected }: {
  title: string; x: string[]; series: Series[]; format?: (v: number) => string; height?: number; yLabel?: string
  references?: { index: number; label: string }[]; xLabelEvery?: number
  /** Called with a point's index when it is clicked or chosen with Enter (drill-down). */
  onSelect?: (index: number) => void; selected?: number | null
}) {
  const [ref, width] = useWidth<HTMLDivElement>()
  const [hover, setHover] = useState<number | null>(null)
  const id = useId()
  const pad = { l: 44, r: 16, t: 14, b: 28 }
  const iw = Math.max(10, width - pad.l - pad.r)
  const ih = height - pad.t - pad.b
  const max = Math.max(1, ...series.flatMap((s) => [...s.values.filter((v): v is number => v != null), ...(s.band ?? []).flatMap((b) => (b ? [b[1]] : []))]))
  const ticks = niceTicks(max)
  const top = ticks[ticks.length - 1]
  const px = (i: number) => pad.l + (x.length <= 1 ? iw / 2 : (i / (x.length - 1)) * iw)
  const py = (v: number) => pad.t + ih - (v / top) * ih
  const every = xLabelEvery ?? Math.max(1, Math.ceil(x.length / Math.max(2, Math.floor(iw / 70))))

  const path = (vals: (number | null)[]) => {
    let d = ''
    let pen = false
    vals.forEach((v, i) => { if (v == null) { pen = false; return } d += `${pen ? 'L' : 'M'}${px(i).toFixed(1)},${py(v).toFixed(1)}`; pen = true })
    return d
  }
  const bandPath = (band: ([number, number] | null)[]) => {
    const idx = band.map((b, i) => (b ? i : -1)).filter((i) => i >= 0)
    if (idx.length === 0) return ''
    const upper = idx.map((i, k) => `${k ? 'L' : 'M'}${px(i).toFixed(1)},${py(band[i]![1]).toFixed(1)}`).join('')
    const lower = [...idx].reverse().map((i) => `L${px(i).toFixed(1)},${py(band[i]![0]).toFixed(1)}`).join('')
    return `${upper}${lower}Z`
  }
  const onMove = (e: React.PointerEvent<SVGSVGElement>) => {
    const rect = e.currentTarget.getBoundingClientRect()
    const rel = e.clientX - rect.left - pad.l
    setHover(Math.max(0, Math.min(x.length - 1, Math.round((rel / iw) * (x.length - 1)))))
  }
  const onKey = (e: KeyboardEvent) => {
    if (e.key === 'ArrowRight' || e.key === 'ArrowLeft') {
      e.preventDefault()
      setHover((h) => Math.max(0, Math.min(x.length - 1, (h ?? (e.key === 'ArrowRight' ? -1 : x.length)) + (e.key === 'ArrowRight' ? 1 : -1))))
    } else if (e.key === 'Escape') setHover(null)
    else if ((e.key === 'Enter' || e.key === ' ') && onSelect && hover != null) { e.preventDefault(); onSelect(hover) }
  }
  const lastIndex = (s: Series) => { for (let i = s.values.length - 1; i >= 0; i--) if (s.values[i] != null) return i; return -1 }

  return (
    <figure className="chart" aria-labelledby={`${id}-t`}>
      <figcaption id={`${id}-t`} className="chart-title">{title}</figcaption>
      {series.length > 1 && <Legend items={series.map((s) => ({ name: s.name, tone: s.tone, band: !!s.band }))} />}
      {series.length === 1 && series[0].band && <Legend items={[{ name: series[0].name, tone: series[0].tone, band: true }]} />}
      <div className="chart-frame" ref={ref}>
        <svg width={width} height={height} role="img" tabIndex={0} aria-label={`${title}. Use the arrow keys to read values${onSelect ? '; press Enter to list the records behind a value' : ''}; a table view follows.`}
          className={onSelect ? 'is-selectable' : undefined} onClick={() => { if (onSelect && hover != null) onSelect(hover) }}
          onPointerMove={onMove} onPointerLeave={() => setHover(null)} onKeyDown={onKey} onBlur={() => setHover(null)}>
          {ticks.map((t) => (
            <g key={t}>
              <line className="grid" x1={pad.l} x2={pad.l + iw} y1={py(t)} y2={py(t)} />
              <text className="axis" x={pad.l - 6} y={py(t)} dy="0.32em" textAnchor="end">{format(t)}</text>
            </g>
          ))}
          {yLabel && <text className="axis" x={pad.l} y={pad.t - 4}>{yLabel}</text>}
          {x.map((label, i) => (i % every === 0 || i === x.length - 1) && (
            <text key={i} className="axis" x={px(i)} y={height - 8} textAnchor={i === 0 ? 'start' : i === x.length - 1 ? 'end' : 'middle'}>{label}</text>
          ))}
          {references.map((r) => (
            <g key={r.label}>
              <line className="ref" x1={px(r.index)} x2={px(r.index)} y1={pad.t} y2={pad.t + ih} />
              <text className="axis ref-label" x={px(r.index) + (px(r.index) > width - 110 ? -4 : 4)} y={pad.t + 10} textAnchor={px(r.index) > width - 110 ? 'end' : 'start'}>{r.label}</text>
            </g>
          ))}
          {selected != null && selected >= 0 && selected < x.length && <line className="selected-mark" x1={px(selected)} x2={px(selected)} y1={pad.t} y2={pad.t + ih} />}
          {series.map((s) => s.band && <path key={`${s.key}-band`} className={`band tone-${s.tone}`} d={bandPath(s.band)} />)}
          {series.map((s) => <path key={s.key} className={`line tone-${s.tone}`} d={path(s.values)} />)}
          {series.map((s) => { const i = lastIndex(s); return i >= 0 && <circle key={`${s.key}-end`} className={`dot tone-${s.tone}`} cx={px(i)} cy={py(s.values[i]!)} r={4} /> })}
          {hover != null && (
            <g>
              <line className="crosshair" x1={px(hover)} x2={px(hover)} y1={pad.t} y2={pad.t + ih} />
              {series.map((s) => s.values[hover] != null && <circle key={s.key} className={`dot tone-${s.tone}`} cx={px(hover)} cy={py(s.values[hover]!)} r={4} />)}
            </g>
          )}
        </svg>
        {hover != null && (
          <div className="chart-tip" role="status" style={{ left: Math.min(px(hover) + 12, width - 190), top: pad.t }}>
            <div className="tip-head">{x[hover]}</div>
            {series.map((s) => (
              <div className="tip-row" key={s.key}>
                <span className={`key key-line tone-${s.tone}`} aria-hidden />
                <strong>{s.values[hover] == null ? '—' : format(s.values[hover]!)}</strong>
                {s.band?.[hover] && <span className="subtle"> ({format(s.band[hover]![0])}–{format(s.band[hover]![1])})</span>}
                <span className="subtle"> {s.name}</span>
              </div>
            ))}
          </div>
        )}
      </div>
      <TableView caption={title} head={['', ...series.flatMap((s) => (s.band ? [s.name, `${s.name} range`] : [s.name]))]}
        rows={x.map((label, i) => [label, ...series.flatMap((s) => {
          const v = s.values[i] == null ? '—' : format(s.values[i]!)
          return s.band ? [v, s.band[i] ? `${format(s.band[i]![0])}–${format(s.band[i]![1])}` : '—'] : [v]
        })])} />
    </figure>
  )
}

/** Vertical columns from a zero baseline (counts per category). Single series: the title names it. */
export function ColumnChart({ title, labels, values, tone = 'estimate', format = fmtDefault, height = 180, valueName = 'Value', highlight, onSelect, selected, integer }: {
  title: string; labels: string[]; values: number[]; tone?: SeriesTone; format?: (v: number) => string; height?: number; valueName?: string
  highlight?: (i: number) => string | null
  /** Called with a column's index when it is clicked or chosen with Enter (drill-down). */
  onSelect?: (index: number) => void; selected?: number | null
  /** Values are whole counts: the axis shows whole numbers only. */
  integer?: boolean
}) {
  const [ref, width] = useWidth<HTMLDivElement>()
  const [hover, setHover] = useState<number | null>(null)
  const id = useId()
  const pad = { l: 44, r: 8, t: 12, b: 28 }
  const iw = Math.max(10, width - pad.l - pad.r)
  const ih = height - pad.t - pad.b
  const ticks = integer ? niceTicks(Math.max(4, ...values)).filter((t) => Number.isInteger(t)) : niceTicks(Math.max(1, ...values))
  const top = ticks[ticks.length - 1]
  const slot = iw / Math.max(1, labels.length)
  const bw = Math.max(2, Math.min(24, slot - 2))
  const every = Math.max(1, Math.ceil(labels.length / Math.max(2, Math.floor(iw / 56))))
  const col = (i: number) => {
    const h = (values[i] / top) * ih
    const x = pad.l + i * slot + (slot - bw) / 2
    const y = pad.t + ih - h
    const r = Math.min(4, bw / 2, h)
    return h <= 0 ? '' : `M${x},${pad.t + ih}V${y + r}Q${x},${y} ${x + r},${y}H${x + bw - r}Q${x + bw},${y} ${x + bw},${y + r}V${pad.t + ih}Z`
  }
  return (
    <figure className="chart" aria-labelledby={`${id}-t`}>
      <figcaption id={`${id}-t`} className="chart-title">{title}</figcaption>
      <div className="chart-frame" ref={ref}>
        <svg width={width} height={height} role="group" aria-label={`${title}. A table view follows.`} onPointerLeave={() => setHover(null)}>
          {ticks.map((t) => (
            <g key={t}>
              <line className="grid" x1={pad.l} x2={pad.l + iw} y1={pad.t + ih - (t / top) * ih} y2={pad.t + ih - (t / top) * ih} />
              <text className="axis" x={pad.l - 6} y={pad.t + ih - (t / top) * ih} dy="0.32em" textAnchor="end">{format(t)}</text>
            </g>
          ))}
          {values.map((_, i) => <path key={i} className={`col tone-${tone}${hover === i || selected === i ? ' is-hover' : ''}`} d={col(i)} />)}
          {labels.map((l, i) => (i % every === 0 || i === labels.length - 1) && (
            <text key={i} className="axis" x={pad.l + i * slot + slot / 2} y={height - 8} textAnchor="middle">{l}</text>
          ))}
          {values.map((v, i) => (
            <rect key={`hit-${i}`} role={onSelect ? 'button' : 'img'} className={onSelect ? 'hit is-selectable' : 'hit'} x={pad.l + i * slot} y={pad.t} width={slot} height={ih} tabIndex={0}
              aria-label={`${labels[i]}: ${format(v)} ${valueName}${onSelect ? '. Show the records behind it' : ''}`} aria-pressed={onSelect ? selected === i : undefined}
              onClick={onSelect ? () => onSelect(i) : undefined}
              onKeyDown={onSelect ? (e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); onSelect(i) } } : undefined} onPointerEnter={() => setHover(i)} onFocus={() => setHover(i)} onBlur={() => setHover(null)} />
          ))}
        </svg>
        {hover != null && (
          <div className="chart-tip" role="status" style={{ left: Math.min(pad.l + hover * slot + slot, width - 190), top: pad.t }}>
            <div className="tip-head">{labels[hover]}</div>
            <div className="tip-row"><strong>{format(values[hover])}</strong><span className="subtle"> {valueName}</span></div>
            {highlight?.(hover) && <div className="tip-row subtle">{highlight(hover)}</div>}
          </div>
        )}
      </div>
      <TableView caption={title} head={['', valueName]} rows={labels.map((l, i) => [l, format(values[i])])} />
    </figure>
  )
}

/** One row per scenario: a line from P50 to P95 with a dot at P50 and a tick at P85, against an optional deadline. */
export function RangeRows({ title, rows, deadline, format }: {
  title: string; rows: { name: string; p50: number; p85: number; p95: number; detail?: string }[]; deadline?: { value: number; label: string } | null
  format: (weeks: number) => string
}) {
  const [ref, width] = useWidth<HTMLDivElement>()
  const [hover, setHover] = useState<number | null>(null)
  const id = useId()
  const labelW = Math.min(180, Math.max(110, width * 0.3))
  const pad = { l: labelW, r: 24, t: 8, b: 26 }
  const rowH = 34
  const height = pad.t + pad.b + rows.length * rowH
  const iw = Math.max(10, width - pad.l - pad.r)
  const ticks = niceTicks(Math.max(1, deadline?.value ?? 0, ...rows.map((r) => r.p95)))
  const top = ticks[ticks.length - 1]
  const px = (v: number) => pad.l + (v / top) * iw
  return (
    <figure className="chart" aria-labelledby={`${id}-t`}>
      <figcaption id={`${id}-t`} className="chart-title">{title}</figcaption>
      <Legend items={[{ name: 'Likely (P50)', tone: 'estimate', shape: 'dot' }, { name: 'Safe (P85)', tone: 'estimate', shape: 'tick' }, { name: 'Range to worst case (P95)', tone: 'estimate' }]} />
      <div className="chart-frame" ref={ref}>
        <svg width={width} height={height} role="group" aria-label={`${title}. A table view follows.`} onPointerLeave={() => setHover(null)}>
          {ticks.map((t) => (
            <g key={t}>
              <line className="grid" x1={px(t)} x2={px(t)} y1={pad.t} y2={height - pad.b} />
              <text className="axis" x={px(t)} y={height - 8} textAnchor="middle">{t}</text>
            </g>
          ))}
          <text className="axis" x={pad.l - 8} y={height - 8} textAnchor="end">weeks from now</text>
          {deadline && (
            <g>
              <line className="ref" x1={px(deadline.value)} x2={px(deadline.value)} y1={pad.t} y2={height - pad.b} />
              <text className="axis ref-label" x={px(deadline.value) + (px(deadline.value) > width - 130 ? -4 : 4)} y={pad.t + 10} textAnchor={px(deadline.value) > width - 130 ? 'end' : 'start'}>{deadline.label}</text>
            </g>
          )}
          {rows.map((r, i) => {
            const cy = pad.t + i * rowH + rowH / 2
            return (
              <g key={r.name} className={hover === i ? 'is-hover' : undefined}>
                <text className="row-label" x={pad.l - 8} y={cy} dy="0.32em" textAnchor="end">{r.name.length > 26 ? `${r.name.slice(0, 25)}…` : r.name}</text>
                <line className="line tone-estimate" x1={px(r.p50)} x2={px(r.p95)} y1={cy} y2={cy} />
                <line className="tick tone-estimate" x1={px(r.p85)} x2={px(r.p85)} y1={cy - 7} y2={cy + 7} />
                <circle className="dot tone-estimate" cx={px(r.p50)} cy={cy} r={5} />
                <rect role="img" className="hit" x={0} y={cy - rowH / 2} width={width} height={rowH} tabIndex={0}
                  aria-label={`${r.name}: likely ${format(r.p50)}, safe ${format(r.p85)}, worst case ${format(r.p95)}`}
                  onPointerEnter={() => setHover(i)} onFocus={() => setHover(i)} onBlur={() => setHover(null)} />
              </g>
            )
          })}
        </svg>
        {hover != null && (
          <div className="chart-tip" role="status" style={{ left: Math.min(px(rows[hover].p85) + 12, width - 210), top: pad.t + hover * rowH + rowH }}>
            <div className="tip-head">{rows[hover].name}</div>
            <div className="tip-row"><strong>{format(rows[hover].p50)}</strong><span className="subtle"> likely</span></div>
            <div className="tip-row"><strong>{format(rows[hover].p85)}</strong><span className="subtle"> safe (85%)</span></div>
            <div className="tip-row"><strong>{format(rows[hover].p95)}</strong><span className="subtle"> worst case (95%)</span></div>
            {rows[hover].detail && <div className="tip-row subtle">{rows[hover].detail}</div>}
          </div>
        )}
      </div>
      <TableView caption={title} head={['Scenario', 'Likely (P50)', 'Safe (P85)', 'Worst case (P95)']} rows={rows.map((r) => [r.name, format(r.p50), format(r.p85), format(r.p95)])} />
    </figure>
  )
}

/**
 * Small horizontal meter for a probability (0–1). Fill carries severity; the track is a lighter step of the same hue.
 * `goodWhenHigh` for chances of success (on time), otherwise for risks (missing a date).
 */
export function ProbabilityMeter({ value, label, goodWhenHigh = false }: { value: number; label: string; goodWhenHigh?: boolean }) {
  const risk = goodWhenHigh ? 1 - value : value
  const tone = risk >= 0.6 ? 'danger' : risk >= 0.35 ? 'warn' : 'ok'
  return (
    <span className="prob-meter" role="img" aria-label={`${label}: ${Math.round(value * 100)}%`}>
      <span className={`prob-track prob-${tone}`}><span className="prob-fill" style={{ width: `${Math.max(2, value * 100)}%` }} /></span>
      <span className="prob-value" aria-hidden>{Math.round(value * 100)}%</span>
    </span>
  )
}

/** Keeps the previous render visible at reduced opacity while refetching (no layout jump). */
export function Refetching({ active, children }: { active: boolean; children: ReactNode }) {
  return <div className={active ? 'is-refetching' : undefined} aria-busy={active || undefined}>{children}</div>
}
