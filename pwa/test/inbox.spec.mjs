// A session's Inbox in its Details (#5891), in demo mode: the demo host plays one that offers
// inbox.person (#5868's verbs) with ?inbox=1. Show lists sender, age and state, the sender as text;
// Purge and Spill each go only after a confirmation; a host without the capability offers none.
import { test, expect } from '@playwright/test';
import { open } from './nav.mjs';

const COPILOT = '02d9e5d5-6b35-49bd-b083-39572fbff648';
const log = (page) => page.evaluate(() => window.agentBridgeDemo.host.inboxLog.map((r) => r.verb));

async function details(page, query) {
  await page.setViewportSize({ width: 1400, height: 900 });
  await page.goto(`?demo=1&static=1${query}`);
  await page.waitForSelector('html[data-demo-ready]');
  const card = await open(page, COPILOT);
  await expect(card.locator('.facts .fact-id')).toBeVisible();
  return card.locator('.session-inbox');
}

test('a host without inbox.person offers no Inbox and is sent nothing', async ({ page }) => {
  const inbox = await details(page, '');
  await expect(inbox).toBeHidden();
  expect(await page.evaluate(() => window.agentBridgeDemo.host.calls.includes('inbox.person'))).toBe(false);
});

test('Show lists queued messages; Purge and Spill wait for a confirmation, and Cancel sends nothing', async ({ page }) => {
  const inbox = await details(page, '&inbox=1');
  await inbox.getByRole('button', { name: 'Show inbox' }).click();
  const rows = inbox.locator('.inbox-list li');
  await expect(rows).toHaveCount(3);
  await expect(rows.first()).toContainText('SG Lead <b>R3</b>');
  await expect(rows.first()).toContainText('unread');
  await expect(rows.first()).toContainText(/ago/);
  await expect(inbox.locator('.inbox-list b')).toHaveCount(0);

  await inbox.getByRole('button', { name: 'Purge' }).click();
  const sheet = page.getByRole('alertdialog');
  await expect(sheet).toContainText('Purge');
  await sheet.getByRole('button', { name: 'Cancel' }).click();
  await expect(sheet).toBeHidden();
  expect(await log(page)).toEqual(['show']);

  await inbox.getByRole('button', { name: 'Spill to a file' }).click();
  await page.getByRole('alertdialog').getByRole('button', { name: 'Spill' }).click();
  await expect(inbox.getByRole('status')).toContainText(/^Spilled to .+ on Demo machine\.$/);

  await inbox.getByRole('button', { name: 'Purge' }).click();
  await page.getByRole('alertdialog').getByRole('button', { name: 'Purge' }).click();
  await expect(inbox.getByRole('status')).toHaveText('Purged 2 messages; 0 skipped. 3 listed on Demo machine.');
  // Read again after the purge: the expired one was never queued, so it stays as it was.
  await expect(rows.filter({ hasText: 'purged' })).toHaveCount(2);
  await expect(rows.filter({ hasText: 'expired' })).toHaveCount(1);
  expect(await log(page)).toEqual(['show', 'spill', 'purge', 'show']);
});
