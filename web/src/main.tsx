import { StrictMode, Suspense, lazy, useEffect } from 'react'
import { createRoot } from 'react-dom/client'
import { createBrowserRouter, Navigate, RouterProvider, ScrollRestoration, Outlet } from 'react-router'
import { MutationCache, QueryCache, QueryClient, QueryClientProvider } from '@tanstack/react-query'
import * as Tooltip from '@radix-ui/react-tooltip'
import { MotionConfig } from 'motion/react'

import '@fontsource-variable/fraunces/full.css'
import '@fontsource-variable/fraunces/full-italic.css'
import '@fontsource-variable/instrument-sans'
import '@fontsource-variable/jetbrains-mono'
import './styles/tokens.css'
import './styles/base.css'
import './styles/ui.css'
import './styles/landing.css'
import './styles/app.css'
import './styles/integrations.css'
import './styles/ingestion.css'
import './styles/knowledge.css'
import './styles/intelligence.css'
import './styles/predictions.css'
import './styles/decisions.css'
import './styles/analytics.css'
import './styles/demo.css'

import { ApiError, refreshSession } from './lib/api'
import { NAV } from './app/navigation'
import { Toasts } from './components/ui'
import { Mark } from './brand/Wordmark'

// Route-level code splitting: the marketing site, auth screens and the application load independently.
const LandingPage = lazy(() => import('./landing/LandingPage').then((m) => ({ default: m.LandingPage })))
const auth = () => import('./auth/AuthPages')
const SignInPage = lazy(() => auth().then((m) => ({ default: m.SignInPage })))
const CreateOrganizationPage = lazy(() => auth().then((m) => ({ default: m.CreateOrganizationPage })))
const AcceptInvitationPage = lazy(() => auth().then((m) => ({ default: m.AcceptInvitationPage })))
const shell = () => import('./app/AppShell')
const AppShell = lazy(() => shell().then((m) => ({ default: m.AppShell })))
const overview = () => import('./app/pages/OverviewPage')
const OverviewPage = lazy(() => overview().then((m) => ({ default: m.OverviewPage })))
const modulePage = () => import('./app/pages/ModulePage')
const ModulePage = lazy(() => modulePage().then((m) => ({ default: m.ModulePage })))
const NotFoundPage = lazy(() => modulePage().then((m) => ({ default: m.NotFoundPage })))
const OnboardingPage = lazy(() => import('./app/pages/OnboardingPage').then((m) => ({ default: m.OnboardingPage })))
const admin = () => import('./app/pages/admin/AdminPages')
const AdminLayout = lazy(() => admin().then((m) => ({ default: m.AdminLayout })))
const MembersPage = lazy(() => admin().then((m) => ({ default: m.MembersPage })))
const InvitationsPage = lazy(() => admin().then((m) => ({ default: m.InvitationsPage })))
const TeamsPage = lazy(() => admin().then((m) => ({ default: m.TeamsPage })))
const AuditPage = lazy(() => admin().then((m) => ({ default: m.AuditPage })))
const PlatformPage = lazy(() => admin().then((m) => ({ default: m.PlatformPage })))
const settings = () => import('./app/pages/settings/SettingsPages')
const SettingsLayout = lazy(() => settings().then((m) => ({ default: m.SettingsLayout })))
const OrganizationSettingsPage = lazy(() => settings().then((m) => ({ default: m.OrganizationSettingsPage })))
const ProfileSettingsPage = lazy(() => settings().then((m) => ({ default: m.ProfileSettingsPage })))

