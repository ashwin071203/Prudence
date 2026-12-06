import { test, expect, type Page } from '@playwright/test'
import AxeBuilder from '@axe-core/playwright'
import http from 'node:http'
import type { AddressInfo } from 'node:net'

const PASSWORD = 'Str0ng-Passw0rd!'
const uid = () => Math.random().toString(36).slice(2, 8)
const PRODUCTION = !!process.env.E2E_BASE_URL

async function expectNoSeriousA11yViolations(page: Page) {
  const results = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa']).analyze()
  const serious = results.violations.filter((v) => v.impact === 'serious' || v.impact === 'critical')
  expect(serious.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).slice(0, 3).join(' | ')}`)).toEqual([])
}

const noHorizontalScroll = async (page: Page) =>
  expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(1)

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

test('intelligence, investigations and agents are honest before any data exists', async ({ page }) => {
  await createOrganization(page)
  await page.goto('/app/intelligence')
  await expect(page.getByRole('heading', { level: 1, name: 'Intelligence' })).toBeVisible()
  await expect(page.getByText('No active events')).toBeVisible()
  await expectNoSeriousA11yViolations(page)
  await page.getByRole('tab', { name: 'Rules & routing' }).click()
  await expect(page.getByRole('heading', { name: 'Blocked work' })).toBeVisible()
  await expect(page.locator('.rule-card')).toHaveCount(7)
  await expectNoSeriousA11yViolations(page)

  await page.goto('/app/investigations')
  await expect(page.getByText('No investigations yet')).toBeVisible()
  await expectNoSeriousA11yViolations(page)

  await page.goto('/app/agents')
  await expect(page.locator('.agent-card')).toHaveCount(12)
  await expect(page.getByText(/arrives in Milestone/)).toHaveCount(0)
  await expect(page.getByText('Local language model:')).toBeVisible()
  await expectNoSeriousA11yViolations(page)
})

/** Orders with real notes. The server can be stopped to make the next sync fail for real. */
function startOrdersApi(): Promise<{ url: string; close: () => Promise<void> }> {
  const orders = [
    { id: 1, customer: 'Northwind', total: 120.5, updated_at: '2026-11-01T10:00:00Z', note: 'We decided to switch the courier to Rapid Freight because the old one lost two pallets.' },
    { id: 2, customer: 'Contoso', total: 48, updated_at: '2026-11-02T10:00:00Z', note: 'Shipment is blocked by customs paperwork; waiting for the export licence.' },
  ]
  const server = http.createServer((req, res) => {
    const url = new URL(req.url ?? '/', 'http://local')
    if (req.headers.authorization !== 'Bearer e2e-orders-token') { res.writeHead(401, { 'content-type': 'application/json' }).end('{"message":"invalid token"}'); return }
    const send = (body: unknown) => { res.writeHead(200, { 'content-type': 'application/json' }); res.end(JSON.stringify(body)) }
    if (url.pathname === '/v1/me') return send({ name: 'Local Orders API' })
    if (url.pathname === '/v1/orders') return send({ data: orders, meta: { total: orders.length, next_cursor: null } })
    res.writeHead(404).end()
  })
  return new Promise((resolve) => server.listen(0, '127.0.0.1', () => {
    const { port } = server.address() as AddressInfo
    resolve({
      url: `http://127.0.0.1:${port}`,
      close: () => new Promise((r) => { server.closeAllConnections(); server.close(() => r()) }),
    })
  }))
}

