import { Fragment, useEffect, useState } from 'react'
import { NavLink, Outlet } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useForm } from 'react-hook-form'
import { zodResolver } from '@hookform/resolvers/zod'
import { z } from 'zod'
import { ChevronDown, ChevronLeft, ChevronRight, History, Mail, Pencil, Plus, Search, Trash2, Users } from 'lucide-react'
import { api } from '../../../lib/api'
import { useAuth, useCan } from '../../../lib/auth'
import { dateTime, humanizeAction, relativeTime } from '../../../lib/format'
import { toast } from '../../../lib/toast'
import { Permission, ROLE_RANK, type AuditPage, type Invitation, type Member, type ModuleInfo, type Role, type Team } from '../../../lib/types'
import { Avatar, Badge, Button, Callout, Dialog, EmptyState, ErrorState, Field, Input, PermissionDenied, RoleBadge, Select, SkeletonRows, Textarea, applyServerErrors } from '../../../components/ui'
import { PageHeader, DependencyList } from '../OverviewPage'
import { useModules } from '../../AppShell'
import { InviteForm, assignableRoles } from './InviteForm'
import { OperationsPanel } from './OperationsPanel'

export function AdminLayout() {
  const canAudit = useCan(Permission.AuditRead)
  useEffect(() => { document.title = 'Administration · PRUDENCE' }, [])
  return (
    <div className="page-inner">
      <PageHeader eyebrow="Govern" title="Administration" lede="People, access, teams and the record of everything that changed." />
      <nav className="tabs-list" aria-label="Administration sections">
        <NavLink end to="/app/administration" className={({ isActive }) => `tab ${isActive ? 'active' : ''}`}>Members</NavLink>
        <NavLink to="/app/administration/invitations" className={({ isActive }) => `tab ${isActive ? 'active' : ''}`}>Invitations</NavLink>
        <NavLink to="/app/administration/teams" className={({ isActive }) => `tab ${isActive ? 'active' : ''}`}>Teams</NavLink>
        <NavLink to="/app/administration/audit" className={({ isActive }) => `tab ${isActive ? 'active' : ''}`}>Audit log{!canAudit && <span className="sr-only"> (restricted)</span>}</NavLink>
        <NavLink to="/app/administration/platform" className={({ isActive }) => `tab ${isActive ? 'active' : ''}`}>Platform health</NavLink>
      </nav>
      <div className="tab-panel"><Outlet /></div>
    </div>
  )
}

function ConfirmDialog({ open, onOpenChange, title, body, confirmLabel, onConfirm, busy }: {
  open: boolean; onOpenChange: (o: boolean) => void; title: string; body: React.ReactNode; confirmLabel: string; onConfirm: () => void; busy?: boolean
}) {
  return (
    <Dialog open={open} onOpenChange={onOpenChange} title={title}>
      <div className="form-grid">
        <p className="muted">{body}</p>
        <div className="form-actions">
          <Button variant="ghost" onClick={() => onOpenChange(false)}>Cancel</Button>
          <Button variant="danger" onClick={onConfirm} loading={busy}>{confirmLabel}</Button>
        </div>
      </div>
    </Dialog>
  )
}