const integrations = () => import('./app/pages/integrations/IntegrationPages')
const IntegrationsPage = lazy(() => integrations().then((m) => ({ default: m.IntegrationsPage })))
const IntegrationDetailPage = lazy(() => integrations().then((m) => ({ default: m.IntegrationDetailPage })))
const marketplace = () => import('./app/pages/integrations/MarketplacePages')
const MarketplacePage = lazy(() => marketplace().then((m) => ({ default: m.MarketplacePage })))
const ConnectorPage = lazy(() => marketplace().then((m) => ({ default: m.ConnectorPage })))
const DeveloperPage = lazy(() => import('./app/pages/integrations/DeveloperPage').then((m) => ({ default: m.DeveloperPage })))
const DataExplorerPage = lazy(() => import('./app/pages/ingestion/DataExplorerPage').then((m) => ({ default: m.DataExplorerPage })))
const OrganizationMapPage = lazy(() => import('./app/pages/knowledge/OrganizationMapPage').then((m) => ({ default: m.OrganizationMapPage })))
const EntityPage = lazy(() => import('./app/pages/knowledge/EntityPage').then((m) => ({ default: m.EntityPage })))
const MemoryPage = lazy(() => import('./app/pages/knowledge/MemoryPage').then((m) => ({ default: m.MemoryPage })))
const IntelligencePage = lazy(() => import('./app/pages/intelligence/IntelligencePage').then((m) => ({ default: m.IntelligencePage })))
const InvestigationsPage = lazy(() => import('./app/pages/intelligence/InvestigationsPage').then((m) => ({ default: m.InvestigationsPage })))
const InvestigationPage = lazy(() => import('./app/pages/intelligence/InvestigationPage').then((m) => ({ default: m.InvestigationPage })))
const PredictionsPage = lazy(() => import('./app/pages/predictions/PredictionsPage').then((m) => ({ default: m.PredictionsPage })))
const SimulationsPage = lazy(() => import('./app/pages/predictions/SimulationsPage').then((m) => ({ default: m.SimulationsPage })))
const SimulationPage = lazy(() => import('./app/pages/predictions/SimulationPage').then((m) => ({ default: m.SimulationPage })))
const decisions = () => import('./app/pages/decisions/DecisionsPage')
const DecisionsPage = lazy(() => decisions().then((m) => ({ default: m.DecisionsPage })))
const DecisionPage = lazy(() => import('./app/pages/decisions/DecisionPage').then((m) => ({ default: m.DecisionPage })))
const ActionCenterPage = lazy(() => import('./app/pages/actions/ActionCenterPage').then((m) => ({ default: m.ActionCenterPage })))
const PlanPage = lazy(() => import('./app/pages/actions/PlanPage').then((m) => ({ default: m.PlanPage })))
const CalendarPage = lazy(() => import('./app/pages/actions/CalendarPage').then((m) => ({ default: m.CalendarPage })))
const AnalyticsPage = lazy(() => import('./app/pages/analytics/AnalyticsPage').then((m) => ({ default: m.AnalyticsPage })))
const DemoPage = lazy(() => import('./app/pages/demo/DemoPage').then((m) => ({ default: m.DemoPage })))
const AgentsPage = lazy(() => import('./app/pages/intelligence/AgentsPage').then((m) => ({ default: m.AgentsPage })))
const Boot = () => <div className="boot" aria-busy="true" aria-label="Loading"><Mark size={36} /></div>
import { useAuth } from './lib/auth'

const queryClient = new QueryClient({
  defaultOptions: {
    queries: {
      staleTime: 30_000,
      refetchOnWindowFocus: false,
      // Never retry permission or validation failures; retry transient failures once.
      retry: (count, err) => !(err instanceof ApiError && err.status >= 400 && err.status < 500) && count < 1,
    },
  },
  queryCache: new QueryCache(),
  mutationCache: new MutationCache(),
})

/** Restores the session from the HttpOnly refresh cookie, then keeps the access token fresh. */
function SessionKeeper() {
  const expiresAt = useAuth((s) => s.session?.accessTokenExpiresAt)
  useEffect(() => { if (useAuth.getState().status === 'unknown') refreshSession() }, [])
  useEffect(() => {
    if (!expiresAt) return
    const ms = Math.max(5_000, new Date(expiresAt).getTime() - Date.now() - 60_000)
    const t = setTimeout(() => refreshSession(), ms)
    return () => clearTimeout(t)
  }, [expiresAt])
  return null
}

