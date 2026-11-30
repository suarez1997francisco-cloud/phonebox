const { test, expect } = require('@playwright/test');

// Update widget: one tap asks the computer to look for a new release (POST /api/phone/update in tools/pages/demo.js).
const config = { night: { enabled: false }, shortcuts: [], pages: [{ id: 'test', title: 'Test', enabled: true,
  widgets: [{ id: 'up', type: 'update', x: 0, y: 0, w: 4, h: 2, options: {} }] }] };

async function open(page, update) {
  await page.goto('/panel/');
  await page.evaluate(({ c, u }) => { localStorage.clear(); localStorage.setItem('pb-demo-config', JSON.stringify(c)); }, { c: config, u: update });
  if (update) await page.addInitScript((u) => { window.__demoUpdate = u; }, update);
  await page.reload();
}

test('up to date: a tap checks and says so, with the computer\'s version', async ({ page }) => {
  const errors = [];
  page.on('pageerror', (e) => errors.push(String(e)));
  await open(page);
  const w = page.locator('.w-update');
  await expect(w.locator('.up-t')).toHaveText('Update');
  await expect(w.locator('.up-s')).toContainText('PC ');
  await w.locator('.up').click();
  await expect(w.locator('.up-t')).toHaveText('Up to date');
  await expect(w.locator('.up')).toHaveClass(/done/);
  expect(errors).toEqual([]);
});

test('a new version shows in green, and a tap updates the computer', async ({ page }) => {
  const errors = [];
  page.on('pageerror', (e) => errors.push(String(e)));
  await open(page, { latest: '9.9.9', app: false, agent: true });
  const w = page.locator('.w-update');
  await expect(w.locator('.up-t')).toHaveText('9.9.9 available');
  await expect(w.locator('.up')).toHaveClass(/new/);
  await w.locator('.up').click();
  await expect(w.locator('.up-t')).toHaveText('Updating the computer…');
  expect(errors).toEqual([]);
});
