import { test, expect, type Page } from '@playwright/test'
import AxeBuilder from '@axe-core/playwright'
import { execFileSync } from 'node:child_process'

const PASSWORD = 'Str0ng-Passw0rd!'
const uid = () => Math.random().toString(36).slice(2, 8)
const PRODUCTION = !!process.env.E2E_BASE_URL
const PG_CONTAINER = process.env.E2E_PG_CONTAINER ?? 'prudence-postgres-1'

async function expectNoSeriousA11yViolations(page: Page) {
  const results = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa']).analyze()
  const serious = results.violations.filter((v) => v.impact === 'serious' || v.impact === 'critical')
  expect(serious.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).slice(0, 3).join(' | ')}`)).toEqual([])
}

/**
 * Fails with the elements responsible listed: hides each subtree in turn and reports the ones whose removal shrinks
 * the page width (this catches overflow from flex rows that element rectangles alone do not reveal).
 */
async function noHorizontalScroll(page: Page) {
  const overflow = await page.evaluate(() => {
    const width = () => document.documentElement.scrollWidth
    const culprits: string[] = []
    const probe = (root: Element, depth: number) => {
      for (const child of [...root.children] as HTMLElement[]) {
        const before = width()
        const old = child.style.display
        child.style.display = 'none'
        const after = width()
        child.style.display = old
        if (after < before) {
          culprits.push(`${'  '.repeat(depth)}${child.tagName.toLowerCase()}.${child.getAttribute('class') ?? ''} (${before} → ${after})`)
          if (depth < 8) probe(child, depth + 1)
        }
      }
    }
    const by = width() - window.innerWidth
    if (by > 1) probe(document.body, 0)
    return { by, culprits }
  })
  expect(overflow.by, overflow.culprits.join('\n')).toBeLessThanOrEqual(1)
}

async function createOrganization(page: Page) {
  const n = uid()
  const name = `Fabrikam ${n}`
  await page.goto('/create')
  await page.getByLabel('Organization name').fill(name)
  await page.getByLabel('Your name').fill('Noor Haddad')
  await page.getByLabel('Work email').fill(`noor-${n}@fabrikam.test`)
  await page.getByLabel('Password', { exact: true }).fill(PASSWORD)
  await page.getByRole('checkbox').check()
  await page.getByRole('button', { name: 'Create organization' }).click()
  await expect(page).toHaveURL(/\/app\/onboarding$/)
  return name
}

/**
 * Test fixture only: Jira-shaped work items written straight into the local database, because the Jira connector
 * only talks to *.atlassian.net. The real Jira → graph pipeline is covered by the backend integration tests.
 * 40 completed items over ~20 weeks (2–14 days each, due after 8), plus 3 open ones (one blocked, one overdue).
 */
function seedWorkItems(orgName: string) {
  const sql = `
