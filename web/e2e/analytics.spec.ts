import { test, expect, type Page } from '@playwright/test'
import AxeBuilder from '@axe-core/playwright'

const PASSWORD = 'Str0ng-Passw0rd!'
const uid = () => Math.random().toString(36).slice(2, 8)

async function expectNoSeriousA11yViolations(page: Page) {
  const results = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa']).analyze()
  const serious = results.violations.filter((v) => v.impact === 'serious' || v.impact === 'critical')
  expect(serious.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).slice(0, 3).join(' | ')}`)).toEqual([])
}

async function settleDialog(page: Page) {
  await page.getByRole('dialog').evaluate((el) => Promise.all(el.getAnimations({ subtree: true }).map((a) => a.finished)))
}

async function createOrganization(page: Page) {
  const n = uid()
  await page.goto('/create')
  await page.getByLabel('Organization name').fill(`Northwind ${n}`)
  await page.getByLabel('Your name').fill('Kai Moreno')
  await page.getByLabel('Work email').fill(`kai-${n}@northwind.test`)
  await page.getByLabel('Password', { exact: true }).fill(PASSWORD)
  await page.getByRole('checkbox').check()
  await page.getByRole('button', { name: 'Create organization' }).click()
  await expect(page).toHaveURL(/\/app\/onboarding$/)
}

test('analytics explains every KPI, says when there is no data, and saves dashboards', async ({ page }) => {
  test.setTimeout(90_000)
  await createOrganization(page)
  await page.goto('/app/analytics')
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('Analytics')

  // A new organization has no synced work: the page says so instead of showing invented numbers.
  await expect(page.getByText(/No data for these KPIs/)).toBeVisible()
  await expect(page.getByRole('heading', { name: 'Throughput', exact: true })).toBeVisible()
  const card = page.locator('article', { has: page.getByRole('heading', { name: 'Throughput', exact: true }) })
  await expect(card.locator('.kpi-value')).toHaveText('0')
  await card.getByText('How it is calculated').click()
  await expect(card.getByText(/Count of Jira issues and GitHub issues/)).toBeVisible()
  await expect(card.getByText('Sources')).toBeVisible()
  await expect(page.getByRole('heading', { name: 'Open work', exact: true })).toBeVisible()
  await expect(page.locator('article', { has: page.getByRole('heading', { name: 'Open work', exact: true }) }).getByText('estimated')).toBeVisible()
  await expectNoSeriousA11yViolations(page)

  // Range and KPI choice live in the URL; the picker lists only permitted KPIs.
  await page.getByRole('button', { name: '26 weeks' }).click()
  await expect(page).toHaveURL(/weeks=26/)
  await page.getByRole('button', { name: /^KPIs/ }).click()
  await settleDialog(page)
  const picker = page.getByRole('dialog')
  await expect(picker.getByText('Failed syncs')).toBeVisible()
  await expectNoSeriousA11yViolations(page)
  await picker.getByLabel(/^Business events detected/).check()
  await picker.getByRole('button', { name: /^Show \d+ KPIs$/ }).click()
  await expect(page.getByRole('heading', { name: 'Business events detected', exact: true })).toBeVisible()

  // Save as a dashboard; it becomes selectable.
  await page.getByRole('button', { name: 'Save as dashboard' }).click()
  await page.getByRole('dialog').getByLabel('Name').fill('Weekly delivery review')
  await page.getByRole('dialog').getByRole('button', { name: 'Save', exact: true }).click()
  await expect(page.getByLabel('Saved dashboard')).toHaveValue(/[0-9a-f-]{36}/)
  await expect(page.getByLabel('Saved dashboard').locator('option', { hasText: 'Weekly delivery review' })).toHaveCount(1)
  await expect(page.getByRole('button', { name: 'Update dashboard' })).toBeVisible()

  // Exports download real files.
  const csv = page.waitForEvent('download')
  await page.getByRole('button', { name: 'Export CSV' }).click()
  expect((await csv).suggestedFilename()).toMatch(/^prudence-kpis-.*\.csv$/)
  const md = page.waitForEvent('download')
  await page.getByRole('button', { name: 'Executive summary' }).click()
  expect((await md).suggestedFilename()).toMatch(/^prudence-summary-.*\.md$/)

  // Choosing a week lists the records behind it (none here).
  await card.getByRole('button', { name: /Show the records behind it/ }).last().click()
  await expect(page.getByRole('dialog').getByText('No records this week')).toBeVisible()
})

test('administrators see operations: workers, queues, failures and alerts', async ({ page }) => {
  await createOrganization(page)
  await page.goto('/app/administration/platform')
  await expect(page.getByRole('heading', { name: 'Operational alerts' })).toBeVisible()
  await expect(page.getByRole('heading', { name: 'Background workers' })).toBeVisible()
  await expect(page.getByRole('heading', { name: 'Queues' })).toBeVisible()
  await expect(page.getByText('Records awaiting processing')).toBeVisible()
  await page.getByRole('button', { name: 'Check now' }).click()
  await expect(page.getByText(/Checked: /).first()).toBeVisible()
  await expect(page.getByRole('heading', { name: /API usage/ })).toBeVisible()
  await expectNoSeriousA11yViolations(page)
})
