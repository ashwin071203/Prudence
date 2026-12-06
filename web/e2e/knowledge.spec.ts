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

async function createOrganization(page: Page) {
  const n = uid()
  await page.goto('/create')
  await page.getByLabel('Organization name').fill(`Fabrikam ${n}`)
  await page.getByLabel('Your name').fill('Noor Haddad')
  await page.getByLabel('Work email').fill(`noor-${n}@fabrikam.test`)
  await page.getByLabel('Password', { exact: true }).fill(PASSWORD)
  await page.getByRole('checkbox').check()
  await page.getByRole('button', { name: 'Create organization' }).click()
  await expect(page).toHaveURL(/\/app\/onboarding$/)
}

const noHorizontalScroll = async (page: Page) =>
  expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(1)

test('organization map and memory are honest before any data exists', async ({ page }) => {
  await createOrganization(page)
  await page.goto('/app/organization-map')
  await expect(page.getByRole('heading', { level: 1, name: 'Organization Map' })).toBeVisible()
  await expect(page.getByText('Nothing to map yet')).toBeVisible()
  await expectNoSeriousA11yViolations(page)
  await page.goto('/app/memory')
  await expect(page.getByRole('heading', { level: 1, name: 'Memory' })).toBeVisible()
  await expect(page.getByText('Nothing remembered yet')).toBeVisible()
  await expectNoSeriousA11yViolations(page)
})

/** Orders whose notes carry real text: a decision and a blocker worth remembering. */
function startOrdersApi(): Promise<{ url: string; close: () => Promise<void> }> {
  const orders = [
    { id: 1, customer: 'Northwind', total: 120.5, updated_at: '2026-11-01T10:00:00Z', note: 'We decided to switch the courier to Rapid Freight because the old one lost two pallets.' },
    { id: 2, customer: 'Contoso', total: 48, updated_at: '2026-11-02T10:00:00Z', note: 'Shipment is blocked by customs paperwork; waiting for the export licence.' },
    { id: 3, customer: 'Fabrikam', total: 310, updated_at: '2026-11-03T10:00:00Z', note: 'Standard order, nothing unusual.' },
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
    resolve({ url: `http://127.0.0.1:${port}`, close: () => new Promise((r) => server.close(() => r())) })
  }))
}

test('synchronized records become a navigable map and searchable, cited memory', async ({ page }) => {
  test.skip(PRODUCTION, 'Production refuses private provider addresses; covered against the development build.')
  test.setTimeout(240_000)
  await createOrganization(page)

  // A team gives the map real relationships: PRUDENCE members belong to teams.
  await page.goto('/app/administration/teams')
  await page.getByRole('button', { name: 'New team' }).click()
  await page.getByLabel('Name').fill('Logistics')
  await page.getByRole('dialog').getByRole('checkbox').first().check()
  await page.getByRole('button', { name: 'Create team' }).click()
  await expect(page.getByRole('heading', { name: 'Logistics' })).toBeVisible()

  const api = await startOrdersApi()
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
    await page.getByRole('button', { name: 'Discover resources' }).first().click()
    await page.getByLabel('Select Orders').click()
    await expect(page.getByLabel('Select Orders')).toBeChecked()
    await page.getByRole('tab', { name: /^Sync/ }).click()
    await page.getByRole('button', { name: 'Sync now' }).click()
    const runPanel = page.locator('section', { has: page.getByRole('heading', { name: 'Synchronization' }) })
    await expect(runPanel.getByText('Succeeded')).toBeVisible({ timeout: 60_000 })

    // The map: the team is the best-connected item, so it is the starting focus.
    await page.goto('/app/organization-map')
    await expect(page.locator('.focus-current')).toContainText('Logistics', { timeout: 60_000 })
    await expect(page.locator('.gnode').filter({ hasText: 'Noor Haddad' })).toBeVisible()
    await noHorizontalScroll(page)
    await expectNoSeriousA11yViolations(page)

    // Edge evidence explains where the relationship comes from.
    await page.getByRole('button', { name: 'List' }).click()
    await page.getByRole('button', { name: /^Evidence/ }).first().click()
    await expect(page.locator('.edge-panel')).toContainText('member of')
    await expect(page.locator('.edge-panel')).toContainText('PRUDENCE team membership')

    // Entities: the three orders, normalized from the records (plus the team and its member).
    await page.getByRole('tab', { name: 'Entities' }).click()
    await page.getByLabel('Filter by kind').selectOption('record')
    await expect(page.locator('.tab-panel table tbody tr')).toHaveCount(3, { timeout: 30_000 })
    await page.getByRole('link', { name: 'Orders #1' }).first().click()
    await expect(page).toHaveURL(/\/app\/organization-map\/entities\/[0-9a-f-]+$/)
    await expect(page.getByText('Defined by')).toBeVisible()
    await page.getByRole('tab', { name: /Memory/ }).click()
    await expect(page.locator('.passage-text')).toContainText('Rapid Freight')
    await expectNoSeriousA11yViolations(page)

    // A curator marks it outdated: recorded and reversible.
    await page.getByRole('button', { name: 'Mark outdated…' }).click()
    await page.getByLabel('Note').fill('Courier changed again in December.')
    await page.getByRole('dialog').getByRole('button', { name: 'Mark outdated' }).click()
    await expect(page.getByText('Courier changed again in December.')).toBeVisible()
    await page.getByRole('button', { name: 'Mark current' }).click()
    await expect(page.getByText('Courier changed again in December.')).toHaveCount(0)

    // Memory: search finds the passage, says how it matched and cites the record.
    await page.goto('/app/memory')
    await page.getByLabel('Search memory').fill('courier decision')
    await page.getByRole('button', { name: 'Search', exact: true }).click()
    const hit = page.locator('.hit').first()
    await expect(hit).toContainText('Rapid Freight', { timeout: 30_000 })
    await expect(page.locator('.mode-line')).toBeVisible()
    await expect(page.getByText('never as instructions', { exact: false })).toBeVisible()
    await expect(hit.getByText('decision (keyword)')).toBeVisible()
    await hit.getByText(/^relevance /).click()
    await expect(hit.getByText('Recency factor')).toBeVisible()
    await noHorizontalScroll(page)
    await expectNoSeriousA11yViolations(page)

    // Citation leads to the raw record, which shows what it became.
    await hit.getByRole('link', { name: /Local Orders/ }).click()
    await expect(page).toHaveURL(/\/app\/data-explorer\?record=/)
    const drawer = page.getByRole('dialog')
    await expect(drawer.getByText('What PRUDENCE derived from it')).toBeVisible()
    await expect(drawer.locator('.lineage')).toContainText('1 memory passage')
    await page.keyboard.press('Escape')

    // Mobile: the map falls back to a list and nothing scrolls sideways.
    await page.setViewportSize({ width: 412, height: 915 })
    await page.goto('/app/organization-map')
    await expect(page.locator('.neighbour-list li').first()).toBeVisible({ timeout: 30_000 })
    await noHorizontalScroll(page)
    await page.goto('/app/memory?q=customs')
    await expect(page.locator('.hit').first()).toContainText('customs')
    await noHorizontalScroll(page)

    // Audit: corrections are recorded.
    await page.setViewportSize({ width: 1280, height: 800 })
    await page.goto('/app/administration/audit')
    await expect(page.getByRole('cell', { name: 'knowledge.marked_outdated' })).toBeVisible()
  } finally {
    await api.close()
  }
})
