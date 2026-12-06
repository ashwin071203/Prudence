import { useEffect, useState } from 'react'
import { Link, NavLink, Navigate, Outlet, useLocation, useNavigate } from 'react-router'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import * as Menu from '@radix-ui/react-dropdown-menu'
import * as Popover from '@radix-ui/react-popover'
import { Command } from 'cmdk'
import {
  Bell, Building2, Check, FlaskConical, ChevronDown, CornerDownLeft, LogOut, Menu as MenuIcon, PanelLeftClose, PanelLeftOpen, Search, Settings, User, Users, X,
} from 'lucide-react'
import { Mark, Wordmark } from '../brand/Wordmark'
import { api, refreshSession, signOut } from '../lib/api'
import { useAuth } from '../lib/auth'
import { subscribeLiveStatus, useLiveConnection, type LiveStatus } from '../lib/live'
import { relativeTime } from '../lib/format'
import { toast } from '../lib/toast'
import type { ModuleInfo, Notification, SearchResult } from '../lib/types'
import { KindIcon } from './pages/knowledge/shared'
import { Avatar, Badge, Button, Tip } from '../components/ui'
import { GROUPS, mergeAvailability } from './navigation'

export function useModules() {
  return useQuery({
    queryKey: ['modules'],
    queryFn: () => api<{ currentMilestone: number; modules: ModuleInfo[] }>('/api/platform/modules', { anonymous: true }),
    staleTime: 10 * 60_000,
  })
}

function Sidebar({ collapsed, onToggle, onNavigate }: { collapsed: boolean; onToggle: () => void; onNavigate?: () => void }) {
  const { data } = useModules()
  const items = mergeAvailability(data?.modules)
  return (
    <nav className={`sidenav ${collapsed ? 'is-collapsed' : ''}`} aria-label="Main">
      <div className="sidenav-head">
        <Link to="/app" className="sidenav-brand" aria-label="PRUDENCE overview" onClick={onNavigate}>{collapsed ? <Mark size={24} /> : <Wordmark />}</Link>
        <Tip label={collapsed ? 'Expand navigation' : 'Collapse navigation'} side="right">
          <button className="btn btn-ghost btn-icon btn-sm sidenav-toggle" onClick={onToggle} aria-label={collapsed ? 'Expand navigation' : 'Collapse navigation'}>
            {collapsed ? <PanelLeftOpen /> : <PanelLeftClose />}
          </button>
        </Tip>
      </div>
      <div className="sidenav-scroll">
        {GROUPS.map((g) => (
          <div key={g} className="sidenav-group">
            <div className="sidenav-group-label eyebrow">{g}</div>
            {items.filter((i) => i.group === g).map((i) => {
              const planned = i.info?.status === 'planned'
              const link = (
                <NavLink to={i.path} end={i.path === '/app'} onClick={onNavigate}
                  className={({ isActive }) => `sidenav-link ${isActive ? 'is-active' : ''} ${planned ? 'is-planned' : ''}`}>
                  <i.icon aria-hidden />
                  <span className="sidenav-label">{i.label}</span>
                  {planned && <span className="sidenav-ms mono" aria-label={`arrives in milestone ${i.info?.milestone}`}>M{i.info?.milestone}</span>}
                </NavLink>
              )
              return collapsed ? <Tip key={i.key} label={`${i.label}${planned ? ` · Milestone ${i.info?.milestone}` : ''}`} side="right">{link}</Tip> : <div key={i.key}>{link}</div>
            })}
          </div>
        ))}
      </div>
    </nav>
  )
}

