import { useEffect, useMemo, useState } from 'react'
import { NavLink, Outlet } from 'react-router'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { useForm } from 'react-hook-form'
import { zodResolver } from '@hookform/resolvers/zod'
import { z } from 'zod'
import { Save } from 'lucide-react'
import { api } from '../../../lib/api'
import { useAuth, useCan } from '../../../lib/auth'
import { dateTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import { Permission, type Organization, type UserDto } from '../../../lib/types'
import { Badge, Button, Callout, ErrorState, Field, Input, Select, SkeletonRows, applyServerErrors } from '../../../components/ui'
import { PageHeader } from '../OverviewPage'
import { INDUSTRIES, SIZES, timeZones } from '../OnboardingPage'

export function SettingsLayout() {
  useEffect(() => { document.title = 'Settings · PRUDENCE' }, [])
  return (
    <div className="page-inner">
      <PageHeader eyebrow="Settings" title="Settings" />
      <nav className="tabs-list" aria-label="Settings sections">
        <NavLink to="/app/settings/organization" className={({ isActive }) => `tab ${isActive ? 'active' : ''}`}>Organization</NavLink>
        <NavLink to="/app/settings/profile" className={({ isActive }) => `tab ${isActive ? 'active' : ''}`}>Profile &amp; security</NavLink>
      </nav>
      <div className="tab-panel"><Outlet /></div>
    </div>
  )
}

const orgSchema = z.object({
  name: z.string().trim().min(2, 'Use at least 2 characters.').max(160),
  industry: z.string(),
  size: z.string(),
  timeZone: z.string().min(1),
  workdayStart: z.string().regex(/^\d{2}:\d{2}$/, 'Use HH:mm.'),
  workdayEnd: z.string().regex(/^\d{2}:\d{2}$/, 'Use HH:mm.'),
}).refine((v) => v.workdayEnd > v.workdayStart, { path: ['workdayEnd'], message: 'The workday must end after it starts.' })
type OrgForm = z.infer<typeof orgSchema>

export function OrganizationSettingsPage() {
  const canManage = useCan(Permission.OrganizationManage)
  const session = useAuth((s) => s.session)!
  const setSession = useAuth((s) => s.setSession)
  const qc = useQueryClient()
  const zones = useMemo(timeZones, [])
  const q = useQuery({ queryKey: ['organization'], queryFn: () => api<Organization>('/api/organization') })
  const { register, handleSubmit, reset, setError, formState: { errors, isSubmitting, isDirty } } = useForm<OrgForm>({ resolver: zodResolver(orgSchema) })
  useEffect(() => {
    if (q.data) reset({ name: q.data.name, industry: q.data.industry ?? '', size: q.data.size ?? '', timeZone: q.data.timeZone, workdayStart: q.data.workdayStart, workdayEnd: q.data.workdayEnd })
  }, [q.data, reset])

  if (q.isPending) return <div className="panel"><SkeletonRows rows={6} /></div>
  if (q.isError) return <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>

  const save = async (v: OrgForm) => {
    try {
      const o = await api<Organization>('/api/organization', { method: 'PUT', body: v })
      qc.setQueryData(['organization'], o)
      qc.invalidateQueries({ queryKey: ['overview'] })
      setSession({ ...session, organization: { ...session.organization, name: o.name } })
      reset(v)
      toast.ok('Organization settings saved.')
    } catch (e) { const m = applyServerErrors(e, setError as never); if (m) toast.error(m) }
  }

  return (
    <div className="grid-2 grid-2-wide">
      <section className="panel">
        <div className="panel-head"><h2 className="panel-title">Organization profile</h2>{!canManage && <Badge>Read only</Badge>}</div>
        <form className="form-grid panel-body" onSubmit={handleSubmit(save)} noValidate>
          <fieldset disabled={!canManage} className="form-grid" style={{ border: 0, padding: 0, margin: 0 }}>
            <Field label="Name" htmlFor="org-name" error={errors.name?.message}><Input id="org-name" invalid={!!errors.name} {...register('name')} /></Field>
            <div className="form-row">
              <Field label="Industry" htmlFor="org-industry"><Select id="org-industry" {...register('industry')}><option value="">Not specified</option>{INDUSTRIES.map((x) => <option key={x}>{x}</option>)}</Select></Field>
              <Field label="Size" htmlFor="org-size"><Select id="org-size" {...register('size')}><option value="">Not specified</option>{SIZES.map((x) => <option key={x}>{x}</option>)}</Select></Field>
            </div>
            <Field label="Time zone" htmlFor="org-tz"><Select id="org-tz" {...register('timeZone')}>{zones.map((z) => <option key={z}>{z}</option>)}</Select></Field>
            <div className="form-row">
              <Field label="Workday starts" htmlFor="org-ws" error={errors.workdayStart?.message}><Input id="org-ws" type="time" {...register('workdayStart')} /></Field>
              <Field label="Workday ends" htmlFor="org-we" error={errors.workdayEnd?.message}><Input id="org-we" type="time" {...register('workdayEnd')} /></Field>
            </div>
          </fieldset>
          {canManage && <div className="form-actions"><Button type="submit" variant="primary" loading={isSubmitting} disabled={!isDirty}><Save />Save changes</Button></div>}
        </form>
      </section>
      <section className="panel">
        <div className="panel-head"><h2 className="panel-title">Details</h2></div>
        <dl className="kv panel-body">
          <div><dt>Workspace slug</dt><dd className="mono">{q.data.slug}</dd></div>
          <div><dt>Data origin</dt><dd>{q.data.origin === 'Demo' ? <Badge tone="demo">Demo data</Badge> : <Badge tone="ok">Live</Badge>}</dd></div>
          <div><dt>Created</dt><dd>{dateTime(q.data.createdAt)}</dd></div>
          <div><dt>Setup completed</dt><dd>{q.data.onboardingCompletedAt ? dateTime(q.data.onboardingCompletedAt) : 'Not yet'}</dd></div>
          <div><dt>Focus areas</dt><dd>{q.data.focusAreas.length ? q.data.focusAreas.join(', ') : '—'}</dd></div>
        </dl>
      </section>
    </div>
  )
}

const profileSchema = z.object({ displayName: z.string().trim().min(2, 'Use at least 2 characters.').max(120) })
const passwordSchema = z.object({
  currentPassword: z.string().min(1, 'Enter your current password.'),
  newPassword: z.string().min(10, 'Use at least 10 characters.').max(128).refine((p) => [/[a-z]/, /[A-Z]/, /\d/, /[^A-Za-z0-9]/].filter((r) => r.test(p)).length >= 3, 'Mix at least three of: lowercase, uppercase, digits, symbols.'),
  confirm: z.string(),
}).refine((v) => v.newPassword === v.confirm, { path: ['confirm'], message: 'Passwords do not match.' })

export function ProfileSettingsPage() {
  const session = useAuth((s) => s.session)!
  const setSession = useAuth((s) => s.setSession)
  const [pwDone, setPwDone] = useState(false)
  const p = useForm<z.infer<typeof profileSchema>>({ resolver: zodResolver(profileSchema), defaultValues: { displayName: session.user.displayName } })
  const pw = useForm<z.infer<typeof passwordSchema>>({ resolver: zodResolver(passwordSchema) })

  const saveProfile = async (v: z.infer<typeof profileSchema>) => {
    try {
      const u = await api<UserDto>('/api/me/profile', { method: 'PUT', body: v })
      setSession({ ...session, user: u })
      p.reset(v)
      toast.ok('Profile updated.')
    } catch (e) { const m = applyServerErrors(e, p.setError as never); if (m) toast.error(m) }
  }
  const changePassword = async ({ confirm: _c, ...v }: z.infer<typeof passwordSchema>) => {
    try {
      await api('/api/me/password', { method: 'POST', body: v })
      pw.reset({ currentPassword: '', newPassword: '', confirm: '' })
      setPwDone(true)
      toast.ok('Password changed.')
    } catch (e) { const m = applyServerErrors(e, pw.setError as never); if (m) toast.error(m) }
  }

  return (
    <div className="grid-2">
      <section className="panel">
        <div className="panel-head"><h2 className="panel-title">Profile</h2></div>
        <form className="form-grid panel-body" onSubmit={p.handleSubmit(saveProfile)} noValidate>
          <Field label="Display name" htmlFor="displayName" error={p.formState.errors.displayName?.message}><Input id="displayName" invalid={!!p.formState.errors.displayName} {...p.register('displayName')} /></Field>
          <Field label="Email" htmlFor="me-email" hint="Email changes are not supported yet."><Input id="me-email" value={session.user.email} readOnly disabled /></Field>
          <div className="form-actions"><Button type="submit" variant="primary" loading={p.formState.isSubmitting} disabled={!p.formState.isDirty}><Save />Save</Button></div>
        </form>
      </section>
      <section className="panel">
        <div className="panel-head"><h2 className="panel-title">Password</h2></div>
        <form className="form-grid panel-body" onSubmit={pw.handleSubmit(changePassword)} noValidate>
          {pwDone && <Callout tone="ok">Password changed. Your other sessions were signed out.</Callout>}
          <Field label="Current password" htmlFor="currentPassword" error={pw.formState.errors.currentPassword?.message}><Input id="currentPassword" type="password" autoComplete="current-password" {...pw.register('currentPassword')} /></Field>
          <Field label="New password" htmlFor="newPassword" error={pw.formState.errors.newPassword?.message}><Input id="newPassword" type="password" autoComplete="new-password" {...pw.register('newPassword')} /></Field>
          <Field label="Confirm new password" htmlFor="confirm" error={pw.formState.errors.confirm?.message}><Input id="confirm" type="password" autoComplete="new-password" {...pw.register('confirm')} /></Field>
          <div className="form-actions"><Button type="submit" loading={pw.formState.isSubmitting}>Change password</Button></div>
        </form>
      </section>
    </div>
  )
}