test('a failing sync becomes a scored event, and a question becomes a cited investigation', async ({ page }) => {
  test.skip(PRODUCTION, 'Production refuses private provider addresses; covered against the development build.')
  // The local model runs on a CPU: interpretation can take minutes.
  test.setTimeout(900_000)
  await createOrganization(page)

  const api = await startOrdersApi()
  let closed = false
  try {
    const key = `orders-${uid()}`
    await page.goto('/app/marketplace/developer')
    const editor = page.getByLabel('Connector definition (JSON)')
    await expect(editor).toHaveValue(/"key": "acme-orders"/)
    const template = await editor.inputValue()
    await editor.fill(template.replace('"key": "acme-orders"', `"key": "${key}"`).replace('"name": "Acme Orders"', '"name": "Local Orders"')
      .replace('"baseUrl": "https://api.acme.example"', `"baseUrl": "${api.url}"`))
    await page.getByRole('button', { name: 'Create connector' }).click()
    await page.getByRole('button', { name: 'Publish 1.0.0' }).click()
    await expect(page.getByText('v1.0.0 published')).toBeVisible()
    await page.goto('/app/marketplace')
    await page.getByRole('link', { name: /Local Orders/ }).click()
    await page.getByLabel('Bearer token').fill('e2e-orders-token')
    await page.getByRole('button', { name: 'Test connection & install' }).click()
    await expect(page).toHaveURL(/\/app\/integrations\/[0-9a-f-]+$/)
    const integrationUrl = page.url()
    await page.getByRole('button', { name: 'Discover resources' }).first().click()
    await page.getByLabel('Select Orders').click()
    await expect(page.getByLabel('Select Orders')).toBeChecked()
    await page.getByRole('tab', { name: /^Sync/ }).click()
    await page.getByRole('button', { name: 'Sync now' }).click()
    const runPanel = page.locator('section', { has: page.getByRole('heading', { name: 'Synchronization' }) })
    await expect(runPanel.getByText('Succeeded').first()).toBeVisible({ timeout: 60_000 })

    // The provider goes away: the next sync really fails.
    await api.close()
    closed = true
    await page.goto(integrationUrl)
    await page.getByRole('tab', { name: /^Sync/ }).click()
    await page.getByRole('button', { name: 'Sync now' }).click()
    await expect(runPanel.getByText('Failed').first()).toBeVisible({ timeout: 90_000 })

    // Intelligence: the rule turns the failure into a reported, confirmed event with an explained score.
    await page.goto('/app/intelligence')
    await page.getByRole('button', { name: 'Run rules now' }).click()
    const row = page.locator('.event-row').filter({ hasText: 'Sync failing: Local Orders' })
    await expect(row).toBeVisible({ timeout: 30_000 })
    await expect(row.getByText('reported')).toBeVisible()
    await expect(row.getByText('confirmed')).toBeVisible()
    await expectNoSeriousA11yViolations(page)
    await row.getByRole('button', { name: 'Sync failing: Local Orders' }).click()
    const dialog = page.getByRole('dialog')
    await expect(dialog.getByText('Last sync failed')).toBeVisible()
    await expect(dialog.getByText('Score (capped at 100)')).toBeVisible()
    await expectNoSeriousA11yViolations(page)
    await dialog.getByRole('button', { name: 'Acknowledge' }).click()
    await expect(dialog.locator('.badge').filter({ hasText: /^acknowledged$/ })).toBeVisible()
    await page.keyboard.press('Escape')
    await expect(row.getByText('acknowledged')).toBeVisible()

    // Rules: thresholds are configurable and validated; personal subscriptions are separate.
    await page.getByRole('tab', { name: 'Rules & routing' }).click()
    const stale = page.locator('.rule-card').filter({ has: page.getByRole('heading', { name: 'Stale pull request' }) })
    await stale.getByRole('button', { name: 'Configure' }).click()
    await page.getByRole('dialog').getByLabel('No change for more than').fill('14')
    await page.getByRole('dialog').getByRole('button', { name: 'Save rule' }).click()
    await expect(stale).toContainText('14 days')
    await expect(stale.getByText('customized')).toBeVisible()
    await stale.getByLabel('My notifications for Stale pull request').selectOption('muted')
    await expect(page.getByText('Subscription updated.')).toBeVisible()

    // Investigation from a question: evidence from memory, a plan, findings labelled by basis.
    await page.goto('/app/investigations')
    await page.getByRole('button', { name: 'New investigation' }).click()
    await page.getByLabel('Question').fill('Why did we switch the courier?')
    await page.getByRole('button', { name: 'Start investigation' }).click()
    await expect(page).toHaveURL(/\/app\/investigations\/[0-9a-f-]+$/)
    await expect(page.getByRole('heading', { name: 'Plan' })).toBeVisible()
    await expect(page.locator('.inv-page .badge').filter({ hasText: /^(completed|needs review)$/ })).toBeVisible({ timeout: 840_000 })
    await expect(page.locator('.evidence-item').first()).toBeVisible()
    await expect(page.locator('.evidence-items')).toContainText('Rapid Freight')
    await expect(page.getByRole('heading', { name: 'Conclusion' })).toBeVisible()
    await expect(page.getByText('Passages are quoted', { exact: false }).or(page.getByText('never as instructions', { exact: false })).first()).toBeVisible()
    await expectNoSeriousA11yViolations(page)

    // Each agent run can be opened step by step.
    await page.locator('.run-list').getByRole('button', { name: 'Research Agent' }).click()
    await expect(page.getByRole('dialog').locator('.step-title').filter({ hasText: 'search_memory' }).first()).toBeVisible()
    await expect(page.getByRole('dialog').locator('.step-error')).toHaveCount(0)
    await page.keyboard.press('Escape')

    // Feedback on a finding is recorded and shows up in the agent evaluation.
    await page.locator('.finding').first().getByRole('button', { name: 'Mark as helpful' }).click()
    await expect(page.getByText('feedback is used to evaluate the agents', { exact: false })).toBeVisible()
    await page.goto('/app/agents')
    const research = page.locator('.agent-card').filter({ has: page.getByRole('heading', { name: 'Research Agent' }) })
    await expect(research).toContainText(/Runs\s*[1-9]/)

    // Mobile: nothing scrolls sideways.
    await page.setViewportSize({ width: 412, height: 915 })
    for (const path of ['/app/intelligence', '/app/investigations', '/app/agents']) {
      await page.goto(path)
      await expect(page.getByRole('heading', { level: 1 })).toBeVisible()
      await noHorizontalScroll(page)
    }

    // Audit: acknowledgement, rule change and the investigation are recorded.
    await page.setViewportSize({ width: 1280, height: 800 })
    await page.goto('/app/administration/audit')
    await expect(page.getByRole('cell', { name: 'event.acknowledged' })).toBeVisible()
    await expect(page.getByRole('cell', { name: 'event_rule.updated' })).toBeVisible()
    await expect(page.getByRole('cell', { name: 'investigation.started' })).toBeVisible()
  } finally {
    if (!closed) await api.close()
  }
})
