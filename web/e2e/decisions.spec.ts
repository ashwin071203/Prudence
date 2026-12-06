import { test, expect, type Page } from '@playwright/test'
import AxeBuilder from '@axe-core/playwright'

const PASSWORD = 'Str0ng-Passw0rd!'
const uid = () => Math.random().toString(36).slice(2, 8)

async function expectNoSeriousA11yViolations(page: Page) {
  const results = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa']).analyze()
  const serious = results.violations.filter((v) => v.impact === 'serious' || v.impact === 'critical')
  expect(serious.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).slice(0, 3).join(' | ')}`)).toEqual([])
}

async function createOrganization(page: Page) {
  const n = uid()
  await page.goto('/create')
  await page.getByLabel('Organization name').fill(`Tailspin ${n}`)
  await page.getByLabel('Your name').fill('Ines Duarte')
  await page.getByLabel('Work email').fill(`ines-${n}@tailspin.test`)
  await page.getByLabel('Password', { exact: true }).fill(PASSWORD)
  await page.getByRole('checkbox').check()
  await page.getByRole('button', { name: 'Create organization' }).click()
  await expect(page).toHaveURL(/\/app\/onboarding$/)
}

test('empty decision, action and calendar views explain what fills them', async ({ page }) => {
  await createOrganization(page)
  await page.goto('/app/decisions')
  await expect(page.getByText('No open recommendations')).toBeVisible()
  await expectNoSeriousA11yViolations(page)
  await page.goto('/app/action-center')
  await expect(page.getByText('No open action plans')).toBeVisible()
  await expectNoSeriousA11yViolations(page)
  await page.goto('/app/calendar')
  await expect(page.getByText('Nothing booked')).toBeVisible()
  await expect(page.getByText('No Google Calendar connected')).toBeVisible()
  await expectNoSeriousA11yViolations(page)
})

test('a recommendation is decided, planned, approved, executed and verified done', async ({ page }) => {
  test.setTimeout(120_000)
  await createOrganization(page)

  // Record a recommendation by hand (detected ones need synced data; the backend tests cover those).
  await page.goto('/app/decisions')
  await page.getByRole('button', { name: 'New recommendation' }).click()
  const dialog = page.getByRole('dialog')
  await dialog.getByLabel('Title', { exact: true }).fill('Stabilise the release checklist')
  await dialog.getByLabel('Problem').fill('Two of the last three releases slipped because the checklist was incomplete.')
  await dialog.getByLabel('Urgency').selectOption('high')
  await dialog.getByLabel('Task 1 title').fill('Write the missing release steps')
  await dialog.getByRole('button', { name: 'Add task' }).click()
  await dialog.getByLabel('Task 2 title').fill('Dry-run the checklist')
  await dialog.getByRole('button', { name: 'Create' }).click()
  await expect(page).toHaveURL(/\/app\/decisions\/[0-9a-f-]+$/)
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('Stabilise the release checklist')
  await expect(page.getByText('Proposed', { exact: true })).toBeVisible()
  await expectNoSeriousA11yViolations(page)

  // Rejecting needs a reason; cancel and accept instead.
  await page.getByRole('button', { name: 'Reject' }).click()
  await expect(page.getByRole('dialog').getByLabel('Why are you rejecting it?')).toBeVisible()
  await page.getByRole('dialog').getByRole('button', { name: 'Cancel' }).click()
  await page.getByRole('button', { name: 'Accept', exact: true }).click()
  await expect(page.getByText('Accepted', { exact: true }).first()).toBeVisible()

  // Draft the plan: tasks come from the recommendation and have no external target.
  await page.getByRole('button', { name: 'Plan actions' }).click()
  await expect(page).toHaveURL(/\/app\/action-center\/[0-9a-f-]+$/)
  await expect(page.getByText('Write the missing release steps')).toBeVisible()
  await expect(page.getByText('Dry-run the checklist')).toBeVisible()
  await expect(page.getByText(/tracked in PRUDENCE only/).first()).toBeVisible()
  await expectNoSeriousA11yViolations(page)

  // Approval: submit, then approve (the same person — recorded as a self-approval).
  await page.getByRole('button', { name: 'Submit for approval' }).click()
  await expect(page.getByText('Awaiting approval', { exact: true })).toBeVisible()
  await page.getByRole('button', { name: 'Approve' }).click()
  await expect(page.getByRole('dialog').getByText(/recorded and shown as a self-approval/)).toBeVisible()
  await page.getByRole('dialog').getByRole('button', { name: 'Approve' }).click()
  await expect(page.getByText('self-approved')).toBeVisible()

  // Execute: nothing external, both tasks are tracked in PRUDENCE.
  await page.getByRole('button', { name: 'Execute' }).click()
  await expect(page.getByRole('dialog').getByText('2 in PRUDENCE only')).toBeVisible()
  await page.getByRole('button', { name: 'Execute now' }).click()
  await expect(page.getByRole('dialog').getByText('2 task(s) tracked in PRUDENCE only')).toBeVisible()
  await page.getByRole('dialog').getByRole('button', { name: 'Close', exact: true }).last().click()
  await expect(page.getByText('In progress', { exact: true })).toBeVisible()

  // A person verifies each tracked task; the plan then completes.
  await page.getByRole('button', { name: 'Done' }).first().click()
  await expect(page.getByRole('button', { name: 'Done' })).toHaveCount(1)
  await page.getByRole('button', { name: 'Done' }).click()
  await expect(page.getByText('Completed', { exact: true }).first()).toBeVisible()
  await expect(page.getByText(/verified by Ines Duarte/).first()).toBeVisible()
  await expect(page.getByText(/Approved .* \(version/).first()).toBeVisible()

  // The recommendation reflects the finished plan, and the audit-backed history is visible.
  await page.getByRole('link', { name: 'Stabilise the release checklist' }).click()
  await expect(page.getByText('Completed', { exact: true }).first()).toBeVisible()
  await expect(page.getByText('Action plan drafted', { exact: true })).toBeVisible()
})
