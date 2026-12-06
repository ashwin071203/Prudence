import { useState } from 'react'
import { CircleAlert, CircleCheck, Eye, EyeOff, TriangleAlert } from 'lucide-react'
import { ApiError } from '../../../lib/api'
import type { CheckStatus, ConfigFieldSpec, ConnectionCheck, CredentialFieldSpec, InstallationStatus, ResourceAccess } from '../../../lib/types'
import { Badge, Field, Input } from '../../../components/ui'

/** A neutral monogram. PRUDENCE does not reproduce provider logos. */
export function Monogram({ name, size = 40 }: { name: string; size?: number }) {
  const letters = name.replace(/[^A-Za-z0-9 ]/g, '').split(/\s+/).filter(Boolean).slice(0, 2).map((w) => w[0]).join('').toUpperCase() || '?'
  let hash = 0
  for (const ch of name) hash = (hash * 31 + ch.charCodeAt(0)) >>> 0
  return <span className={`monogram monogram-${hash % 5}`} style={{ width: size, height: size, fontSize: size * 0.36 }} aria-hidden>{letters}</span>
}

export const STATUS_LABEL: Record<InstallationStatus, string> = {
  pending_authorization: 'Awaiting authorization',
  connected: 'Connected',
  error: 'Needs attention',
  disabled: 'Disabled',
}

export function StatusBadge({ status }: { status: InstallationStatus }) {
  const tone = status === 'connected' ? 'ok' : status === 'error' ? 'danger' : status === 'pending_authorization' ? 'warn' : undefined
  return <Badge tone={tone}><span className={`dot ${status === 'connected' ? 'dot-ok' : status === 'error' ? 'dot-danger' : status === 'pending_authorization' ? 'dot-warn' : 'dot-idle'}`} aria-hidden />{STATUS_LABEL[status]}</Badge>
}

export const CHECK_LABEL: Record<CheckStatus, string> = {
  ok: 'Healthy',
  auth_failed: 'Credentials rejected',
  forbidden: 'Insufficient permission',
  rate_limited: 'Rate limited',
  unreachable: 'Unreachable',
  misconfigured: 'Misconfigured',
  provider_error: 'Provider error',
}

export function AccessBadge({ access }: { access: ResourceAccess }) {
  return access === 'available' ? <Badge tone="ok">Readable</Badge> : access === 'limited' ? <Badge tone="warn">Limited</Badge> : <Badge tone="danger">Unavailable</Badge>
}

export const AVAILABILITY_LABEL = { available: 'Available', requires_configuration: 'Needs server setup', planned: 'Not built yet' } as const

/** Shows the outcome of a connection check, including provider warnings. */
export function CheckResult({ check }: { check: ConnectionCheck }) {
  return (
    <div className={`check-result ${check.ok ? 'check-result-ok' : 'check-result-fail'}`} role={check.ok ? 'status' : 'alert'}>
      {check.ok ? <CircleCheck aria-hidden /> : <CircleAlert aria-hidden />}
      <div>
        <strong>{check.ok ? 'Connection works' : CHECK_LABEL[check.status]}</strong>
        <p>{check.message}</p>
        {check.warnings?.length > 0 && (
          <ul>{check.warnings.map((w) => <li key={w}><TriangleAlert size={13} aria-hidden />{w}</li>)}</ul>
        )}
      </div>
    </div>
  )
}

/** Extracts a connection check from a 422 problem response, if the API attached one. */
export function checkFromError(error: unknown): ConnectionCheck | null {
  return error instanceof ApiError && error.problem.check ? (error.problem.check as ConnectionCheck) : null
}

type FieldSpec = (CredentialFieldSpec & { kind: 'credential' }) | (ConfigFieldSpec & { kind: 'config' })

