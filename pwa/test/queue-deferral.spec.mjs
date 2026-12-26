import { test, expect } from '@playwright/test';
import { row, view } from './nav.mjs';

const laneFixtures = [
  { name: 'queued', status: 'idle', queueDeferral: { reason: 'busy', pendingCount: 3, oldestAgeSeconds: 120 }, queue: '3 waiting to be typed, oldest 2m' },
  { name: 'errored', status: 'errored', queueDeferral: { reason: 'other', pendingCount: 1, oldestAgeSeconds: 45 }, queue: '1 waiting to be typed, oldest 45s', badge: 'Errored' },
  { name: 'lane-parked', status: 'errored', attention: { kind: 'notResponding', code: 'lane-parked', reason: 'foreign-draft' },
    queueDeferral: { reason: 'foreign-draft', laneError: 'foreign-draft', pendingCount: 4, oldestAgeSeconds: 3660 }, queue: '4 waiting to be typed, oldest 1h 1m', badge: 'Lane parked' },
  { name: 'asking while parked', status: 'waiting', question: { id: 'q', kind: 'free', message: 'Continue?', fields: [] },
    queueDeferral: { reason: 'composer-unverified', laneError: 'composer-unverified', pendingCount: 2 }, queue: '2 waiting to be typed', badge: 'Lane parked' },
];

for (const fixture of laneFixtures) {
  test(`the session list shows ${fixture.name} lane state from registry fields and clears it after drain`, async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto('?demo=1&static=1');
    await page.waitForSelector('html[data-demo-ready]');
    const id = 'demo-lane-state';
    await page.evaluate(async ({ fixture, id }) => {
      const { readSession } = await import('./js/protocol.js');
      const now = new Date().toISOString();
      window.agentBridgeDemo.upsert(readSession({
        id, title: 'Lane state', agent: 'copilot', driver: 'agent', activity: {}, updatedAt: now, statusSince: now, ...fixture,
      }));
    }, { fixture, id });
    const listed = row(page, id);
    await expect(listed.locator('.row-queue')).toHaveText(fixture.queue);
    await expect(listed.locator('.row-queue')).toBeVisible();
    expect(await listed.locator('.row-queue').evaluate((el) => el.scrollWidth <= el.clientWidth)).toBe(true);
    await expect(listed.locator('.row-main')).toHaveAccessibleName(new RegExp(fixture.queue));
    expect((await listed.locator('.row-main').getAttribute('aria-label')).match(/\bwaiting to be typed\b/g)).toHaveLength(1);
    if (fixture.badge) { await expect(listed.locator('.badge')).toHaveText(fixture.badge); }
    if (fixture.question) { await expect(listed.locator('.row-facts')).toContainText('Driven by an agent'); }
    await listed.locator('.row-main').click();
    await expect(view(page, id).locator('.status-text')).toContainText(fixture.queue);
    if (fixture.question) { await expect(view(page, id).getByText('Continue?', { exact: true })).toBeVisible(); }
    await page.evaluate((id) => {
      const now = new Date().toISOString();
      window.agentBridgeDemo.upsert({ id, title: 'Lane state', agent: 'copilot', status: 'idle', activity: {}, updatedAt: now, statusSince: now });
    }, id);
    await expect(listed.locator('.row-queue')).toBeHidden();
    await expect(listed.locator('.badge')).toHaveCount(0);
    await expect(view(page, id).locator('.status-text')).not.toContainText('waiting to be typed');
  });
}

