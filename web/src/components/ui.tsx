import { forwardRef, type ButtonHTMLAttributes, type InputHTMLAttributes, type ReactNode, type SelectHTMLAttributes, type TextareaHTMLAttributes } from 'react'
import * as RDialog from '@radix-ui/react-dialog'
import * as RTooltip from '@radix-ui/react-tooltip'
import { CircleAlert, CircleCheck, Info, Loader2, Lock, RefreshCw, WifiOff, X } from 'lucide-react'
import { ApiError } from '../lib/api'
import { useToasts } from '../lib/toast'
import { initials } from '../lib/format'
import type { Role } from '../lib/types'

type BtnProps = ButtonHTMLAttributes<HTMLButtonElement> & {
  variant?: 'default' | 'primary' | 'dark' | 'ghost' | 'danger'
  size?: 'sm' | 'md' | 'lg'
  icon?: boolean
  loading?: boolean
}

export const Button = forwardRef<HTMLButtonElement, BtnProps>(function Button(
  { variant = 'default', size = 'md', icon, loading, className = '', children, disabled, ...rest }, ref) {
  const cls = ['btn', variant !== 'default' && `btn-${variant}`, size !== 'md' && `btn-${size}`, icon && 'btn-icon', className].filter(Boolean).join(' ')
  return (
    <button ref={ref} className={cls} disabled={disabled || loading} aria-busy={loading || undefined} {...rest}>
      {loading && <Loader2 className="spin" aria-hidden />}
      {children}
    </button>
  )
})

export function Field({ label, hint, error, children, htmlFor }: { label: string; hint?: ReactNode; error?: string; children: ReactNode; htmlFor: string }) {
  return (
    <div className="field">
      <label className="field-label" htmlFor={htmlFor}>{label}</label>
      {children}
      {error ? <span className="field-error" role="alert" id={`${htmlFor}-error`}><CircleAlert size={13} aria-hidden />{error}</span>
        : hint ? <span className="field-hint" id={`${htmlFor}-hint`}>{hint}</span> : null}
    </div>
  )
}

export const Input = forwardRef<HTMLInputElement, InputHTMLAttributes<HTMLInputElement> & { invalid?: boolean }>(function Input({ invalid, className = '', ...rest }, ref) {
  return <input ref={ref} className={`input ${className}`} aria-invalid={invalid || undefined} aria-describedby={rest.id ? `${rest.id}-${invalid ? 'error' : 'hint'}` : undefined} {...rest} />
})

export const Select = forwardRef<HTMLSelectElement, SelectHTMLAttributes<HTMLSelectElement>>(function Select({ className = '', ...rest }, ref) {
  return <select ref={ref} className={`select ${className}`} {...rest} />
})

export const Textarea = forwardRef<HTMLTextAreaElement, TextareaHTMLAttributes<HTMLTextAreaElement>>(function Textarea({ className = '', ...rest }, ref) {
  return <textarea ref={ref} className={`textarea ${className}`} {...rest} />
})

export function Badge({ tone, children, title }: { tone?: 'wine' | 'ok' | 'warn' | 'danger' | 'info' | 'demo'; children: ReactNode; title?: string }) {
  return <span className={`badge ${tone ? `badge-${tone}` : ''}`} title={title}>{children}</span>
}

export function RoleBadge({ role }: { role: Role }) {
  const tone = role === 'Owner' ? 'wine' : role === 'Admin' ? 'info' : undefined
  return <Badge tone={tone}>{role}</Badge>
}

export function Avatar({ name, size }: { name: string; size?: 'lg' }) {
  return <span className={`avatar ${size === 'lg' ? 'avatar-lg' : ''}`} aria-hidden>{initials(name)}</span>
}

export function Skeleton({ w = '100%', h = 14, style }: { w?: number | string; h?: number | string; style?: React.CSSProperties }) {
  return <span className="skeleton" style={{ display: 'block', width: w, height: h, ...style }} aria-hidden />
}

export function SkeletonRows({ rows = 4 }: { rows?: number }) {
  return (
    <div style={{ display: 'grid', gap: 14, padding: 20 }} aria-busy="true" aria-label="Loading">
      {Array.from({ length: rows }, (_, i) => <Skeleton key={i} h={18} w={`${92 - i * 9}%`} />)}
    </div>
  )
}