/** Validates values against manifest fields in the browser; the server re-validates everything. */
export function validateFields(fields: FieldSpec[], values: Record<string, string>): Record<string, string> {
  const errors: Record<string, string> = {}
  for (const f of fields) {
    const name = `${f.kind === 'credential' ? 'credentials' : 'config'}.${f.key}`
    const v = (values[name] ?? '').trim()
    if (!v) { if (f.required) errors[name] = `${f.label} is required.`; continue }
    if (f.pattern) {
      try { if (!new RegExp(f.pattern).test(v)) errors[name] = f.kind === 'config' && f.help ? f.help : `This does not look like a valid ${f.label.toLowerCase()}.` } catch { /* server validates */ }
    }
    if (f.kind === 'config' && f.type === 'url' && !/^https?:\/\//i.test(v)) errors[name] = 'Enter a full URL starting with https://'
  }
  return errors
}

export function fieldSpecs(config: ConfigFieldSpec[], credentials: CredentialFieldSpec[]): FieldSpec[] {
  return [...config.map((c) => ({ ...c, kind: 'config' as const })), ...credentials.map((c) => ({ ...c, kind: 'credential' as const }))]
}

/** Splits flat form values back into the API's { config, credentials } shape. */
export function splitValues(values: Record<string, string>) {
  const config: Record<string, string> = {}
  const credentials: Record<string, string> = {}
  for (const [k, v] of Object.entries(values)) {
    if (!v.trim()) continue
    if (k.startsWith('config.')) config[k.slice(7)] = v.trim()
    else if (k.startsWith('credentials.')) credentials[k.slice(12)] = v.trim()
  }
  return { config, credentials }
}

export function DynamicFields({ fields, values, errors, onChange, idPrefix }: {
  fields: FieldSpec[]; values: Record<string, string>; errors: Record<string, string>; onChange: (name: string, value: string) => void; idPrefix: string
}) {
  return (
    <>
      {fields.map((f) => {
        const name = `${f.kind === 'credential' ? 'credentials' : 'config'}.${f.key}`
        const id = `${idPrefix}-${f.kind}-${f.key}`
        const secret = f.kind === 'credential' && f.secret
        return (
          <Field key={name} label={`${f.label}${f.required ? '' : ' (optional)'}`} htmlFor={id} error={errors[name]}
            hint={f.help ?? (secret ? 'Encrypted at rest. It is never shown again after saving.' : undefined)}>
            {f.kind === 'credential' && f.multiline
              // Multi-line secrets (e.g. a JSON configuration) are not masked while typing; they are still never shown after saving.
              ? <textarea id={id} className={`input code-editor code-editor-sm ${errors[name] ? 'is-invalid' : ''}`} value={values[name] ?? ''}
                  placeholder={f.placeholder ?? undefined} aria-invalid={!!errors[name]} autoComplete="off" spellCheck={false} rows={6}
                  onChange={(e) => onChange(name, e.target.value)} />
              : secret
              ? <SecretInput id={id} value={values[name] ?? ''} placeholder={f.placeholder ?? undefined} invalid={!!errors[name]} onChange={(v) => onChange(name, v)} />
              : <Input id={id} value={values[name] ?? ''} placeholder={f.placeholder ?? undefined} invalid={!!errors[name]}
                  type={f.kind === 'config' && f.type === 'url' ? 'url' : 'text'} autoComplete="off" spellCheck={false}
                  onChange={(e) => onChange(name, e.target.value)} />}
          </Field>
        )
      })}
    </>
  )
}

function SecretInput({ id, value, placeholder, invalid, onChange }: { id: string; value: string; placeholder?: string; invalid: boolean; onChange: (v: string) => void }) {
  const [shown, setShown] = useState(false)
  return (
    <div className="pw">
      <Input id={id} type={shown ? 'text' : 'password'} value={value} placeholder={placeholder} invalid={invalid}
        autoComplete="off" spellCheck={false} data-1p-ignore onChange={(e) => onChange(e.target.value)} />
      <button type="button" className="pw-toggle" onClick={() => setShown((s) => !s)} aria-label={shown ? 'Hide value' : 'Show value'}>
        {shown ? <EyeOff size={15} /> : <Eye size={15} />}
      </button>
    </div>
  )
}

/** Merges server field errors (keys like "credentials.token") into a flat record. */
export function serverFieldErrors(error: unknown): Record<string, string> {
  if (!(error instanceof ApiError)) return {}
  return Object.fromEntries(Object.entries(error.fieldErrors).map(([k, v]) => [k, v[0]]))
}
