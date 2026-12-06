export type Role = 'Owner' | 'Admin' | 'Manager' | 'Analyst' | 'Viewer'
export const ROLES: Role[] = ['Owner', 'Admin', 'Manager', 'Analyst', 'Viewer']
export const ROLE_RANK: Record<Role, number> = { Owner: 0, Admin: 1, Manager: 2, Analyst: 3, Viewer: 4 }
export const ROLE_DESCRIPTIONS: Record<Role, string> = {
  Owner: 'Full control, including other owners and organization settings.',
  Admin: 'Manages members, integrations, agents and audit. Cannot manage owners.',
  Manager: 'Approves decisions, executes actions, invites analysts and viewers.',
  Analyst: 'Explores data and intelligence; can view integrations.',
  Viewer: 'Read-only access to organizational intelligence.',
}

export interface UserDto { id: string; email: string; displayName: string }
export interface OrganizationSummary { id: string; name: string; slug: string; origin: 'Live' | 'Demo' | 'Manual'; onboardingCompletedAt: string | null }
export interface MembershipSummary { organizationId: string; name: string; slug: string; role: Role }
export interface Session {
  accessToken: string
  accessTokenExpiresAt: string
  user: UserDto
  organization: OrganizationSummary
  role: Role
  permissions: string[]
  memberships: MembershipSummary[]
}

export interface Organization {
  id: string; name: string; slug: string; industry: string | null; size: string | null; timeZone: string
  workdayStart: string; workdayEnd: string; origin: string; createdAt: string; onboardingCompletedAt: string | null; focusAreas: string[]
}

export interface Member {
  membershipId: string; userId: string; displayName: string; email: string; role: Role; title: string | null
  joinedAt: string; lastLoginAt: string | null; teams: string[]
}
export type InvitationStatus = 'Pending' | 'Accepted' | 'Revoked' | 'Expired'
export interface Invitation { id: string; email: string; role: Role; status: InvitationStatus; createdAt: string; expiresAt: string; invitedBy: string }
export interface CreatedInvitation { invitation: Invitation; acceptUrl: string; emailDelivered: boolean; deliveryNote: string }
export interface InvitationPreview { organizationName: string; email: string; role: Role; accountExists: boolean; expiresAt: string }
export interface Team { id: string; name: string; description: string | null; createdAt: string; members: { membershipId: string; displayName: string; role: Role }[] }

export interface AuditEvent {
  id: string; occurredAt: string; action: string; actorKind: string; actorName: string | null; targetType: string | null
  targetId: string | null; summary: string | null; details: Record<string, string | null>; ipAddress: string | null; correlationId: string | null
}
export interface AuditPage { items: AuditEvent[]; total: number; page: number; pageSize: number; actions: string[] }

export type Severity = 'Info' | 'Notice' | 'Warning' | 'Critical'
export interface Notification { id: string; severity: Severity; category: string; title: string; body: string | null; link: string | null; createdAt: string; readAt: string | null }

export type MetricKind = 'measured' | 'estimated' | 'interpreted'
export interface Metric { key: string; label: string; value: number | null; kind: MetricKind; source: string; definition: string; asOf: string; link: string | null }
export interface ChecklistItem { key: string; label: string; done: boolean; available: boolean; link: string | null; note: string | null }
export interface Overview {
  organization: Organization
  generatedAt: string
  metrics: Metric[]
  checklist: ChecklistItem[]
  recentActivity: { id: string; action: string; summary: string | null; occurredAt: string; actorName: string | null }[] | null
  recentActivityAvailable: boolean
}

export interface ModuleInfo { key: string; name: string; group: string; milestone: number; status: 'available' | 'planned'; summary: string }
export interface DependencyStatus { key: string; name: string; status: 'healthy' | 'degraded' | 'unavailable' | 'not_configured'; detail: string; latencyMs: number | null; role: string }
export interface SearchResult { type: string; id: string; title: string; subtitle: string; link: string }

export const Permission = {
  OrganizationRead: 'organization.read',
  OrganizationManage: 'organization.manage',
  MembersRead: 'members.read',
  MembersInvite: 'members.invite',
  MembersManage: 'members.manage',
  TeamsManage: 'teams.manage',
  AuditRead: 'audit.read',
  IntegrationsRead: 'integrations.read',
  IntegrationsManage: 'integrations.manage',
  DecisionsApprove: 'decisions.approve',
  ActionsExecute: 'actions.execute',
  AgentsConfigure: 'agents.configure',
  DataRead: 'data.read',
  KnowledgeCurate: 'knowledge.curate',
  EventsManage: 'events.manage',
  InvestigationsRun: 'investigations.run',
  SimulationsRun: 'simulations.run',
  PredictionsManage: 'predictions.manage',
} as const

// ---------------- Integrations (Milestone 2) ----------------
export type Availability = 'available' | 'requires_configuration' | 'planned'
export type InstallationStatus = 'pending_authorization' | 'connected' | 'error' | 'disabled'
export type CheckStatus = 'ok' | 'auth_failed' | 'forbidden' | 'rate_limited' | 'unreachable' | 'misconfigured' | 'provider_error'
export type ResourceAccess = 'available' | 'limited' | 'unavailable'

