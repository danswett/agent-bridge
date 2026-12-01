import { test, expect } from '@playwright/test';
import { open, row } from './nav.mjs';

const ID = '02d9e5d5-6b35-49bd-b083-39572fbff648';
const queued = { depth: 15, oldestAgeSeconds: 1860, distinctSenders: 3, pressure: 'overloaded' };
const put = (page, backlog) => page.evaluate(({ id, backlog }) => {
  const demo = window.agentBridgeDemo;
  demo.upsert({ ...demo.host.get(id), backlog });
}, { id: ID, backlog });

for (const width of [390, 1440]) {
  test(`at ${width} a backlog-only update draws accessible pressure and Details, then clears without typing`, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 });
    await page.goto('?demo=1&static=1');
    await page.waitForSelector('html[data-demo-ready]');
    await put(page, queued);
    const item = row(page, ID);
    await expect(item.locator('.backlog-badge')).toHaveText('Queue overloaded');
    await expect(item.locator('.row-main')).toHaveAccessibleName(/Queue overloaded/);
    expect(await item.evaluate((el) => el.scrollWidth <= el.clientWidth)).toBe(true);
    const card = await open(page, ID);
    if (width < 600) {
      await card.locator('.more').click();
      await page.locator('.row-menu').getByRole('menuitem', { name: 'Details' }).click();
    }
    await expect(card.locator('.fact-queue')).toContainText('15 messages queued');
    await expect(card.locator('.fact-queue-oldest')).toContainText('31m');
    await put(page, { depth: 0, oldestAgeSeconds: 0, distinctSenders: 0, pressure: 'normal' });
    await expect(card.locator('.fact-queue')).toContainText('0 messages queued');
    await expect(item.locator('.backlog-badge')).toBeHidden();
    expect(await page.evaluate(() => window.agentBridgeDemo.host.typedReplies)).toEqual([]);
  });
}
