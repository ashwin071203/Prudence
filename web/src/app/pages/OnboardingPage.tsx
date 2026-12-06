import { useEffect, useMemo, useState } from 'react'
import { Navigate, useNavigate } from 'react-router'
import { useForm } from 'react-hook-form'
import { zodResolver } from '@hookform/resolvers/zod'
import { z } from 'zod'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { AnimatePresence, motion } from 'motion/react'
import { ArrowLeft, ArrowRight, Check } from 'lucide-react'
import { api } from '../../lib/api'
import { useAuth, useCan } from '../../lib/auth'
import { toast } from '../../lib/toast'
import { Permission, type Organization } from '../../lib/types'
import { Button, Callout, ErrorState, Field, Input, Select, SkeletonRows, applyServerErrors } from '../../components/ui'
import { InviteForm } from './admin/InviteForm'

export const INDUSTRIES = ['Software & SaaS', 'Agency & services', 'E-commerce & retail', 'Financial services', 'Healthcare', 'Manufacturing', 'Education', 'Public sector', 'Non-profit', 'Other']
export const SIZES = ['1–10', '11–50', '51–200', '201–1,000', '1,001–5,000', '5,000+']
const FOCUS = [
  { key: 'delivery', label: 'Project delivery', d: 'Deadlines, dependencies, blockers and delivery risk.' },
  { key: 'engineering', label: 'Engineering', d: 'Repositories, pull requests, reviews and deployments.' },
  { key: 'operations', label: 'Operations', d: 'Workflows, bottlenecks and recurring delays.' },
  { key: 'customers', label: 'Customers', d: 'Feedback, support volume and churn signals.' },
  { key: 'finance', label: 'Finance', d: 'Accessible costs and spending patterns.' },
  { key: 'workforce', label: 'Workforce capacity', d: 'Aggregate team capacity — never individual surveillance.' },
  { key: 'risk', label: 'Risk & compliance', d: 'Emerging risks, policy monitoring and evidence.' },
]
const CONNECTORS = [['github', 'GitHub'], ['jira', 'Jira Cloud'], ['slack', 'Slack'], ['notion', 'Notion'], ['google-drive', 'Google Drive'], ['google-calendar', 'Google Calendar']] as const

export function timeZones(): string[] {
  try { return (Intl as unknown as { supportedValuesOf(k: string): string[] }).supportedValuesOf('timeZone') } catch { return ['UTC'] }
}

const profileSchema = z.object({
  name: z.string().trim().min(2, 'Use at least 2 characters.').max(160),
  industry: z.string().min(1, 'Choose an industry.'),
  size: z.string().min(1, 'Choose a size.'),
  timeZone: z.string().min(1),
  workdayStart: z.string().regex(/^\d{2}:\d{2}$/, 'Use HH:mm.'),
  workdayEnd: z.string().regex(/^\d{2}:\d{2}$/, 'Use HH:mm.'),
}).refine((v) => v.workdayEnd > v.workdayStart, { path: ['workdayEnd'], message: 'The workday must end after it starts.' })
type Profile = z.infer<typeof profileSchema>

const STEPS = ['Profile', 'Focus', 'Team', 'Applications']

