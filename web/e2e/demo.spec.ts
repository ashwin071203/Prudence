import { test, expect, type Page } from '@playwright/test'
import AxeBuilder from '@axe-core/playwright'

const PASSWORD = 'Str0ng-Passw0rd!'
const uid = () => Math.random().toString(36).slice(2, 8)

async function expectNoSeriousA11yViolations(page: Page) {
  const results = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa']).analyze()
  const serious = results.violations.filter((v) => v.impact === 'serious' || v.impact === 'critical')
  expect(serious.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).slice(0, 3).join(' | ')}`)).toEqual([])
}

test('the Shopping App demo opens in its own organization, prepares itself and is labelled as fictional', async ({ page }) => {
  test.setTimeout(180_000)
  const n = uid()
  await page.goto('/create')
  await page.getByLabel('Organization name').fill(`Northwind ${n}`)
  await page.getByLabel('Your name').fill('Kai Moreno')
  await page.getByLabel('Work email').fill(`kai-${n}@northwind.test`)
  await page.getByLabel('Password', { exact: true }).fill(PASSWORD)
  await page.getByRole('checkbox').check()
  await page.getByRole('button', { name: 'Create organization' }).click()
  await expect(page).toHaveURL(/\/app\/onboarding$/)

  // The real organization offers the demo; it is not a demo itself.
  await page.goto('/app')
  await page.getByRole('link', { name: /Explore the demo/ }).click()
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('The Shopping App demo')
  await expect(page.getByText('Demo organization.')).toHaveCount(0)
  await page.getByRole('button', { name: 'Open the demo' }).click()

  // Now inside the demo organization: banner, badge and the walkthrough.
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('Shopping App demo', { timeout: 30_000 })
  await expect(page.getByText('Demo organization.')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Switch organization' })).toContainText('Brightcart')
  await expect(page.getByText(/fictional records in 5 demo integrations/)).toBeVisible()
  // Preparation runs the normal pipeline in the background; the steps update by themselves.
  await expect(page.getByText(/3 of the 3 story issues are in the knowledge graph/)).toBeVisible({ timeout: 120_000 })
  await expect(page.getByText(/active events, including/)).toBeVisible({ timeout: 60_000 })
  await expect(page.getByRole('cell', { name: /SHOP-210/ })).toBeVisible()
  await expectNoSeriousA11yViolations(page)

  // Demo integrations explain what they cannot do.
  await page.goto('/app/integrations')
  await expect(page.getByText('Jira — Brightcart (demo)')).toBeVisible()
  await page.getByText('Jira — Brightcart (demo)').click()
  await expect(page.getByText(/Demo integration\./)).toBeVisible()
  await expect(page.getByRole('button', { name: 'Discover resources' })).toHaveCount(0)

  // Playing the team in the demo Jira.
  await page.goto('/app/demo')
  await page.getByLabel('New status for SHOP-205').selectOption('Done')
  await expect(page.getByText(/SHOP-205 moved from In Progress to Done/)).toBeVisible({ timeout: 45_000 })
})