export interface ConnectorCapabilities { discovery: boolean; fullRefresh: boolean; incremental: boolean; webhooks: boolean; write: boolean }

export interface ConnectorCard {
  key: string; name: string; version: string; category: string; publisher: string; summary: string; authKind: string
  availability: Availability; availabilityNote: string | null; plannedMilestone: number | null
  capabilities: ConnectorCapabilities; custom: boolean; installed: number
}

export interface CredentialFieldSpec { key: string; label: string; secret: boolean; required: boolean; placeholder: string | null; help: string | null; pattern: string | null; multiline?: boolean }
export interface ConfigFieldSpec { key: string; label: string; required: boolean; placeholder: string | null; help: string | null; pattern: string | null; type: 'text' | 'url' }
export interface ResourceSpec { key: string; name: string; description: string; syncModes: string[]; cursorField: string | null; primaryKey: string[]; supportsDeletes: boolean; requiredScopes: string[] }

export interface ConnectorManifest {
  key: string; name: string; version: string; category: string; publisher: string; summary: string; description: string
  auth: { kind: string; fields: CredentialFieldSpec[]; oAuth: { provider: string; authorizeUrl: string } | null; scopes: string[] }
  resources: ResourceSpec[]; capabilities: ConnectorCapabilities; permissions: string[]; setupSteps: string[]; limitations: string[]
  config: ConfigFieldSpec[]; documentationUrl: string | null; availability: Availability; availabilityNote: string | null; plannedMilestone: number | null
}

export interface ConnectorDetail {
  card: ConnectorCard; manifest: ConnectorManifest; oAuthRedirectUri: string | null
  installations: { id: string; displayName: string; status: InstallationStatus; identity: string | null; lastCheckedAt: string | null }[]
}

export interface ConnectionCheck { status: CheckStatus; message: string; identity: string | null; grantedScopes: string[]; warnings: string[]; ok: boolean }

export interface ResourceCounts { total: number; available: number; limited: number; unavailable: number; selected: number; missing: number }

export interface Installation {
  id: string; connectorKey: string; connectorName: string; connectorVersion: string; latestVersion: string | null
  category: string; authKind: string; custom: boolean; displayName: string; status: InstallationStatus
  health: { status: CheckStatus | null; message: string | null; checkedAt: string | null; lastSuccessAt: string | null; consecutiveFailures: number }
  identity: string | null; grantedScopes: string[]; warnings: string[]; config: Record<string, string>; credentialHints: Record<string, string>
  credentialsUpdatedAt: string | null; credentialsExpireAt: string | null; lastDiscoveredAt: string | null; discoveryLimitations: string[]
  resources: ResourceCounts; createdAt: string; createdBy: string | null; disabledAt: string | null; sync: SyncSummary; isDemo: boolean
}

export interface FieldSchema { name: string; type: string; nullable: boolean }

export interface InstallationDetail {
  installation: Installation; manifest: ConnectorManifest | null; schemas: Record<string, FieldSchema[]> | null
  activity: { at: string; action: string; actor: string | null; summary: string | null }[]
}

export interface DiscoveredResource {
  id: string; key: string; name: string; type: string; access: ResourceAccess; parentKey: string | null; url: string | null
  estimatedCount: number | null; limitationReason: string | null; fields: FieldSchema[] | null; selected: boolean; present: boolean
  firstSeenAt: string; lastSeenAt: string
}

export interface ResourcePage { items: DiscoveredResource[]; total: number; page: number; pageSize: number; types: string[] }

export interface SpecIssue { path: string; message: string }

export interface CustomConnectorVersion { id: string; version: string; name: string; status: 'draft' | 'published' | 'superseded'; createdAt: string; updatedAt: string; publishedAt: string | null; author: string | null }

export interface CustomConnector {
  id: string; key: string; marketplaceKey: string; name: string; publishedVersion: string | null; draft: CustomConnectorVersion | null
  versions: CustomConnectorVersion[]; installations: number; createdAt: string; updatedAt: string
}

// ---------------- Ingestion (Milestone 3) ----------------
export type SyncStatus = 'queued' | 'running' | 'succeeded' | 'partial' | 'failed' | 'cancelled'
export type SyncMode = 'incremental' | 'full_refresh'

export interface SyncSummary { syncable: boolean; intervalMinutes: number | null; lastSyncAt: string | null; lastStatus: SyncStatus | null; lastSuccessAt: string | null }

export interface SyncResourceResult { resourceKey: string; name: string; status: 'succeeded' | 'partial' | 'failed' | 'skipped'; read: number; created: number; updated: number; deleted: number; error: string | null }

export interface SyncJob {
  id: string; installationId: string; installationName: string | null; status: SyncStatus; mode: SyncMode; trigger: 'manual' | 'schedule'
  requestedBy: string | null; createdAt: string; startedAt: string | null; finishedAt: string | null; durationMs: number | null
  resourcesTotal: number; resourcesDone: number; resourcesFailed: number
  records: { read: number; created: number; updated: number; unchanged: number; deleted: number }
  capReached: boolean; cancelRequested: boolean; message: string | null; warnings: string[]; results: SyncResourceResult[]
}