function WorkspaceSwitcher() {
  const session = useAuth((s) => s.session)!
  const qc = useQueryClient()
  const nav = useNavigate()
  const [busy, setBusy] = useState(false)
  const switchTo = async (orgId: string) => {
    if (orgId === session.organization.id) return
    setBusy(true)
    try {
      await refreshSession(orgId)
      qc.clear()
      nav('/app')
    } catch {
      toast.error('Could not switch organization.')
    } finally { setBusy(false) }
  }
  return (
    <Menu.Root>
      <Menu.Trigger asChild>
        <button className="ws-switch" aria-label="Switch organization" aria-busy={busy}>
          <span className="ws-mark">{session.organization.name.slice(0, 1).toUpperCase()}</span>
          <span className="ws-name">{session.organization.name}</span>
          {session.organization.origin === 'Demo' && <Badge tone="demo">Demo data</Badge>}
          <ChevronDown size={14} aria-hidden />
        </button>
      </Menu.Trigger>
      <Menu.Portal>
        <Menu.Content className="menu" align="start" sideOffset={6}>
          <Menu.Label className="menu-label eyebrow">Organizations</Menu.Label>
          {session.memberships.map((m) => (
            <Menu.Item key={m.organizationId} className="menu-item" onSelect={() => switchTo(m.organizationId)}>
              <Building2 aria-hidden />
              <span style={{ flex: 1 }}>{m.name}</span>
              <span className="subtle" style={{ fontSize: 11 }}>{m.role}</span>
              {m.organizationId === session.organization.id && <Check aria-label="current" />}
            </Menu.Item>
          ))}
          <Menu.Separator className="menu-sep" />
          <Menu.Item className="menu-item" onSelect={() => nav('/app/settings/organization')}><Settings aria-hidden />Organization settings</Menu.Item>
          <Menu.Item className="menu-item" onSelect={() => nav('/app/demo')}><FlaskConical aria-hidden />{session.organization.origin === 'Demo' ? 'Demo walkthrough' : 'Explore the Shopping App demo'}</Menu.Item>
        </Menu.Content>
      </Menu.Portal>
    </Menu.Root>
  )
}

function LiveIndicator() {
  const [status, setStatus] = useState<LiveStatus>('offline')
  useEffect(() => subscribeLiveStatus(setStatus), [])
  const label = status === 'live' ? 'Live updates connected' : status === 'connecting' ? 'Connecting to live updates…' : 'Live updates offline — data refreshes on navigation'
  return (
    <Tip label={label}>
      <span className="live" role="status" aria-label={label}>
        <span className={`dot ${status === 'live' ? 'dot-ok' : status === 'connecting' ? 'dot-warn' : 'dot-idle'}`} />
        <span className="live-text mono">{status === 'live' ? 'Live' : status === 'connecting' ? 'Sync' : 'Offline'}</span>
      </span>
    </Tip>
  )
}

function Notifications() {
  const qc = useQueryClient()
  const nav = useNavigate()
  const { data, isError } = useQuery({
    queryKey: ['notifications'],
    queryFn: () => api<{ items: Notification[]; unread: number }>('/api/notifications'),
    refetchInterval: 120_000,
  })
  const markAll = async () => { await api('/api/notifications/read-all', { method: 'POST' }); qc.invalidateQueries({ queryKey: ['notifications'] }) }
  const open = async (n: Notification) => {
    if (!n.readAt) { await api(`/api/notifications/${n.id}/read`, { method: 'POST' }); qc.invalidateQueries({ queryKey: ['notifications'] }) }
    if (n.link) nav(n.link)
  }
  const unread = data?.unread ?? 0
  return (
    <Popover.Root>
      <Popover.Trigger asChild>
        <button className="btn btn-ghost btn-icon topbar-icon" aria-label={`Notifications${unread ? `, ${unread} unread` : ''}`}>
          <Bell />{unread > 0 && <span className="notif-count tabular">{unread > 9 ? '9+' : unread}</span>}
        </button>
      </Popover.Trigger>
      <Popover.Portal>
        <Popover.Content className="menu notif" align="end" sideOffset={8}>
          <div className="notif-head">
            <span className="panel-title" style={{ fontSize: 15 }}>Notifications</span>
            {unread > 0 && <Button size="sm" variant="ghost" onClick={markAll}>Mark all read</Button>}
          </div>
          {isError && <p className="notif-empty">Notifications could not be loaded.</p>}
          {data && data.items.length === 0 && <p className="notif-empty">You are all caught up. Approvals, alerts and changes to your access will appear here.</p>}
          <ul className="notif-list">
            {data?.items.map((n) => (
              <li key={n.id}>
                <button className={`notif-item ${n.readAt ? '' : 'is-unread'}`} onClick={() => open(n)}>
                  <span className={`dot ${n.severity === 'Critical' ? 'dot-danger' : n.severity === 'Warning' ? 'dot-warn' : n.readAt ? 'dot-idle' : 'dot-ok'}`} />
                  <span className="notif-body">
                    <span className="notif-title">{n.title}</span>
                    {n.body && <span className="notif-text">{n.body}</span>}
                    <span className="notif-meta mono">{n.category} · {relativeTime(n.createdAt)}</span>
                  </span>
                </button>
              </li>
            ))}
          </ul>
        </Popover.Content>
      </Popover.Portal>
    </Popover.Root>
  )
}

