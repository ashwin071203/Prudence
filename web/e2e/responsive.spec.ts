import { test, expect } from '@playwright/test'

test('mobile: landing and app navigation drawer work on a phone viewport', async ({ page }) => {
  await page.goto('/')
  await expect(page.getByRole('heading', { level: 1 })).toBeVisible()
  // No horizontal overflow on the landing page.
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)
  expect(overflow).toBeLessThanOrEqual(1)

  const n = Math.random().toString(36).slice(2, 8)
  await page.goto('/create')
  await page.getByLabel('Organization name').fill(`Mobile ${n}`)
  await page.getByLabel('Your name').fill('Mo Bile')
  await page.getByLabel('Work email').fill(`mo-${n}@northwind.test`)
  await page.getByLabel('Password', { exact: true }).fill('Str0ng-Passw0rd!')
  await page.getByRole('checkbox').check()
  await page.getByRole('button', { name: 'Create organization' }).click()
  await expect(page).toHaveURL(/onboarding/)
  await page.goto('/app')
  await page.getByRole('button', { name: 'Open navigation' }).click()
  await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'Administration' }).click()
  await expect(page).toHaveURL(/administration$/)
  await expect(page.getByRole('heading', { level: 1, name: 'Administration' })).toBeVisible()

  // Decision and action pages fit a phone without sideways scrolling.
  for (const [path, title] of [['/app/decisions', 'Decisions'], ['/app/action-center', 'Action Center'], ['/app/calendar', 'Calendar'], ['/app/analytics', 'Analytics'], ['/app/administration/platform', 'Administration']]) {
    await page.goto(path)
    await expect(page.getByRole('heading', { level: 1, name: title })).toBeVisible()
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)
    expect(overflow, path).toBeLessThanOrEqual(1)
  }
})