export interface SyncOverview {
  syncable: boolean; incremental: boolean; intervalMinutes: number | null; allowedIntervals: number[]
  lastSyncAt: string | null; lastStatus: SyncStatus | null; lastSuccessAt: string | null
  activeJob: SyncJob | null; recentJobs: SyncJob[]
  resources: { key: string; name: string; type: string; streams: string[]; counts: { stream: string; records: number; deleted: number; lastRetrievedAt: string | null }[]; checkpoints: { key: string; cursor: string; updatedAt: string }[] }[]
  records: number; deleted: number; versions: number; note: string | null
}

export interface DataStream {
  installationId: string; installationName: string; connectorKey: string; resourceKey: string; resourceName: string
  stream: string; records: number; deleted: number; lastRetrievedAt: string; lastChangedAt: string
}

export interface DataOverview { records: number; deleted: number; versions: number; streams: number; integrations: number; lastRetrievedAt: string | null; lastChangedAt: string | null; streamList: DataStream[] }

export interface RecordRow {
  id: string; installationId: string; installationName: string; resourceKey: string; stream: string; externalId: string
  title: string | null; sourceUrl: string | null; version: number; deleted: boolean; providerUpdatedAt: string | null; retrievedAt: string; changedAt: string
}

export interface Page<T> { items: T[]; total: number; page: number; pageSize: number }

export interface RecordDetail {
  id: string; title: string | null; version: number; deleted: boolean; deletedAt: string | null; data: unknown
  provenance: {
    connectorKey: string; connectorVersion: string; installationId: string; installationName: string; resourceKey: string; resourceName: string | null
    stream: string; externalId: string; sourceUrl: string | null; providerUpdatedAt: string | null; firstSeenAt: string; retrievedAt: string
    changedAt: string; lastJobId: string | null; contentHash: string
  }
  versions: { version: number; deleted: boolean; retrievedAt: string; archivedAt: string; contentHash: string; data: unknown }[]
  notice: string
}

// ---------------- Knowledge graph & memory (Milestone 4) ----------------
export interface EntitySummary {
  id: string; kind: string; title: string; status: string | null; statusCategory: string | null; sourceUrl: string | null; connectorKey: string | null
  isStub: boolean; deleted: boolean; outdated: boolean
}

export interface KnowledgeOverview {
  entities: Record<string, number>; stubs: number; identities: number
  relationships: { current: number; historical: number; rejected: number }; events: number
  memory: { passages: number; embedded: number; superseded: number; embeddingModel: string | null; embeddingState: string; embeddingMessage: string | null; lastEmbeddedAt: string | null }
  normalization: { records: number; pending: number; failed: number; lastNormalizedAt: string | null; unresolvedReferences: number; pipeline: number }
  openSuggestions: number
  normalizers: { name: string; version: string }[]
}

export interface EntityListRow { entity: EntitySummary; sourceUpdatedAt: string | null; lastSeenAt: string; connections: number }

export interface GraphNode { id: string; kind: string; title: string; status: string | null; statusCategory: string | null; isStub: boolean; deleted: boolean; outdated: boolean; depth: number }
export interface GraphEdge { id: string; from: string; to: string; type: string; current: boolean; validFrom: string; validTo: string | null; evidence: number; methods: string[]; confidence: number }
export interface GraphData { focus: string | null; nodes: GraphNode[]; edges: GraphEdge[]; truncated: boolean }

export interface RelationRow {
  id: string; type: string; direction: 'in' | 'out'; other: EntitySummary; current: boolean; validFrom: string; validTo: string | null
  explicitPeriod: boolean; method: string; confidence: number; rejected: boolean; rejectedReason: string | null; sourceRecordId: string | null
}

export interface PersonIdentity {
  id: string; namespace: string; system: string; externalId: string; email: string | null; displayName: string | null; handle: string | null
  isBot: boolean; method: string; firstSeenAt: string; lastSeenAt: string
}

export interface EntityDetail {
  entity: EntitySummary; key: string; refKey: string | null; attributes: Record<string, unknown> | null
  sourceCreatedAt: string | null; sourceUpdatedAt: string | null; firstSeenAt: string; lastSeenAt: string; deletedAtSource: string | null
  outdatedAt: string | null; outdatedNote: string | null; normalizerVersion: string | null; installationId: string | null
  mergedInto: { id: string; title: string } | null
  identities: PersonIdentity[]; identityMethods: Record<string, string>; relationships: RelationRow[]
  source: { id: string; title: string | null; stream: string; resourceKey: string; installationId: string; integration: string | null; version: number; retrievedAt: string; changedAt: string; deleted: boolean; normalizedAt: string | null } | null
  evidenceRecords: number; memoryPassages: number; timelineEvents: number; personPolicy: string | null
}

export interface EdgeEvidence {
  from: EntitySummary | null; to: EntitySummary | null; type: string
  rows: {
    id: string; current: boolean; validFrom: string; validTo: string | null; explicitPeriod: boolean; method: string; confidence: number; normalizerVersion: string
    rejected: boolean; rejectedReason: string | null; rejectedAt: string | null
    record: { id: string; title: string | null; stream: string; integration: string | null; version: number; retrievedAt: string; sourceUrl: string | null; deleted: boolean } | null
    identity: { system: string; displayName: string | null; handle: string | null; method: string } | null
  }[]
}

