// Settings › Shortcuts › "Add all and sort into pages": every key on one page of its kind, at most 12 a page, each key
// once, and a grid that showed every key (45 tiny keys after "Add all") taken off.
const { test, expect } = require('@playwright/test');

test('Add all and sort into pages spreads the keys over pages of 12 at most, each key once', async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  const errors = [];
  page.on('pageerror', (e) => errors.push(String(e)));
  await page.goto('/settings/');
  await page.evaluate(() => localStorage.clear());
  await page.goto('/settings/#shortcuts');
  await expect(page.locator('#actionPack .btn.primary')).toBeVisible();
  await page.evaluate(() => {
    cfg.pages = [{ id: 'keys', title: 'Keys', icon: '🎛️', enabled: true, widgets: [{ id: 'shortcuts', type: 'shortcuts', x: 0, y: 0, w: 12, h: 6, options: { columns: 4 } }] }];
    renderDeck(); renderPages();
  });
  await page.locator('#remoteSetup').click();
  await page.locator('#actionPack .btn.primary').click();
  const pages = await page.evaluate(() => cfg.pages.map((p) => ({ title: p.title, widgets: p.widgets.map((w) => ({ type: w.type, ids: w.options?.ids })) })));
  // the all-keys page is gone
  expect(pages.some((p) => p.title === 'Keys')).toBe(false);
  const grids = pages.flatMap((p) => p.widgets).filter((w) => w.type === 'shortcuts');
  for (const g of grids) expect(g.ids.length).toBeLessThanOrEqual(12);
  // every key shows somewhere, the new pages place each key once and nothing the remote panel already shows
  const added = pages.slice(pages.findIndex((p) => p.title === 'Mouse') + 1).flatMap((p) => p.widgets.flatMap((w) => w.ids || []));
  expect(new Set(added).size).toBe(added.length);
  const remote = new Set(pages.slice(0, 3).flatMap((p) => p.widgets.flatMap((w) => w.ids || [])));
  expect(added.filter((id) => remote.has(id))).toEqual([]);
  const shown = new Set(grids.flatMap((g) => g.ids));
  const all = await page.evaluate(() => cfg.shortcuts.map((s) => s.id));
  const left = all.filter((id) => !shown.has(id));
  // only the hold-for key and the ones that do the same as another key are left off
  for (const id of left) expect(['sleepnow', 'screenshot', 'monitoroff']).toContain(id);
  // a second press adds no page
  const n = pages.length;
  await page.locator('#actionPack .btn.primary').click();
  expect(await page.evaluate(() => cfg.pages.length)).toBe(n);
  expect(errors).toEqual([]);
});

test('a Shortcut grid of more than four rows keeps its keys readable and scrolls', async ({ page }) => {
  await page.goto('/panel/style.css');
  await page.evaluate(() => {
    localStorage.clear();
    const shortcuts = Array.from({ length: 40 }, (_, i) => ({ id: 'k' + i, label: 'Key ' + i, icon: '⭐', color: '#0ea5e9', cmd: 'calc.exe' }));
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, shortcuts,
      pages: [{ id: 'test', title: 'Test', enabled: true, widgets: [{ id: 'g', type: 'shortcuts', x: 0, y: 0, w: 12, h: 6, options: { columns: 4 } }] }] }));
  });
  await page.goto('/panel/');
  const grid = page.locator('.deck-grid');
  await expect(grid).toHaveClass(/deck-grid-scroll/);
  const key = await page.locator('.deck-grid .key').first().boundingBox();
  expect(key.height).toBeGreaterThanOrEqual(63);
  await expect(page.locator('.deck-grid .key .k-label').first()).toBeVisible();
  expect(await grid.evaluate((el) => el.scrollHeight > el.clientHeight)).toBe(true);
});