function Root() {
  return (
    <>
      <SessionKeeper />
      <ScrollRestoration />
      <Suspense fallback={<Boot />}><Outlet /></Suspense>
      <Toasts />
    </>
  )
}

const BUILT = ['overview', 'administration', 'integrations', 'marketplace', 'data-explorer', 'organization-map', 'memory', 'intelligence', 'investigations', 'agents', 'predictions', 'simulations', 'decisions', 'action-center', 'calendar', 'analytics']
const plannedRoutes = NAV.filter((n) => !BUILT.includes(n.key)).map((n) => ({
  path: n.path.replace('/app/', ''),
  element: <ModulePage moduleKey={n.key} />,
}))

const router = createBrowserRouter([
  {
    element: <Root />,
    children: [
      { path: '/', element: <LandingPage /> },
      { path: '/sign-in', element: <SignInPage /> },
      { path: '/create', element: <CreateOrganizationPage /> },
      { path: '/invite/:token', element: <AcceptInvitationPage /> },
      {
        path: '/app',
        element: <AppShell />,
        children: [
          { index: true, element: <OverviewPage /> },
          { path: 'onboarding', element: <OnboardingPage /> },
          {
            path: 'administration',
            element: <AdminLayout />,
            children: [
              { index: true, element: <MembersPage /> },
              { path: 'members', element: <Navigate to="/app/administration" replace /> },
              { path: 'invitations', element: <InvitationsPage /> },
              { path: 'teams', element: <TeamsPage /> },
              { path: 'audit', element: <AuditPage /> },
              { path: 'platform', element: <PlatformPage /> },
            ],
          },
          {
            path: 'settings',
            element: <SettingsLayout />,
            children: [
              { index: true, element: <Navigate to="/app/settings/organization" replace /> },
              { path: 'organization', element: <OrganizationSettingsPage /> },
              { path: 'profile', element: <ProfileSettingsPage /> },
            ],
          },
          { path: 'integrations', element: <IntegrationsPage /> },
          { path: 'integrations/:id', element: <IntegrationDetailPage /> },
          { path: 'marketplace', element: <MarketplacePage /> },
          { path: 'marketplace/developer', element: <DeveloperPage /> },
          { path: 'marketplace/:key', element: <ConnectorPage /> },
          { path: 'data-explorer', element: <DataExplorerPage /> },
          { path: 'organization-map', element: <OrganizationMapPage /> },
          { path: 'organization-map/entities/:id', element: <EntityPage /> },
          { path: 'memory', element: <MemoryPage /> },
          { path: 'intelligence', element: <IntelligencePage /> },
          { path: 'predictions', element: <PredictionsPage /> },
          { path: 'simulations', element: <SimulationsPage /> },
          { path: 'simulations/:id', element: <SimulationPage /> },
          { path: 'investigations', element: <InvestigationsPage /> },
          { path: 'investigations/:id', element: <InvestigationPage /> },
          { path: 'agents', element: <AgentsPage /> },
          { path: 'decisions', element: <DecisionsPage /> },
          { path: 'decisions/:id', element: <DecisionPage /> },
          { path: 'action-center', element: <ActionCenterPage /> },
          { path: 'action-center/:id', element: <PlanPage /> },
          { path: 'calendar', element: <CalendarPage /> },
          { path: 'analytics', element: <AnalyticsPage /> },
          { path: 'demo', element: <DemoPage /> },
          ...plannedRoutes,
          { path: '*', element: <NotFoundPage /> },
        ],
      },
      { path: '*', element: <Navigate to="/" replace /> },
    ],
  },
])

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <QueryClientProvider client={queryClient}>
      <MotionConfig reducedMotion="user">
        <Tooltip.Provider>
          <RouterProvider router={router} />
        </Tooltip.Provider>
      </MotionConfig>
    </QueryClientProvider>
  </StrictMode>,
)