export function EmptyState({ icon, title, children, action }: { icon: ReactNode; title: string; children?: ReactNode; action?: ReactNode }) {
  return (
    <div className="state">
      <div className="state-icon">{icon}</div>
      <div className="state-title">{title}</div>
      {children && <p>{children}</p>}
      {action}
    </div>
  )
}

export function PermissionDenied({ what }: { what?: string }) {
  return (
    <EmptyState icon={<Lock />} title="You don't have access to this">
      {what ?? 'Your role in this organization does not include this capability.'} Ask an owner or admin if you need it.
    </EmptyState>
  )
}

/** Uniform error rendering: network, permission, not-found and generic failures each read differently. */
export function ErrorState({ error, onRetry }: { error: unknown; onRetry?: () => void }) {
  if (error instanceof ApiError && error.isForbidden) return <PermissionDenied what={error.detail} />
  const network = error instanceof ApiError && error.isNetwork
  const title = network ? 'PRUDENCE is unreachable' : error instanceof ApiError ? error.title : 'Something went wrong'
  const detail = error instanceof ApiError ? error.detail : (error as Error)?.message
  return (
    <div className="state state-danger" role="alert">
      <div className="state-icon">{network ? <WifiOff /> : <CircleAlert />}</div>
      <div className="state-title">{title}</div>
      {detail && <p>{detail}</p>}
      {onRetry && <Button size="sm" onClick={onRetry}><RefreshCw />Try again</Button>}
    </div>
  )
}

export function Callout({ tone, icon, children }: { tone?: 'wine' | 'warn' | 'ok'; icon?: ReactNode; children: ReactNode }) {
  return <div className={`callout ${tone ? `callout-${tone}` : ''}`}>{icon ?? <Info aria-hidden />}<div>{children}</div></div>
}

export function Dialog({ open, onOpenChange, title, description, children, wide }: {
  open: boolean; onOpenChange: (o: boolean) => void; title: string; description?: string; children: ReactNode; wide?: boolean
}) {
  return (
    <RDialog.Root open={open} onOpenChange={onOpenChange}>
      <RDialog.Portal>
        <RDialog.Overlay className="overlay" />
        <RDialog.Content className={`dialog ${wide ? 'dialog-wide' : ''}`} aria-describedby={description ? undefined : undefined}>
          <div className="dialog-head">
            <div>
              <RDialog.Title className="dialog-title">{title}</RDialog.Title>
              {description ? <RDialog.Description className="dialog-desc">{description}</RDialog.Description>
                : <RDialog.Description className="sr-only">{title}</RDialog.Description>}
            </div>
            <RDialog.Close asChild><Button variant="ghost" icon size="sm" aria-label="Close"><X /></Button></RDialog.Close>
          </div>
          <div className="dialog-body">{children}</div>
        </RDialog.Content>
      </RDialog.Portal>
    </RDialog.Root>
  )
}

export function Tip({ label, children, side = 'top' }: { label: ReactNode; children: ReactNode; side?: 'top' | 'right' | 'bottom' | 'left' }) {
  return (
    <RTooltip.Root delayDuration={250}>
      <RTooltip.Trigger asChild>{children}</RTooltip.Trigger>
      <RTooltip.Portal>
        <RTooltip.Content className="tooltip" side={side} sideOffset={6}>{label}</RTooltip.Content>
      </RTooltip.Portal>
    </RTooltip.Root>
  )
}

export function Toasts() {
  const { toasts, dismiss } = useToasts()
  return (
    <div className="toasts" role="status" aria-live="polite">
      {toasts.map((t) => (
        <div key={t.id} className={`toast toast-${t.kind}`}>
          {t.kind === 'error' ? <CircleAlert aria-hidden /> : t.kind === 'ok' ? <CircleCheck aria-hidden /> : <Info aria-hidden />}
          <span>{t.message}</span>
          <button onClick={() => dismiss(t.id)} aria-label="Dismiss"><X size={14} /></button>
        </div>
      ))}
    </div>
  )
}

/** Applies server-side field errors (RFC 9457 validation problems) to a react-hook-form instance. */
export function applyServerErrors(error: unknown, setError: (name: never, e: { message: string }) => void): string | null {
  if (!(error instanceof ApiError)) return 'Something went wrong.'
  const entries = Object.entries(error.fieldErrors)
  for (const [field, msgs] of entries) setError(field as never, { message: msgs[0] })
  return entries.length ? null : (error.detail ?? error.title)
}
