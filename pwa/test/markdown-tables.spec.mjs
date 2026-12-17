import { test, expect } from '@playwright/test';
import { open } from './nav.mjs';

const ID = '019a1b2c-codex-example';
const SENTENCE = 'Every word of this deliberately long table cell stays available at the right edge, including the final word: complete.';
const table = (cells) => `| ${cells.map((_, i) => `Column ${i + 1}`).join(' | ')} |\n| ${cells.map(() => '---').join(' | ')} |\n| ${cells.join(' | ')} |`;
const TABLES = [table(['Result', SENTENCE]), table(Array.from({ length: 7 }, (_, i) => `Column-${i + 1}-${'wide'.repeat(12)}`))];

for (const width of [390, 1440]) {
  for (const colorScheme of ['light', 'dark']) {
    test(`tables scroll inside their own blocks at ${width}px in ${colorScheme}`, async ({ page }, info) => {
      await page.setViewportSize({ width, height: 1000 });
      await page.emulateMedia({ colorScheme, reducedMotion: 'reduce' });
      await page.goto('?demo=1&static=1');
      await page.waitForSelector('html[data-demo-ready]');
      await page.evaluate(({ id, response }) => {
        const demo = window.agentBridgeDemo;
        const session = demo.host.get(id);
        demo.upsert({ ...session, updatedAt: new Date(Date.now() + 1000).toISOString(),
          activity: { ...session.activity, response } });
      }, { id: ID, response: `\`\`\`\ngit status\n\`\`\`\n\n${TABLES.join('\n\n')}` });
      const card = await open(page, ID);
      const response = card.locator('.response');
      const regions = response.getByRole('region', { name: 'Scrollable table', exact: true });
      await expect(regions).toHaveCount(2);
      await expect(regions.nth(0).getByRole('columnheader')).toHaveText(['Column 1', 'Column 2']);
      await expect(regions.nth(0).locator('tbody td')).toHaveText(['Result', SENTENCE]);
      await expect(regions.nth(1).locator('tbody td')).toHaveCount(7);
      await response.getByRole('button', { name: 'Copy code' }).focus();
      for (let i = 0; i < 2; i++) {
        await page.keyboard.press('Tab');
        const region = regions.nth(i);
        await expect(region).toBeFocused();
        expect(await region.evaluate((e) => {
          e.setAttribute('data-focus-quiet', '');
          const outline = getComputedStyle(e).outlineStyle;
          e.removeAttribute('data-focus-quiet');
          return outline;
        })).toBe('none');
        const bounds = await region.evaluate((e) => ({
          viewport: e.clientWidth, extent: e.scrollWidth, overflow: getComputedStyle(e).overflowX,
          page: document.documentElement.scrollWidth, window: innerWidth,
        }));
        expect(bounds.extent).toBeGreaterThan(bounds.viewport);
        expect(bounds.overflow).toBe('auto');
        expect(bounds.page).toBeLessThanOrEqual(bounds.window);
        const before = await card.locator('.stream-scroll').evaluate((e) => e.scrollLeft);
        await page.keyboard.press('ArrowRight');
        await expect.poll(() => region.evaluate((e) => e.scrollLeft)).toBeGreaterThan(0);
        await region.evaluate((e) => { e.scrollLeft = e.scrollWidth; });
        const end = await region.evaluate((e) => {
          const text = e.querySelector('tbody tr').lastElementChild;
          const range = document.createRange();
          range.selectNodeContents(text);
          const rect = range.getBoundingClientRect();
          return { right: rect.right, edge: e.getBoundingClientRect().right, remaining: e.scrollWidth - e.clientWidth - e.scrollLeft };
        });
        expect(end.remaining).toBeLessThanOrEqual(1);
        expect(end.right).toBeLessThanOrEqual(end.edge + 1);
        expect(await card.locator('.stream-scroll').evaluate((e) => e.scrollLeft)).toBe(before);
        await region.screenshot({ path: info.outputPath(`table-${i + 1}-${width}-${colorScheme}.png`) });
      }
    });
  }
}
