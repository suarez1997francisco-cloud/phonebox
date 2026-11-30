const { test, expect } = require('@playwright/test');

// Videos widget, against the web demo's made-up videos, songs and posters (tools/pages/demo.js answers /api/videos/*
// and keeps a pretend player). The phone only picks: what it picks "plays" on the computer.
const config = (options = {}, extra = {}) => ({ night: { enabled: false }, shortcuts: [], ...extra, pages: [{ id: 'test', title: 'Test', enabled: true,
  widgets: [{ id: 'vd', type: 'videos', x: 0, y: 0, w: 12, h: 6, options }] }] });

async function open(page, options, extra) {
  await page.goto('/panel/');
  await page.evaluate((c) => { localStorage.clear(); localStorage.setItem('pb-demo-config', JSON.stringify(c)); }, config(options, extra));
  await page.reload();
}
const watch = (page) => { const errors = []; page.on('pageerror', (e) => errors.push(String(e))); return errors; };

test('YouTube opens on "For you": what to keep watching and the followed channels', async ({ page }) => {
  const errors = watch(page);
  await open(page);
  const w = page.locator('.w-videos');
  await expect(w.locator('.vd-tab.on')).toHaveText('YouTube');
  await expect(w.locator('.vd-chip.on')).toHaveText('For you');
  await expect(w.locator('.vd-h')).toHaveText(['Continue watching', 'From your channels', 'Watched recently']);
  await expect(w.locator('.vd-card').first().locator('.vd-prog')).toHaveAttribute('style', /width: 38/);
  expect(errors).toEqual([]);
});

test('a topic searches, scrolling loads the next page, and a tap plays it on the computer', async ({ page }) => {
  const errors = watch(page);
  await open(page);
  const w = page.locator('.w-videos');
  await w.locator('.vd-chip', { hasText: 'Sports' }).click();
  await expect(w.locator('.vd-card')).toHaveCount(12);
  await w.locator('.vd-body').evaluate((b) => { b.scrollTop = b.scrollHeight; b.dispatchEvent(new Event('scroll')); });
  await expect(w.locator('.vd-card')).toHaveCount(24);
  await w.locator('.vd-card').nth(1).click();
  await expect(w.locator('.vd-pill')).toContainText('On the TV');
  await expect(w.locator('.vd-now')).toBeVisible();
  await expect(w.locator('.vd-now b')).toHaveText('Derby highlights: all the goals');
  // the remote: pause, and the bar follows
  await w.locator('.vd-now').click();
  await expect(w.locator('.vd-remote')).toHaveClass(/on/);
  await w.locator('.vd-remote .vd-rb.big').click();
  await expect(w.locator('.vd-now small')).toContainText('Paused');
  await w.locator('.vd-tog', { hasText: 'Stop' }).click();
  await expect(w.locator('.vd-now')).toBeHidden();
  expect(errors).toEqual([]);
});

test('⋮ queues a video, and the queue shows on the remote', async ({ page }) => {
  await open(page);
  const w = page.locator('.w-videos');
  await w.locator('.vd-search input').fill('derby');
  await w.locator('.vd-search input').press('Enter');
  await w.locator('.vd-card').first().click();
  await w.locator('.vd-card').nth(2).locator('.vd-more').click();
  await expect(w.locator('.vd-sheet')).toHaveClass(/on/);
  await w.locator('.vd-opt', { hasText: 'Add to the queue' }).click();
  await expect(w.locator('.vd-pill')).toContainText('Added to the queue');
  await w.locator('.vd-now').click();
  await expect(w.locator('.vd-side .vd-h').first()).toHaveText('Queue');
  await expect(w.locator('.vd-side .vd-row').first()).toContainText('Bread at home in 20 minutes');
});

test('music lists songs, and Stremio shows posters with "Open in Stremio"', async ({ page }) => {
  await open(page);
  const w = page.locator('.w-videos');
  await w.locator('.vd-tab', { hasText: 'Music' }).click();
  await expect(w.locator('.vd-card.song')).toHaveCount(8);
  await w.locator('.vd-tab', { hasText: 'Movies' }).click();
  await expect(w.locator('.vd-po')).toHaveCount(14);
  await w.locator('.vd-po').first().click();
  await expect(w.locator('.vd-opt.main')).toHaveText('Open in Stremio');
});

test('the widget speaks the panel language', async ({ page }) => {
  await open(page, {}, { display: { language: 'es' } });
  const w = page.locator('.w-videos');
  await expect(w.locator('.vd-tab')).toHaveText(['YouTube', 'Música', 'Películas', 'Series', 'Anime']);
  await expect(w.locator('.vd-chip.on')).toHaveText('Para vos');
});
