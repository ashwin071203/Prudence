import { useEffect, useMemo, useState, type ReactNode } from 'react'
import { Link, Navigate, useLocation, useNavigate, useParams } from 'react-router'
import { useForm } from 'react-hook-form'
import { zodResolver } from '@hookform/resolvers/zod'
import { z } from 'zod'
import { useQuery } from '@tanstack/react-query'
import { ArrowRight, Eye, EyeOff, MailCheck } from 'lucide-react'
import { Wordmark } from '../brand/Wordmark'
import { api, ApiError } from '../lib/api'
import { useAuth } from '../lib/auth'
import type { InvitationPreview, Session } from '../lib/types'
import { Button, Callout, ErrorState, Field, Input, RoleBadge, SkeletonRows, applyServerErrors } from '../components/ui'

function AuthLayout({ title, lede, children, aside }: { title: ReactNode; lede: ReactNode; children: ReactNode; aside?: ReactNode }) {
  return (
    <div className="auth">
      <aside className="auth-aside">
        <Link to="/" aria-label="PRUDENCE home"><Wordmark tone="light" /></Link>
        <div className="auth-aside-body">
          {aside ?? (
            <>
              <p className="display auth-quote">“Prudence is the ability to govern and discipline oneself by the use of reason.”</p>
              <p className="auth-quote-sub">PRUDENCE brings that discipline to organizations: evidence before conclusions, approval before action.</p>
            </>
          )}
        </div>
        <ul className="auth-points mono">
          <li>Tenant-isolated by construction</li>
          <li>Every consequential action requires approval</li>
          <li>Complete, append-only audit trail</li>
        </ul>
      </aside>
      <main className="auth-main" id="main">
        <div className="auth-card">
          <h1 className="display auth-title">{title}</h1>
          <p className="auth-lede">{lede}</p>
          {children}
        </div>
      </main>
    </div>
  )
}

function PasswordInput(props: React.InputHTMLAttributes<HTMLInputElement> & { invalid?: boolean }) {
  const [show, setShow] = useState(false)
  return (
    <div className="pw">
      <Input {...props} type={show ? 'text' : 'password'} />
      <button type="button" className="pw-toggle" onClick={() => setShow((s) => !s)} aria-label={show ? 'Hide password' : 'Show password'}>
        {show ? <EyeOff size={16} /> : <Eye size={16} />}
      </button>
    </div>
  )
}

const passwordRule = z.string().min(10, 'Use at least 10 characters.').max(128).refine(
  (p) => [/[a-z]/, /[A-Z]/, /\d/, /[^A-Za-z0-9]/].filter((r) => r.test(p)).length >= 3,
  'Mix at least three of: lowercase, uppercase, digits, symbols.',
)

/** True only if the visitor was already signed in when the page opened — not after they sign in here. */
function useRedirectIfAuthed() {
  const [initial] = useState(() => useAuth.getState().status)
  const status = useAuth((s) => s.status)
  const [wasAnonymous, setWasAnonymous] = useState(initial !== 'authenticated')
  useEffect(() => { if (status === 'anonymous') setWasAnonymous(true) }, [status])
  return status === 'authenticated' && !wasAnonymous
}

// ---------------- Sign in ----------------
const signInSchema = z.object({ email: z.string().trim().email('Enter a valid email address.'), password: z.string().min(1, 'Enter your password.') })
type SignInForm = z.infer<typeof signInSchema>

export function SignInPage() {
  const nav = useNavigate()
  const loc = useLocation()
  const setSession = useAuth((s) => s.setSession)
  const [formError, setFormError] = useState<string | null>(null)
  const { register, handleSubmit, setError, formState: { errors, isSubmitting } } = useForm<SignInForm>({ resolver: zodResolver(signInSchema) })
  useEffect(() => { document.title = 'Sign in · PRUDENCE' }, [])
  if (useRedirectIfAuthed()) return <Navigate to="/app" replace />

  const onSubmit = async (v: SignInForm) => {
    setFormError(null)
    try {
      const s = await api<Session>('/api/auth/login', { method: 'POST', body: v, anonymous: true })
      setSession(s)
      const from = (loc.state as { from?: string } | null)?.from
      nav(from && from.startsWith('/app') ? from : '/app', { replace: true })
    } catch (e) {
      setFormError(applyServerErrors(e, setError as never))
    }
  }

  return (
    <AuthLayout title={<>Welcome <em>back.</em></>} lede="Sign in to your organization's intelligence workspace.">
      <form className="form-grid" onSubmit={handleSubmit(onSubmit)} noValidate>
        {formError && <Callout tone="wine">{formError}</Callout>}
        <Field label="Work email" htmlFor="email" error={errors.email?.message}>
          <Input id="email" type="email" autoComplete="email" autoFocus invalid={!!errors.email} {...register('email')} />
        </Field>
        <Field label="Password" htmlFor="password" error={errors.password?.message}>
          <PasswordInput id="password" autoComplete="current-password" invalid={!!errors.password} {...register('password')} />
        </Field>
        <Button type="submit" variant="primary" size="lg" loading={isSubmitting}>Sign in <ArrowRight /></Button>
        <p className="auth-switch">New to PRUDENCE? <Link to="/create">Create an organization</Link></p>
      </form>
    </AuthLayout>
  )
}