// ---------------- Members ----------------
export function MembersPage() {
  const session = useAuth((s) => s.session)!
  const canManage = useCan(Permission.MembersManage)
  const qc = useQueryClient()
  const [filter, setFilter] = useState('')
  const [removing, setRemoving] = useState<Member | null>(null)
  const q = useQuery({ queryKey: ['members'], queryFn: () => api<Member[]>('/api/members') })
  const changeRole = useMutation({
    mutationFn: ({ m, role }: { m: Member; role: Role }) => api(`/api/members/${m.membershipId}`, { method: 'PUT', body: { role } }),
    onSuccess: (_, { m, role }) => { toast.ok(`${m.displayName} is now ${role}.`); qc.invalidateQueries({ queryKey: ['members'] }) },
    onError: (e) => toast.error(applyServerErrors(e, () => {}) ?? 'Could not change role.'),
  })
  const remove = useMutation({
    mutationFn: (m: Member) => api(`/api/members/${m.membershipId}`, { method: 'DELETE' }),
    onSuccess: (_, m) => { toast.ok(`${m.displayName} was removed.`); setRemoving(null); qc.invalidateQueries({ queryKey: ['members'] }); qc.invalidateQueries({ queryKey: ['overview'] }) },
    onError: (e) => toast.error(applyServerErrors(e, () => {}) ?? 'Could not remove member.'),
  })

  if (q.isPending) return <div className="panel"><SkeletonRows rows={5} /></div>
  if (q.isError) return <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div>
  const rows = q.data.filter((m) => !filter || `${m.displayName} ${m.email} ${m.role}`.toLowerCase().includes(filter.toLowerCase()))
  const manageable = (m: Member) => canManage && m.userId !== session.user.id && (session.role === 'Owner' || ROLE_RANK[m.role] > ROLE_RANK[session.role])

  return (
    <section className="panel" aria-label="Members">
      <div className="panel-head">
        <div className="search-inline"><Search size={15} aria-hidden /><input className="input" placeholder="Filter members" value={filter} onChange={(e) => setFilter(e.target.value)} aria-label="Filter members" /></div>
        <span className="subtle" style={{ fontSize: 13 }}>{q.data.length} member{q.data.length === 1 ? '' : 's'}</span>
      </div>
      {rows.length === 0 ? <EmptyState icon={<Users />} title="No matching members">Try a different name, email or role.</EmptyState> : (
        <div className="table-wrap">
          <table className="table">
            <thead><tr><th>Person</th><th>Role</th><th>Teams</th><th>Joined</th><th>Last sign-in</th>{canManage && <th><span className="sr-only">Actions</span></th>}</tr></thead>
            <tbody>
              {rows.map((m) => (
                <tr key={m.membershipId}>
                  <td><div className="cell-person"><Avatar name={m.displayName} /><div><div style={{ fontWeight: 550 }}>{m.displayName}{m.userId === session.user.id && <span className="subtle"> · you</span>}</div><div className="subtle" style={{ fontSize: 12 }}>{m.email}</div></div></div></td>
                  <td>
                    {manageable(m) ? (
                      <Select aria-label={`Role for ${m.displayName}`} value={m.role} style={{ height: 32, width: 130 }} disabled={changeRole.isPending}
                        onChange={(e) => changeRole.mutate({ m, role: e.target.value as Role })}>
                        {assignableRoles(session.role).map((r) => <option key={r}>{r}</option>)}
                      </Select>
                    ) : <RoleBadge role={m.role} />}
                  </td>
                  <td>{m.teams.length ? m.teams.join(', ') : <span className="subtle">—</span>}</td>
                  <td title={dateTime(m.joinedAt)}>{relativeTime(m.joinedAt)}</td>
                  <td title={dateTime(m.lastLoginAt)}>{m.lastLoginAt ? relativeTime(m.lastLoginAt) : <span className="subtle">Never</span>}</td>
                  {canManage && <td style={{ textAlign: 'right' }}>{manageable(m) && <Button size="sm" variant="danger" onClick={() => setRemoving(m)}><Trash2 />Remove</Button>}</td>}
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      <ConfirmDialog open={!!removing} onOpenChange={(o) => !o && setRemoving(null)} title="Remove member?"
        body={<>{removing?.displayName} will lose access to this organization immediately and all of their sessions here will end. This is recorded in the audit log.</>}
        confirmLabel="Remove member" busy={remove.isPending} onConfirm={() => removing && remove.mutate(removing)} />
    </section>
  )
}

// ---------------- Invitations ----------------
const STATUS_TONE = { Pending: 'info', Accepted: 'ok', Revoked: undefined, Expired: 'warn' } as const

export function InvitationsPage() {
  const canInvite = useCan(Permission.MembersInvite)
  const qc = useQueryClient()
  const q = useQuery({ queryKey: ['invitations'], queryFn: () => api<Invitation[]>('/api/invitations') })
  const revoke = useMutation({
    mutationFn: (i: Invitation) => api(`/api/invitations/${i.id}`, { method: 'DELETE' }),
    onSuccess: (_, i) => { toast.ok(`Invitation for ${i.email} revoked.`); qc.invalidateQueries({ queryKey: ['invitations'] }); qc.invalidateQueries({ queryKey: ['overview'] }) },
    onError: (e) => toast.error(applyServerErrors(e, () => {}) ?? 'Could not revoke.'),
  })
  return (
    <div style={{ display: 'grid', gap: 20 }}>
      {canInvite ? (
        <section className="panel">
          <div className="panel-head"><h2 className="panel-title">Invite a colleague</h2></div>
          <div className="panel-body"><InviteForm compact /></div>
        </section>
      ) : <Callout>Your role cannot invite members. Managers, admins and owners can.</Callout>}
      <section className="panel" aria-label="Invitations">
        <div className="panel-head"><h2 className="panel-title">Invitations</h2></div>
        {q.isPending ? <SkeletonRows /> : q.isError ? <ErrorState error={q.error} onRetry={() => q.refetch()} /> : q.data.length === 0 ? (
          <EmptyState icon={<Mail />} title="No invitations yet">Invitations you create appear here with their status. Links expire after 7 days.</EmptyState>
        ) : (
          <div className="table-wrap">
            <table className="table">
              <thead><tr><th>Email</th><th>Role</th><th>Status</th><th>Invited by</th><th>Created</th><th>Expires</th>{canInvite && <th><span className="sr-only">Actions</span></th>}</tr></thead>
              <tbody>
                {q.data.map((i) => (
                  <tr key={i.id}>
                    <td className="mono" style={{ fontSize: 12.5 }}>{i.email}</td>
                    <td><RoleBadge role={i.role} /></td>
                    <td><Badge tone={STATUS_TONE[i.status]}>{i.status}</Badge></td>
                    <td>{i.invitedBy}</td>
                    <td title={dateTime(i.createdAt)}>{relativeTime(i.createdAt)}</td>
                    <td title={dateTime(i.expiresAt)}>{i.status === 'Pending' ? relativeTime(i.expiresAt) : '—'}</td>
                    {canInvite && <td style={{ textAlign: 'right' }}>{i.status === 'Pending' && <Button size="sm" variant="danger" loading={revoke.isPending && revoke.variables?.id === i.id} onClick={() => revoke.mutate(i)}>Revoke</Button>}</td>}
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </section>
    </div>
  )
}

// ---------------- Teams ----------------
const teamSchema = z.object({ name: z.string().trim().min(2, 'Use at least 2 characters.').max(120), description: z.string().max(500).optional() })
type TeamForm = z.infer<typeof teamSchema>

function TeamDialog({ team, open, onOpenChange }: { team: Team | null; open: boolean; onOpenChange: (o: boolean) => void }) {
  const qc = useQueryClient()
  const members = useQuery({ queryKey: ['members'], queryFn: () => api<Member[]>('/api/members'), enabled: open })
  const [selected, setSelected] = useState<string[]>([])
  const [formError, setFormError] = useState<string | null>(null)
  const { register, handleSubmit, reset, setError, formState: { errors, isSubmitting } } = useForm<TeamForm>({ resolver: zodResolver(teamSchema) })
  useEffect(() => {
    if (!open) return
    reset({ name: team?.name ?? '', description: team?.description ?? '' })
    setSelected(team?.members.map((m) => m.membershipId) ?? [])
    setFormError(null)
  }, [open, team, reset])
  const submit = async (v: TeamForm) => {
    try {
      await api(team ? `/api/teams/${team.id}` : '/api/teams', { method: team ? 'PUT' : 'POST', body: { ...v, membershipIds: selected } })
      toast.ok(team ? 'Team updated.' : `Team ${v.name} created.`)
      qc.invalidateQueries({ queryKey: ['teams'] }); qc.invalidateQueries({ queryKey: ['members'] }); qc.invalidateQueries({ queryKey: ['overview'] })
      onOpenChange(false)
    } catch (e) { setFormError(applyServerErrors(e, setError as never)) }
  }
  return (
    <Dialog open={open} onOpenChange={onOpenChange} title={team ? 'Edit team' : 'New team'} description="Teams group people for filters, capacity views and routing.">
      <form className="form-grid" onSubmit={handleSubmit(submit)} noValidate>
        {formError && <Callout tone="wine">{formError}</Callout>}
        <Field label="Name" htmlFor="team-name" error={errors.name?.message}><Input id="team-name" autoFocus invalid={!!errors.name} {...register('name')} /></Field>
        <Field label="Description" htmlFor="team-desc" error={errors.description?.message}><Textarea id="team-desc" rows={2} {...register('description')} /></Field>
        <fieldset className="member-pick">
          <legend className="field-label">Members</legend>
          {members.isPending ? <SkeletonRows rows={3} /> : members.isError ? <ErrorState error={members.error} /> : (
            <div className="member-pick-list">
              {members.data.map((m) => (
                <label key={m.membershipId} className="member-pick-item">
                  <input type="checkbox" checked={selected.includes(m.membershipId)} onChange={(e) => setSelected((s) => e.target.checked ? [...s, m.membershipId] : s.filter((x) => x !== m.membershipId))} />
                  <Avatar name={m.displayName} /><span>{m.displayName}</span><span className="subtle" style={{ marginLeft: 'auto', fontSize: 12 }}>{m.role}</span>
                </label>
              ))}
            </div>
          )}
        </fieldset>
        <div className="form-actions"><Button type="button" variant="ghost" onClick={() => onOpenChange(false)}>Cancel</Button><Button type="submit" variant="primary" loading={isSubmitting}>{team ? 'Save changes' : 'Create team'}</Button></div>
      </form>
    </Dialog>
  )
}

export function TeamsPage() {
  const canManage = useCan(Permission.TeamsManage)
  const qc = useQueryClient()
  const [editing, setEditing] = useState<Team | null>(null)
  const [open, setOpen] = useState(false)
  const [deleting, setDeleting] = useState<Team | null>(null)
  const q = useQuery({ queryKey: ['teams'], queryFn: () => api<Team[]>('/api/teams') })
  const del = useMutation({
    mutationFn: (t: Team) => api(`/api/teams/${t.id}`, { method: 'DELETE' }),
    onSuccess: (_, t) => { toast.ok(`Team ${t.name} deleted.`); setDeleting(null); qc.invalidateQueries({ queryKey: ['teams'] }); qc.invalidateQueries({ queryKey: ['members'] }); qc.invalidateQueries({ queryKey: ['overview'] }) },
    onError: () => toast.error('Could not delete team.'),
  })
  return (
    <section aria-label="Teams" style={{ display: 'grid', gap: 16 }}>
      {canManage && <div style={{ display: 'flex', justifyContent: 'flex-end' }}><Button variant="primary" onClick={() => { setEditing(null); setOpen(true) }}><Plus />New team</Button></div>}
      {q.isPending ? <div className="panel"><SkeletonRows /></div> : q.isError ? <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div> : q.data.length === 0 ? (
        <div className="panel"><EmptyState icon={<Users />} title="No teams yet" action={canManage ? <Button onClick={() => { setEditing(null); setOpen(true) }}><Plus />Create the first team</Button> : undefined}>
          Teams let PRUDENCE route alerts and summarise capacity at the team level — never by ranking individuals.
        </EmptyState></div>
      ) : (
        <div className="team-grid">
          {q.data.map((t) => (
            <article key={t.id} className="panel team-card">
              <div className="team-card-head">
                <h3 className="display" style={{ fontSize: 'var(--text-lg)' }}>{t.name}</h3>
                {canManage && (
                  <div style={{ display: 'flex', gap: 4 }}>
                    <Button size="sm" variant="ghost" icon aria-label={`Edit ${t.name}`} onClick={() => { setEditing(t); setOpen(true) }}><Pencil /></Button>
                    <Button size="sm" variant="ghost" icon aria-label={`Delete ${t.name}`} onClick={() => setDeleting(t)}><Trash2 /></Button>
                  </div>
                )}
              </div>
              <p className="muted" style={{ fontSize: 13, minHeight: 20 }}>{t.description ?? 'No description.'}</p>
              <div className="team-members">
                {t.members.length === 0 ? <span className="subtle" style={{ fontSize: 13 }}>No members</span>
                  : t.members.map((m) => <span key={m.membershipId} className="team-chip"><Avatar name={m.displayName} />{m.displayName}</span>)}
              </div>
              <div className="mono subtle" style={{ fontSize: 11 }}>{t.members.length} member{t.members.length === 1 ? '' : 's'} · created {relativeTime(t.createdAt)}</div>
            </article>
          ))}
        </div>
      )}
      <TeamDialog team={editing} open={open} onOpenChange={setOpen} />
      <ConfirmDialog open={!!deleting} onOpenChange={(o) => !o && setDeleting(null)} title="Delete team?"
        body={<>The team “{deleting?.name}” will be deleted. Its members stay in the organization.</>} confirmLabel="Delete team"
        busy={del.isPending} onConfirm={() => deleting && del.mutate(deleting)} />
    </section>
  )
}

// ---------------- Audit log ----------------
export function AuditPage() {
  const canAudit = useCan(Permission.AuditRead)
  const [page, setPage] = useState(1)
  const [action, setAction] = useState('')
  const [search, setSearch] = useState('')
  const [debounced, setDebounced] = useState('')
  const [expanded, setExpanded] = useState<string | null>(null)
  useEffect(() => { const t = setTimeout(() => { setDebounced(search); setPage(1) }, 250); return () => clearTimeout(t) }, [search])
  const q = useQuery({
    queryKey: ['audit', page, action, debounced],
    queryFn: () => api<AuditPage>(`/api/audit?page=${page}&pageSize=20${action ? `&action=${encodeURIComponent(action)}` : ''}${debounced ? `&q=${encodeURIComponent(debounced)}` : ''}`),
    enabled: canAudit,
    placeholderData: (prev) => prev,
  })
  if (!canAudit) return <div className="panel"><PermissionDenied what="The audit log is available to owners and admins." /></div>
  const pages = q.data ? Math.max(1, Math.ceil(q.data.total / q.data.pageSize)) : 1
  return (
    <section className="panel" aria-label="Audit log">
      <div className="panel-head audit-filters">
        <div className="search-inline"><Search size={15} aria-hidden /><input className="input" placeholder="Search summaries" value={search} onChange={(e) => setSearch(e.target.value)} aria-label="Search audit summaries" /></div>
        <Select aria-label="Filter by action" value={action} onChange={(e) => { setAction(e.target.value); setPage(1) }} style={{ width: 240 }}>
          <option value="">All actions</option>
          {q.data?.actions.map((a) => <option key={a} value={a}>{a}</option>)}
        </Select>
      </div>
      {q.isPending ? <SkeletonRows rows={6} /> : q.isError ? <ErrorState error={q.error} onRetry={() => q.refetch()} /> : q.data.items.length === 0 ? (
        <EmptyState icon={<History />} title="No matching events">Adjust the filters to see more of the record.</EmptyState>
      ) : (
        <div className="table-wrap">
          <table className="table">
            <thead><tr><th>When</th><th>Action</th><th>Summary</th><th>Actor</th><th><span className="sr-only">Details</span></th></tr></thead>
            <tbody>
              {q.data.items.map((e) => (
                <Fragment key={e.id}>
                  <tr>
                    <td title={dateTime(e.occurredAt)} style={{ whiteSpace: 'nowrap' }}>{relativeTime(e.occurredAt)}</td>
                    <td><span className="mono" style={{ fontSize: 12 }}>{e.action}</span></td>
                    <td>{e.summary ?? humanizeAction(e.action)}</td>
                    <td>{e.actorName ?? <span className="subtle">{e.actorKind}</span>}</td>
                    <td style={{ textAlign: 'right' }}>
                      <Button size="sm" variant="ghost" icon aria-expanded={expanded === e.id} aria-label="Show details" onClick={() => setExpanded(expanded === e.id ? null : e.id)}>
                        <ChevronDown style={{ transform: expanded === e.id ? 'rotate(180deg)' : undefined, transition: 'transform .2s' }} />
                      </Button>
                    </td>
                  </tr>
                  {expanded === e.id && (
                    <tr className="audit-detail"><td colSpan={5}>
                      <dl className="kv">
                        <div><dt>Occurred</dt><dd>{dateTime(e.occurredAt)}</dd></div>
                        <div><dt>Target</dt><dd className="mono">{e.targetType ?? '—'} {e.targetId ?? ''}</dd></div>
                        <div><dt>IP address</dt><dd className="mono">{e.ipAddress ?? '—'}</dd></div>
                        <div><dt>Correlation ID</dt><dd className="mono">{e.correlationId ?? '—'}</dd></div>
                        {Object.entries(e.details).map(([k, v]) => <div key={k}><dt>{k}</dt><dd className="mono">{v ?? '—'}</dd></div>)}
                      </dl>
                    </td></tr>
                  )}
                </Fragment>
              ))}
            </tbody>
          </table>
        </div>
      )}
      {q.data && q.data.total > 0 && (
        <div className="panel-foot pager">
          <span>{q.data.total} event{q.data.total === 1 ? '' : 's'} · append-only</span>
          <div style={{ display: 'flex', gap: 6, alignItems: 'center' }}>
            <Button size="sm" icon aria-label="Previous page" disabled={page <= 1} onClick={() => setPage((p) => p - 1)}><ChevronLeft /></Button>
            <span className="mono">{page} / {pages}</span>
            <Button size="sm" icon aria-label="Next page" disabled={page >= pages} onClick={() => setPage((p) => p + 1)}><ChevronRight /></Button>
          </div>
        </div>
      )}
    </section>
  )
}

// ---------------- Platform health ----------------
export function PlatformPage() {
  const { data, isPending, isError, error, refetch } = useModules()
  const canOperate = useCan(Permission.AuditRead)
  return (
    <div style={{ display: 'grid', gap: 20 }}>
      {canOperate ? <OperationsPanel /> : <Callout>Operations (workers, queues, failures and alerts) are visible to roles with the audit.read permission.</Callout>}
      <section className="panel" aria-labelledby="dep-h"><div className="panel-head"><h2 id="dep-h" className="panel-title">Dependencies</h2></div><DependencyList /></section>
      <section className="panel" aria-labelledby="mod-h">
        <div className="panel-head"><h2 id="mod-h" className="panel-title">Modules</h2>{data && <span className="mono subtle" style={{ fontSize: 12 }}>current milestone · {data.currentMilestone}</span>}</div>
        {isPending ? <SkeletonRows /> : isError ? <ErrorState error={error} onRetry={() => refetch()} /> : (
          <div className="table-wrap">
            <table className="table">
              <thead><tr><th>Module</th><th>Group</th><th>Status</th><th>Scope</th></tr></thead>
              <tbody>
                {data.modules.map((m: ModuleInfo) => (
                  <tr key={m.key}>
                    <td style={{ fontWeight: 550 }}>{m.name}</td>
                    <td className="subtle">{m.group}</td>
                    <td>{m.status === 'available' ? <Badge tone="ok">Available</Badge> : <Badge>Milestone {m.milestone}</Badge>}</td>
                    <td className="muted" style={{ fontSize: 13 }}>{m.summary}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </section>
    </div>
  )
}