// #6851: at phone width, a long title and a long last fact (the machine, or here the repository
// standing in its place) give up their ends; the parked badge and the status never do.
test('a parked lane stays readable on a phone-width row whatever else the row holds', async ({ page }) => {
  await page.setViewportSize({ width: 360, height: 780 });
  await page.goto('?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  const id = 'demo-lane-long';
  await page.evaluate(async (id) => {
    const { readSession } = await import('./js/protocol.js');
    const now = new Date().toISOString();
    window.agentBridgeDemo.upsert(readSession({
      id, title: 'SG Builder Opus LANE-MESSAGING R14 on DSWETT-DEV-VM1', agent: 'copilot', driver: 'agent', activity: {}, updatedAt: now, statusSince: now,
      status: 'waiting', question: { id: 'q', kind: 'free', message: 'Continue?', fields: [] }, repository: 'danswett/agent-bridge-with-a-very-long-repository-name',
      queueDeferral: { reason: 'composer-unverified', laneError: 'composer-unverified', pendingCount: 2 },
    }));
  }, id);
  const listed = row(page, id);
  await expect(listed.locator('.badge')).toHaveText('Lane parked');
  // Whole means not shrunk at all: weighted shrinking takes a fraction of a pixel from an earlier
  // fact, enough to draw an ellipsis while the integer scrollWidth/clientWidth still match.
  const whole = (el) => {
    const line = el.parentElement.getBoundingClientRect();
    const box = el.getBoundingClientRect();
    const shrink = el.style.flexShrink;
    el.style.flexShrink = '0';
    const natural = el.getBoundingClientRect().width;
    el.style.flexShrink = shrink;
    return box.width > 0 && box.left >= line.left - 0.5 && box.right <= line.right + 0.5 && el.scrollWidth <= el.clientWidth
      && Math.abs(box.width - natural) < 0.01;
  };
  expect(await listed.locator('.badge').evaluate(whole)).toBe(true);
  expect(await listed.locator('.row-status').evaluate(whole)).toBe(true);
  expect(await listed.locator('.row-queue').evaluate(whole)).toBe(true);
  expect(await listed.locator('.repo').evaluate((el) => el.scrollWidth > el.clientWidth)).toBe(true);
});

test('queue-only changes redraw the list and stale rows do not claim live lane state', async ({ page }) => {
  await page.goto('?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  const id = 'demo-lane-update';
  await page.evaluate((id) => {
    const now = new Date().toISOString();
    window.agentBridgeDemo.upsert({ id, title: 'Lane update', agent: 'copilot', status: 'idle', activity: {}, updatedAt: now,
      queueDeferral: { pendingCount: 1, oldestAgeSeconds: 0 } });
  }, id);
  const listed = row(page, id);
  await expect(listed.locator('.row-queue')).toHaveText('1 waiting to be typed, oldest 0s');
  await page.evaluate((id) => {
    const demo = window.agentBridgeDemo;
    demo.upsert({ ...demo.host.get(id), queueDeferral: { pendingCount: 2, oldestAgeSeconds: 180 } });
  }, id);
  await expect(listed.locator('.row-queue')).toHaveText('2 waiting to be typed, oldest 3m');
  await page.evaluate((id) => {
    const demo = window.agentBridgeDemo;
    demo.upsert({ ...demo.host.get(id), queueDeferral: { pendingCount: 2, oldestAgeSeconds: 240 } });
  }, id);
  await expect(listed.locator('.row-queue')).toHaveText('2 waiting to be typed, oldest 4m');
  await page.evaluate((id) => {
    const demo = window.agentBridgeDemo;
    demo.upsert({ ...demo.host.get(id), status: 'errored', queueDeferral: { pendingCount: 2, laneError: 'foreign-draft', oldestAgeSeconds: 240 } });
  }, id);
  await expect(listed.locator('.badge')).toHaveText('Lane parked');
  await page.evaluate((id) => {
    const list = window.agentBridgeDemo.view;
    const since = new Date().toISOString();
    list.stale = () => ({ reason: 'offline', since });
    list.refreshStale();
  }, id);
  await expect(listed.locator('.row-queue')).toBeHidden();
  await expect(listed.locator('.badge')).toHaveCount(0);
});

// #6853's bound: the figure is live only while its machine is synced. A machine that leaves presence
// (the relay drops a silent host within its 20 s + 30 s keepalive) hides it at once, and only a
// whole snapshot after it is back shows it again; while that snapshot is still coming it stays hidden.
test('a queue figure goes when its machine leaves presence and is shown again once it is back and synced', async ({ page }) => {
  await page.goto('?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  const id = 'demo-lane-offline';
  await page.evaluate((id) => {
    const now = new Date().toISOString();
    window.agentBridgeDemo.upsert({ id, title: 'Lane offline', agent: 'copilot', status: 'idle', activity: {}, updatedAt: now,
      queueDeferral: { pendingCount: 2, oldestAgeSeconds: 60 } });
  }, id);
  const listed = row(page, id);
  await expect(listed.locator('.row-queue')).toHaveText('2 waiting to be typed, oldest 1m');
  await page.evaluate(() => window.agentBridgeDemo.setOnline(window.agentBridgeDemo.host.machine.id, false));
  await expect(listed).toBeVisible();
  await expect(listed.locator('.row-queue')).toBeHidden();
  // Back, its snapshot not yet whole: its rows show, but the figure is not the host's word yet.
  await page.evaluate(() => window.agentBridgeDemo.host.holdSnapshot());
  await page.evaluate(() => window.agentBridgeDemo.setOnline(window.agentBridgeDemo.host.machine.id, true));
  await expect(listed).toHaveAttribute('data-stale', 'confirming');
  await expect(listed.locator('.row-queue')).toBeHidden();
  await page.evaluate(() => window.agentBridgeDemo.host.releaseSnapshot());
  await expect(listed.locator('.row-queue')).toHaveText('2 waiting to be typed, oldest 1m');
});

// #9769: Details is one of those surfaces. While the snapshot is still confirming its Status value
// stays without the figure, on a redraw and on the clock's next tick.
test('Details keeps the queue figure out of Status while the snapshot is still confirming', async ({ page }) => {
  await page.clock.install();
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  const id = 'demo-lane-details';
  await page.evaluate((id) => {
    const now = new Date().toISOString();
    window.agentBridgeDemo.upsert({ id, title: 'Lane details', agent: 'copilot', status: 'idle', activity: {}, updatedAt: now,
      queueDeferral: { pendingCount: 2, oldestAgeSeconds: 60 } });
  }, id);
  await row(page, id).locator('.row-main').click();
  const status = view(page, id).locator('.facts .fact-status dd');
  await expect(status).toContainText('2 waiting to be typed');
  await page.evaluate(() => window.agentBridgeDemo.setOnline(window.agentBridgeDemo.host.machine.id, false));
  await page.evaluate(() => window.agentBridgeDemo.host.holdSnapshot());
  await page.evaluate(() => window.agentBridgeDemo.setOnline(window.agentBridgeDemo.host.machine.id, true));
  await expect(row(page, id)).toHaveAttribute('data-stale', 'confirming');
  await expect(status).toBeVisible();
  await expect(status).not.toContainText('waiting to be typed');
  await page.clock.runFor(61000);
  await expect(status).not.toContainText('waiting to be typed');
  await page.evaluate(() => window.agentBridgeDemo.host.releaseSnapshot());
  await expect(status).toContainText('2 waiting to be typed');
});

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