export interface PersonRow { entity: EntitySummary; systems: string[]; identities: number; member: boolean; bot: boolean }

export interface IdentitySuggestion {
  id: string; reason: string; detail: string | null; status: string; createdAt: string; decidedAt: string | null
  a: { entity: EntitySummary; identities: { system: string; displayName: string | null; handle: string | null; email: string | null }[] }
  b: { entity: EntitySummary; identities: { system: string; displayName: string | null; handle: string | null; email: string | null }[] }
}

export interface TimelineEvent { id: string; kind: string; occurredAt: string; summary: string; entity: EntitySummary; actor: EntitySummary | null; data: unknown; sourceRecordId: string | null }

export interface Lineage {
  normalizer: string; state: 'normalized' | 'pending' | 'failed'; normalizedAt: string | null; error: string | null
  entities: EntitySummary[]; relationships: number; events: number; memoryPassages: number; unresolvedReferences: string[]
}

export interface MemoryScore { total: number; keywordRank: number | null; similarity: number | null; recency: number }
export interface MemoryHit {
  id: string; kind: string; title: string | null; text: string; tags: string[]; occurredAt: string | null; sourceUrl: string | null
  outdated: boolean; outdatedNote: string | null; entity: EntitySummary | null; author: EntitySummary | null
  source: { recordId: string; integration: string | null; connector: string; stream: string; recordVersion: number; currentVersion: number; retrievedAt: string; deletedAtSource: boolean } | null
  score: MemoryScore
}
export interface MemorySearchResponse { query: string; mode: 'hybrid' | 'keyword' | string; modeReason: string | null; notice: string; ranking: string; items: MemoryHit[] }
export interface MemoryStatus {
  passages: number; embedded: number; kinds: Record<string, number>; signals: Record<string, number>
  embeddings: { enabled: boolean; model: string; dimensions: number; state: string; message: string | null; lastSuccessAt: string | null }
  signalNote: string
}
export interface EntityMemoryItem {
  id: string; kind: string; title: string | null; text: string; tags: string[]; occurredAt: string | null; sourceUrl: string | null
  rawRecordId: string; recordVersion: number; outdated: boolean; outdatedNote: string | null; embedded: boolean
}

// ---------------- Intelligence, investigations and agents (Milestone 5) ----------------
export type EventSeverity = 'info' | 'low' | 'medium' | 'high' | 'critical'
export type EventStatus = 'open' | 'acknowledged' | 'resolved' | 'dismissed'

export interface BusinessEvent {
  id: string; rule: string; ruleName: string; category: string; kind: 'raw' | 'inferred'; certainty: 'confirmed' | 'potential'
  severity: EventSeverity; score: number; title: string; summary: string; status: EventStatus; active: boolean
  occurredAt: string | null; firstDetectedAt: string; lastDetectedAt: string; detections: number; clearedAt: string | null
  acknowledgedAt: string | null; resolvedAt: string | null; resolutionNote: string | null; escalatedAt: string | null
  investigationId: string | null; subject: EntitySummary | null
}
export interface EventPage extends Page<BusinessEvent> { activeBySeverity: Partial<Record<EventSeverity, number>>; lastDetectedAt: string | null }
export interface EventEvidence {
  kind: 'entity' | 'relationship' | 'memory' | string; id: string; label: string; entity: EntitySummary | null; recordId: string | null
  excerpt: string | null; relationship: { from: string; to: string; type: string } | null
}
export interface EventDetail {
  event: BusinessEvent; factors: { factor: string; points: number }[]; data: Record<string, unknown>
  rule: { key: string; name: string; description: string; basis: string } | null
  evidence: EventEvidence[]; related: BusinessEvent[]; history: BusinessEvent[]
  explanation: { kind: string; certainty: string; severity: string }
}
export interface RuleParameter { key: string; label: string; default: number; min: number; max: number; unit: string; value: number }
export interface EventRule {
  key: string; name: string; category: string; description: string; basis: string; parameters: RuleParameter[]
  enabled: boolean; notifySeverity: EventSeverity; notifyRole: string; autoInvestigate: boolean; autoInvestigateSeverity: EventSeverity
  escalateAfterHours: number | null; customized: boolean; activeEvents: number; subscription: 'default' | 'all' | 'muted'
}

