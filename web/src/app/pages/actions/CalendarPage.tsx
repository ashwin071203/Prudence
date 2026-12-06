import { useEffect } from 'react'
import { Link } from 'react-router'
import { useMutation, useQuery } from '@tanstack/react-query'
import { CalendarDays, ExternalLink, KeyRound, Plug } from 'lucide-react'
import { api } from '../../../lib/api'
import { useCan } from '../../../lib/auth'
import { toast } from '../../../lib/toast'
import { Permission, type CalendarOverview, type CalendarTarget } from '../../../lib/types'
import { Badge, Button, Callout, EmptyState, ErrorState, PermissionDenied, SkeletonRows } from '../../../components/ui'
import { PageHeader } from '../OverviewPage'
import { errorText } from '../knowledge/shared'
import { PlanStatusBadge, TaskStateBadge } from '../decisions/shared'

export function CalendarPage() {
  const canRead = useCan(Permission.DataRead)
  useEffect(() => { document.title = 'Calendar · PRUDENCE' }, [])
  const q = useQuery({ queryKey: ['calendar'], queryFn: () => api<CalendarOverview>('/api/calendar'), enabled: canRead })

  const days = new Map<string, CalendarOverview['bookings']>()
  for (const b of q.data?.bookings ?? []) {
    const k = new Date(b.booking.start).toDateString()
    days.set(k, [...(days.get(k) ?? []), b])
  }
  const today = new Date().toDateString()

  return (
    <div className="page-inner">
      <PageHeader eyebrow="Act" title="Calendar"
        lede="Focus time and checkpoints booked for action plans, checked against Google Calendar free/busy. Events are created only when an approved plan is executed, and a calendar event never marks a task done." />
      {!canRead ? <div className="panel"><PermissionDenied what="The calendar requires the data.read permission." /></div> : q.isPending ? <div className="panel"><SkeletonRows rows={6} /></div>
        : q.isError ? <div className="panel"><ErrorState error={q.error} onRetry={() => q.refetch()} /></div> : (
          <div className="grid-2 grid-2-wide">
            <section className="panel" aria-label="Agenda">
              <div className="panel-head"><h2 className="panel-title"><CalendarDays aria-hidden />Agenda</h2><span className="subtle">last 7 days to 60 days ahead</span></div>
              {q.data.bookings.length === 0 ? (
                <EmptyState icon={<CalendarDays />} title="Nothing booked" action={<Link className="btn" to="/app/action-center">Open Action Center</Link>}>
                  Add focus time or a checkpoint to an action plan. It appears here as proposed, and in Google Calendar once the plan is executed.
                </EmptyState>
              ) : (
                <div className="panel-body">
                  {[...days].map(([day, items]) => (
                    <div key={day} className="agenda-day">
                      <h3 className="agenda-date">{day === today ? 'Today · ' : ''}{new Date(items[0].booking.start).toLocaleDateString(undefined, { weekday: 'long', month: 'long', day: 'numeric' })}</h3>
                      <ul className="booking-list">
                        {items.map(({ booking: b, plan, planId, task }) => (
                          <li key={b.id}>
                            <div className="booking-head">
                              <div>
                                <span className="agenda-time">{new Date(b.start).toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit' })}–{new Date(b.end).toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit' })}</span>
                                <strong> {b.title}</strong> <Badge tone={b.state === 'scheduled' ? 'ok' : b.state === 'failed' ? 'danger' : undefined}>{b.state}</Badge>
                                <div className="subtle">
                                  <Link to={`/app/action-center/${planId}`}>{plan?.title ?? 'Action plan'}</Link> {plan && <PlanStatusBadge status={plan.status} />}
                                  {task && <> · task {task.externalUrl ? <a href={task.externalUrl} target="_blank" rel="noreferrer noopener">{task.externalKey ?? task.title}</a> : task.title} <TaskStateBadge state={task.state} /></>}
                                </div>
                              </div>
                              {b.externalUrl && <a href={b.externalUrl} target="_blank" rel="noreferrer noopener" aria-label={`Open ${b.title} in Google Calendar`}><ExternalLink size={14} /></a>}
                            </div>
                            {b.state === 'proposed' && b.availability === 'measured' && !!b.conflicts?.length && <Badge tone="warn">overlaps busy time</Badge>}
                            {b.lastError && <div className="subtle">{b.lastError}</div>}
                          </li>
                        ))}
                      </ul>
                    </div>
                  ))}
                </div>
              )}
            </section>
            <CalendarsPanel calendars={q.data.calendars} />
          </div>
        )}
    </div>
  )
}

function CalendarsPanel({ calendars }: { calendars: CalendarTarget[] }) {
  const canManage = useCan(Permission.IntegrationsManage)
  const grant = useMutation({
    mutationFn: (id: string) => api<{ authorizationUrl: string }>(`/api/integrations/${id}/oauth/start`, { method: 'POST', body: { access: 'scheduling' } }),
    onSuccess: (r) => window.location.assign(r.authorizationUrl),
    onError: (e) => toast.error(errorText(e, 'Could not start authorization.')),
  })
  return (
    <section className="panel" aria-label="Connected calendars">
      <div className="panel-head"><h2 className="panel-title">Connected calendars</h2></div>
      <div className="panel-body stack">
        {calendars.length === 0 ? (
          <EmptyState icon={<Plug />} title="No Google Calendar connected" action={<Link className="btn" to="/app/marketplace/google-calendar">Connect Google Calendar</Link>}>
            Connecting it lets PRUDENCE read free/busy for deadline suggestions. Creating events needs a second, separate permission.
          </EmptyState>
        ) : calendars.map((c) => (
          <div key={c.installationId} className="calendar-card">
            <div className="booking-head">
              <div>
                <Link to={`/app/integrations/${c.installationId}`}><strong>{c.name}</strong></Link>
                <div className="badge-row">
                  <Badge tone={c.healthy ? 'ok' : 'danger'}>{c.healthy ? 'connected' : 'not connected'}</Badge>
                  <Badge tone={c.canWrite ? 'ok' : 'warn'}>{c.canWrite ? 'can create events' : 'read-only'}</Badge>
                </div>
              </div>
            </div>
            {c.calendars.length > 0 && <p className="subtle">{c.calendars.length} calendar(s): {c.calendars.slice(0, 4).map((x) => x.name).join(', ')}{c.calendars.length > 4 ? '…' : ''}</p>}
            {!c.canWrite && (
              canManage ? (
                <div className="stack">
                  <p className="subtle">To book approved events, Google must grant <code>{c.writeScope}</code>. You are sent to Google to approve just that; existing access is kept.</p>
                  <Button size="sm" onClick={() => grant.mutate(c.installationId)} loading={grant.isPending && grant.variables === c.installationId}><KeyRound />Grant scheduling access</Button>
                </div>
              ) : <Callout>An owner or admin must grant scheduling access before events can be booked.</Callout>
            )}
          </div>
        ))}
      </div>
    </section>
  )
}