DO $$
DECLARE o uuid; p uuid; e uuid; b uuid; c timestamptz; d int;
BEGIN
  SELECT id INTO o FROM organizations WHERE name = '${orgName}';
  p := gen_random_uuid();
  INSERT INTO entities (id, organization_id, kind, key, title, attributes, connector_key, first_seen_at, last_seen_at, is_stub, search_text)
  VALUES (p, o, 'project', 'e2e:project:DEL', 'Delivery (DEL)', '{"key":"DEL"}', 'jira', now(), now(), false, 'delivery (del)');
  FOR i IN 0..39 LOOP
    c := now() - make_interval(days => 140 - i * 3);
    d := 2 + (i % 7) * 2;
    e := gen_random_uuid();
    INSERT INTO entities (id, organization_id, kind, key, title, status, status_category, attributes, connector_key, source_created_at, source_updated_at, first_seen_at, last_seen_at, is_stub, search_text)
    VALUES (e, o, 'work_item', 'e2e:issue:' || i, 'DEL-' || i || ' Delivered change ' || i, 'Done', 'done',
      jsonb_build_object('key', 'DEL-' || i, 'type', CASE WHEN i % 4 = 0 THEN 'Bug' ELSE 'Story' END,
        'priority', CASE i % 3 WHEN 0 THEN 'High' WHEN 1 THEN 'Medium' ELSE 'Low' END,
        'due', to_char(c + interval '8 days', 'YYYY-MM-DD'), 'resolved_at', to_char((c + make_interval(days => d)) AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS"Z"')),
      'jira', c, c + make_interval(days => d), now(), now(), false, 'del-' || i);
    INSERT INTO relationships (id, organization_id, from_id, type, to_id, source_record_version, valid_from, explicit_period, method, confidence, created_at, updated_at)
    VALUES (gen_random_uuid(), o, e, 'part_of', p, 0, c, false, 'structured', 1, now(), now());
  END LOOP;
  b := gen_random_uuid();
  INSERT INTO entities (id, organization_id, kind, key, title, status, status_category, attributes, connector_key, source_created_at, first_seen_at, last_seen_at, is_stub, search_text)
  VALUES (b, o, 'work_item', 'e2e:issue:901', 'DEL-901 Payment retries', 'In Progress', 'in_progress',
    jsonb_build_object('key', 'DEL-901', 'priority', 'High', 'due', to_char(now() + interval '10 days', 'YYYY-MM-DD')), 'jira', now() - interval '3 days', now(), now(), false, 'del-901 payment retries');
  INSERT INTO relationships (id, organization_id, from_id, type, to_id, source_record_version, valid_from, explicit_period, method, confidence, created_at, updated_at)
  VALUES (gen_random_uuid(), o, b, 'part_of', p, 0, now(), false, 'structured', 1, now(), now());
  e := gen_random_uuid();
  INSERT INTO entities (id, organization_id, kind, key, title, status, status_category, attributes, connector_key, source_created_at, first_seen_at, last_seen_at, is_stub, search_text)
  VALUES (e, o, 'work_item', 'e2e:issue:902', 'DEL-902 Refund flow', 'To Do', 'open', '{"key":"DEL-902"}', 'jira', now() - interval '2 days', now(), now(), false, 'del-902 refund flow');
  INSERT INTO relationships (id, organization_id, from_id, type, to_id, source_record_version, valid_from, explicit_period, method, confidence, created_at, updated_at)
  VALUES (gen_random_uuid(), o, e, 'part_of', p, 0, now(), false, 'structured', 1, now(), now()),
         (gen_random_uuid(), o, b, 'blocks', e, 0, now(), false, 'structured', 1, now(), now());
  e := gen_random_uuid();
  INSERT INTO entities (id, organization_id, kind, key, title, status, status_category, attributes, connector_key, source_created_at, first_seen_at, last_seen_at, is_stub, search_text)
  VALUES (e, o, 'work_item', 'e2e:issue:903', 'DEL-903 Invoice export', 'To Do', 'open',
    jsonb_build_object('key', 'DEL-903', 'due', to_char(now() - interval '1 day', 'YYYY-MM-DD')), 'jira', now() - interval '1 day', now(), now(), false, 'del-903 invoice export');
  INSERT INTO relationships (id, organization_id, from_id, type, to_id, source_record_version, valid_from, explicit_period, method, confidence, created_at, updated_at)
  VALUES (gen_random_uuid(), o, e, 'part_of', p, 0, now(), false, 'structured', 1, now(), now());
END $$;`
  execFileSync('docker', ['exec', '-i', PG_CONTAINER, 'psql', '-U', 'prudence', '-d', 'prudence', '-v', 'ON_ERROR_STOP=1', '-q'], { input: sql })
}

test('predictions and simulations are honest before any data exists', async ({ page }) => {
  await createOrganization(page)
  await page.goto('/app/predictions')
  await expect(page.getByRole('heading', { level: 1, name: 'Predictions' })).toBeVisible()
  await expect(page.getByText(/These are estimates/)).toBeVisible()
  await expect(page.getByRole('heading', { name: 'Completion time' })).toBeVisible()
  await expect(page.getByText('not trained')).toHaveCount(2)
  await expect(page.getByText('No model has been trained yet.').first()).toBeVisible()
  await expect(page.getByText('Open items past their due date')).toBeVisible()
  await expectNoSeriousA11yViolations(page)
  await page.getByRole('tab', { name: 'Deadline risk' }).click()
  await expect(page.getByText('No estimates yet')).toBeVisible()
  await page.getByRole('tab', { name: 'Intake forecasts' }).click()
  await expect(page.getByText('No intake forecasts yet')).toBeVisible()
  await page.getByRole('tab', { name: 'Accuracy' }).click()
  await expect(page.getByText('No outcomes to compare yet')).toBeVisible()
  await page.getByRole('tab', { name: 'Model history' }).click()
  await expect(page.getByText('No training runs yet')).toBeVisible()

  await page.goto('/app/simulations')
  await expect(page.getByRole('heading', { level: 1, name: 'Decision Simulation Lab' })).toBeVisible()
  await expect(page.getByText('No simulations yet')).toBeVisible()
  await page.getByRole('button', { name: 'New simulation' }).click()
  await expect(page.getByText('No project or repository has open work items yet.')).toBeVisible()
  // Let the dialog finish its entrance animation: axe measures contrast on whatever opacity it sees.
  await page.getByRole('dialog').evaluate((el) => Promise.all(el.getAnimations({ subtree: true }).map((a) => a.finished)))
  await expectNoSeriousA11yViolations(page)
})

test('real models, forecasts and a decision simulation from synchronized work', async ({ page }) => {
  test.skip(PRODUCTION, 'Seeds the local development database directly.')
  test.setTimeout(180_000)
  const org = await createOrganization(page)
  seedWorkItems(org)

  // Train with the real scikit-learn service.
  await page.goto('/app/predictions')
  await page.getByRole('button', { name: 'Retrain and refresh' }).click()
  await expect(page.getByText(/^Done: 2 model\(s\) trained/)).toBeVisible({ timeout: 60_000 })
  const completion = page.locator('.model-card').filter({ has: page.getByRole('heading', { name: 'Completion time' }) })
  await expect(completion.getByText('ready')).toBeVisible()
  await expect(completion.getByText(/Mean error .* days vs .* for the baseline/)).toBeVisible()
  await expect(completion.getByText('40 items, created', { exact: false })).toBeVisible()
  await expect(page.locator('.indicator').filter({ hasText: 'past their due date' }).locator('.indicator-n')).toHaveText('1')
  await expectNoSeriousA11yViolations(page)

  await page.getByRole('tab', { name: 'Deadline risk' }).click()
  const risk = page.getByRole('row').filter({ hasText: 'DEL-901 Payment retries' })
  await expect(risk).toBeVisible()
  await expect(risk.getByRole('img', { name: /Chance of missing the due date: \d+%/ })).toBeVisible()
  await expect(risk.getByText('model estimate')).toBeVisible()
  await page.getByRole('tab', { name: 'Completion estimates' }).click()
  await expect(page.getByRole('row')).toHaveCount(4) // header + 3 open items

  // Weekly intake forecast with a measured history line, keyboard readout and a table view.
  await page.getByRole('tab', { name: 'Intake forecasts' }).click()
  const card = page.locator('.forecast-card').first()
  await expect(card.getByRole('link', { name: 'Delivery (DEL)' })).toBeVisible()
  const chart = card.getByRole('img', { name: /New items per week/ })
  await chart.focus()
  await page.keyboard.press('ArrowRight')
  await expect(card.locator('.chart-tip')).toContainText('Measured')
  await card.getByText('Show as table').click()
  await expect(card.locator('.chart-table table')).toBeVisible()
  await expectNoSeriousA11yViolations(page)

  await page.getByRole('tab', { name: 'Model history' }).click()
  await expect(page.getByText(/scikit-learn 1\.\d/).first()).toBeVisible()

  // The entity page shows the item's estimates.
  await page.getByRole('tab', { name: 'Deadline risk' }).click()
  await page.getByRole('link', { name: 'DEL-901 Payment retries' }).click()
  await page.getByRole('tab', { name: 'Predictions' }).click()
  await expect(page.getByText('Deadline risk', { exact: true })).toBeVisible()
  await expect(page.getByText('Completion time', { exact: true })).toBeVisible()

  // Decision simulation: baseline, an alternative, comparison and report.
  await page.goto('/app/simulations')
  await page.getByRole('button', { name: 'New simulation' }).click()
  await page.getByLabel('Project or repository').selectOption({ label: 'Delivery (DEL) — 3 open' })
  const target = new Date(Date.now() + 21 * 86400000).toISOString().slice(0, 10)
  await page.getByLabel('Target date (optional)').fill(target)
  await page.getByRole('button', { name: 'Create simulation' }).click()
  await expect(page).toHaveURL(/\/app\/simulations\/[0-9a-f-]+$/)
  await expect(page.getByRole('heading', { name: 'Baseline (current plan)', exact: true })).toBeVisible()
  await expect(page.getByText('Estimates, not commitments.', { exact: false })).toBeVisible()
  await expect(page.getByRole('img', { name: /Chance of finishing by/ }).first()).toBeVisible()
  await expect(page.getByText('waits on 1')).toBeVisible()
  await expectNoSeriousA11yViolations(page)

  await page.getByRole('button', { name: 'Add scenario' }).click()
  await page.getByLabel('Name').fill('Drop refund flow')
  await page.getByRole('group', { name: 'Remove from scope' }).getByLabel('DEL-902 Refund flow').check()
  await page.getByLabel(/Capacity change/).fill('50')
  await page.getByRole('button', { name: 'Simulate' }).click()
  await expect(page.getByRole('heading', { name: 'Drop refund flow', exact: true })).toBeVisible()
  await expect(page.getByText('Descoped: DEL-902 Refund flow')).toBeVisible()
  await expect(page.getByText('Capacity +50%')).toBeVisible()
  await expect(page.getByRole('heading', { name: 'Drop refund flow: details' })).toBeVisible()
  const comparison = page.getByRole('region', { name: 'Comparison' })
  await expect(comparison.getByRole('group', { name: /When will all open work be done/ })).toBeVisible()
  await comparison.getByText('Show as table').click()
  await expect(comparison.getByRole('cell', { name: 'Drop refund flow' })).toBeVisible()

  const download = page.waitForEvent('download')
  await page.getByRole('button', { name: 'Comparison report' }).click()
  expect((await download).suggestedFilename()).toMatch(/comparison\.md$/)

  await page.getByRole('button', { name: 'Clone' }).click()
  await expect(page.getByRole('heading', { level: 1, name: /\(copy\)$/ })).toBeVisible()
  await expect(page.getByRole('heading', { name: 'Drop refund flow', exact: true })).toBeVisible()
  await expectNoSeriousA11yViolations(page)

  await page.setViewportSize({ width: 390, height: 844 })
  await noHorizontalScroll(page)
  await page.goto('/app/predictions?tab=forecasts')
  await expect(page.locator('.forecast-card').first()).toBeVisible()
  await noHorizontalScroll(page)

  await page.setViewportSize({ width: 1280, height: 800 })
  await page.goto('/app/administration/audit')
  await expect(page.getByText(/Ran predictions with retraining/)).toBeVisible()
  await expect(page.getByText(/Added scenario “?"?Drop refund flow/)).toBeVisible()
})