export type InvestigationStatus = 'queued' | 'running' | 'completed' | 'needs_review' | 'failed' | 'cancelled'
export interface InvestigationRow {
  id: string; title: string; trigger: 'manual' | 'event' | 'recurring' | string; status: InvestigationStatus; phase: string | null
  confidence: number | null; aiUsed: boolean; createdAt: string; completedAt: string | null; eventId: string | null; subjectId: string | null
  findings: number; requestedBy: string | null
}
export type FindingBasis = 'measured' | 'inferred' | 'estimated' | 'ai_interpreted'
export interface Finding {
  id: string; kind: string; statement: string; confidence: number; basis: FindingBasis; evidence: string[]; assumptions: string[]
  missingEvidence: string[]; agent: string | null; feedback: 'helpful' | 'wrong' | null; feedbackNote: string | null
}
export interface EvidenceItem {
  id: string; ref: string; kind: string; targetId: string | null; recordId: string | null; title: string; excerpt: string | null
  system: string | null; sourceUrl: string | null; sourceTimestamp: string | null; note: string | null; collectedBy: string | null
}
export interface PlanStep { agent: string; purpose: string; status: string; runId: string | null }
export interface RunSummary {
  id: string; agent: { key: string; name: string } | null; parentRunId: string | null; task: string; status: string; attempts: number; model: string | null
  startedAt: string | null; finishedAt: string | null; durationMs: number | null; toolCalls: number; llmCalls: number; llmMs: number
  promptTokens: number; completionTokens: number; confidence: number | null; error: string | null
}
export interface InvestigationDetail {
  id: string; title: string; question: string | null; trigger: string; status: InvestigationStatus; phase: string | null; plan: PlanStep[]
  conclusion: string | null; confidence: number | null; aiUsed: boolean; aiNote: string | null; impact: Record<string, unknown> | null
  createdAt: string; startedAt: string | null; completedAt: string | null; error: string | null; cancelRequested: boolean; requestedBy: string | null
  subject: EntitySummary | null; event: { id: string; title: string; severity: EventSeverity; status: EventStatus } | null
  findings: Finding[]; evidence: EvidenceItem[]; timeline: { at: string; ref: string; kind: string; title: string }[]; runs: RunSummary[]; notice: string
}
export interface InvestigationSchedule { id: string; name: string; interval: 'daily' | 'weekly'; enabled: boolean; nextRunAt: string; lastRunAt: string | null; lastInvestigationId: string | null }

export interface AgentEvaluation {
  runs: number; succeeded: number; failed: number; averageMs: number | null; averageConfidence: number | null; toolCalls: number; llmCalls: number
  llmSeconds: number; tokens: number; lastRunAt: string | null; helpful: number; wrong: number
}
export interface AgentInfo {
  id: string; key: string; name: string; responsibility: string; objectives: string; instructions: string; tools: string[]; model: string | null
  enabled: boolean; timeoutSeconds: number; maxToolCalls: number; maxLlmCalls: number; availableFromMilestone: number | null
  scope: string[]; coverage: number | null; evaluation: AgentEvaluation
}
export interface AgentsResponse {
  model: { model: string; reachable: boolean; installed: boolean; message: string; enabled: boolean }
  agents: AgentInfo[]; tools: { name: string; description: string }[]; policy: string
}
export interface AgentRunRow { id: string; investigationId: string | null; task: string; status: string; createdAt: string; durationMs: number | null; toolCalls: number; llmCalls: number; confidence: number | null; error: string | null; model: string | null }
export interface AgentStepRow { index: number; kind: 'plan' | 'tool' | 'llm' | 'delegate' | 'finding' | 'error' | string; title: string; detail: Record<string, unknown>; at: string; durationMs: number }
export interface AgentRunDetail extends RunSummary { investigationId: string | null; createdAt: string; steps: AgentStepRow[] }

// ---------------------------------------------------------------- Milestone 6: predictions & simulations

export type PredictionKind = 'completion_time' | 'deadline_risk' | 'intake_volume'
export type ModelStatus = 'ready' | 'insufficient_data' | 'failed'

