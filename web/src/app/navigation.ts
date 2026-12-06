import {
  Bot, Brain, CalendarDays, ChartLine, Database, FlaskConical, LayoutDashboard, ListChecks, Microscope, Network, Plug, Radar,
  Scale, ShieldCheck, Store, TrendingUp, type LucideIcon,
} from 'lucide-react'
import type { ModuleInfo } from '../lib/types'

export interface NavItem { key: string; label: string; path: string; icon: LucideIcon; group: string }

/** Order and grouping of the primary navigation. Availability comes from the server's module catalogue. */
export const NAV: NavItem[] = [
  { key: 'overview', label: 'Overview', path: '/app', icon: LayoutDashboard, group: 'Command' },
  { key: 'intelligence', label: 'Intelligence', path: '/app/intelligence', icon: Radar, group: 'Command' },
  { key: 'investigations', label: 'Investigations', path: '/app/investigations', icon: Microscope, group: 'Command' },
  { key: 'agents', label: 'Agents', path: '/app/agents', icon: Bot, group: 'Command' },
  { key: 'organization-map', label: 'Organization Map', path: '/app/organization-map', icon: Network, group: 'Understand' },
  { key: 'memory', label: 'Memory', path: '/app/memory', icon: Brain, group: 'Understand' },
  { key: 'predictions', label: 'Predictions', path: '/app/predictions', icon: TrendingUp, group: 'Anticipate' },
  { key: 'simulations', label: 'Simulations', path: '/app/simulations', icon: FlaskConical, group: 'Anticipate' },
  { key: 'decisions', label: 'Decisions', path: '/app/decisions', icon: Scale, group: 'Act' },
  { key: 'action-center', label: 'Action Center', path: '/app/action-center', icon: ListChecks, group: 'Act' },
  { key: 'calendar', label: 'Calendar', path: '/app/calendar', icon: CalendarDays, group: 'Act' },
  { key: 'analytics', label: 'Analytics', path: '/app/analytics', icon: ChartLine, group: 'Measure' },
  { key: 'data-explorer', label: 'Data Explorer', path: '/app/data-explorer', icon: Database, group: 'Connect' },
  { key: 'integrations', label: 'Integrations', path: '/app/integrations', icon: Plug, group: 'Connect' },
  { key: 'marketplace', label: 'Marketplace', path: '/app/marketplace', icon: Store, group: 'Connect' },
  { key: 'administration', label: 'Administration', path: '/app/administration', icon: ShieldCheck, group: 'Govern' },
]

export const GROUPS = ['Command', 'Understand', 'Anticipate', 'Act', 'Measure', 'Connect', 'Govern']

/** What each planned module will depend on — shown on its page so the roadmap is concrete, not vague. */
export const MODULE_DETAILS: Record<string, { capabilities: string[]; dependsOn: string[] }> = {
  intelligence: { capabilities: ['Event classification and correlation across applications', 'Severity scoring and deduplication', 'Configurable rules, thresholds, subscriptions and escalation', 'Raw vs. inferred and confirmed vs. potential distinctions'], dependsOn: ['Integrations', 'Normalization & entity resolution'] },
  investigations: { capabilities: ['Event-triggered, scheduled and manual investigations', 'Evidence collections with source timestamps', 'Timelines, root-cause hypotheses and alternative explanations', 'Explicit confidence, assumptions and missing evidence'], dependsOn: ['Event intelligence', 'Agent runtime', 'Organizational memory'] },
  agents: { capabilities: ['Twelve specialised agents with persistent identities', 'Bounded tools via MCP and deterministic permission checks', 'Run histories, timeouts, retries and human escalation', 'Local models through Ollama'], dependsOn: ['Ollama', 'MCP runtime', 'Permission policies'] },
  'organization-map': { capabilities: ['Temporal knowledge graph of people, work and documents', 'Identity resolution across applications', 'Relationship provenance and history', 'Interactive exploration with evidence panels'], dependsOn: ['Ingestion', 'Normalization'] },
  memory: { capabilities: ['Decisions, outcomes, blockers and lessons learned', 'Semantic and temporal retrieval (pgvector)', 'Correction, outdated-marking and reprocessing', 'Every conclusion traced to evidence'], dependsOn: ['Knowledge graph', 'Embeddings'] },
  predictions: { capabilities: ['Delivery delay and task completion forecasting', 'Temporal validation and measured accuracy', 'Uncertainty estimates and contributing factors', 'Rule-based indicators when history is insufficient'], dependsOn: ['Historical data', 'Python ML service'] },
  simulations: { capabilities: ['Baseline vs. alternative scenarios', 'Dependency impact visualisation', 'Sensitivity analysis and scenario cloning', 'Explicit assumptions; always labelled as estimates'], dependsOn: ['Predictions', 'Knowledge graph'] },
  decisions: { capabilities: ['Evidence-backed, prioritised recommendations', 'Accept, reject, modify, defer or investigate further', 'Recorded rationale and outcome comparison', 'Approval policies by role'], dependsOn: ['Investigations', 'Predictions', 'Simulations'] },
  'action-center': { capabilities: ['Action plans with owners, dependencies and deadlines', 'Tasks created in Jira or GitHub after approval', 'External system remains the source of truth', 'Completion verification'], dependsOn: ['Decisions', 'Jira / GitHub write access'] },
  calendar: { capabilities: ['Google Calendar availability and conflict detection', 'Approved time blocks, checkpoints and reminders', 'Rescheduling suggestions when dependencies change', 'Links between events, tasks and decisions'], dependsOn: ['Google OAuth configuration', 'Action Center'] },
  analytics: { capabilities: ['Configurable KPIs with lineage and freshness', 'Trend analysis, drill-downs and saved dashboards', 'Forecast accuracy and decision effectiveness', 'No individual productivity scoring'], dependsOn: ['Normalized data', 'Predictions'] },
  'data-explorer': { capabilities: ['Raw records exactly as received, with provenance', 'Version history and deletions at the source', 'Sync runs, counts, failures and freshness', 'Search across stored records'], dependsOn: ['Ingestion pipeline'] },
  integrations: { capabilities: ['Installed connectors and their authorization', 'Permission scopes and health status', 'Sync schedules and last synchronization', 'Disable, update and remove'], dependsOn: ['Connector SDK', 'OAuth configuration'] },
  marketplace: { capabilities: ['Discover connectors, MCP servers and custom APIs', 'Supported resources and auth requirements per connector', 'Verification indicators grounded in tests', 'Extension developer area'], dependsOn: ['Connector SDK'] },
}

export function mergeAvailability(modules: ModuleInfo[] | undefined) {
  const byKey = new Map(modules?.map((m) => [m.key, m]))
  return NAV.map((n) => ({ ...n, info: byKey.get(n.key) }))
}
