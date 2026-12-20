import { test, expect } from '@playwright/test';
test('smoke: page loads and screenshot works', async ({ page }) => {
  await page.setContent('<h1>Eva smoke test</h1>');
  await expect(page.locator('h1')).toHaveText('Eva smoke test');
  await page.screenshot({ path: '/tmp/pw-smoke/smoke.png' });
});