export interface ModelMetrics {
  metric: 'mae' | 'brier'; unit: string; baseline: number; model: number; skill: number; candidates?: Record<string, number>
  interval?: string; interval_coverage_last_fold?: number | null; auc?: number | null; log_loss?: number; base_rate?: number; folds?: number; test_rows?: number
}
export interface PredictionModelInfo {
  id: string; kind: PredictionKind; kindName: string; version: number; status: ModelStatus; active: boolean; algorithm: string | null
  metrics: ModelMetrics | Record<string, never>
  features: { names?: string[]; labels?: Record<string, string>; medians?: Record<string, number | null>; importances?: { feature: string; importance: number; std: number }[]; imputed_values?: number; dropped_rows?: number }
  dataSummary: { examples?: number; missed?: number; excluded?: Record<string, number>; still_open?: number; label?: string; window?: { from: string; to: string } }
  rows: number; reason: string | null; versions: Record<string, string> | null; durationMs: number; trainedAt: string
}
export interface PredictionFactor { feature: string; label: string; value?: number | null; typical?: number | null; importance?: number | null }
export interface PredictionRow {
  id: string; kind: PredictionKind; kindName: string; basis: 'model' | 'history'; subject: EntitySummary | null; madeAt: string; targetDate: string | null
  value: number | null; lower: number | null; upper: number | null; probability: number | null; unit: string; factors: PredictionFactor[]
  status: 'open' | 'resolved' | 'void'; actual: number | null; resolvedAt: string | null; absoluteError: number | null; withinInterval: boolean | null
  note: string | null; modelVersion: number | null
}
export interface AccuracyRow { kind: PredictionKind; basis: string; modelVersion: number | null; resolved: number; mae: number | null; coverage: number | null; brier: number | null; baseRateBrier: number | null; observedRate: number | null }
export interface PredictionOverview {
  ml: { reachable: boolean; message: string }
  kinds: { kind: PredictionKind; name: string; active: PredictionModelInfo | null; latest: PredictionModelInfo | null; open: number }[]
  accuracy: AccuracyRow[]; lastPredictionAt: string | null
  workItems: { total: number; open: number; completedWithTime: number }
  indicators: { key: string; label: string; count: number; basis: string; sample: { id: string; title: string }[] }[]
}
export interface PredictionAccuracy {
  byKind: AccuracyRow[]; byVersion: AccuracyRow[]; voided: number
  calibration: { bucket: string; predicted: number; observed: number; count: number }[]; recent: PredictionRow[]
}
export interface ForecastSeries {
  subject: EntitySummary; madeAt: string; note: string | null
  factors: { algorithm: string; weeks: number; metrics: ModelMetrics & { backtest_weeks?: number }; anomalies: { week: string; value: number; score: number }[] }
  points: { week: string; value: number; lower: number; upper: number }[]
  history: { week: string; count: number }[]
  past: { week: string; value: number; lower: number; upper: number; actual: number; withinInterval: boolean }[]
}
export interface EntityPredictions {
  latest: PredictionRow[]; history: PredictionRow[]; unavailable: string | null
  models: { kind: PredictionKind; version: number; algorithm: string | null; metrics: ModelMetrics; trainedAt: string }[]
}
export interface PredictionRunResult { trained: string[]; scored: number; resolved: number; forecasts: number; messages: string[] }

export interface ScenarioParameters {
  deadline?: string | null; capacityChangePct?: number; removeItems?: string[]; addItems?: number; resolveDependencies?: string[]
  prioritize?: string[]; delayWeeks?: number; assumedThroughput?: number | null; externalBlockerWeeks?: number
}
export interface SimulationItemResult {
  id: string | null; title: string; added: boolean; priority: number | null; due: string | null; queuePosition: number; prioritized: boolean
  blockedBy: string[]; externalBlockers: string[]; p50Week: number; p85Week: number; p50Date: string; p85Date: string; onTimeProbability: number | null
}
export interface SimulationResult {
  status: 'ok' | 'insufficient_data'; reason?: string; label?: string; runs?: number; seed?: number; start?: string
  scope?: { open: number; removed: number; added: number; total: number }
  throughput: { source: 'measured' | 'assumed'; weeks: number; samples: number[]; mean: number; assumed: number | null }
  capacityFactor?: number; p50Weeks?: number; p85Weeks?: number; p95Weeks?: number; p50Date?: string; p85Date?: string; p95Date?: string
  deadline?: string | null; onTimeProbability?: number | null; items?: SimulationItemResult[]
  histogram?: { week: number; runs: number }[]; burndown?: { week: number; date: string; p15: number; p50: number; p85: number }[]
  sensitivity?: { capacityChangePct: number; p50Weeks: number; p85Weeks: number; onTimeProbability: number | null }[]
  graph?: { nodes: { id: string; title: string; external: boolean }[]; edges: { from: string; to: string }[] }
  assumptions?: string[]
}
export interface SimulationScenario { id: string; name: string; isBaseline: boolean; parameters: ScenarioParameters; result: SimulationResult; computedAt: string | null; createdAt: string; stale: boolean }
export interface SimulationDetail {
  id: string; name: string; container: EntitySummary | null; createdAt: string; updatedAt: string; clonedFromId: string | null
  scenarios: SimulationScenario[]; items: { id: string; title: string; priority: number | null; due: string | null; blockedBy: number }[]; throughput: number[]
}
export interface SimulationRow {
  id: string; name: string; container: EntitySummary | null; createdAt: string; updatedAt: string; clonedFromId: string | null; scenarios: number
  baseline: { status: string; p85Date: string | null; onTimeProbability: number | null; deadline: string | null } | null
}
export interface SimulationContainer { id: string; title: string; open: number; completedLast12Weeks: number }

