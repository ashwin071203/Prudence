import { test, expect, type Page } from '@playwright/test'
import AxeBuilder from '@axe-core/playwright'

const PASSWORD = 'Str0ng-Passw0rd!'
const uid = () => Math.random().toString(36).slice(2, 8)

async function expectNoSeriousA11yViolations(page: Page) {
  const results = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa']).analyze()
  const serious = results.violations.filter((v) => v.impact === 'serious' || v.impact === 'critical')
  expect(serious.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).slice(0, 3).join(' | ')}`)).toEqual([])
}

async function createOrganization(page: Page, n: string) {
  await page.goto('/create')
  await page.getByLabel('Organization name').fill(`Northwind ${n}`)
  await page.getByLabel('Your name').fill('Ava Chen')
  await page.getByLabel('Work email').fill(`ava-${n}@northwind.test`)
  await page.getByLabel('Password', { exact: true }).fill(PASSWORD)
  await page.getByRole('checkbox').check()
  await page.getByRole('button', { name: 'Create organization' }).click()
  await expect(page).toHaveURL(/\/app\/onboarding$/)
}

test.describe('Landing', () => {
  test('renders the story and reports real module availability', async ({ page }) => {
    await page.goto('/')
    await expect(page.getByRole('heading', { level: 1 })).toContainText('has been missing')
    const modules = page.locator('#modules')
    await modules.scrollIntoViewIfNeeded()
    await expect(modules.getByText('Available').first()).toBeVisible()
    await expect(modules.getByText('Analytics', { exact: true }).first()).toBeVisible()
    await expect(modules.getByText(/^Milestone \d+$/)).toHaveCount(0) // every module is built
    await expect(page.getByText('Illustrative preview · sample data · not a live organization')).toBeVisible()
    await page.getByRole('tab', { name: /Investigate/ }).click()
    await expect(page.getByRole('tabpanel')).toContainText('Agents gather evidence')
    await expectNoSeriousA11yViolations(page)
  })

  test('primary call to action leads to organization creation', async ({ page }) => {
    await page.goto('/')
    await page.getByRole('link', { name: 'Create your organization' }).first().click()
    await expect(page).toHaveURL(/\/create$/)
    await expectNoSeriousA11yViolations(page)
  })
})

test.describe('Authentication', () => {
  test('client-side validation and server errors are shown on the fields', async ({ page }) => {
    await page.goto('/create')
    await page.getByRole('button', { name: 'Create organization' }).click()
    await expect(page.getByText('Enter a valid email address.')).toBeVisible()
    await expect(page.getByText('Please confirm to continue.')).toBeVisible()

    await page.goto('/sign-in')
    await page.getByLabel('Work email').fill(`nobody-${uid()}@northwind.test`)
    await page.getByLabel('Password', { exact: true }).fill('Wrong-Passw0rd')
    await page.getByRole('button', { name: 'Sign in' }).click()
    await expect(page.getByText('Email or password is incorrect.')).toBeVisible()
  })

  test('protected routes redirect to sign-in', async ({ page }) => {
    await page.goto('/app/administration')
    await expect(page).toHaveURL(/\/sign-in$/)
    await expectNoSeriousA11yViolations(page)
  })
})

test('full organization lifecycle: create → onboard → invite → accept → govern', async ({ page, browser }) => {
  test.setTimeout(150_000) // the longest journey in the suite: two users, two browser contexts
  const n = uid()
  await createOrganization(page, n)

  // Onboarding — profile
  await page.getByLabel('Industry').selectOption('Software & SaaS')
  await page.getByLabel('Size').selectOption('11–50')
  await page.getByRole('button', { name: 'Continue' }).click()
  // Focus
  await page.getByText('Project delivery').click()
  await page.getByText('Engineering', { exact: true }).click()
  await page.getByRole('button', { name: 'Continue' }).click()
  // Invite
  await page.getByLabel('Email').fill(`ben-${n}@northwind.test`)
  await page.getByLabel('Role').selectOption('Manager')
  await page.getByRole('button', { name: 'Invite' }).click()
  await expect(page.getByText('Email delivery is not configured')).toBeVisible()
  const inviteUrl = await page.getByLabel(/Invitation link for/).inputValue()
  expect(inviteUrl).toContain('/invite/')
  await page.getByRole('button', { name: 'Continue' }).click()
  // Founding connectors are offered as real, installable choices
  await expect(page.getByRole('button', { name: 'Jira Cloud' })).toBeVisible()
  await page.getByRole('button', { name: 'Finish setup' }).click()

  // Overview — measured metrics with provenance
  await expect(page).toHaveURL(/\/app$/)
  await expect(page.getByRole('heading', { level: 1 })).toContainText('Ava')
  const members = page.getByRole('article', { name: 'Members' })
  await expect(members.locator('.metric-value')).toHaveText('1')
  await expect(page.getByRole('article', { name: 'Pending invitations' }).locator('.metric-value')).toHaveText('1')
  await expect(page.getByRole('article', { name: 'Connected applications' }).locator('.metric-value')).toHaveText('0')
  await members.getByRole('button', { name: /How Members is calculated/ }).click()
  await expect(page.getByText('PRUDENCE directory · memberships')).toBeVisible()
  await page.keyboard.press('Escape')
  await expectNoSeriousA11yViolations(page)

  // Perspectives
  await page.getByRole('tab', { name: 'Technical' }).click()
  await expect(page.getByText('PostgreSQL + pgvector')).toBeVisible()
  await expect(page.getByText('Healthy').first()).toBeVisible()
  await page.getByRole('tab', { name: 'Operational' }).click()
  await expect(page.getByText('Completed onboarding')).toBeVisible()

  // Teams
  await page.goto('/app/administration/teams')
  await page.getByRole('button', { name: 'New team' }).click()
  await page.getByLabel('Name').fill('Platform Engineering')
  await page.getByLabel('Description').fill('Payments and checkout')
  await page.getByRole('dialog').getByRole('checkbox').first().check()
  await page.getByRole('button', { name: 'Create team' }).click()
  await expect(page.getByRole('heading', { name: 'Platform Engineering' })).toBeVisible()

  // Command palette search finds the team
  await page.keyboard.press('Control+k')
  await page.getByPlaceholder(/Search people, teams/).fill('Platform')
  await expect(page.getByRole('option', { name: /Platform Engineering/ })).toBeVisible()
  await page.keyboard.press('Escape')

  // Audit log records everything
  await page.goto('/app/administration/audit')
  await expect(page.getByRole('cell', { name: 'team.created' })).toBeVisible()
  await expect(page.getByRole('cell', { name: 'invitation.created' })).toBeVisible()
  await page.getByRole('button', { name: 'Show details' }).first().click()
  await expect(page.getByText('Correlation ID')).toBeVisible()

  // Session survives reload (HttpOnly refresh cookie)
  await page.reload()
  await expect(page.getByRole('cell', { name: 'team.created' })).toBeVisible()

  // Invitee accepts in a separate browser context
  const ctx = await browser.newContext()
  const invitee = await ctx.newPage()
  await invitee.goto(inviteUrl.replace(/^https?:\/\/[^/]+/, ''))
  await expect(invitee.getByRole('heading', { level: 1 })).toContainText(`Northwind ${n}`)
  await invitee.getByLabel('Your name').fill('Ben Ortiz')
  await invitee.getByLabel('Choose a password').fill(PASSWORD)
  await invitee.getByRole('button', { name: 'Accept and continue' }).click()
  await expect(invitee).toHaveURL(/\/app$/)

  // Managers cannot read the audit log (server-enforced; UI explains)
  await invitee.goto('/app/administration/audit')
  await expect(invitee.getByText("You don't have access to this")).toBeVisible()

  // Owner promotes the manager → the invitee receives a live notification
  await page.goto('/app/administration')
  await page.getByLabel('Role for Ben Ortiz').selectOption('Admin')
  await expect(page.getByText('Ben Ortiz is now Admin.')).toBeVisible()
  await invitee.goto('/app')
  await invitee.getByRole('button', { name: /Notifications, 1 unread/ }).click()
  await expect(invitee.getByText('Your role is now Admin')).toBeVisible()
  // ...and the new permission is effective immediately.
  await invitee.goto('/app/administration/audit')
  await expect(invitee.getByRole('cell', { name: 'member.role_changed' })).toBeVisible()

  // Sign out ends the session
  await invitee.getByRole('button', { name: 'Account menu' }).click()
  await invitee.getByRole('menuitem', { name: 'Sign out' }).click()
  await expect(invitee).toHaveURL(/\/sign-in$/)
  await invitee.goto('/app')
  await expect(invitee).toHaveURL(/\/sign-in$/)
  await ctx.close()
})

test('former placeholder routes are real pages and unknown routes say so', async ({ page }) => {
  await createOrganization(page, uid())
  await page.goto('/app/analytics')
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('Analytics')
  await expect(page.getByText('Not available yet — by design.')).toHaveCount(0)
  await page.goto('/app/does-not-exist')
  await expect(page.getByText('This page does not exist')).toBeVisible()
})

test('every primary navigation item resolves to a working page', async ({ page }) => {
  await createOrganization(page, uid())
  await page.goto('/app')
  const links = page.getByRole('navigation', { name: 'Main' }).getByRole('link')
  await expect(links).toHaveCount(17) // brand mark + 16 modules
  const count = await links.count()
  for (let i = 1; i < count; i++) {
    const link = links.nth(i)
    const href = await link.getAttribute('href')
    await link.click()
    await expect(page).toHaveURL(new RegExp(`${href}$`))
    await expect(page.getByRole('heading', { level: 1 })).toBeVisible()
  }
})
