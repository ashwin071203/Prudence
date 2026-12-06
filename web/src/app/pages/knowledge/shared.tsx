import { Link } from 'react-router'
import {
  Box, CalendarDays, CircleDot, FileText, FolderGit2, FolderKanban, GitCommitHorizontal, GitPullRequest, Hash, HardDrive, ListTodo, User, Users,
} from 'lucide-react'
import type { LucideIcon } from 'lucide-react'
import { ApiError } from '../../../lib/api'
import { dateTime } from '../../../lib/format'
import type { EntitySummary } from '../../../lib/types'
import { Badge } from '../../../components/ui'

export const KINDS: Record<string, { label: string; plural: string; icon: LucideIcon }> = {
  person: { label: 'Person', plural: 'People', icon: User },
  team: { label: 'Team', plural: 'Teams', icon: Users },
  project: { label: 'Project', plural: 'Projects', icon: FolderKanban },
  repository: { label: 'Repository', plural: 'Repositories', icon: FolderGit2 },
  work_item: { label: 'Work item', plural: 'Work items', icon: ListTodo },
  pull_request: { label: 'Pull request', plural: 'Pull requests', icon: GitPullRequest },
  commit: { label: 'Commit', plural: 'Commits', icon: GitCommitHorizontal },
  document: { label: 'Document', plural: 'Documents', icon: FileText },
  database: { label: 'Database', plural: 'Databases', icon: HardDrive },
  channel: { label: 'Channel', plural: 'Channels', icon: Hash },
  meeting: { label: 'Meeting', plural: 'Meetings', icon: CalendarDays },
  record: { label: 'Record', plural: 'Records', icon: Box },
}
export const kindInfo = (kind: string) => KINDS[kind] ?? { label: kind.replace(/_/g, ' '), plural: kind.replace(/_/g, ' '), icon: CircleDot }

export function KindIcon({ kind, size = 14 }: { kind: string; size?: number }) {
  const Icon = kindInfo(kind).icon
  return <Icon size={size} aria-hidden />
}

/** Reads "A {verb} B" in the stored (outward) direction, and "B {inverse} A" from the other end. */
export const RELATIONS: Record<string, { out: string; in: string }> = {
  assigned_to: { out: 'assigned to', in: 'assignee of' },
  reported_by: { out: 'reported by', in: 'reported' },
  authored_by: { out: 'authored by', in: 'author of' },
  part_of: { out: 'part of', in: 'contains' },
  child_of: { out: 'child of', in: 'parent of' },
  blocks: { out: 'blocks', in: 'blocked by' },
  relates_to: { out: 'relates to', in: 'related to' },
  duplicates: { out: 'duplicates', in: 'duplicated by' },
  references: { out: 'references', in: 'referenced by' },
  resolves: { out: 'resolves', in: 'resolved by' },
  discussed_in: { out: 'discussed in', in: 'discusses' },
  owned_by: { out: 'owned by', in: 'owner of' },
  last_edited_by: { out: 'last edited by', in: 'last edited' },
  organized_by: { out: 'organized by', in: 'organizer of' },
  invites: { out: 'invites', in: 'invited to' },
  led_by: { out: 'led by', in: 'leads' },
  member_of: { out: 'member of', in: 'has member' },
}
export const relationLabel = (type: string, direction: 'in' | 'out' = 'out') => RELATIONS[type]?.[direction] ?? type.replace(/_/g, ' ')

export const METHODS: Record<string, string> = {
  structured: 'Read from a structured field of the source record (for example an assignee or parent field).',
  history: 'Reconstructed from the change history the provider returned.',
  text_reference: 'Found as a reference in text (for example "Fixes #12" or a Jira key). Text references are less certain than structured fields.',
  manual: 'Added by a person in PRUDENCE.',
  directory: 'From PRUDENCE team membership.',
}

export const STATUS_TONE: Record<string, 'ok' | 'warn' | 'info' | 'danger' | undefined> = {
  done: 'ok', in_progress: 'info', open: undefined, cancelled: 'danger', scheduled: 'info', unknown: undefined,
}

export function EntityFlags({ e }: { e: Pick<EntitySummary, 'isStub' | 'deleted' | 'outdated'> }) {
  return (
    <>
      {e.isStub && <Badge title="Mentioned by another record, but PRUDENCE has not read this item itself.">mentioned only</Badge>}
      {e.deleted && <Badge tone="warn" title="The provider no longer returns this item. It is kept for history.">deleted at source</Badge>}
      {e.outdated && <Badge tone="warn" title="A curator marked this as outdated.">outdated</Badge>}
    </>
  )
}

export function EntityStatus({ e }: { e: Pick<EntitySummary, 'status' | 'statusCategory'> }) {
  if (!e.status) return null
  return <Badge tone={STATUS_TONE[e.statusCategory ?? 'unknown']} title={e.statusCategory ? `Status category: ${e.statusCategory.replace(/_/g, ' ')}` : undefined}>{e.status}</Badge>
}

export function EntityLink({ e, showKind }: { e: EntitySummary; showKind?: boolean }) {
  return (
    <span className="entity-link">
      <KindIcon kind={e.kind} />
      <Link to={`/app/organization-map/entities/${e.id}`}>{e.title}</Link>
      {showKind && <span className="subtle">{kindInfo(e.kind).label.toLowerCase()}</span>}
    </span>
  )
}

export function period(validFrom: string, validTo: string | null, explicit: boolean): string {
  const from = dateTime(validFrom)
  if (validTo) return `${explicit ? '' : 'observed '}${from} → ${dateTime(validTo)}`
  return `${explicit ? 'since' : 'observed since'} ${from}`
}

export const errorText = (e: unknown, fallback: string) => (e instanceof ApiError ? (e.detail ?? e.title) : fallback)