// ---------------- Create organization ----------------
const createSchema = z.object({
  organizationName: z.string().trim().min(2, 'Use at least 2 characters.').max(160),
  displayName: z.string().trim().min(2, 'Use at least 2 characters.').max(120),
  email: z.string().trim().email('Enter a valid email address.'),
  password: passwordRule,
  acknowledge: z.literal(true, { message: 'Please confirm to continue.' }),
})
type CreateForm = z.infer<typeof createSchema>

function strength(p: string) {
  let s = 0
  if (p.length >= 10) s++
  if (p.length >= 14) s++
  s += [/[a-z]/, /[A-Z]/, /\d/, /[^A-Za-z0-9]/].filter((r) => r.test(p)).length >= 3 ? 1 : 0
  if (p.length >= 18) s++
  return s
}

export function CreateOrganizationPage() {
  const nav = useNavigate()
  const setSession = useAuth((s) => s.setSession)
  const [formError, setFormError] = useState<string | null>(null)
  const timeZone = useMemo(() => Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC', [])
  const { register, handleSubmit, setError, watch, formState: { errors, isSubmitting } } = useForm<CreateForm>({ resolver: zodResolver(createSchema) })
  const pw = watch('password') ?? ''
  const st = strength(pw)
  useEffect(() => { document.title = 'Create organization · PRUDENCE' }, [])
  if (useRedirectIfAuthed()) return <Navigate to="/app" replace />

  const onSubmit = async ({ acknowledge: _ack, ...v }: CreateForm) => {
    setFormError(null)
    try {
      const s = await api<Session>('/api/auth/register', { method: 'POST', body: { ...v, timeZone }, anonymous: true })
      setSession(s)
      nav('/app/onboarding', { replace: true })
    } catch (e) {
      if (e instanceof ApiError && e.status === 409) setError('email', { message: e.detail ?? 'Account exists.' })
      else setFormError(applyServerErrors(e, setError as never))
    }
  }

  return (
    <AuthLayout
      title={<>Create your <em>organization.</em></>}
      lede="You will be its first owner. Invite colleagues and connect applications after setup."
      aside={
        <ol className="auth-steps">
          <li className="is-on"><span className="mono">01</span>Create the organization</li>
          <li><span className="mono">02</span>Describe how you work</li>
          <li><span className="mono">03</span>Invite your team</li>
          <li><span className="mono">04</span>Connect applications</li>
        </ol>
      }>
      <form className="form-grid" onSubmit={handleSubmit(onSubmit)} noValidate>
        {formError && <Callout tone="wine">{formError}</Callout>}
        <Field label="Organization name" htmlFor="organizationName" error={errors.organizationName?.message}>
          <Input id="organizationName" autoFocus autoComplete="organization" invalid={!!errors.organizationName} {...register('organizationName')} />
        </Field>
        <div className="form-row">
          <Field label="Your name" htmlFor="displayName" error={errors.displayName?.message}>
            <Input id="displayName" autoComplete="name" invalid={!!errors.displayName} {...register('displayName')} />
          </Field>
          <Field label="Work email" htmlFor="email" error={errors.email?.message}>
            <Input id="email" type="email" autoComplete="email" invalid={!!errors.email} {...register('email')} />
          </Field>
        </div>
        <Field label="Password" htmlFor="password" error={errors.password?.message} hint="10+ characters, mixing at least three of lowercase, uppercase, digits and symbols.">
          <PasswordInput id="password" autoComplete="new-password" invalid={!!errors.password} {...register('password')} />
        </Field>
        <div className="pw-meter" aria-hidden><span data-on={st >= 1} /><span data-on={st >= 2} /><span data-on={st >= 3} /><span data-on={st >= 4} /></div>
        <label className="check-tile" style={{ padding: 12 }}>
          <input type="checkbox" {...register('acknowledge')} />
          <span className="field-hint" style={{ color: 'var(--ash-700)' }}>
            I understand that PRUDENCE only processes data from applications I explicitly connect and authorize.
            {errors.acknowledge && <span className="field-error" role="alert" style={{ marginTop: 4 }}>{errors.acknowledge.message}</span>}
          </span>
        </label>
        <p className="field-hint">Time zone detected: <span className="mono">{timeZone}</span> — you can change it in settings.</p>
        <Button type="submit" variant="primary" size="lg" loading={isSubmitting}>Create organization <ArrowRight /></Button>
        <p className="auth-switch">Already have an account? <Link to="/sign-in">Sign in</Link></p>
      </form>
    </AuthLayout>
  )
}

// ---------------- Accept invitation ----------------
const acceptNewSchema = z.object({ displayName: z.string().trim().min(2, 'Use at least 2 characters.').max(120), password: passwordRule })
const acceptExistingSchema = z.object({ displayName: z.string().optional(), password: z.string().min(1, 'Enter your password.') })
type AcceptForm = { displayName?: string; password: string }

export function AcceptInvitationPage() {
  const { token = '' } = useParams()
  const nav = useNavigate()
  const setSession = useAuth((s) => s.setSession)
  const [formError, setFormError] = useState<string | null>(null)
  const preview = useQuery({
    queryKey: ['invitation', token],
    queryFn: () => api<InvitationPreview>(`/api/auth/invitations/${encodeURIComponent(token)}`, { anonymous: true }),
    retry: 0,
  })
  const existing = preview.data?.accountExists ?? false
  const { register, handleSubmit, setError, formState: { errors, isSubmitting } } = useForm<AcceptForm>({
    resolver: zodResolver(existing ? acceptExistingSchema : acceptNewSchema) as never,
  })
  useEffect(() => { document.title = 'Accept invitation · PRUDENCE' }, [])

  const onSubmit = async (v: AcceptForm) => {
    setFormError(null)
    try {
      const s = await api<Session>('/api/auth/invitations/accept', { method: 'POST', body: { token, ...v }, anonymous: true })
      setSession(s)
      nav('/app', { replace: true })
    } catch (e) {
      if (e instanceof ApiError && e.status === 401) setError('password', { message: e.detail ?? 'Incorrect password.' })
      else setFormError(applyServerErrors(e, setError as never))
    }
  }

  if (preview.isPending) return <AuthLayout title="Checking invitation…" lede=""><SkeletonRows rows={3} /></AuthLayout>
  if (preview.isError) {
    return (
      <AuthLayout title={<>This invitation is <em>unavailable.</em></>} lede="">
        <ErrorState error={preview.error} />
        <p className="auth-switch">Ask the person who invited you for a new link, or <Link to="/sign-in">sign in</Link>.</p>
      </AuthLayout>
    )
  }
  const inv = preview.data
  return (
    <AuthLayout title={<>Join <em>{inv.organizationName}.</em></>} lede={<>You have been invited as <RoleBadge role={inv.role} /> with <span className="mono">{inv.email}</span>.</>}>
      <form className="form-grid" onSubmit={handleSubmit(onSubmit)} noValidate>
        {formError && <Callout tone="wine">{formError}</Callout>}
        {existing ? (
          <Callout icon={<MailCheck aria-hidden />}>You already have a PRUDENCE account. Confirm your password to add this organization to it.</Callout>
        ) : (
          <Field label="Your name" htmlFor="displayName" error={errors.displayName?.message}>
            <Input id="displayName" autoFocus autoComplete="name" invalid={!!errors.displayName} {...register('displayName')} />
          </Field>
        )}
        <Field label={existing ? 'Password' : 'Choose a password'} htmlFor="password" error={errors.password?.message}
          hint={existing ? undefined : '10+ characters, mixing at least three of lowercase, uppercase, digits and symbols.'}>
          <PasswordInput id="password" autoComplete={existing ? 'current-password' : 'new-password'} invalid={!!errors.password} {...register('password')} />
        </Field>
        <Button type="submit" variant="primary" size="lg" loading={isSubmitting}>Accept and continue <ArrowRight /></Button>
      </form>
    </AuthLayout>
  )
}
