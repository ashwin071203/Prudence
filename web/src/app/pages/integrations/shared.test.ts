import { describe, expect, it } from 'vitest'
import { ApiError } from '../../../lib/api'
import { checkFromError, fieldSpecs, serverFieldErrors, splitValues, validateFields } from './shared'

const fields = fieldSpecs(
  [{ key: 'siteUrl', label: 'Jira site', required: true, placeholder: null, help: 'Your Jira Cloud address.', pattern: '^https://[A-Za-z0-9-]+\\.atlassian\\.net/?$', type: 'text' },
   { key: 'url', label: 'Server URL', required: false, placeholder: null, help: null, pattern: null, type: 'url' }],
  [{ key: 'token', label: 'Personal access token', secret: true, required: true, placeholder: null, help: null, pattern: '^ghp_[A-Za-z0-9]{4,}$' },
   { key: 'note', label: 'Note', secret: false, required: false, placeholder: null, help: null, pattern: null }],
)

describe('integration form helpers', () => {
  it('reports required, pattern and url problems under API field names', () => {
    const errors = validateFields(fields, { 'config.siteUrl': 'https://evil.example', 'config.url': 'mcp.example.com' })
    expect(errors['config.siteUrl']).toBe('Your Jira Cloud address.')
    expect(errors['config.url']).toMatch(/https/)
    expect(errors['credentials.token']).toMatch(/required/)
    expect(errors['credentials.note']).toBeUndefined()
  })

  it('accepts valid values', () => {
    expect(validateFields(fields, { 'config.siteUrl': 'https://acme.atlassian.net', 'credentials.token': 'ghp_abcd1234' })).toEqual({})
  })

  it('splits flat values into config and credentials, trimming and dropping blanks', () => {
    expect(splitValues({ displayName: 'x', 'config.siteUrl': ' https://a.atlassian.net ', 'credentials.token': 'ghp_1', 'credentials.note': '  ' }))
      .toEqual({ config: { siteUrl: 'https://a.atlassian.net' }, credentials: { token: 'ghp_1' } })
  })

  it('extracts the connection check and field errors from problem responses', () => {
    const check = { status: 'auth_failed', message: 'Bad credentials.', identity: null, grantedScopes: [], warnings: [], ok: false }
    const err = new ApiError(422, 'Connection check failed', 'Bad credentials.', {}, { check })
    expect(checkFromError(err)).toEqual(check)
    expect(checkFromError(new Error('x'))).toBeNull()
    expect(serverFieldErrors(new ApiError(400, 'Invalid', undefined, { 'credentials.token': ['Nope.', 'Second'] }))).toEqual({ 'credentials.token': 'Nope.' })
  })
})
