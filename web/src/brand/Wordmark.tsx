/**
 * PRUDENCE wordmark: a high-contrast serif set in small caps with an open aperture mark —
 * a ring (memory) with a wine point of focus (decision) resting on its edge.
 */
export function Mark({ size = 22, tone = 'wine' }: { size?: number; tone?: 'wine' | 'light' }) {
  const ring = tone === 'light' ? '#fffdfa' : '#5a1823'
  const dot = tone === 'light' ? '#e9bfc6' : '#8e2c3e'
  return (
    <svg width={size} height={size} viewBox="0 0 32 32" aria-hidden="true">
      <circle cx="15" cy="16" r="10.5" fill="none" stroke={ring} strokeWidth="2.2" />
      <path d="M15 5.5a10.5 10.5 0 0 1 10.5 10.5" fill="none" stroke={dot} strokeWidth="2.2" strokeLinecap="round" />
      <circle cx="15" cy="16" r="2.6" fill={ring} />
      <circle cx="25.5" cy="16" r="2.9" fill={dot} />
    </svg>
  )
}

export function Wordmark({ tone = 'wine', size = 'md' }: { tone?: 'wine' | 'light'; size?: 'sm' | 'md' | 'lg' }) {
  const fs = size === 'lg' ? '1.5rem' : size === 'sm' ? '1rem' : '1.2rem'
  const mark = size === 'lg' ? 28 : size === 'sm' ? 18 : 22
  return (
    <span className="wordmark" style={{ fontSize: fs, color: tone === 'light' ? 'var(--paper)' : 'var(--ink)' }}>
      <Mark size={mark} tone={tone} />
      <span className="wordmark-text">Prudence</span>
    </span>
  )
}