function ProfileMenu() {
  const session = useAuth((s) => s.session)!
  const nav = useNavigate()
  const qc = useQueryClient()
  return (
    <Menu.Root>
      <Menu.Trigger asChild>
        <button className="profile-btn" aria-label="Account menu"><Avatar name={session.user.displayName} /></button>
      </Menu.Trigger>
      <Menu.Portal>
        <Menu.Content className="menu" align="end" sideOffset={8}>
          <div className="profile-card">
            <Avatar name={session.user.displayName} size="lg" />
            <div><div style={{ fontWeight: 600 }}>{session.user.displayName}</div><div className="subtle" style={{ fontSize: 12 }}>{session.user.email}</div></div>
          </div>
          <div style={{ padding: '0 12px 8px' }}><Badge tone="wine">{session.role}</Badge></div>
          <Menu.Separator className="menu-sep" />
          <Menu.Item className="menu-item" onSelect={() => nav('/app/settings/profile')}><User aria-hidden />Profile &amp; security</Menu.Item>
          <Menu.Item className="menu-item" onSelect={() => nav('/app/administration')}><Users aria-hidden />Members &amp; teams</Menu.Item>
          <Menu.Separator className="menu-sep" />
          <Menu.Item className="menu-item" onSelect={async () => { await signOut(); qc.clear(); nav('/sign-in') }}><LogOut aria-hidden />Sign out</Menu.Item>
        </Menu.Content>
      </Menu.Portal>
    </Menu.Root>
  )
}

function CommandPalette({ open, onOpenChange }: { open: boolean; onOpenChange: (o: boolean) => void }) {
  const nav = useNavigate()
  const { data } = useModules()
  const items = mergeAvailability(data?.modules)
  const [q, setQ] = useState('')
  const [debounced, setDebounced] = useState('')
  useEffect(() => { const t = setTimeout(() => setDebounced(q.trim()), 180); return () => clearTimeout(t) }, [q])
  useEffect(() => { if (!open) setQ('') }, [open])
  const search = useQuery({
    queryKey: ['search', debounced],
    queryFn: ({ signal }) => api<SearchResult[]>(`/api/search?q=${encodeURIComponent(debounced)}`, { signal }),
    enabled: open && debounced.length >= 2,
  })
  const go = (path: string) => { onOpenChange(false); nav(path) }
  return (
    <Command.Dialog open={open} onOpenChange={onOpenChange} label="Command palette" className="cmdk" overlayClassName="overlay" shouldFilter={true}>
      <div className="cmdk-input-wrap"><Search size={16} aria-hidden /><Command.Input value={q} onValueChange={setQ} placeholder="Search people, teams, projects and work, or jump to a module…" className="cmdk-input" /><kbd className="mono">esc</kbd></div>
      <Command.List className="cmdk-list">
        <Command.Empty className="cmdk-empty">{search.isFetching ? 'Searching…' : 'No matches.'}</Command.Empty>
        {search.data && search.data.some((r) => !r.link.startsWith('/app/organization-map')) && (
          <Command.Group heading="Directory" className="cmdk-group">
            {search.data.filter((r) => !r.link.startsWith('/app/organization-map')).map((r) => (
              <Command.Item key={`${r.type}-${r.id}`} value={`${r.title} ${r.subtitle} ${r.id}`} onSelect={() => go(r.link)} className="cmdk-item">
                {r.type === 'person' ? <User size={15} aria-hidden /> : <Users size={15} aria-hidden />}
                <span>{r.title}</span><span className="cmdk-sub">{r.subtitle}</span>
              </Command.Item>
            ))}
          </Command.Group>
        )}
        {search.data && search.data.some((r) => r.link.startsWith('/app/organization-map')) && (
          <Command.Group heading="Organization map" className="cmdk-group">
            {search.data.filter((r) => r.link.startsWith('/app/organization-map')).map((r) => (
              <Command.Item key={`entity-${r.id}`} value={`${r.title} ${r.subtitle} ${r.id}`} onSelect={() => go(r.link)} className="cmdk-item">
                <KindIcon kind={r.type} size={15} />
                <span>{r.title}</span><span className="cmdk-sub">{r.subtitle}</span>
              </Command.Item>
            ))}
          </Command.Group>
        )}
        <Command.Group heading="Navigate" className="cmdk-group">
          {items.map((i) => (
            <Command.Item key={i.key} value={`${i.label} ${i.group}`} onSelect={() => go(i.path)} className="cmdk-item">
              <i.icon size={15} aria-hidden /><span>{i.label}</span>
              {i.info?.status === 'planned' && <span className="cmdk-sub mono">Milestone {i.info.milestone}</span>}
            </Command.Item>
          ))}
          <Command.Item value="Organization settings" onSelect={() => go('/app/settings/organization')} className="cmdk-item"><Settings size={15} aria-hidden /><span>Organization settings</span></Command.Item>
          <Command.Item value="Profile security password" onSelect={() => go('/app/settings/profile')} className="cmdk-item"><User size={15} aria-hidden /><span>Profile &amp; security</span></Command.Item>
          <Command.Item value="Invite member invitation" onSelect={() => go('/app/administration/invitations')} className="cmdk-item"><Users size={15} aria-hidden /><span>Invite a colleague</span></Command.Item>
        </Command.Group>
      </Command.List>
      <div className="cmdk-foot mono"><CornerDownLeft size={12} aria-hidden /> to select · ↑↓ to move</div>
    </Command.Dialog>
  )
}