export function OnboardingPage() {
  const canManage = useCan(Permission.OrganizationManage)
  const session = useAuth((s) => s.session)!
  const setSession = useAuth((s) => s.setSession)
  const nav = useNavigate()
  const qc = useQueryClient()
  const [step, setStep] = useState(0)
  const [focus, setFocus] = useState<string[]>([])
  const [finishing, setFinishing] = useState(false)
  const zones = useMemo(timeZones, [])
  const org = useQuery({ queryKey: ['organization'], queryFn: () => api<Organization>('/api/organization') })
  const { register, handleSubmit, reset, setError, formState: { errors, isSubmitting } } = useForm<Profile>({ resolver: zodResolver(profileSchema) })
  useEffect(() => { document.title = 'Set up · PRUDENCE' }, [])
  useEffect(() => {
    if (!org.data) return
    reset({ name: org.data.name, industry: org.data.industry ?? '', size: org.data.size ?? '', timeZone: org.data.timeZone, workdayStart: org.data.workdayStart, workdayEnd: org.data.workdayEnd })
    setFocus(org.data.focusAreas)
  }, [org.data, reset])

  if (!canManage) return <Navigate to="/app" replace />
  if (org.isPending) return <div className="page-inner"><SkeletonRows rows={6} /></div>
  if (org.isError) return <div className="page-inner"><ErrorState error={org.error} onRetry={() => org.refetch()} /></div>

  const saveProfile = async (v: Profile) => {
    try {
      await api<Organization>('/api/organization', { method: 'PUT', body: v })
      qc.invalidateQueries({ queryKey: ['organization'] })
      setStep(1)
    } catch (e) { const m = applyServerErrors(e, setError as never); if (m) toast.error(m) }
  }
  const saveFocus = async () => {
    try { await api('/api/organization/onboarding', { method: 'POST', body: { focusAreas: focus, complete: false } }); setStep(2) }
    catch { toast.error('Could not save focus areas.') }
  }
  const finish = async (destination = '/app') => {
    setFinishing(true)
    try {
      const o = await api<Organization>('/api/organization/onboarding', { method: 'POST', body: { focusAreas: focus, complete: true } })
      setSession({ ...session, organization: { ...session.organization, name: o.name, onboardingCompletedAt: o.onboardingCompletedAt } })
      qc.invalidateQueries()
      toast.ok('Your organization is set up.')
      nav(destination, { replace: true })
    } catch { toast.error('Could not complete setup.') } finally { setFinishing(false) }
  }

  return (
    <div className="page-inner onboarding">
      <p className="eyebrow">Set up {session.organization.name}</p>
      <h1 className="display page-title">Teach PRUDENCE <em>how you work.</em></h1>
      <ol className="steps" aria-label="Setup progress">
        {STEPS.map((s, i) => (
          <li key={s} className={i === step ? 'is-active' : i < step ? 'is-done' : ''} aria-current={i === step ? 'step' : undefined}>
            <span className="step-n mono">{i < step ? <Check size={12} /> : i + 1}</span>{s}
          </li>
        ))}
      </ol>
      <div className="panel onboarding-panel">
        <AnimatePresence mode="wait">
          <motion.div key={step} initial={{ opacity: 0, x: 12 }} animate={{ opacity: 1, x: 0 }} exit={{ opacity: 0, x: -12 }} transition={{ duration: 0.25 }}>
            {step === 0 && (
              <form className="form-grid panel-body" onSubmit={handleSubmit(saveProfile)} noValidate>
                <h2 className="panel-title">Organization profile</h2>
                <Field label="Organization name" htmlFor="name" error={errors.name?.message}><Input id="name" invalid={!!errors.name} {...register('name')} /></Field>
                <div className="form-row">
                  <Field label="Industry" htmlFor="industry" error={errors.industry?.message}>
                    <Select id="industry" {...register('industry')}><option value="">Choose…</option>{INDUSTRIES.map((x) => <option key={x}>{x}</option>)}</Select>
                  </Field>
                  <Field label="Size" htmlFor="size" error={errors.size?.message}>
                    <Select id="size" {...register('size')}><option value="">Choose…</option>{SIZES.map((x) => <option key={x}>{x}</option>)}</Select>
                  </Field>
                </div>
                <Field label="Time zone" htmlFor="timeZone" hint="Used for deadlines, working hours and scheduling.">
                  <Select id="timeZone" {...register('timeZone')}>{zones.map((z) => <option key={z}>{z}</option>)}</Select>
                </Field>
                <div className="form-row">
                  <Field label="Workday starts" htmlFor="workdayStart" error={errors.workdayStart?.message}><Input id="workdayStart" type="time" {...register('workdayStart')} /></Field>
                  <Field label="Workday ends" htmlFor="workdayEnd" error={errors.workdayEnd?.message}><Input id="workdayEnd" type="time" {...register('workdayEnd')} /></Field>
                </div>
                <div className="form-actions"><Button type="submit" variant="primary" loading={isSubmitting}>Continue <ArrowRight /></Button></div>
              </form>
            )}
            {step === 1 && (
              <div className="form-grid panel-body">
                <div><h2 className="panel-title">Where should PRUDENCE focus first?</h2><p className="muted" style={{ marginTop: 4 }}>This shapes the default emphasis of your command center. You can change it later.</p></div>
                <div className="focus-grid">
                  {FOCUS.map((f) => (
                    <label key={f.key} className="check-tile">
                      <input type="checkbox" checked={focus.includes(f.key)} onChange={(e) => setFocus((cur) => e.target.checked ? [...cur, f.key] : cur.filter((k) => k !== f.key))} />
                      <span><span style={{ fontWeight: 600, display: 'block' }}>{f.label}</span><span className="field-hint">{f.d}</span></span>
                    </label>
                  ))}
                </div>
                <div className="form-actions" style={{ justifyContent: 'space-between' }}>
                  <Button variant="ghost" onClick={() => setStep(0)}><ArrowLeft />Back</Button>
                  <Button variant="primary" onClick={saveFocus}>Continue <ArrowRight /></Button>
                </div>
              </div>
            )}
            {step === 2 && (
              <div className="form-grid panel-body">
                <div><h2 className="panel-title">Invite your team</h2><p className="muted" style={{ marginTop: 4 }}>Optional. PRUDENCE becomes more useful when the people who make decisions can review its findings.</p></div>
                <InviteForm compact />
                <div className="form-actions" style={{ justifyContent: 'space-between' }}>
                  <Button variant="ghost" onClick={() => setStep(1)}><ArrowLeft />Back</Button>
                  <Button variant="primary" onClick={() => setStep(3)}>Continue <ArrowRight /></Button>
                </div>
              </div>
            )}
            {step === 3 && (
              <div className="form-grid panel-body">
                <div><h2 className="panel-title">Connect applications</h2><p className="muted" style={{ marginTop: 4 }}>Choose one to finish setup and connect it now, or finish and connect later from the Marketplace. Nothing is read until you authorize it.</p></div>
                <div className="connector-grid">
                  {CONNECTORS.map(([key, name]) => (
                    <button key={key} type="button" className="connector-tile connector-tile-live" disabled={finishing} onClick={() => finish(`/app/marketplace/${key}`)}><span>{name}</span><ArrowRight size={14} aria-hidden /></button>
                  ))}
                </div>
                <Callout>Google Drive and Calendar use OAuth and need a server administrator to register a Google OAuth app first; the Marketplace explains exactly what to configure.</Callout>
                <div className="form-actions" style={{ justifyContent: 'space-between' }}>
                  <Button variant="ghost" onClick={() => setStep(2)}><ArrowLeft />Back</Button>
                  <Button variant="primary" onClick={() => finish()} loading={finishing}>Finish setup <Check /></Button>
                </div>
              </div>
            )}
          </motion.div>
        </AnimatePresence>
      </div>
    </div>
  )
}
