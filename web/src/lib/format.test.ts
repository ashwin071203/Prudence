import { describe, expect, it } from 'vitest'
import { humanizeAction, initials, relativeTime } from './format'
import { assignableRoles } from '../app/pages/admin/InviteForm'

describe('format', () => {
  it('builds initials from names', () => {
    expect(initials('Ava Chen')).toBe('AC')
    expect(initials('  priya  ')).toBe('P')
    expect(initials('Jean Luc Picard')).toBe('JP')
    expect(initials('')).toBe('?')
  })
  it('humanizes audit actions', () => {
    expect(humanizeAction('member.role_changed')).toBe('Member role changed')
  })
  it('formats relative time', () => {
    const now = Date.parse('2026-01-01T12:00:00Z')
    expect(relativeTime('2026-01-01T11:59:50Z', now)).toBe('just now')
    expect(relativeTime('2026-01-01T09:00:00Z', now)).toBe('3 hours ago')
    expect(relativeTime(null)).toBe('—')
  })
})

describe('role assignment mirrors the server rule', () => {
  it('owners can grant any role', () => expect(assignableRoles('Owner')).toEqual(['Owner', 'Admin', 'Manager', 'Analyst', 'Viewer']))
  it('admins grant only below themselves', () => expect(assignableRoles('Admin')).toEqual(['Manager', 'Analyst', 'Viewer']))
  it('managers grant analysts and viewers', () => expect(assignableRoles('Manager')).toEqual(['Analyst', 'Viewer']))
  it('viewers grant nothing', () => expect(assignableRoles('Viewer')).toEqual([]))
})