// ---------------- Decisions and actions (Milestone 7) ----------------
export type RecommendationStatus = 'proposed' | 'accepted' | 'rejected' | 'deferred' | 'investigating' | 'obsolete' | 'completed'
export type Urgency = 'low' | 'medium' | 'high' | 'critical'
export type OutcomeStatus = 'pending' | 'met' | 'missed' | 'unknown' | 'not_applicable'
export interface SuggestedOwner { personId?: string | null; name: string; basis: string }
export interface RecommendationRow {
  id: string; title: string; source: string; template: string; status: RecommendationStatus; urgency: Urgency; priority: number; confidence: number
  groupId: string | null; groupTitle: string | null; subjectId: string | null; proposedDeadline: string | null; effortHours: number | null
  owner: SuggestedOwner | null; createdAt: string; updatedAt: string; lastDetectedAt: string; detections: number
  outcomeStatus: OutcomeStatus | null; deferredUntil: string | null; planId: string | null; evidenceCount: number
}
export interface RecommendationList { items: RecommendationRow[]; counts: Record<string, number>; lastDetectedAt: string | null }
export interface EvidenceRef { kind: string; id: string; label: string; url: string | null; detail: string | null }
export interface ProposedTask { title: string; description: string; criteria: string; effortHours: number; containerId: string | null; subjectId: string | null }
export interface RecommendationDetail {
  recommendation: RecommendationRow & {
    problem: string; rootCause: string | null; sourceId: string | null; priorityFactors: { factor: string; points: number }[] | null; confidenceBasis: string | null
    evidence: EvidenceRef[] | null; affected: { id: string; kind: string; title: string }[] | null; benefits: string[]; consequences: string[]
    alternatives: { title: string; detail: string }[] | null; dependencies: { id: string; title: string; status: string | null }[] | null
    proposedTasks: ProposedTask[] | null; effortBasis: string | null; deadlineBasis: string | null; approvalRole: string
    decisionReason: string | null; decidedBy: string | null; decidedAt: string | null; investigationId: string | null
    expectedOutcome: { kind: string; subjectId: string | null; date: string | null; statement: string } | null
    outcomeNote: string | null; outcomeAt: string | null
  }
  activity: { id: string; kind: string; note: string | null; changes: Record<string, unknown> | null; at: string; user: string | null }[]
  plans: { id: string; title: string; status: PlanStatus; createdAt: string }[]
  related: { id: string; title: string; status: RecommendationStatus; urgency: Urgency; priority: number }[]
  can: { decide: boolean; comment: boolean }
  trackRecord: TrackRecord | null
}

export type PlanStatus = 'draft' | 'pending_approval' | 'approved' | 'executing' | 'active' | 'attention' | 'completed' | 'cancelled'
export type TaskState = 'planned' | 'creating' | 'created' | 'failed' | 'done' | 'cancelled'
export interface PlanRow {
  id: string; title: string; status: PlanStatus; deadline: string | null; createdAt: string; updatedAt: string; approvedAt: string | null
  executedAt: string | null; completedAt: string | null; recommendationId: string | null; tasks: number; done: number; failed: number; overdue: number
}
export interface PlanList { items: PlanRow[]; counts: Record<string, number> }
export interface ActionTaskDto {
  id: string; order: number; title: string; description: string; completionCriteria: string; priority: 'low' | 'medium' | 'high'; effortHours: number
  dependsOn: string[]; ownerPersonId: string | null; ownerName: string | null; ownerBasis: string | null; due: string | null; dueBasis: string | null
  dueExplanation: string | null; targetInstallationId: string | null; target: string | null; targetContainerId: string | null; targetContainer: string | null
  targetConnector: string | null; state: TaskState; externalKey: string | null; externalUrl: string | null; externalStatus: string | null
  externalAssignee: string | null; externalDue: string | null; doneAt: string | null; verifiedBy: string | null; verifiedByUser: string | null
  lastCheckedAt: string | null; lastError: string | null; overdue: boolean
}
export interface TimeSlot { start: string; end: string }
export interface BookingDto {
  id: string; taskId: string | null; kind: 'focus' | 'checkpoint'; title: string; description: string | null; start: string; end: string; timeZone: string
  installationId: string | null; calendarId: string | null; attendees: string[]; reminderMinutes: number; occurrences: number; notifyAttendees: boolean
  availability: 'measured' | 'unknown'; conflicts: (TimeSlot & { calendar: string })[] | null; alternatives: TimeSlot[] | null; checkedAt: string | null
  state: 'proposed' | 'scheduled' | 'failed' | 'cancelled'; externalUrl: string | null; lastError: string | null; rescheduleReason: string | null
}
export interface ExecutionDto {
  id: string; operation: string; connector: string | null; target: string | null; status: 'running' | 'succeeded' | 'failed' | 'reused'
  request: unknown; result: unknown; error: string | null; startedAt: string; finishedAt: string | null; executedBy: string | null; approvedBy: string | null
  taskId: string | null; bookingId: string | null
}
export interface PlanDetail {
  plan: {
    id: string; title: string; goal: string; status: PlanStatus; startDate: string; deadline: string | null; timeZone: string; hoursPerDay: number
    workingDays: number[]; workdayStartHour: number; workdayEndHour: number; version: number; createdAt: string; updatedAt: string; createdBy: string | null
    submittedAt: string | null; submittedBy: string | null; approvedAt: string | null; approvedBy: string | null; approvedVersion: number | null
    approvalNote: string | null; executedAt: string | null; executedBy: string | null; completedAt: string | null; lastCheckedAt: string | null; selfApproved: boolean
  }
  recommendation: { id: string; title: string; status: RecommendationStatus; urgency: Urgency; outcomeStatus: OutcomeStatus | null } | null
  tasks: ActionTaskDto[]
  bookings: { booking: BookingDto; calendar: string | null }[]
  executions: ExecutionDto[]
  history: { action: string; summary: string; occurredAt: string; user: string | null }[]
  warnings: string[]
  can: { edit: boolean; submit: boolean; approve: boolean; execute: boolean; refresh: boolean; cancel: boolean; changeExecuted: boolean }
}
export interface ExecutionSummary { created: number; reused: number; failed: number; events: number; eventsFailed: number; tracked: number }
export interface RefreshSummary { checked: number; done: number; reopened: number; cancelled: number; errors: number; planCompleted: boolean }
export interface TaskTarget {
  installationId: string; name: string; connector: string; containerKind: string; limitations: string[]; healthy: boolean
  containers: { id: string; title: string; key: string }[]
}
export interface CalendarTarget {
  installationId: string; name: string; healthy: boolean; canWrite: boolean; writeScope: string
  calendars: { id: string; name: string; primary: boolean }[]
}
export interface ActionTargets { tasks: TaskTarget[]; calendars: CalendarTarget[] }
export interface CalendarOverview {
  bookings: { booking: BookingDto; plan: { title: string; status: PlanStatus } | null; planId: string; task: { title: string; state: TaskState; externalUrl: string | null; externalKey: string | null } | null }[]
  calendars: CalendarTarget[]
}
export interface PersonRow { entity: EntitySummary; systems: string[]; identities: number; member: boolean; bot: boolean }