/** A persistent reminder that a demo organization holds fictional data, and a guard for its links, which lead nowhere. */
function DemoBanner() {
  const isDemo = useAuth((s) => s.session?.organization.origin === 'Demo')
  useEffect(() => {
    if (!isDemo) return
    const onClick = (e: MouseEvent) => {
      const a = (e.target as Element | null)?.closest?.('a[href]') as HTMLAnchorElement | null
      if (!a) return
      try {
        if (new URL(a.href).hostname.endsWith('.demo.invalid')) {
          e.preventDefault()
          toast.info('This link belongs to the fictional demo data and does not lead anywhere.')
        }
      } catch { /* not a URL */ }
    }
    document.addEventListener('click', onClick, true)
    return () => document.removeEventListener('click', onClick, true)
  }, [isDemo])
  if (!isDemo) return null
  return (
    <div className="demo-banner" role="note">
      <FlaskConical size={15} aria-hidden />
      <span><strong>Demo organization.</strong> All data is fictional and nothing is sent to real applications.</span>
      <Link to="/app/demo">Walkthrough</Link>
    </div>
  )
}

export function AppShell() {
  const status = useAuth((s) => s.status)
  const loc = useLocation()
  const [collapsed, setCollapsed] = useState(() => localStorage.getItem('prudence.nav.collapsed') === '1')
  const [mobileOpen, setMobileOpen] = useState(false)
  const [paletteOpen, setPaletteOpen] = useState(false)
  useLiveConnection()

  useEffect(() => { localStorage.setItem('prudence.nav.collapsed', collapsed ? '1' : '0') }, [collapsed])
  useEffect(() => { setMobileOpen(false) }, [loc.pathname])
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === 'k') { e.preventDefault(); setPaletteOpen((o) => !o) }
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [])

  if (status === 'anonymous') return <Navigate to="/sign-in" replace state={{ from: loc.pathname }} />
  if (status === 'unknown') return <div className="boot" aria-busy="true"><Mark size={36} /></div>

  return (
    <div className={`shell ${collapsed ? 'nav-collapsed' : ''}`}>
      <a href="#app-main" className="skip-link">Skip to content</a>
      <div className={`sidenav-wrap ${mobileOpen ? 'is-open' : ''}`}>
        <Sidebar collapsed={collapsed && !mobileOpen} onToggle={() => (mobileOpen ? setMobileOpen(false) : setCollapsed((c) => !c))} onNavigate={() => setMobileOpen(false)} />
      </div>
      {mobileOpen && <div className="sidenav-scrim" onClick={() => setMobileOpen(false)} aria-hidden />}
      <div className="shell-main">
        <header className="topbar">
          <button className="btn btn-ghost btn-icon mobile-only" onClick={() => setMobileOpen(true)} aria-label="Open navigation"><MenuIcon /></button>
          <WorkspaceSwitcher />
          <button className="search-trigger" onClick={() => setPaletteOpen(true)} aria-label="Search and commands (Ctrl+K)">
            <Search size={15} aria-hidden /><span>Search people, teams, modules…</span><kbd className="mono">Ctrl K</kbd>
          </button>
          <div className="topbar-right">
            <LiveIndicator />
            <Notifications />
            <ProfileMenu />
          </div>
        </header>
        <DemoBanner />
        <main id="app-main" className="page" tabIndex={-1}>
          <Outlet />
        </main>
      </div>
      <CommandPalette open={paletteOpen} onOpenChange={setPaletteOpen} />
      {mobileOpen && <button className="sr-only" onClick={() => setMobileOpen(false)}><X />Close navigation</button>}
    </div>
  )
}
