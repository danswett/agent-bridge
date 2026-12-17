import { test, expect } from '@playwright/test';
import { row, view } from './nav.mjs';

test('a session card shows and clears draft blocking without replacing the question', async ({ page }) => {
  await page.goto('?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  const id = 'demo-draft-blocked';
  await page.evaluate((id) => {
    const now = new Date().toISOString();
    window.agentBridgeDemo.upsert({
      id, title: 'Draft blocked queue', agent: 'copilot', status: 'waiting',
      updatedAt: now, statusSince: now, activity: {}, question: { id: 'q', kind: 'free', message: 'Continue?', fields: [] },
      queueDeferral: { reason: 'composerNotEmpty', since: now, oldestPendingAt: now, oldestAgeSeconds: 120, draftBlocked: true },
    });
  }, id);
  await row(page, id).locator('.row-main').click();
  const card = view(page, id);
  await expect(card.locator('.status-text')).toContainText('Queue blocked by a draft in the input box');
  await expect(card.getByText('Waiting on you', { exact: false }).first()).toBeVisible();
  await page.evaluate((id) => {
    const now = new Date().toISOString();
    window.agentBridgeDemo.upsert({
      id, title: 'Draft blocked queue', agent: 'copilot', status: 'idle',
      updatedAt: now, statusSince: now, activity: {},
    });
  }, id);
  await expect(card.getByText('Queue blocked by a draft in the input box', { exact: false })).toHaveCount(0);
});