// ---------------- Analytics and operations (Milestone 8) ----------------
export type KpiAggregation = 'sum' | 'rate' | 'median' | 'mean' | 'level'
export interface KpiDefinition {
  key: string; name: string; group: string; unit: string; aggregation: KpiAggregation; basis: 'measured' | 'estimated'
  higherIsBetter: boolean; projectFilter: boolean; definition: string; calculation: string; sources: string[]; permission: string; freshness: string
}
export type KpiDirection = 'improved' | 'worsened' | 'flat' | 'up' | 'down' | 'unknown'
export interface KpiSeries {
  kpi: KpiDefinition
  points: { week: string; value: number | null; n: number; partial: boolean }[]
  summary: { current: number | null; previous: number | null; change: number | null; direction: KpiDirection; currentN: number; previousN: number }
  dataAsOf: string | null; note: string | null
}
export interface SeriesResponse { weeks: number; containerId: string | null; generatedAt: string; series: KpiSeries[] }
export interface DrillResponse {
  kpi: KpiDefinition; week: string; value: number | null; total: number; truncated: boolean
  rows: { id: string; title: string; detail: string | null; value: number; at: string; link: string | null }[]
}
export interface ReportSummary {
  generatedAt: string; weeks: number; container: string | null; improved: string[]; worsened: string[]
  sentences: { key: string; group: string; direction: KpiDirection; text: string }[]
}
export interface AnalyticsContainer { id: string; title: string; kind: string; connector: string | null }
export interface AnalyticsDashboard {
  id: string; name: string; shared: boolean; mine: boolean; owner: string | null; kpis: string[]; weeks: number; containerId: string | null; createdAt: string; updatedAt: string
}
export interface WorkerStatus {
  key: string; label: string; status: 'healthy' | 'working' | 'stalled' | 'failing' | 'starting'; busySince: string | null; lastSuccessAt: string | null
  lastFailureAt: string | null; lastError: string | null; consecutiveFailures: number; runs: number; failures: number; lastDurationSeconds: number | null; expectedEverySeconds: number
}
export interface OperationalAlert {
  id: string; key: string; severity: 'warning' | 'critical'; title: string; detail: string; link: string | null
  firstSeenAt: string; lastSeenAt: string; resolvedAt: string | null; occurrences: number
}
export interface OperationsView {
  checkedAt: string
  workers: WorkerStatus[]
  queues: Record<string, number>
  failures: {
    syncs: { id: string; installationId: string; integration: string | null; status: string; message: string | null; finishedAt: string; trigger: string; retry: string }[]
    investigations: { id: string; title: string; error: string | null; completedAt: string; retry: string }[]
    executions: { id: string; planId: string; operation: string; connector: string | null; error: string | null; startedAt: string; retry: string }[]
    normalization: { id: string; title: string | null; connectorKey: string; normalizationError: string; changedAt: string }[]
  }
  alerts: OperationalAlert[]
  apiUsage: { since: string; routes: { route: string; requests: number; clientErrors: number; serverErrors: number }[]; hours: { hour: string; requests: number; errors: number }[] }
  telemetry: { metrics: string | null; otlp: boolean; logs: string }
}
export interface TrackRecord {
  key: string; source: string; template: string; total: number; accepted: number; rejected: number; met: number; missed: number
  helpful: number; notHelpful: number; acceptanceRate: number | null; outcomeMetRate: number | null; medianHoursToDecision: number | null; plansCompleted: number
}

// ---------- Milestone 9: the Shopping App demo ----------

export interface DemoStep { key: string; title: string; state: 'done' | 'in_progress' | 'todo'; detail: string; link: string | null }
export interface DemoStatus {
  phase: string | null
  steps: DemoStep[]
  story: {
    credentials: string; integration: string; savedCards: string; rollout: string; rounding: string; project: string; provider: string
    issues: { id: string; key: string; title: string; status: string | null }[]
  }
  sandbox: { id: string; kind: 'jira_issue' | 'github_issue' | 'calendar_event'; key: string; title: string | null; status: string | null; createdAt: string }[]
  statuses: string[]
}
