import { useState } from 'react'
import { useForm } from 'react-hook-form'
import { zodResolver } from '@hookform/resolvers/zod'
import { z } from 'zod'
import { useQueryClient } from '@tanstack/react-query'
import { Check, Copy, UserPlus } from 'lucide-react'
import { api } from '../../../lib/api'
import { useAuth } from '../../../lib/auth'
import { toast } from '../../../lib/toast'
import { ROLES, ROLE_DESCRIPTIONS, ROLE_RANK, type CreatedInvitation, type Role } from '../../../lib/types'
import { Button, Callout, Field, Input, Select, applyServerErrors } from '../../../components/ui'

const schema = z.object({ email: z.string().trim().email('Enter a valid email address.'), role: z.enum(['Owner', 'Admin', 'Manager', 'Analyst', 'Viewer']) })
type Form = z.infer<typeof schema>

/** Roles the current user may grant: strictly below their own, except owners who may grant any. */
export function assignableRoles(actor: Role): Role[] {
  return ROLES.filter((r) => actor === 'Owner' || ROLE_RANK[r] > ROLE_RANK[actor])
}

export function CopyField({ value, label }: { value: string; label: string }) {
  const [copied, setCopied] = useState(false)
  return (
    <div className="copy-field">
      <input className="input mono" readOnly value={value} aria-label={label} onFocus={(e) => e.currentTarget.select()} />
      <Button type="button" onClick={async () => {
        try { await navigator.clipboard.writeText(value); setCopied(true); setTimeout(() => setCopied(false), 1800) } catch { toast.error('Copy failed — select the link and copy it manually.') }
      }}>{copied ? <><Check />Copied</> : <><Copy />Copy</>}</Button>
    </div>
  )
}

export function InviteForm({ onCreated, compact }: { onCreated?: (c: CreatedInvitation) => void; compact?: boolean }) {
  const role = useAuth((s) => s.session!.role)
  const qc = useQueryClient()
  const roles = assignableRoles(role)
  const [created, setCreated] = useState<CreatedInvitation | null>(null)
  const [formError, setFormError] = useState<string | null>(null)
  const { register, handleSubmit, reset, setError, watch, formState: { errors, isSubmitting } } = useForm<Form>({
    resolver: zodResolver(schema),
    defaultValues: { role: roles.includes('Analyst') ? 'Analyst' : roles[roles.length - 1] },
  })
  const selected = watch('role')

  const onSubmit = async (v: Form) => {
    setFormError(null)
    try {
      const c = await api<CreatedInvitation>('/api/invitations', { method: 'POST', body: v })
      setCreated(c)
      reset({ email: '', role: v.role })
      qc.invalidateQueries({ queryKey: ['invitations'] })
      qc.invalidateQueries({ queryKey: ['overview'] })
      toast.ok(`Invitation created for ${c.invitation.email}`)
      onCreated?.(c)
    } catch (e) {
      setFormError(applyServerErrors(e, setError as never))
    }
  }

  return (
    <div className="form-grid">
      <form className="form-grid" onSubmit={handleSubmit(onSubmit)} noValidate>
        {formError && <Callout tone="wine">{formError}</Callout>}
        <div className={compact ? 'invite-row' : 'form-row'}>
          <Field label="Email" htmlFor="invite-email" error={errors.email?.message}>
            <Input id="invite-email" type="email" placeholder="colleague@company.com" invalid={!!errors.email} {...register('email')} />
          </Field>
          <Field label="Role" htmlFor="invite-role">
            <Select id="invite-role" {...register('role')}>{roles.map((r) => <option key={r} value={r}>{r}</option>)}</Select>
          </Field>
          {compact && <Button type="submit" variant="primary" loading={isSubmitting} style={{ alignSelf: 'end' }}><UserPlus />Invite</Button>}
        </div>
        {selected && <p className="field-hint">{ROLE_DESCRIPTIONS[selected]}</p>}
        {!compact && <div className="form-actions"><Button type="submit" variant="primary" loading={isSubmitting}><UserPlus />Create invitation</Button></div>}
      </form>
      {created && (
        <div className="invite-result" role="status">
          <Callout tone="warn">{created.deliveryNote}</Callout>
          <CopyField value={created.acceptUrl} label={`Invitation link for ${created.invitation.email}`} />
        </div>
      )}
    </div>
  )
}
