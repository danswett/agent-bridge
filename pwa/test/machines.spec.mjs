// Every machine at once, in demo mode with more than one simulated machine (?machines=2 or 3):
// All, in the machine tabs above the sessions and on the Machines page, as the Windows app's
// picker offers it; every machine's
// sessions in one list, newest first, each row naming its machine; what each session sends going
// to its own machine; a read-only shadow machine beside the others; a machine that can't be
// reached saying so on its own; and the launch panel asking which machine to launch on.
import { test, expect } from '@playwright/test';
import { go, open, view, selectSort } from './nav.mjs';

const LAPTOP = 'demo-laptop';
const SHADOW = 'demo-shadow';

// A session's row, and (sv) its view, on its machine (#179).
const card = (page, host, id) => page.locator(`.session[data-host-id="${host}"][data-id="${id}"]`);
const sv = (page, host, id) => view(page, id, host);
const row = (page, id) => page.locator(`#machine-list [data-device-id="${id}"] .machine-button`);
// The machine tabs above the sessions: All, then each machine.
const tab = (page, id) => page.locator(`#machine-tabs [data-device-id="${id}"]`);
const machine = (page, id, field) => page.evaluate(([id, field]) => window.agentBridgeDemo.machines[id][field], [id, field]);

async function openDemo(page, { machines = 3 } = {}) {
  await page.addInitScript(() => {
    window.__cspViolations = [];
    document.addEventListener('securitypolicyviolation', (e) => window.__cspViolations.push(`${e.violatedDirective} ${e.blockedURI}`));
  });
  await page.goto(`?demo=1&static=1&answerDelay=200&machines=${machines}`);
  await page.waitForSelector('html[data-demo-ready]');
}

test.afterEach(async ({ page }) => {
  expect(await page.evaluate(() => window.__cspViolations ?? [])).toEqual([]);
});

test.use({ viewport: { width: 390, height: 664 }, hasTouch: true });

for (const width of [390, 1024, 1440]) {
  test(`the Fleet page and navigation keep their name at ${width}px, including after reload`, async ({ page }) => {
    await page.setViewportSize({ width, height: 800 });
    await openDemo(page);
    const nav = page.locator('[data-nav="machines"]');
    await expect(nav).toHaveAccessibleName('Fleet');
    await expect(nav).toHaveAttribute('title', 'Fleet');
    await nav.click();
    await expect(page).toHaveURL(/#\/machines$/);
    await expect(page.locator('#machines').getByRole('heading', { name: 'Fleet', exact: true })).toBeVisible();
    await expect(page.getByRole('heading', { name: 'Machines', exact: true })).toHaveCount(0);
    await expect(page.locator('#machine-summary')).toHaveText('3 machines · 3 online');
    await page.reload();
    await expect(page.locator('#machines-h')).toBeVisible();
    await expect(page.locator('#machines-h')).toHaveText('Fleet');
    await expect(nav).toHaveAccessibleName('Fleet');
  });
}

test('with more than one machine, every machine is shown at first: one list, newest first, each row naming its machine', async ({ page }) => {
  await openDemo(page);
  await expect(tab(page, 'all')).toHaveAttribute('aria-selected', 'true');
  // The tabs that fit are drawn; the rest wait under More, and every machine is in one or the other.
  const shown = await page.locator('#machine-tabs [role="tab"]').evaluateAll((els) => els.map((e) => e.dataset.deviceId));
  await page.locator('#machine-tabs .machine-more').click();
  const hidden = await page.locator('#machine-tabs .row-menu [role="menuitem"]').evaluateAll((els) => els.map((e) => e.textContent));
  expect(shown.length + hidden.length).toBe(4);
  expect(shown[0]).toBe('all');
  await page.keyboard.press('Escape');
  await expect(page.locator('#sessions-h')).toHaveText('Sessions on all machines');

  const all = await page.evaluate(() => window.agentBridgeDemo.store.list().map((e) => ({ host: e.hostId, id: e.session.id })));
  expect(new Set(all.map((e) => e.host))).toEqual(new Set(['demo', LAPTOP, SHADOW]));
  await expect(page.locator('.session')).toHaveCount(all.length);
  await expect(page.locator('#session-count')).toHaveText(`${all.length} live on 3 machines`);
  const drawn = () => page.locator('.session').evaluateAll((cards) => cards.map((c) => ({ host: c.dataset.hostId, id: c.dataset.id })));
  // In your order (#164), first seen: each machine's sessions newest first, placed as each
  // machine finished sending them.
  await expect(page.locator('#session-sort')).toHaveAttribute('title', 'Sort sessions: Your order');
  const yours = await drawn();
  expect(new Set(yours.map((e) => `${e.host}/${e.id}`))).toEqual(new Set(all.map((e) => `${e.host}/${e.id}`)));
  for (const host of ['demo', LAPTOP, SHADOW]) {
    expect(yours.filter((e) => e.host === host)).toEqual(all.filter((e) => e.host === host));
  }
  // Most recent: as the app sorted them before, most recently updated first, whichever machine
  // they are on.
  await selectSort(page, 'recent');
  await expect.poll(drawn).toEqual(all);
  const updated = await page.evaluate(() => window.agentBridgeDemo.store.list().map((e) => e.session.updatedAt));
  expect(updated).toEqual([...updated].sort().reverse());

  await expect(card(page, LAPTOP, 'laptop-ask-1').locator('.row-facts .machine-label')).toHaveText('Laptop');
  await expect(card(page, SHADOW, 'shadow-ask-1').locator('.row-facts .machine-label')).toHaveText('DEV-VM1 (shadow)');
  await expect(card(page, 'demo', '6f1c2b7e-claude-example').locator('.row-facts .machine-label')).toHaveText('Demo machine');
  // In text colour, not Bridge: a machine's name is not a link (#214).
  expect(await card(page, LAPTOP, 'laptop-ask-1').locator('.machine-label').evaluate((e) => getComputedStyle(e).color))
    .toBe(await card(page, LAPTOP, 'laptop-ask-1').locator('.row-facts').evaluate((e) => getComputedStyle(e).color));

  // The tabs say what is shown, and the app bar how many are online.
  await expect(page.locator('#machine-tabs [aria-selected="true"]')).toHaveText('All');
  await expect(page.locator('#online')).toHaveAttribute('aria-label', '3 machines online');
});

// The Machines page's tiles (#1147 S1): a frame per machine in one order, not-reported-yet
// forms where the host doesn't report a figure, no row for All, and one line for the fleet.
test('the Machines page has no All machines row, says the fleet in one line, and frames each machine in a tile', async ({ page }) => {
  await openDemo(page);
  await go(page, 'machines');
  await expect(page.locator('#machine-list [data-device-id="all"]')).toHaveCount(0);
  await expect(page.locator('#machine-summary')).toHaveText('3 machines · 3 online');
  const laptop = page.locator(`#machine-list [data-device-id="${LAPTOP}"]`);
  await expect(laptop.getByRole('region', { name: 'Laptop' })).toBeVisible();
  await expect(laptop.locator('.tile-health-word')).toHaveText('Not measured yet');
  await expect(laptop.getByRole('button', { name: 'Running, 1 idle · 1 needs you on Laptop', exact: true })).toHaveAttribute('aria-expanded', 'false');
  await expect(laptop.getByText('Can run')).toHaveCount(0);
  await expect(laptop.getByRole('button', { name: 'Launch here' })).toBeVisible();
  // A machine that is view only says why there is nothing to launch, in text.
  const shadow = page.locator(`#machine-list [data-device-id="${SHADOW}"]`);
  await expect(shadow.getByRole('button', { name: 'Launch here' })).toHaveCount(0);
  await expect(shadow.locator('.tile-actions-note')).toContainText('view only');
});

test.describe('Fleet running sessions', () => {
  test.use({ isMobile: true });
  test('activity reordering between pointerdown and pointerup preserves the Fleet action', async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 1000 });
    await openDemo(page);
    await go(page, 'machines');
    const laptop = page.locator(`#machine-list [data-device-id="${LAPTOP}"]`);
    await laptop.locator('.tile-running-toggle').click();
    const rows = laptop.locator('.tile-running-list > li');
    await expect(rows).toHaveCount(2);
    const names = await rows.allTextContents();
    const action = laptop.locator('.machine-view');
    await action.scrollIntoViewIfNeeded();
    const held = await action.elementHandle(), box = await action.boundingBox();
    await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
    await page.mouse.down();
    const newest = await page.evaluate((id) => {
      const { hosts, machines } = window.agentBridgeDemo, sessions = hosts.link(id).store.list();
      const session = machines[id].get(sessions.at(-1).id);
      machines[id].upsert({ ...session,
        updatedAt: new Date(Date.parse(sessions[0].activityAt ?? sessions[0].updatedAt) + 1000).toISOString(),
        activity: { ...session.activity, turnCount: (session.activity.turnCount ?? 0) + 1 },
      });
      return session.id;
    }, LAPTOP);
    await expect.poll(() => page.evaluate((id) => window.agentBridgeDemo.hosts.link(id).store.list()[0].id, LAPTOP)).toBe(newest);
    await page.evaluate(() => window.agentBridgeDemo.page.drawMachines());
    expect(await held.evaluate((el) => el.isConnected)).toBe(true);
    await expect(rows).toHaveText(names);
    await page.mouse.up();
    await expect(page).toHaveURL(/#\/sessions$/);
    await expect(tab(page, LAPTOP)).toHaveAttribute('aria-selected', 'true');
  });

  // The roster names every machine's sessions (#7658): an unchosen card lists them without a link.
  test('an unchosen Fleet card lists its roster sessions without linking the machine', async ({ page }) => {
    await openDemo(page);
    await go(page, 'machines');
    await page.locator('#machine-list [data-device-id="demo"] .machine-view').click();
    await expect.poll(() => page.evaluate(() => window.agentBridgeDemo.hosts.selection)).toBe('demo');
    await go(page, 'machines');
    const laptop = page.locator(`#machine-list [data-device-id="${LAPTOP}"]`);
    await laptop.locator('.tile-running-toggle').click();
    await expect(laptop.locator('.tile-running-list > li')).toHaveCount(2);
    expect(await page.evaluate((id) => window.agentBridgeDemo.hosts.link(id), LAPTOP)).toBeNull();
  });

  // Health is the roster's band and its age, never a figure; an age-only redraw keeps the card.
  test('a Fleet card reads its roster health band and moves its age on in place', async ({ page }) => {
    await openDemo(page);
    await go(page, 'machines');
    const laptop = page.locator(`#machine-list [data-device-id="${LAPTOP}"]`);
    await page.evaluate((id) => {
      const host = window.agentBridgeDemo.machines[id];
      host.load = { value: 'tight', state: 'fresh', measuredAt: new Date(Date.now() - 5000).toISOString() };
      host.changed();
    }, LAPTOP);
    await expect(laptop.locator('.tile-health-word')).toHaveText('Tight');
    await expect(laptop.getByText(/^Updated \d+ s ago$/)).toBeVisible();
    await expect(laptop.getByRole('meter')).toHaveCount(0);
    const held = await laptop.locator('.tile-health').elementHandle();
    await page.evaluate(() => window.agentBridgeDemo.page.drawMachines());
    expect(await held.evaluate((el) => el.isConnected)).toBe(true);
  });

  for (const [width, scale] of [[390, 100], [390, 200], [768, 100], [1024, 200]]) {
    test(`a Fleet card Running disclosure lists three running sessions at ${width}px and ${scale}% text`, async ({ page }) => {
      await page.setViewportSize({ width, height: 1000 });
      await page.addInitScript(() => { Object.defineProperty(navigator, 'standalone', { value: true }); });
      await openDemo(page);
      const titles = ['Build service', 'Check <ready> & tests', 'LongSession'.repeat(12)];
      await page.evaluate(({ titles, scale, id }) => {
        document.documentElement.style.setProperty('--text-scale', scale / 100);
        const host = window.agentBridgeDemo.machines[id];
        for (const key of [...host.sessions.keys()]) { host.remove(key); }
        titles.forEach((title, i) => host.upsert({
          id: `running-${i}`, title, agent: 'copilot', status: i ? 'idle' : 'working',
          updatedAt: '2026-11-12T20:00:00Z', activity: {},
        }));
      }, { titles, scale, id: LAPTOP });
      await go(page, 'machines');
      const laptop = page.locator(`#machine-list [data-device-id="${LAPTOP}"]`);
      const running = laptop.getByRole('button', { name: /^Running,/ });
      const rows = laptop.locator('.tile-running-list > li');
      const named = rows.locator('.tile-running-title');
      await expect(running).toHaveAccessibleName('Running, 1 working · 2 idle on Laptop');
      await expect(running).toHaveAttribute('aria-expanded', 'false');
      await running.click();
      await expect(rows).toHaveCount(3);
      await expect(named).toHaveText(titles);
      await expect(rows.locator('.tile-running-state')).toHaveText(['Working', 'Idle', 'Idle']);
      await expect(laptop.getByRole('list', { name: 'Running sessions on Laptop' })).toBeVisible();
      for (const row of await rows.all()) {
        await expect(row).toBeVisible();
        expect(await row.evaluate((el) => el.scrollWidth <= el.clientWidth + 1)).toBe(true);
      }
      expect(await laptop.evaluate((el) => [...el.querySelectorAll('*')].every((e) => !e.clientWidth || e.scrollWidth <= e.clientWidth + 1))).toBe(true);
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
      await running.focus();
      await page.evaluate((id) => {
        const host = window.agentBridgeDemo.machines[id];
        host.upsert({ ...host.get('running-0'), title: 'Renamed build' });
      }, LAPTOP);
      await expect(named).toHaveText(['Renamed build', ...titles.slice(1)]);
      await expect(running).toHaveAttribute('aria-expanded', 'true');
      await expect(running).toBeFocused();
      await page.evaluate((id) => window.agentBridgeDemo.machines[id].remove('running-1'), LAPTOP);
      await expect(rows).toHaveCount(2);
      await expect(named).toHaveText(['Renamed build', titles[2]]);
      await laptop.getByRole('button', { name: 'Show sessions on Laptop', exact: true }).click();
      await expect(page).toHaveURL(/#\/sessions$/);
      await expect(tab(page, LAPTOP)).toHaveAttribute('aria-selected', 'true');
    });
  }

  test('a Fleet card shows five running sessions, then Show all N, which reveals the rest and keeps them through a redraw', async ({ page }) => {
    await openDemo(page);
    await page.evaluate((id) => {
      const host = window.agentBridgeDemo.machines[id];
      for (const key of [...host.sessions.keys()]) { host.remove(key); }
      for (let i = 0; i < 7; i++) {
        host.upsert({ id: `many-${i}`, title: `Session ${i}`, agent: 'copilot', status: 'idle', model: 'model-a', effort: 'high',
          updatedAt: `2026-11-12T20:00:0${i}Z`, activity: {} });
      }
    }, LAPTOP);
    await go(page, 'machines');
    const laptop = page.locator(`#machine-list [data-device-id="${LAPTOP}"]`);
    await laptop.locator('.tile-running-toggle').click();
    const rows = laptop.locator('.tile-running-list > li');
    await expect(laptop.locator('.tile-running-list > li:visible')).toHaveCount(5);
    await expect(rows.first().locator('.tile-running-detail')).toHaveText('model-a · high');
    await laptop.getByRole('button', { name: 'Show all 7 running sessions on Laptop' }).click();
    await expect(laptop.locator('.tile-running-list > li:visible')).toHaveCount(7);
    await expect(rows.nth(5)).toBeFocused();
    await expect(laptop.locator('.tile-running-all')).toHaveCount(0);
    await page.evaluate((id) => {
      const host = window.agentBridgeDemo.machines[id];
      host.upsert({ ...host.get('many-0'), title: 'Renamed' });
    }, LAPTOP);
    await expect(rows.locator('.tile-running-title').filter({ hasText: 'Renamed' })).toBeVisible();
    await expect(laptop.locator('.tile-running-list > li:visible')).toHaveCount(7);
  });

  test('a Fleet card with no sessions renders no invented running list', async ({ page }) => {
    await openDemo(page);
    await page.evaluate((id) => {
      const host = window.agentBridgeDemo.machines[id];
      for (const key of [...host.sessions.keys()]) { host.remove(key); }
    }, LAPTOP);
    await go(page, 'machines');
    const laptop = page.locator(`#machine-list [data-device-id="${LAPTOP}"]`);
    await expect(laptop.getByRole('button', { name: /^Running, No sessions running/ })).toBeVisible();
    await laptop.locator('.tile-running-toggle').click();
    await expect(laptop.locator('.tile-running-list')).toHaveCount(0);
    await expect(laptop.locator('.tile-running li')).toHaveCount(0);
    await expect(laptop.getByRole('button', { name: 'Show sessions on Laptop', exact: true })).toBeVisible();
  });
});

const launchHere = async (page) => {
  const panel = page.locator('#launch');
  await expect(panel.locator('.launch-title')).toHaveText('Start a session on Laptop');
  await expect(panel.locator('[name="agent"]')).toBeVisible();
  await panel.locator('[name="prompt"]').fill('From the tile');
  await panel.getByRole('button', { name: 'Launch' }).click();
  await expect(panel.locator('.launch-status')).toHaveText('Session started in a new worktree.');
  expect((await machine(page, LAPTOP, 'launchLog')).length).toBe(1);
  expect(await machine(page, 'demo', 'launchLog')).toEqual([]);
};

// #8903: CPU and Memory come back from the bridge's own load feed, beside the roster Health line.
test.describe('live load wiring', () => {
  const sample = { state: 'fresh', ageMs: 2000, staleAfterMs: 15000,
    cpu: { percent: 37.5 }, memory: { totalBytes: 16000, availableBytes: 10000 } };
  const tile = (page, id = LAPTOP) => page.locator(`#machine-list [data-device-id="${id}"]`);
  const ops = (page) => page.evaluate(() => window.loadOps);
  const attach = (page, refuse = null, hold = null) => page.evaluate(async ({ sample, refuse, hold, id }) => {
    const { hosts, machines } = window.agentBridgeDemo, host = machines[id];
    const receive = host.receive.bind(host);
    window.loadOps = [];
    window.loadRecord = sample;
    host.receive = (t, m) => {
      if (!m.op.startsWith('load.')) { return receive(t, m); }
      window.loadOps.push(m.op);
      if (m.op === hold) { window.heldLoad = () => t.deliver({ re: m.id, ok: true, result: window.loadRecord }); return undefined; }
      if (m.op === refuse) {
        const no = () => t.deliver({ re: m.id, ok: false, error: 'unknown op' });
        if (hold) { window.refuseLoad = no; return undefined; }
        return no();
      }
      if (m.op === 'load.subscribe') { t.loadSubscribed = true; }
      if (m.op === 'load.unsubscribe') { t.loadSubscribed = false; }
      t.deliver({ re: m.id, ok: true, result: window.loadRecord });
    };
    host.capabilities.push('load');
    await hosts.refresh(id);
  }, { sample, refuse, hold, id: LAPTOP });

  test('hello attaches one feed and host-declared stale updates remove exact figures', async ({ page }) => {
    await openDemo(page);
    await go(page, 'machines');
    await attach(page);
    await expect.poll(() => ops(page)).toEqual(['load.get', 'load.subscribe']);
    await expect(tile(page).getByRole('meter', { name: 'CPU' })).toHaveAttribute('aria-valuenow', '37.5');
    await expect(tile(page).getByRole('meter', { name: 'Memory' })).toHaveAttribute('aria-valuenow', '37.5');
    await expect(tile(page, SHADOW).locator('.machine-load')).toHaveCount(0);
    await page.evaluate(({ sample, id }) => {
      for (const t of window.agentBridgeDemo.machines[id].transports) {
        if (t.loadSubscribed) { t.deliver({ ev: 'load.update', seq: ++t.seq, data: { ...sample, ageMs: 15001 } }); }
      }
    }, { sample, id: LAPTOP });
    await expect(tile(page).getByRole('meter')).toHaveCount(0);
    await expect(tile(page).locator('.machine-load-value')).toHaveText(['No figure', 'No figure']);
    await page.evaluate(() => window.agentBridgeDemo.page.refresh());
    expect(await ops(page)).toEqual(['load.get', 'load.subscribe']);
  });

  test('disconnect clears figures, reconnect resubscribes and page cleanup unsubscribes', async ({ page }) => {
    await openDemo(page);
    await go(page, 'machines');
    await attach(page);
    await expect(tile(page).getByRole('meter')).toHaveCount(2);
    await page.evaluate((id) => {
      const { hosts, machines } = window.agentBridgeDemo;
      hosts.reopenMs = 100;
      hosts.retryMs = 100;
      machines[id].failOpen = true;
      machines[id].disconnect();
    }, LAPTOP);
    await expect(tile(page).getByRole('meter')).toHaveCount(0);
    await page.evaluate((id) => { window.agentBridgeDemo.machines[id].failOpen = false; }, LAPTOP);
    await expect.poll(() => ops(page)).toEqual(['load.get', 'load.subscribe', 'load.get', 'load.subscribe']);
    await expect(tile(page).getByRole('meter')).toHaveCount(2);
    await page.evaluate(async (id) => {
      const { hosts, machines } = window.agentBridgeDemo;
      machines[id].capabilities = machines[id].capabilities.filter((c) => c !== 'load');
      await hosts.refresh(id);
    }, LAPTOP);
    await expect.poll(() => ops(page)).toEqual(['load.get', 'load.subscribe', 'load.get', 'load.subscribe', 'load.unsubscribe']);
    await expect(tile(page).getByRole('meter')).toHaveCount(0);
    await page.evaluate(async (id) => {
      const { hosts, machines } = window.agentBridgeDemo;
      machines[id].capabilities.push('load');
      await hosts.refresh(id);
    }, LAPTOP);
    await expect(tile(page).getByRole('meter')).toHaveCount(2);
    await page.evaluate(() => window.agentBridgeDemo.page.clear());
    await expect.poll(async () => (await ops(page)).filter((op) => op === 'load.unsubscribe').length).toBe(2);
    await page.evaluate(() => window.agentBridgeDemo.page.refresh());
    expect((await ops(page)).filter((op) => op === 'load.subscribe')).toHaveLength(3);
  });

  // Q12 P2: Fleet's look reads machines not shown; a shown machine's own channel is the truth, so
  // when it stops offering load, an older reading from a look must not stand in for it.
  test('a shown machine that stops offering load draws no bars, even with an older reading from a look', async ({ page }) => {
    await openDemo(page);
    await go(page, 'machines');
    await attach(page);
    await expect(tile(page).getByRole('meter')).toHaveCount(2);
    await page.evaluate(async ({ sample, id }) => {
      const { hosts, machines, page: sessions } = window.agentBridgeDemo;
      sessions.probedLoad = (m) => (m === id ? { ...sample, readAt: Date.now() - 60000 } : null);
      machines[id].capabilities = machines[id].capabilities.filter((c) => c !== 'load');
      await hosts.refresh(id);
    }, { sample, id: LAPTOP });
    await expect.poll(() => ops(page)).toEqual(['load.get', 'load.subscribe', 'load.unsubscribe']);
    await expect(tile(page).locator('.machine-load')).toHaveCount(0);
  });

  test('a channel event gap recovers load figures with the confirmed session snapshot', async ({ page }) => {
    await openDemo(page);
    await go(page, 'machines');
    await attach(page);
    await expect(tile(page).getByRole('meter')).toHaveCount(2);
    await expect.poll(() => ops(page)).toEqual(['load.get', 'load.subscribe']);
    await page.evaluate((id) => {
      window.loadRecord = { ...window.loadRecord, cpu: { percent: 81 } };
      for (const t of window.agentBridgeDemo.machines[id].transports) {
        if (t.loadSubscribed) { t.deliver({ ev: 'load.update', seq: t.seq += 2, data: window.loadRecord }); }
      }
    }, LAPTOP);
    await expect.poll(() => ops(page)).toEqual(['load.get', 'load.subscribe', 'load.unsubscribe', 'load.get', 'load.subscribe']);
    await expect(tile(page).getByRole('meter', { name: 'CPU' })).toHaveAttribute('aria-valuenow', '81');
  });

  for (const target of [LAPTOP, SHADOW]) {
    test(`a press on ${target} survives another load reading before pointer release`, async ({ page }) => {
      await page.setViewportSize({ width: 1440, height: 1000 });
      await openDemo(page);
      await go(page, 'machines');
      await attach(page);
      await expect(tile(page).getByRole('meter', { includeHidden: true })).toHaveCount(2);
      const action = tile(page, target).locator('.machine-view');
      await action.scrollIntoViewIfNeeded();
      const held = await action.elementHandle(), box = await action.boundingBox();
      await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
      await page.mouse.down();
      await page.evaluate((id) => {
        for (const t of window.agentBridgeDemo.machines[id].transports) {
          if (t.loadSubscribed) { t.deliver({ ev: 'load.update', seq: ++t.seq, data: { ...window.loadRecord, cpu: { percent: 81 } } }); }
        }
      }, LAPTOP);
      await expect(tile(page).getByRole('meter', { name: 'CPU', includeHidden: true })).toHaveAttribute('aria-valuenow', '81');
      expect(await held.evaluate((el) => el.isConnected)).toBe(true);
      await page.mouse.up();
      await expect(page).toHaveURL(/#\/sessions$/);
      expect(await page.evaluate(() => window.agentBridgeDemo.hosts.selection)).toBe(target);
    });
  }

  // The bars' space is kept whether they are drawn or not: a record arriving or going mid-press
  // must not move the button under the pointer, or the release lands elsewhere.
  test('a press released with the first load record drawn lands on its button, which did not move', async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 1000 });
    await openDemo(page);
    await go(page, 'machines');
    await attach(page, 'load.subscribe', 'load.get');
    await expect.poll(() => ops(page)).toEqual(['load.get']);
    const action = tile(page).locator('.machine-view');
    await action.scrollIntoViewIfNeeded();
    const held = await action.elementHandle(), box = await action.boundingBox();
    await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
    await page.mouse.down();
    await page.evaluate(() => window.heldLoad());
    await expect(tile(page).getByRole('meter', { includeHidden: true })).toHaveCount(2);
    expect(await held.evaluate((el) => el.isConnected)).toBe(true);
    expect(await action.boundingBox()).toEqual(box);
    await page.mouse.up();
    await expect(page).toHaveURL(/#\/sessions$/);
  });

  // Q13 P3: on a phone the note sits in a narrow column; however long it is, the slot keeps its
  // height so a record arriving mid-press still leaves the button where the press began. The
  // measured note comes only from Fleet's look at a machine whose own link is not open (#8940).
  for (const [width, scale] of [[320, 100], [360, 100], [320, 200]]) {
    for (const [name, record] of [['fresh', {}], ['stale', { ageMs: 15001 }], ['measured', null]]) {
      test(`at ${width}px and ${scale}% text a ${name} load record drawn mid-press leaves the button where it was`, async ({ page }) => {
        await page.setViewportSize({ width, height: 800 });
        await openDemo(page);
        await page.evaluate((scale) => document.documentElement.style.setProperty('--text-scale', scale / 100), scale);
        await go(page, 'machines');
        if (record) {
          await attach(page, 'load.subscribe', 'load.get');
          await page.evaluate((r) => { window.loadRecord = { ...window.loadRecord, ...r }; }, record);
          await expect.poll(() => ops(page)).toEqual(['load.get']);
        } else {
          await page.evaluate((id) => {
            const { hosts, machines } = window.agentBridgeDemo;
            hosts.reopenMs = 600000;
            hosts.retryMs = 600000;
            machines[id].failOpen = true;
            machines[id].disconnect();
          }, LAPTOP);
          await expect.poll(() => page.evaluate((id) => window.agentBridgeDemo.hosts.link(id)?.phase ?? null, LAPTOP)).not.toBe('open');
          await expect(tile(page).locator('.machine-view')).toBeVisible();
        }
        const action = tile(page).locator('.machine-view');
        await action.scrollIntoViewIfNeeded();
        const box = await action.boundingBox();
        await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
        await page.mouse.down();
        if (record) { await page.evaluate(() => window.heldLoad()); } else {
          await page.evaluate(({ sample, id }) => {
            const { page: sessions } = window.agentBridgeDemo;
            sessions.probedLoad = (m) => (m === id ? { ...sample, readAt: Date.now() - 59 * 60000 } : null);
            sessions.refresh();
          }, { sample, id: LAPTOP });
        }
        await expect(tile(page).locator('.machine-load')).toHaveCount(2);
        if (!record) { await expect(tile(page).locator('.machine-load-state').first()).toHaveText(/Last measured 59 min ago$/); }
        expect(await action.boundingBox()).toEqual(box);
        for (const track of await tile(page).locator('.machine-load-track').all()) { expect((await track.boundingBox()).width).toBeGreaterThan(8); }
        for (const note of await tile(page).locator('.machine-load-note').all()) {
          expect((await note.boundingBox()).height).toBeLessThanOrEqual(await note.evaluate((el) => parseFloat(getComputedStyle(el).lineHeight)) + 1);
        }
        await page.mouse.up();
        await expect(page).toHaveURL(/#\/sessions$/);
      });
    }
  }

  test('a press survives the load record going on a refused subscription, its button not moved', async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 1000 });
    await openDemo(page);
    await go(page, 'machines');
    await attach(page, 'load.subscribe', 'load.get');
    await expect.poll(() => ops(page)).toEqual(['load.get']);
    await page.evaluate(() => window.heldLoad());
    await expect(tile(page).getByRole('meter', { includeHidden: true })).toHaveCount(2);
    await expect.poll(() => ops(page)).toEqual(['load.get', 'load.subscribe']);
    const action = tile(page).locator('.machine-view');
    await action.scrollIntoViewIfNeeded();
    const held = await action.elementHandle(), box = await action.boundingBox();
    await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
    await page.mouse.down();
    await page.evaluate(() => window.refuseLoad());
    await expect(tile(page).locator('.machine-load')).toHaveCount(0);
    expect(await held.evaluate((el) => el.isConnected)).toBe(true);
    expect(await action.boundingBox()).toEqual(box);
    await page.mouse.up();
    await expect(page).toHaveURL(/#\/sessions$/);
  });

  for (const refuse of ['load.get', 'load.subscribe']) {
    test(`a host answering unknown op to ${refuse} draws no bars without retrying or breaking sessions`, async ({ page }) => {
      const errors = [];
      page.on('console', (m) => { if (m.type() === 'error') { errors.push(m.text()); } });
      await openDemo(page);
      await go(page, 'machines');
      await attach(page, refuse);
      await expect.poll(() => errors.some((e) => e.includes('unknown op'))).toBe(true);
      await expect(tile(page).locator('.machine-load')).toHaveCount(0);
      await page.evaluate(() => window.agentBridgeDemo.page.refresh());
      expect(await ops(page)).toEqual(refuse === 'load.get' ? ['load.get'] : ['load.get', 'load.subscribe']);
      await go(page, 'sessions');
      await expect(card(page, LAPTOP, 'laptop-ask-1')).toBeVisible();
    });
  }
});

test.describe('roster health band', () => {
  test('a band change during a press updates the word in place and keeps the press', async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 1000 });
    await openDemo(page);
    await go(page, 'machines');
    const band = (value) => page.evaluate(({ value, id }) => {
      const { connection, page: p } = window.agentBridgeDemo;
      const at = new Date().toISOString();
      connection.registry = { snapshot: () => [{ id, live: true, record: { machine: id, health: { load: { value, state: 'fresh', measuredAt: at } } } }], nextExpiry: () => Infinity };
      p.drawMachines();
    }, { value, id: LAPTOP });
    const tile = page.locator(`#machine-list [data-device-id="${LAPTOP}"]`);
    await band('healthy');
    await expect(tile.locator('.tile-health-word')).toHaveText('Healthy');
    const action = page.locator(`#machine-list [data-device-id="${SHADOW}"] .machine-view`);
    await action.scrollIntoViewIfNeeded();
    const held = await action.elementHandle(), box = await action.boundingBox();
    await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
    await page.mouse.down();
    await band('tight');
    await expect(tile.locator('.tile-health-word')).toHaveText('Tight');
    expect(await held.evaluate((el) => el.isConnected)).toBe(true);
    await page.mouse.up();
    await expect(page).toHaveURL(/#\/sessions$/);
    expect(await page.evaluate(() => window.agentBridgeDemo.hosts.selection)).toBe(SHADOW);
  });

  test('a band change is said once, politely, with its machine, and a refresh is not', async ({ page }) => {
    await openDemo(page);
    await go(page, 'machines');
    const band = (value) => page.evaluate(({ value, id }) => {
      const { connection, page: p } = window.agentBridgeDemo;
      const at = new Date().toISOString();
      connection.registry = { snapshot: () => [{ id, live: true, record: { machine: id, health: { load: { value, state: 'fresh', measuredAt: at } } } }], nextExpiry: () => Infinity };
      p.drawMachines();
    }, { value, id: LAPTOP });
    const region = page.locator('#machine-list ~ .machine-health-announce');
    // Present and empty from the first draw, before its first words (#8925 review), so the first change is heard.
    await expect(region).toHaveAttribute('aria-live', 'polite');
    await expect(region).toHaveText('');
    await band('healthy');
    await band('full');
    await expect(region).toHaveText(/^.+: Health Full$/);
    await region.evaluate((el) => { el.textContent = ''; });
    await band('full');
    await expect(region).toHaveText('');
  });
});

test.describe('held update clocks', () => {
  test.use({ timezoneId: 'Asia/Tokyo' });
  test('a legacy hold shows a quiet age and checking again soon in another time zone', async ({ page }) => {
    await page.clock.setFixedTime(new Date('2026-11-10T17:40:00Z'));
    await page.goto('?demo=1&static=1&updates=1&updateNow=1#/machines');
    await page.waitForSelector('html[data-demo-ready]');
    await expect.poll(() => page.evaluate(() => [...window.agentBridgeDemo.host.transports]
      .some((t) => t.updateSubscribed))).toBe(true);
    await page.evaluate(() => window.agentBridgeDemo.client.request('update.get'));
    await page.evaluate(() => window.agentBridgeDemo.setUpdate({
      ...window.agentBridgeDemo.host.update, current: '0.1.4415', available: null,
      checkedAt: '2026-11-10T17:20:00Z', checkSource: 'github',
      gitHubRemaining: 0, gitHubQuotaAt: '2026-11-10T17:39:00Z',
      last: {
        outcome: 'failed', at: '2026-11-10T17:39:00Z',
        reason: "the release feed's rate limit refused the check; checking again after 9:46 AM",
      },
    }));
    const block = page.locator('#machine-list [data-device-id="demo"] .machine-update');
    await expect(block.locator('.machine-update-detail')).toHaveText(['Checked 20 minutes ago \u00b7 checking again soon']);
    await expect(block).not.toContainText(/9:46|AM|PM|limit|quota|failed|refused/i);
  });
});

test.describe('approved Fleet card structure', () => {
  test.use({ isMobile: true });
  for (const mode of ['dark', 'light', 'contrast']) {
    test(`the current machine keeps its visible cue, hover and contrast in ${mode}`, async ({ page, browserName }) => {
      test.skip(mode === 'contrast' && browserName === 'webkit', 'WebKit has no forced-colors emulation');
      await page.emulateMedia({ colorScheme: mode === 'dark' ? 'dark' : 'light', forcedColors: mode === 'contrast' ? 'active' : 'none' });
      await openDemo(page);
      await page.evaluate((id) => window.agentBridgeDemo.hosts.select(id), LAPTOP);
      await go(page, 'machines');
      const current = page.locator(`#machine-list [data-device-id="${LAPTOP}"]`);
      await expect(current.locator('.machine-button')).toHaveAttribute('aria-current', 'true');
      await expect(current.locator('.machine-state')).toContainText('Viewing');
      const cue = await current.evaluate((el) => {
        const s = getComputedStyle(el, '::before'), probe = document.createElement('span');
        probe.style.color = 'Highlight'; el.append(probe);
        const highlight = getComputedStyle(probe).color; probe.remove();
        return { content: s.content, width: parseFloat(s.width), height: parseFloat(s.height), color: s.backgroundColor, adjust: s.forcedColorAdjust, highlight };
      });
      expect(cue.content).not.toBe('none');
      expect(cue.width).toBeGreaterThan(0);
      expect(cue.height).toBeGreaterThan(cue.width);
      if (mode === 'contrast') {
        expect(cue.adjust).toBe('none');
        expect(cue.color).toBe(cue.highlight);
      }
      if (mode === 'light') {
        const text = await page.locator('body').evaluate((el) => getComputedStyle(el).color);
        await expect(current.locator('.machine-state')).toHaveCSS('color', text);
        await expect(current.locator('.machine-launch')).toHaveCSS('color', text);
      }
      const transparent = /^rgba\(\d+, \d+, \d+, 0\)$/;
      await expect(current.locator('.machine-block')).toHaveCSS('background-color', transparent);
      await current.locator('.machine-button').hover();
      await expect(current.locator('.machine-button')).not.toHaveCSS('background-color', transparent);
    });
  }
  for (const [width, scale] of [[390, 100], [390, 200], [768, 100], [1024, 100]]) {
    test(`cards keep their hierarchy, disclosures and health at ${width}px and ${scale}% text`, async ({ page }) => {
      await page.setViewportSize({ width, height: 1000 });
      await page.addInitScript(() => { Object.defineProperty(navigator, 'standalone', { value: true }); });
      await openDemo(page);
      await go(page, 'machines');
      const baseNameSize = await page.locator('#machine-list .machine-name').first().evaluate((el) => parseFloat(getComputedStyle(el).fontSize));
      await page.evaluate(async (scale) => {
        document.documentElement.style.setProperty('--text-scale', scale / 100);
        const { renderMachines } = await import('/js/ui/views.js');
        document.getElementById('machine-list').hidden = true;
        const list = document.createElement('ul');
        list.id = 'structure-fixture'; list.className = 'machines';
        document.getElementById('machines').append(list);
        const hosts = ['Small', 'Large'].map((name, i) => ({ id: `structure-${i}`, name, kind: 'host' }));
        window.structureCalls = [];
        window.drawStructure = (version = '0.1.1', state = 'fresh', now = Date.now()) => renderMachines(list, {
          presence: hosts, current: hosts[1].id, me: 'phone',
          facts: () => ({ sessions: '2 sessions', version }),
          now, health: (id) => ({ word: id === hosts[0].id ? 'healthy' : 'full', state, measuredAt: now - (state === 'fresh' ? 12000 : 240000) }),
          onSelect: (id) => window.structureCalls.push(id), onLaunch() {},
        });
        window.drawStructure();
      }, scale);
      const cards = page.locator('#structure-fixture > .machine');
      const disclosures = page.locator('#structure-fixture .tile-running-toggle');
      await expect(disclosures).toHaveCount(2);
      await expect(disclosures.nth(0)).toHaveAccessibleName('Running, 2 sessions on Small');
      await expect(disclosures.nth(1)).toHaveAccessibleName('Running, 2 sessions on Large');
      expect(await cards.first().locator('.machine-name').evaluate((el) => parseFloat(getComputedStyle(el).fontSize))).toBeCloseTo(baseNameSize * scale / 100);
      for (const card of await cards.all()) {
        await expect(card.locator('.tile-health-icon')).toBeVisible();
        await expect(card.getByText('Updated 12 s ago', { exact: true })).toBeVisible();
        await expect(card.getByRole('meter')).toHaveCount(0);
        const running = card.getByRole('button', { name: /^Running, 2/ });
        await expect(running).toHaveAttribute('aria-expanded', 'false');
        await expect(card.getByText('Running: 2 sessions', { exact: true })).toHaveCount(0);
        await expect(card.locator('.machine-status')).toHaveText('2 sessions · 0.1.1');
        await expect(card.locator('.machine-state')).toContainText(await card.locator('[aria-current="true"]').count() ? 'Viewing' : 'Online');
        await expect(card.locator('.machine-state [aria-hidden="true"]')).toBeVisible();
        const actions = [card.getByRole('button', { name: /^Launch here/ }), card.getByRole('button', { name: /^Show sessions/ })];
        const boxes = await Promise.all(actions.map((a) => a.boundingBox()));
        expect(Math.abs(boxes[0].y - boxes[1].y)).toBeLessThanOrEqual(0.5);
        for (const a of actions) { expect((await a.boundingBox()).height).toBeGreaterThanOrEqual(44); }
      }
      await expect(cards.locator('.tile-health-word')).toHaveText(['Healthy', 'Full']);
      const presentation = await cards.evaluateAll((els) => els.map((card) => ({
        bold: [...card.querySelectorAll('*')].filter((el) => el.childNodes.length && [...el.childNodes].some((n) => n.nodeType === 3 && n.textContent.trim()) && Number(getComputedStyle(el).fontWeight) >= 600).map((el) => el.className),
        band: getComputedStyle(card.querySelector('.machine-block')).backgroundColor,
        clipped: [...card.querySelectorAll('*')].some((el) => el.clientWidth && el.scrollWidth > el.clientWidth + 1),
      })));
      for (const p of presentation) {
        expect(p.bold).toEqual(['machine-name']);
        expect(p.band).toBe('rgba(0, 0, 0, 0)');
        expect(p.clipped).toBe(false);
      }
      const running = cards.first().getByRole('button', { name: /^Running, 2/ });
      await running.click();
      await expect(running).toHaveAttribute('aria-expanded', 'true');
      await cards.first().locator('.tile-running').getByRole('button', { name: 'View sessions on Small', exact: true }).tap();
      await running.focus();
      await page.evaluate(() => window.drawStructure('0.1.2'));
      await expect(running).toHaveAttribute('aria-expanded', 'true');
      await expect(running).toBeFocused();
      const showRunning = cards.first().locator('.machine-running-view');
      await showRunning.focus();
      await page.evaluate(() => window.drawStructure('0.1.3'));
      await expect(showRunning).toBeFocused();
      await page.keyboard.press('Enter');
      await expect(cards.first().getByRole('button', { name: /^Show sessions/ })).toHaveCount(1);
      await cards.last().getByRole('button', { name: /^Show sessions/ }).tap();
      expect(await page.evaluate(() => window.structureCalls)).toEqual(['structure-0', 'structure-0', 'structure-1']);
      await page.evaluate(() => window.drawStructure('0.1.2', 'stale'));
      for (const card of await cards.all()) {
        await expect(card.getByText('Last measured 4 min ago', { exact: true })).toBeVisible();
        await expect(card.getByRole('meter')).toHaveCount(0);
        expect(await card.evaluate((el) => [...el.querySelectorAll('*')].some((e) => e.clientWidth && e.scrollWidth > e.clientWidth + 1))).toBe(false);
      }
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    });
  }
});

test.describe('one truthful update line', () => {
  test.use({ timezoneId: 'America/Los_Angeles' });
  const now = new Date('2026-11-10T17:40:00Z');
  const refused = "the release feed's rate limit refused the check (rate limit exceeded; check again after 9:46 AM); checking again after 9:46 AM";
  const heldDetail = 'Checked 28 minutes ago \u00b7 checking again soon';
  const update = (page) => page.locator('#machine-list [data-device-id="demo"] .machine-update');
  // A paused clock must deliver the demo transport's timers before an event reaches the UI.
  const clockPoll = (page, read) => expect.poll(async () => {
    await page.clock.runFor(1);
    return read();
  });
  // The page's clock is pinned (#7217): Date always reads `now`, and once the page is up its
  // timers run only as the test advances them, so no wall-clock timer (a probe, a refresh, a
  // demo step) can land between a seeded state and the check age it shows.
  const shown = new WeakMap();
  // Delivers what the demo transport has queued (its setTimeout(0) hops), and redraws.
  const flush = (page) => page.clock.runFor(100);
  // A page call that waits on the demo transport, its timers advanced until it settles.
  async function settle(page, call) {
    let done = false;
    const result = call.finally(() => { done = true; });
    while (!done) { await page.clock.runFor(1); }
    return result;
  }
  const press = async (page, target) => {
    await target.click();
    await flush(page);
  };
  const set = async (page, change) => {
    await page.evaluate((c) => window.agentBridgeDemo.setUpdate({ ...window.agentBridgeDemo.host.update, ...c }), change);
    await flush(page);
  };
  async function show(page, change) {
    const n = (shown.get(page) ?? 0) + 1;
    shown.set(page, n);
    if (n === 1) { await page.clock.install({ time: now }); } else { await page.clock.resume(); }
    await page.clock.setFixedTime(now);
    await page.goto('?demo=1&static=1&updates=1&updateNow=1#/machines');
    await page.waitForSelector('html[data-demo-ready]');
    await expect.poll(() => page.evaluate(() => [...window.agentBridgeDemo.host.transports]
      .some((t) => t.updateSubscribed))).toBe(true);
    // The subscription's reply must land while the timers still run: pausing first jumps the
    // clock past its request timeout on a loaded runner, and the block is never drawn.
    await expect(update(page).getByRole('button').first()).toBeVisible({ timeout: 15_000 });
    // Each page's timers stop short of its first fleet look (REFRESH_EVERY_MS after it opened).
    await page.clock.pauseAt(new Date(now.getTime() + 30_000));
    // Drain the subscription's initial reply before seeding a newer event on the same channel: the
    // demo transport's hops are timers, so the paused clock run on delivers them, with no page
    // request to wait on whose answer might never come (#5752).
    await flush(page);
    await set(page, { current: '0.1.4415', available: null, checkedAt: '2026-11-10T17:12:00Z', last: null, ...change });
  }

  // #5752: show() must not wait on a page request's answer once the clock is paused. One that
  // never comes (a channel the pause left reconnecting) was waited out 1 ms per round trip, its
  // 15 s timeout 15,000 of them, past the test's own on a loaded WebKit runner (machines:467).
  test('the update block is shown though no update.get is ever answered', async ({ page }) => {
    test.setTimeout(20_000);
    await page.addInitScript(() => {
      let demo;
      Object.defineProperty(window, 'agentBridgeDemo', {
        configurable: true,
        get: () => demo,
        set: (d) => {
          demo = d;
          const receive = d.host.receive.bind(d.host);
          d.host.receive = (t, m) => (m.op === 'update.get' ? undefined : receive(t, m));
        },
      });
    });
    await show(page, { available: '0.1.4448' });
    await expect(update(page).locator('.machine-update-line')).toHaveText('Update available \u00b7 0.1.4448 (running 0.1.4415)');
  });

  for (const [kind, waiting] of [
    ['Needs you', 'Needs you: restart the app to finish its update.'],
    ['Update ready', 'Update ready \u00b7 waiting for a question to be answered'],
  ]) {
    test(`checking preserves the ${kind} waiting line`, async ({ page }) => {
      await show(page, { phase: 'checking', waiting });
      await expect(update(page).locator('.machine-update-line')).toHaveText(waiting);
    });
  }

  test('a failed-check event delivered with the subscription snapshot keeps the truthful update line', async ({ page }) => {
    await show(page, {});
    await settle(page, page.evaluate(async ({ reason, at }) => {
      const { host, hosts } = window.agentBridgeDemo;
      host.capabilities = host.capabilities.filter((c) => c !== 'update');
      await hosts.refresh('demo');
      const receive = host.receive.bind(host);
      host.receive = (transport, request) => {
        if (request.op !== 'update.subscribe') { return receive(transport, request); }
        host.receive = receive;
        const deliver = transport.deliver;
        // Keep wire order, but deliver both frames in one task before promise continuations.
        transport.deliver = (message) => transport.onmessage(message);
        try {
          receive(transport, request);
          host.setUpdate({ ...host.update, available: '0.1.4448',
            last: { outcome: 'failed', reason, at } });
        } finally { transport.deliver = deliver; }
      };
      host.capabilities.push('update');
      await hosts.refresh('demo');
    }, { reason: refused, at: now.toISOString() }));
    const block = update(page);
    // The resubscribe redraws over several hops; advance the clock until the primary action lands.
    await clockPoll(page, () => block.locator('.machine-update-now.primary').count()).toBe(1);
    await expect(block.locator('.machine-update-line')).toHaveText('Update available \u00b7 0.1.4448 (running 0.1.4415)');
    await expect(block.locator('.machine-update-detail')).toHaveText([heldDetail]);
    await expect(block.locator('p')).toHaveCount(2);
    await expect(block).not.toContainText('Up to date');
    await expect(block.getByRole('button')).toHaveCount(1);
    await expect(block.locator('.machine-update-now')).toHaveClass(/\bprimary\b/);
  });

  test('a refusal note preserves the plain check hold description', async ({ page }) => {
    await show(page, {});
    const machine = page.locator('#machine-list > [data-device-id="demo"]');
    const check = update(page).locator('.machine-update-check');
    const note = 'This check was refused.';
    await page.evaluate((note) => window.agentBridgeDemo.host.scriptUpdates([note]), note);
    await press(page, check);
    await expect(machine.locator('.machine-error')).toHaveText(note);
    await set(page, { last: { outcome: 'failed', reason: refused, at: '2026-11-10T17:40:00Z' } });
    await expect(check).toBeEnabled();
    await expect(check).toHaveAccessibleDescription(`${heldDetail} ${note}`);
  });

  for (const refusal of [null, 'The feed still refuses this check.']) {
    test(refusal ? 'a retried check shows a host refusal and remains usable'
      : 'a past limited check permits another manual request without an automatic state change', async ({ page }) => {
      await show(page, { automatic: false, last: { outcome: 'failed', reason: refused, at: now.toISOString() } });
      const check = update(page).locator('.machine-update-check');
      await expect(update(page).locator('.machine-update-detail')).toHaveText([heldDetail]);
      await page.clock.setFixedTime(new Date('2026-11-10T17:47:00Z'));
      await set(page, {});
      await expect(check).toBeEnabled();
      if (refusal) { await page.evaluate((note) => window.agentBridgeDemo.host.scriptUpdates([note]), refusal); }
      await press(page, check);
      const requests = () => page.evaluate(() => window.agentBridgeDemo.updateLog.map(({ op }) => op));
      await clockPoll(page, requests).toEqual(['update.check']);
      if (refusal) {
        await expect(page.locator('#machine-list > [data-device-id="demo"] .machine-error')).toHaveText(refusal);
        await expect(check).toBeEnabled();
        await press(page, check);
        await clockPoll(page, requests).toEqual(['update.check', 'update.check']);
      }
    });
  }

  for (const [phase, label] of [['idle', 'Check now'], ['checking', 'Checking\u2026'], ['asking', 'Asking\u2026']]) {
    test(`the ${phase} check control names each machine`, async ({ page }) => {
      await show(page, {});
      await page.evaluate(async (phase) => {
        const { renderMachines } = await import('/js/ui/views.js');
        const list = document.createElement('ul');
        list.id = 'update-names-fixture'; list.className = 'machines';
        document.getElementById('machines').append(list);
        renderMachines(list, {
          presence: ['Workshop', 'Laptop'].map((name) => ({ id: name, name, kind: 'host' })),
          me: 'phone', current: 'all', onSelect() {},
          updates: {
            state: () => ({ installer: true, phase: phase === 'checking' ? 'checking' : 'idle', current: '0.1.0' }),
            stateOf: () => ({ busy: phase === 'asking' }), press() {}, checkAll() {},
          },
        });
      }, phase);
      const checks = page.locator('#update-names-fixture .machine-update-check');
      await expect(checks).toHaveCount(2);
      for (const [i, machine] of ['Workshop', 'Laptop'].entries()) {
        await expect(checks.nth(i)).toHaveText(label);
        await expect(checks.nth(i)).toHaveAccessibleName(`${label} on ${machine}`);
      }
    });
  }

  for (const interrupted of [false, true]) test(`Update all machines keeps per-machine progress${interrupted ? ' after capability loss and disconnection' : ' through successful sends'}`, async ({ page }) => {
    await show(page, {});
    await page.evaluate(async (interrupted) => {
      const { renderMachines } = await import('/js/ui/views.js');
      const { UpdateControl, readUpdateState } = await import('/js/update.js');
      const list = document.createElement('ul');
      list.id = 'update-all-fixture'; list.className = 'machines';
      document.getElementById('machines').append(list);
      const ready = readUpdateState({ current: '0.1.0', installer: true, available: '0.2.0', checkedAt: new Date().toISOString(), phase: 'idle', canUpdateNow: true, busy: { working: 0, waiting: 0 } });
      const states = new Map([['Workshop', { ...ready, phase: 'waiting', waiting: 'it waits for the update window 02:00-05:00 Pacific Time' }], ['Laptop', ready]]);
      let release;
      const first = new Promise((r) => { release = r; });
      Object.assign(window, { releaseFirst: release, sentTo: [], sentOps: [] });
      const fleet = {
        update: (id) => states.get(id) ?? null, noteUpdate: (id, s) => states.set(id, s), watch() {},
        async call(id, op, make) { window.sentOps.push(op); if (typeof make === 'function') { await make(new Uint8Array([4])); } window.sentTo.push(id); if (id === 'Workshop') { await first; if (interrupted) { throw new Error('connection lost'); } } return { outcome: 'accepted' }; },
      };
      const updates = new UpdateControl({ fleet, sign: async () => ({ body: 'b', by: 'y', mac: 'm' }) });
      const options = { presence: ['Workshop', 'Laptop'].map((name) => ({ id: name, name, kind: 'host' })), me: 'phone', current: 'all', onSelect() {}, updates };
      const draw = () => renderMachines(list, options);
      Object.assign(window, { drawAll: draw, allStates: states, allOptions: options });
      updates.onChange(draw);
      draw();
    }, interrupted);
    const list = page.locator('#update-all-fixture');
    await expect(list.locator('.machine-update-now')).toHaveCount(0);
    await expect(list.locator('[data-device-id="Workshop"] .machine-update-line')).toHaveText('Update ready \u00b7 0.2.0 \u00b7 It waits for the update window 02:00-05:00 Pacific Time.');
    await list.getByRole('button', { name: 'Update all machines now, without waiting for the update window', exact: true }).click();
    await expect(list.locator('[data-device-id="Laptop"] .machine-update-turn')).toHaveText('Waiting its turn in Update all machines');
    await expect(list.locator('.machine-update-all-summary')).toHaveText('Update all machines: 1 under way, 1 waiting to go.');
    const announcement = page.locator('#machines > .machine-update-all-announce');
    await expect(announcement).toHaveAttribute('aria-live', 'polite');
    await expect(announcement).toHaveText('Update all machines: 1 under way, 1 waiting to go.');
    expect(await page.evaluate(() => { const r = document.querySelector('.machine-update-all-announce'), o = new MutationObserver(() => {}); o.observe(r, { childList: true, characterData: true, subtree: true }); window.drawAll(); const changes = o.takeRecords().length; o.disconnect(); return changes; })).toBe(0);
    await expect(list.locator('.machine-update-all')).toHaveAttribute('aria-disabled', 'true');
    await expect(list.locator('.machine-check-all')).toHaveAttribute('aria-disabled', 'true');
    await page.evaluate(() => { window.allStates.get('Laptop').canUpdateNow = false; window.drawAll(); });
    await expect(list.locator('[data-device-id="Laptop"] .machine-update-check')).toHaveAttribute('aria-disabled', 'true');
    await expect(list.locator('[data-device-id="Laptop"] .machine-update-install')).toHaveAttribute('aria-disabled', 'true');
    await list.locator('.machine-check-all').dispatchEvent('click');
    expect(await page.evaluate(() => window.sentOps)).toEqual(['update.install']);
    await page.evaluate(() => { window.allStates.get('Laptop').canUpdateNow = true; window.drawAll(); });
    if (interrupted) {
      await page.evaluate(() => { window.allStates.delete('Laptop'); window.allOptions.presence.shift(); window.allOptions.known = [{ id: 'Workshop', name: 'Workshop', kind: 'host', lastSeen: new Date().toISOString() }]; window.drawAll(); });
      await expect(list.locator('[data-device-id="Laptop"] .machine-update-turn')).toHaveText('Waiting its turn in Update all machines');
      await expect(list.locator('[data-device-id="Workshop"] .machine-update-all-outcome')).toHaveText('In Update all machines: Under way.');
    }
    await page.evaluate(() => window.releaseFirst());
    await clockPoll(page, () => page.evaluate(() => window.sentTo)).toEqual(interrupted ? ['Workshop'] : ['Workshop', 'Laptop']);
    const summary = interrupted ? 'Update all machines: 1 not sent, 1 no answer.' : 'Update all machines: 2 under way.';
    await expect(list.locator('.machine-update-all-summary')).toHaveText(summary);
    await expect(announcement).toHaveText(summary);
    if (interrupted) {
      await expect(list.locator('[data-device-id="Laptop"] .machine-update-all-outcome')).toHaveText('In Update all machines: Not sent.');
      await expect(list.locator('[data-device-id="Workshop"] .machine-error')).toContainText('No answer from the machine');
      await expect(list.locator('.machine-update-actions')).toHaveCount(0);
    }
    await expect(list.locator('.machine-update-turn')).toHaveCount(0);
    if (!interrupted) { await expect(list.locator('.machine-check-all')).not.toHaveAttribute('aria-disabled', 'true'); }
  });

  for (const outcome of ['failed', 'refused']) {
    test(`a current machine with a ${outcome} limited check keeps Check now and plain retry wording`, async ({ page }) => {
      await show(page, { last: { outcome, reason: refused, at: now.toISOString() } });
      const block = update(page);
      await expect(block.locator('.machine-update-line')).toHaveText('Up to date · 0.1.4415');
      await expect(block.locator('.machine-update-detail')).toHaveText([heldDetail]);
      await expect(block).not.toContainText(/9:46|limited|refused|failed|quota/i);
      await expect(block.getByRole('button', { name: 'Check now on Demo machine', exact: true })).toBeEnabled();
    });
  }

  for (const canUpdateNow of [true, false]) {
    test(`a limited check keeps the known release usable through ${canUpdateNow ? 'Update now' : 'legacy Install'}`, async ({ page }) => {
      await show(page, { available: '0.1.4448', canUpdateNow, busy: { working: 0, waiting: 0 },
        last: { outcome: 'failed', reason: refused, at: now.toISOString() } });
      const block = update(page);
      await expect(block.locator('.machine-update-line')).toHaveText('Update available · 0.1.4448 (running 0.1.4415)');
      await expect(block.locator('.machine-update-detail')).toHaveText([heldDetail]);
      await expect(block).not.toContainText('Up to date');
      const action = block.locator(canUpdateNow ? '.machine-update-now' : '.machine-update-install');
      await expect(action).toBeEnabled();
      if (canUpdateNow) {
        await expect(action).toHaveClass(/\bprimary\b/);
        await expect(block.locator('.machine-update-check')).toHaveCount(0);
        await expect(block).not.toContainText(/9:46 AM|Can't check/);
      } else {
        await expect(block.locator('.machine-update-check')).toBeEnabled();
        await expect(block).not.toContainText(/9:46|limited|refused|failed|quota/i);
      }
      await press(page, action);
      await clockPoll(page, () => page.evaluate(() => window.agentBridgeDemo.updateLog.map((e) => e.op))).toEqual(['update.install']);
    });
  }

  test('a current machine shows a quiet check age without exposing feed or quota plumbing', async ({ page }) => {
    await show(page, {});
    await expect(update(page).locator('p')).toHaveText(['Up to date · 0.1.4415', 'Checked 28 min ago']);
    await show(page, { checkedAt: '2026-11-10T16:12:00Z' });
    await expect(update(page).locator('p')).toHaveText(['Up to date · 0.1.4415', 'Checked 1 h ago']);
  });

  test('a current check keeps two text lines and Check now focus through redraws', async ({ page }) => {
    await show(page, {});
    const block = update(page), check = block.locator('.machine-update-check');
    await expect(block.locator('.machine-update-line')).toHaveText('Up to date · 0.1.4415');
    await check.focus();
    await set(page, { phase: 'checking' });
    await expect(block.locator('.machine-update-line')).toHaveText('Checking…');
    await expect(check).toBeFocused();
    await set(page, { phase: 'idle', checkedAt: now.toISOString(), last: { outcome: 'current', at: now.toISOString() } });
    await expect(block.locator('p')).toHaveText(['Up to date · 0.1.4415', 'Checked under a minute ago']);
    await expect(block.getByRole('button', { name: 'Check now on Demo machine', exact: true })).toBeFocused();
    await expect(check).toBeEnabled();
    await expect(block.getByRole('button')).toHaveCount(1);
  });

  test('a successful Check now moves keyboard focus to Update now', async ({ page }) => {
    await show(page, { busy: { working: 0, waiting: 0 } });
    const block = update(page), check = block.locator('.machine-update-check');
    await expect(block.locator('.machine-update-line')).toHaveText('Up to date · 0.1.4415');
    await page.clock.pauseAt(new Date(now.getTime() + 60_000));
    await check.focus();
    await page.keyboard.press('Enter');
    await clockPoll(page, () => check.textContent()).toBe('Checking…');
    await expect(check).toBeFocused();
    await page.evaluate(() => window.agentBridgeDemo.setUpdate({
      ...window.agentBridgeDemo.host.update, available: '0.1.4462',
    }));
    await page.clock.runFor(await page.evaluate(() => window.agentBridgeDemo.host.updateStepMs));
    await clockPoll(page, () => block.locator('.machine-update-line').textContent())
      .toBe('Update available · 0.1.4462 (running 0.1.4415)');
    await expect(check).toHaveCount(0);
    await expect(block.locator('.machine-update-now')).toBeFocused();
    expect(await page.evaluate(() => window.agentBridgeDemo.updateLog.map(({ op }) => op))).toEqual(['update.check']);
    await page.evaluate(() => window.agentBridgeDemo.setUpdate({
      ...window.agentBridgeDemo.host.update, available: null,
    }));
    await clockPoll(page, () => check.count()).toBe(1);
    await expect(check).toBeFocused();
    await page.evaluate(() => window.agentBridgeDemo.setUpdate({
      ...window.agentBridgeDemo.host.update, installer: false,
    }));
    await clockPoll(page, () => block.getByRole('button').count()).toBe(0);
    const machine = page.locator('#machine-list > [data-device-id="demo"]');
    await expect(machine).toBeFocused();
    await page.evaluate(() => window.agentBridgeDemo.setUpdate({
      ...window.agentBridgeDemo.host.update, checkedAt: '2026-11-10T17:00:00Z',
    }));
    await clockPoll(page, () => block.locator('.machine-update-detail').textContent()).toBe('Checked 40 min ago');
    await expect(machine).toBeFocused();
  });

  test('an available update has only primary Update now without changing health', async ({ page }) => {
    await show(page, { available: '0.1.4462', last: null, busy: { working: 0, waiting: 0 } });
    const block = update(page);
    await expect(block.locator('.machine-update-line')).toHaveText('Update available · 0.1.4462 (running 0.1.4415)');
    await expect(block.getByRole('button')).toHaveCount(1);
    await expect(block.locator('.machine-update-now')).toHaveClass(/\bprimary\b/);
    await expect(block.getByRole('link')).toHaveCount(0);
    await expect(block.locator('.machine-update-check')).toHaveCount(0);
    await expect(page.locator('#machine-list [data-device-id="demo"] .tile-health-word')).toHaveText('Not measured yet');
    await press(page, block.locator('.machine-update-now'));
    await clockPoll(page, () => page.evaluate(() => window.agentBridgeDemo.updateLog.map(({ op, now }) => ({ op, now }))))
      .toEqual([{ op: 'update.install', now: true }]);
  });

  for (const available of [null, '0.1.4462']) {
    test(`a failed update ${available ? 'behind' : 'on the current version'} never contradicts its status`, async ({ page }) => {
      await show(page, { available, last: { outcome: 'failed', code: 'release-changed', at: now.toISOString() } });
      const block = update(page);
      await expect(block.locator('.machine-update-line')).toHaveText(available
        ? 'Update available · 0.1.4462 (running 0.1.4415)'
        : 'Up to date · 0.1.4415');
      await expect(block.locator('.machine-update-last')).toHaveText("Not updated: the update didn't take.");
    });
  }

  test('a refused first check never claims the machine is current', async ({ page }) => {
    await show(page, { checkedAt: null, last: { outcome: 'failed', reason: refused, at: now.toISOString() } });
    await expect(update(page)).not.toContainText('Up to date');
    await expect(update(page).locator('.machine-update-line')).toHaveText('Not checked yet');
  });

  test('a successful check after a refusal removes the old retry time', async ({ page }) => {
    await show(page, { last: { outcome: 'failed', reason: refused, at: '2026-11-10T17:00:00Z' } });
    await expect(update(page).locator('p')).toHaveText(['Up to date · 0.1.4415', 'Checked 28 min ago']);
  });

  test('only the check age is shown while historical source and quota change independently', async ({ page }) => {
    await show(page, {
      checkSource: 'cdn', checkedAt: '2026-11-10T17:28:00Z',
      gitHubRemaining: 43, gitHubQuotaAt: '2026-11-10T17:35:00Z',
      last: null,
    });
    const block = update(page);
    const details = block.locator('.machine-update-detail');
    await expect(details).toHaveText(['Checked 12 min ago']);
    await expect(block.getByRole('button', { name: 'Check now' })).toBeEnabled();
    await set(page, { gitHubRemaining: 0 });
    await expect(block.getByRole('button', { name: 'Check now' })).toBeEnabled();
    await set(page, { checkSource: 'github', checkedAt: '2026-11-10T17:41:00Z' });
    await expect(details).toHaveText(['Checked under a minute ago']);
    await set(page, { checkSource: 'unknown', gitHubQuotaAt: now.toISOString() });
    await expect(details).toHaveText(['Checked under a minute ago']);
    await set(page, { checkSource: 'cdn', checkedAt: 'not a time' });
    await expect(details).toHaveCount(0);
    await set(page, { checkedAt: '2026-11-10T17:28:00Z', gitHubQuotaAt: 'not a time' });
    await expect(details).toHaveText(['Checked 12 min ago']);
    await set(page, { checkSource: null, gitHubRemaining: null, gitHubQuotaAt: null });
    await expect(details).toHaveText(['Checked 12 min ago']);
    await expect(block).not.toContainText(/release feed|GitHub|more checks/);
    await show(page, {});
    await expect(update(page).locator('p')).toHaveText(['Up to date · 0.1.4415', 'Checked 28 min ago']);
  });

  for (const width of [390, 820, 1180]) {
    test(`the update block has a 44px secondary Check now and wraps within its card at ${width}px`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await show(page, {});
      const block = update(page), check = block.getByRole('button', { name: 'Check now on Demo machine', exact: true });
      await expect(check).toHaveClass(/\bsecondary\b/);
      expect((await check.boundingBox()).height).toBeGreaterThanOrEqual(44);
      await expect(block.locator('.glyph')).toHaveCount(1);
      await page.clock.pauseAt(new Date(now.getTime() + 60_000));
      await check.click();
      await clockPoll(page, () => block.locator('.machine-update-line').textContent()).toBe('Checking…');
      expect(await page.evaluate(() => window.agentBridgeDemo.updateLog.map((e) => e.op))).toEqual(['update.check']);
      await expect(block.getByRole('button', { name: 'Checking… on Demo machine', exact: true })).toBeDisabled();
      await expect(block.locator('.machine-update-actions .glyph')).toHaveCount(1);
      await page.evaluate(() => window.agentBridgeDemo.setUpdate({
        ...window.agentBridgeDemo.host.update, phase: 'idle', available: '0.1.4462', current: '0.1.4384',
      }));
      await clockPoll(page, () => block.locator('.machine-update-line').textContent())
        .toBe('Update available · 0.1.4462 (running 0.1.4384)');
      const text = block.locator('.machine-update-line > span:last-child');
      const normalSize = await text.evaluate((e) => parseFloat(getComputedStyle(e).fontSize));
      for (const scale of [1, 2]) {
        await page.evaluate((scale) => document.documentElement.style.setProperty('--text-scale', String(scale)), scale);
        expect(await text.evaluate((e) => parseFloat(getComputedStyle(e).fontSize))).toBeCloseTo(normalSize * scale, 2);
        const fit = await block.evaluate((e) => {
          const card = e.getBoundingClientRect();
          return [...e.querySelectorAll('p, button')].every((n) => {
            const r = n.getBoundingClientRect();
            return r.left >= card.left && r.right <= card.right && n.scrollWidth <= n.clientWidth;
          });
        });
        expect(fit).toBe(true);
      }
    });
  }
});

test('Launch here, with every machine shown, opens the panel on that machine and launches there, not on the one last used', async ({ page }) => {
  await openDemo(page);
  // The panel starts on the demo machine, so a press that did not move it would launch there.
  await go(page, 'launch');
  await expect(page.locator('#launch select[name="machine"]')).toHaveValue('demo');
  await go(page, 'machines');
  await page.locator(`#machine-list [data-device-id="${LAPTOP}"]`).getByRole('button', { name: 'Launch here' }).click();
  await expect(page.locator('#launch select[name="machine"]')).toHaveValue(LAPTOP);
  await launchHere(page);
});

test('Launch here, with another machine shown, opens the panel on the pressed machine and launches there', async ({ page }) => {
  await openDemo(page);
  await tab(page, 'demo').click();
  await go(page, 'machines');
  await page.locator(`#machine-list [data-device-id="${LAPTOP}"]`).getByRole('button', { name: 'Launch here' }).click();
  await expect(page.locator('#launch')).toBeVisible();
  await launchHere(page);
});

test.describe('expanded Fleet grid', () => {
  test.use({ isMobile: true });

  for (const [width, height, columns] of [[390, 844, 1], [768, 1024, 2], [1024, 768, 2], [1600, 1000, 4]]) {
    test(`all eight cards are expanded and their actions reachable at ${width}px`, async ({ page, browserName }) => {
      await page.setViewportSize({ width, height });
      await page.addInitScript((phone) => {
        Object.defineProperty(navigator, 'standalone', { value: true });
        Object.defineProperty(navigator, 'userAgentData', { value: undefined });
        Object.defineProperty(navigator, 'maxTouchPoints', { value: 5 });
        Object.defineProperty(navigator, 'userAgent', { value: phone
          ? 'Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15'
          : 'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15' });
      }, width < 760);
      await openDemo(page);
      await go(page, 'machines');
      await expect(page.locator('html')).toHaveAttribute('data-platform', width < 760 ? 'ios' : 'ipados');
      await expect(page.locator('html')).toHaveAttribute('data-standalone', 'true');
      await page.evaluate(async () => {
        const { renderMachines } = await import('/js/ui/views.js');
        document.documentElement.style.setProperty('--env-safe-top', '24px');
        document.documentElement.style.setProperty('--env-safe-bottom', '20px');
        document.getElementById('machine-list').hidden = true;
        const list = document.createElement('ul');
        list.id = 'grid-fixture'; list.className = 'machines';
        document.getElementById('machines').append(list);
        const hosts = Array.from({ length: 8 }, (_, i) => ({ id: `grid-${i}`, name: `Machine ${i + 1}`, kind: 'host', lastSeen: '2026-11-11T18:00:00Z' }));
        window.gridCalls = [];
        const record = (action, id) => window.gridCalls.push(`${action}:${id}`);
        renderMachines(list, {
          presence: hosts.slice(0, 6), known: hosts, me: 'phone', current: 'all',
          facts: () => ({ sessions: '2 sessions', version: '0.1.1' }),
          onSelect: (id) => record('sessions', id), onLaunch: (id) => record('launch', id),
          updates: {
            state: () => ({ installer: true, phase: 'idle', current: '0.1.1', checkedAt: '2026-11-11T18:00:00Z' }),
            stateOf: () => ({}), press: (id) => record('check', id), checkAll() {},
          },
          forget: { stateOf: () => ({}), press: (id) => record('forget', id) },
        });
      });
      const cards = page.locator('#grid-fixture > .machine');
      await expect(cards).toHaveCount(8);
      for (let i = 0; i < 8; i++) {
        const card = cards.nth(i);
        await expect(card).toBeVisible();
        await expect(card.locator('.machine-name')).toHaveText(`Machine ${i + 1}`);
        if (i < 6) {
          await expect(card.getByRole('region', { name: `Machine ${i + 1}`, exact: true })).toBeVisible();
          await expect(card.locator('.tile-health-word')).toHaveText('Not measured yet');
          await expect(card.getByRole('button', { name: 'Running, 2 sessions' })).toHaveAttribute('aria-expanded', 'false');
          await expect(card.locator('.machine-status')).toContainText('0.1.1');
        } else {
          await expect(card).toHaveClass(/\boffline\b/);
          await expect(card.locator('.machine-seen')).toContainText('Last seen');
          await expect(card.locator('.tile-health-word')).toHaveText('Offline');
          await expect(card.locator('.machine-launch')).toHaveCount(0);
        }
      }
      const geometry = await cards.evaluateAll((els) => {
        const rect = (el) => { const r = el.getBoundingClientRect(); return { x: r.x, y: r.y, width: r.width, height: r.height, right: r.right }; };
        return { cards: els.map(rect), list: rect(els[0].parentElement), page: rect(document.querySelector('[data-route="machines"]')), gap: parseFloat(getComputedStyle(els[0].parentElement).columnGap) };
      });
      const xs = [...new Set(geometry.cards.map((r) => Math.round(r.x)))];
      expect(xs).toHaveLength(columns);
      expect(Math.abs(geometry.list.width - geometry.page.width)).toBeLessThanOrEqual(1);
      expect(Math.abs(geometry.cards[columns - 1].right - geometry.list.right)).toBeLessThanOrEqual(1);
      for (const r of geometry.cards) {
        expect(Math.abs(r.width - geometry.cards[0].width)).toBeLessThanOrEqual(1);
        expect(r.height).toBeLessThan(height - 80);
      }
      for (let i = 1; i < columns; i++) {
        expect(geometry.cards[i].x - geometry.cards[i - 1].right).toBeCloseTo(geometry.gap, 0);
      }
      await expect(page.locator('#grid-fixture .detail')).toHaveCount(0);
      await expect(page.locator('#grid-fixture [aria-expanded="false"]')).toHaveCount(6);
      // Tab follows DOM/card order; touch must reach even the last card above the bottom bar.
      const actions = page.locator('#grid-fixture :is(button, a[href]):visible');
      await actions.first().focus();
      for (let i = 0; i < await actions.count(); i++) {
        // Windows/macOS WebKit skips links with Tab (keyboard.spec's reachLink).
        if (browserName === 'webkit' && await actions.nth(i).evaluate((el) => el.matches('a[href]') && el !== document.activeElement)) {
          await actions.nth(i).focus();
        }
        await expect(actions.nth(i)).toBeFocused();
        await page.keyboard.press('Tab');
      }
      for (let i = 0; i < 8; i++) {
        for (const cls of i < 6 ? ['machine-launch', 'machine-view', 'machine-update-check'] : ['machine-forget']) {
          const action = cards.nth(i).locator(`.${cls}`);
          await action.evaluate((el) => el.scrollIntoView({ block: 'center' }));
          const box = await action.boundingBox();
          expect(box.y).toBeGreaterThanOrEqual(width < 760 ? 0 : 80);
          expect(box.y + box.height).toBeLessThanOrEqual(height - (width < 760 ? 76 : 20));
          await action.tap();
        }
      }
      expect(await page.evaluate(() => window.gridCalls)).toEqual([
        ...Array.from({ length: 6 }, (_, i) => [`launch:grid-${i}`, `sessions:grid-${i}`, `check:grid-${i}`]).flat(),
        'forget:grid-6', 'forget:grid-7',
      ]);
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    });
  }
});

test('picking one machine shows only its sessions, unlabelled, and the choice is remembered, as All is', async ({ page }) => {
  await openDemo(page);
  await tab(page, LAPTOP).click();
  await expect(page.locator('#sessions-h')).toHaveText('Sessions on Laptop');
  await expect(page.locator('.session')).toHaveCount(2);
  await expect(page.locator(`.session:not([data-host-id="${LAPTOP}"])`)).toHaveCount(0);
  await expect(page.locator('.machine-label')).toHaveCount(0);
  await expect(page.locator('#session-count')).toHaveText('2 live on Laptop');
  await expect(tab(page, LAPTOP)).toHaveAttribute('aria-selected', 'true');
  await expect(tab(page, LAPTOP)).toBeFocused();
  await expect(tab(page, 'all')).toHaveAttribute('aria-selected', 'false');
  await expect(row(page, LAPTOP)).toHaveAttribute('aria-current', 'true');

  await page.reload();
  await page.waitForSelector('html[data-demo-ready]');
  await expect(page.locator('#sessions-h')).toHaveText('Sessions on Laptop');
  await expect(page.locator('.session')).toHaveCount(2);

  // Picked on the Machines page, as well: it goes back to the sessions.
  await go(page, 'machines');
  await row(page, SHADOW).click();
  await expect(page.locator('#sessions-h')).toHaveText('Sessions on DEV-VM1 (shadow)');
  await expect(page.locator('#session-list')).toBeVisible();
  await page.reload();
  await page.waitForSelector('html[data-demo-ready]');
  await expect(row(page, SHADOW)).toHaveAttribute('aria-current', 'true');
  await expect(tab(page, SHADOW)).toHaveAttribute('aria-selected', 'true');
});

test('an answer, a reply with files, and End session from a session go to the machine the session is on', async ({ page }) => {
  await openDemo(page);
  const asked = await open(page, 'laptop-ask-1', LAPTOP);
  await asked.locator('.choice[data-value="now"]').click();
  await expect(asked.locator('.answer-receipt')).toHaveText('You answered · Yes, now');
  expect((await machine(page, LAPTOP, 'typed')).map((t) => t.said)).toEqual(['answer: "now"']);
  expect(await machine(page, 'demo', 'answerLog')).toEqual([]);

  // A small file through the channel and a large one through the relay's blob store, both
  // for the laptop.
  const idle = await open(page, 'laptop-copilot-1', LAPTOP);
  const reply = idle.locator('form.reply');
  await reply.locator('input.file-picker').setInputFiles([
    { name: 'notes.md', mimeType: 'text/markdown', buffer: Buffer.alloc(40, 'a') },
    { name: 'photo.jpg', mimeType: 'image/jpeg', buffer: Buffer.alloc(400 * 1024, 7) },
  ]);
  await reply.getByRole('textbox', { name: 'Reply' }).fill('see these');
  await reply.getByRole('button', { name: 'Send' }).click();
  await expect(reply).toHaveAttribute('data-reply', 'delivered');
  expect((await machine(page, LAPTOP, 'typedReplies')).map((r) => r.files.map((f) => f.name))).toEqual([['notes.md', 'photo.jpg']]);
  expect(await page.evaluate(() => window.agentBridgeDemo.blobs.log.filter((l) => l.op === 'put').map((l) => l.to))).toEqual([LAPTOP]);
  expect(await machine(page, 'demo', 'replyLog')).toEqual([]);
  expect(await machine(page, 'demo', 'attachmentLog')).toEqual([]);

  // The laptop's session is working on the reply now: ending it takes two presses. On a phone,
  // End session is in the header's overflow menu (ui.md §6.2), and its second press in Details.
  const end = idle.locator('.end-session .end-button');
  await idle.locator('.session-bar .more').click();
  await idle.getByRole('menuitem', { name: 'End session' }).click();
  await expect(end).toBeVisible();
  await expect(end).toHaveAttribute('aria-label', /press again to confirm/);
  await end.click();
  await expect(idle).toHaveCount(0);
  expect((await machine(page, LAPTOP, 'stopLog')).length).toBe(2);
  expect(await machine(page, 'demo', 'stopLog')).toEqual([]);
});

test('a read-only shadow machine\'s cards take nothing from the phone and say why, beside machines that do', async ({ page }) => {
  await openDemo(page);
  const shadow = sv(page, SHADOW, 'shadow-ask-1');
  await expect(shadow.locator('.question')).toHaveAttribute('data-answerable', 'false');
  await expect(shadow.locator('.question')).toContainText('agent-ha-bridge is running for this user');
  await expect(shadow.locator('form.reply')).toHaveCount(0);
  await expect(shadow.locator('.end-session')).toHaveCount(0);
  await expect(sv(page, LAPTOP, 'laptop-ask-1').locator('.question')).toHaveAttribute('data-answerable', 'true');
  await go(page, 'machines');
  await expect(row(page, SHADOW).locator('.machine-status')).toContainText('View only');
});

test('a machine that can\'t be reached says so in a line of its own, keeps its cards, and the others go on', async ({ page }) => {
  await openDemo(page, { machines: 2 });
  await page.evaluate(() => {
    const laptop = window.agentBridgeDemo.machines['demo-laptop'];
    laptop.failOpen = 'the handshake timed out';
    laptop.disconnect();
  });
  const note = page.locator('#return-slot');
  await expect(note).toHaveText("Couldn't reach Laptop");
  await expect(page.locator(`.session[data-host-id="${LAPTOP}"]`)).toHaveCount(2);
  await expect(page.locator('#host-state')).toBeHidden();
  // The other machine still answers.
  const asked = sv(page, 'demo', '02d9e5d5-6b35-49bd-b083-39572fbff648');
  await expect(asked.locator('.question')).toHaveAttribute('data-answerable', 'true');

  // Back: picked again, it is tried at once rather than at the next retry.
  await page.evaluate(() => { window.agentBridgeDemo.machines['demo-laptop'].failOpen = null; });
  await tab(page, 'all').click();
  await expect(note).not.toContainText("Couldn't reach");
  await expect(page.locator('#host-state')).toBeHidden();
});

test('a machine that leaves for a moment keeps its rows, offline, beside the other machine\'s, in their places, and they come back current without duplicates', async ({ page }) => {
  await openDemo(page, { machines: 2 });
  const drawn = () => page.locator('#session-list > .session').evaluateAll((cs) => cs.map((c) => `${c.dataset.hostId}/${c.dataset.id}`));
  const before = await drawn();
  await page.evaluate(() => window.agentBridgeDemo.setOnline('demo-laptop', false));
  await expect(card(page, LAPTOP, 'laptop-copilot-1')).toHaveAttribute('data-stale', 'offline');
  await expect(card(page, LAPTOP, 'laptop-ask-1')).toHaveAttribute('data-stale', 'offline');
  // Read as stale (ui.md §2.2): the failed glyph, "Offline" on line 2, and since when in the header.
  await expect(card(page, LAPTOP, 'laptop-copilot-1').locator('.row-status')).toHaveText('Offline');
  await expect(card(page, LAPTOP, 'laptop-copilot-1').locator('.row-glyph .glyph')).toHaveAttribute('data-glyph', 'failed');
  await expect(sv(page, LAPTOP, 'laptop-copilot-1').locator('.status-text')).toHaveText(/^Offline\s·\s?last seen (just now|\d+s ago)$/);
  await expect(page.locator('.session[data-host-id="demo"][data-stale]')).toHaveCount(0);
  expect(await drawn()).toEqual(before);
  // Still every machine's list, the laptop's tab kept and said to be offline.
  await expect(page.locator('#sessions-h')).toHaveText('Sessions on all machines');
  await expect(tab(page, LAPTOP)).toHaveAccessibleName('Laptop, offline');
  // Machine news is never a sentence over the list (#950): the tab says it, the rows read as stale.
  await expect(page.locator('#host-state')).toBeHidden();
  await expect(page.locator('#return-slot')).toHaveText('');
  // Its question is neither listed nor counted while it may have gone.
  await expect(page.locator(`#needs-you .needs-entry[data-host-id="${LAPTOP}"]`)).toHaveCount(0);

  await page.evaluate(() => window.agentBridgeDemo.setOnline('demo-laptop', true));
  await expect(page.locator('.session[data-stale]')).toHaveCount(0);
  expect(await drawn()).toEqual(before);
  await expect(page.locator(`#needs-you .needs-entry[data-host-id="${LAPTOP}"]`)).toHaveCount(1);
});

// #4547: the count is the fleet roster's: live sessions only. Demo machines=2 is 3 sessions on Demo
// machine's 4 and Laptop's 2 (laptop-copilot-1, laptop-ask-1).
test('rows kept for a machine that left stay listed but are not counted as live, and count again once it is back', async ({ page }) => {
  await openDemo(page, { machines: 2 });
  await expect(page.locator('#session-count')).toHaveText('6 live on 2 machines');
  await page.evaluate(() => window.agentBridgeDemo.setOnline('demo-laptop', false));
  await expect(card(page, LAPTOP, 'laptop-copilot-1')).toHaveAttribute('data-stale', 'offline');
  await expect(page.locator('.session')).toHaveCount(6);
  await expect(page.locator('#session-count')).toHaveText('4 live on 1 machine · 2 offline');
  await page.evaluate(() => window.agentBridgeDemo.setOnline('demo-laptop', true));
  await expect(page.locator('.session[data-stale]')).toHaveCount(0);
  await expect(page.locator('#session-count')).toHaveText('6 live on 2 machines');
});

test.describe('a machine back from offline', () => {
  test.use({ viewport: { width: 1440, height: 900 }, hasTouch: false });
  const ASK = 'laptop-ask-1';
  const IDLE = 'laptop-copilot-1';
  const laptop = (page, fn, arg = null) => page.evaluate(([fn, arg]) => { const m = window.agentBridgeDemo.machines['demo-laptop']; return m[fn](arg); }, [fn, arg]);
  const setOnline = (page, on) => page.evaluate((on) => window.agentBridgeDemo.setOnline('demo-laptop', on), on);
  const drawn = (page) => page.locator('#session-list > .session').evaluateAll((cs) => cs.map((c) => `${c.dataset.hostId}/${c.dataset.id}`));

  test('takes nothing while it is away, nor until its whole list is in, and then everything again', async ({ page }) => {
    await openDemo(page, { machines: 2 });
    await go(page, 'launch');
    await page.locator('#launch select[name="machine"]').selectOption(LAPTOP);
    await expect(page.locator('#launch [name="agent"]')).toBeVisible();
    await go(page, 'sessions');
    const v = sv(page, LAPTOP, IDLE);
    await open(page, IDLE, LAPTOP);
    await v.locator('.reply-input').fill('Push it when done');
    await expect(v.locator('.reply .send')).toBeEnabled();
    await expect(v.locator('.end-button')).toBeEnabled();
    const asked = sv(page, LAPTOP, ASK);
    await expect(asked.locator('.question .choice').first()).toBeEnabled();

    await setOnline(page, false);
    await expect(v.locator('.reply .send')).toBeDisabled();
    await expect(v.locator('.reply .attach')).toBeDisabled();
    await expect(v.locator('.reply-held')).toHaveText('Laptop is offline · you can answer once it\'s back');
    await expect(v.locator('.reply-input')).toHaveValue('Push it when done');
    await expect(v.locator('.end-button')).toBeDisabled();
    await expect(asked.locator('.question .choice').first()).toBeDisabled();
    await expect(asked.locator('.question .answer-held')).toHaveText('Laptop is offline · you can answer once it\'s back');
    await expect(page.locator(`#needs-you .needs-entry[data-host-id="${LAPTOP}"]`)).toHaveCount(0);
    // Launch keeps the laptop picked, held.
    await go(page, 'launch');
    await expect(page.locator('#launch .launch-title')).toHaveText('Start a session on Laptop');
    await expect(page.locator('#launch .launch-busy')).toHaveText('Laptop is offline. Sessions can be started on it once it is back.');
    await expect(page.locator('#launch').getByRole('button', { name: 'Launch' })).toBeDisabled();
    await go(page, 'sessions');

    // Back in presence, its channel not open yet: reconnecting.
    await page.evaluate(() => { window.agentBridgeDemo.machines['demo-laptop'].failOpen = 'the handshake timed out'; });
    await setOnline(page, true);
    await expect(card(page, LAPTOP, IDLE).locator('.row-status')).toHaveText('Reconnecting…');
    await expect(v.locator('.reply .send')).toBeDisabled();

    // Open, its snapshot not yet whole: what it sends shows, and still nothing can be sent.
    await laptop(page, 'holdSnapshot');
    await page.evaluate(() => { window.agentBridgeDemo.machines['demo-laptop'].failOpen = null; });
    await tab(page, 'all').click();
    await expect(card(page, LAPTOP, IDLE)).toHaveAttribute('data-stale', 'confirming');
    await expect(card(page, LAPTOP, IDLE).locator('.row-status')).toHaveText('Idle');
    await expect(v.locator('.reply .send')).toBeDisabled();
    await expect(asked.locator('.question .choice').first()).toBeDisabled();
    expect(await page.evaluate(() => window.agentBridgeDemo.hosts.route('demo-laptop'))).toBeNull();

    await laptop(page, 'releaseSnapshot');
    await expect(card(page, LAPTOP, IDLE)).not.toHaveAttribute('data-stale', /./);
    await expect(v.locator('.reply .send')).toBeEnabled();
    await expect(v.locator('.end-button')).toBeEnabled();
    await expect(asked.locator('.question .choice').first()).toBeEnabled();
    await expect(page.locator(`#needs-you .needs-entry[data-host-id="${LAPTOP}"]`)).toHaveCount(1);
    await go(page, 'launch');
    await expect(page.locator('#launch .launch-busy')).toBeHidden();
    await expect(page.locator('#launch').getByRole('button', { name: 'Launch' })).toBeEnabled();
  });

  test('a machine still in presence whose channel drops reads as reconnecting and takes nothing until its new list is whole', async ({ page }) => {
    await openDemo(page, { machines: 2 });
    await go(page, 'launch');
    await page.locator('#launch select[name="machine"]').selectOption(LAPTOP);
    await expect(page.locator('#launch [name="agent"]')).toBeVisible();
    await go(page, 'sessions');
    const v = sv(page, LAPTOP, IDLE);
    await open(page, IDLE, LAPTOP);
    await v.locator('.reply-input').fill('Push it when done');
    await expect(v.locator('.reply .send')).toBeEnabled();
    const asked = sv(page, LAPTOP, ASK);
    await expect(asked.locator('.question .choice').first()).toBeEnabled();

    await page.evaluate(() => {
      const m = window.agentBridgeDemo.machines['demo-laptop'];
      m.failOpen = 'the handshake timed out';
      m.disconnect();
    });
    await tab(page, 'all').click();
    await expect(card(page, LAPTOP, IDLE).locator('.row-status')).toHaveText('Reconnecting…');
    await expect(card(page, 'demo', '6f1c2b7e-claude-example')).not.toHaveAttribute('data-stale', /./);
    await expect(v.locator('.reply .send')).toBeDisabled();
    await expect(v.locator('.reply .attach')).toBeDisabled();
    await expect(v.locator('.reply-held')).toHaveText('Laptop is reconnecting. This can be replied to once it has sent its sessions again.');
    await expect(v.locator('.end-button')).toBeDisabled();
    await expect(asked.locator('.question .choice').first()).toBeDisabled();
    await expect(page.locator(`#needs-you .needs-entry[data-host-id="${LAPTOP}"]`)).toHaveCount(0);
    await go(page, 'launch');
    await expect(page.locator('#launch .launch-busy')).toHaveText('Laptop is reconnecting. Sessions can be started on it once it has sent its sessions again.');
    await expect(page.locator('#launch').getByRole('button', { name: 'Launch' })).toBeDisabled();
    await go(page, 'sessions');

    await laptop(page, 'holdSnapshot');
    await page.evaluate(() => { window.agentBridgeDemo.machines['demo-laptop'].failOpen = null; });
    // Picked again: tried now rather than at the next retry.
    await tab(page, 'all').click();
    await expect(card(page, LAPTOP, IDLE)).toHaveAttribute('data-stale', 'confirming');
    await expect(v.locator('.reply .send')).toBeDisabled();
    await expect(v.locator('.reply-held')).toHaveText('Laptop is back. This can be replied to once it has sent its sessions again.');
    await laptop(page, 'releaseSnapshot');
    await expect(card(page, LAPTOP, IDLE)).not.toHaveAttribute('data-stale', /./);
    await expect(v.locator('.reply .send')).toBeEnabled();
    await expect(asked.locator('.question .choice').first()).toBeEnabled();
    await expect(page.locator(`#needs-you .needs-entry[data-host-id="${LAPTOP}"]`)).toHaveCount(1);
  });

  test('with every machine shown, a machine away stays in the launch picker, disabled with why, and stays chosen if it was', async ({ page }) => {
    await openDemo(page, { machines: 2 });
    await go(page, 'launch');
    const which = page.locator('#launch select[name="machine"]');
    await which.selectOption(LAPTOP);
    await expect(page.locator('#launch [name="agent"]')).toBeVisible();
    await setOnline(page, false);
    await expect(card(page, LAPTOP, IDLE)).toHaveAttribute('data-stale', 'offline');
    await page.evaluate(() => window.agentBridgeDemo.retarget());
    const away = which.locator(`option[value="${LAPTOP}"]`);
    await expect(away).toHaveText(/^Laptop — Offline · last seen /);
    await expect(away).toHaveJSProperty('disabled', true);
    await expect(which).toHaveValue(LAPTOP);
    await expect(page.locator('#launch .launch-title')).toHaveText('Start a session on Laptop');
    await expect(page.locator('#launch .launch-busy')).toHaveText('Laptop is offline. Sessions can be started on it once it is back.');
    await expect(page.locator('#launch').getByRole('button', { name: 'Launch' })).toBeDisabled();
    // Another can still be picked, and then the one away cannot be picked back while away.
    await which.selectOption('demo');
    await expect(page.locator('#launch .launch-title')).toHaveText('Start a session on Demo machine');
    await expect(away).toHaveJSProperty('disabled', true);
    await expect(which.locator('option')).toHaveCount(2);

    // Back, and its list whole: it can be picked, its choices are asked for, and it launches again.
    await setOnline(page, true);
    await expect(away).toHaveJSProperty('disabled', false);
    await which.selectOption(LAPTOP);
    await expect(page.locator('#launch [name="agent"]')).toBeVisible();
    await expect(page.locator('#launch').getByRole('button', { name: 'Launch' })).toBeEnabled();
  });

  test('a machine away, chosen on its own, still offers All to go back to, where it is kept', async ({ page }) => {
    await openDemo(page, { machines: 2 });
    await setOnline(page, false);
    await expect(card(page, LAPTOP, IDLE)).toHaveAttribute('data-stale', 'offline');
    await tab(page, LAPTOP).click();
    await expect(tab(page, LAPTOP)).toHaveAttribute('aria-selected', 'true');
    await expect(card(page, 'demo', '6f1c2b7e-claude-example')).toHaveCount(0);
    await expect(tab(page, 'all')).toBeVisible();
    await tab(page, 'all').click();
    await expect(card(page, 'demo', '6f1c2b7e-claude-example')).toHaveCount(1);
    await expect(card(page, LAPTOP, IDLE)).toHaveAttribute('data-stale', 'offline');
  });

  test('ends what ended meanwhile, never offers a question that ended, and keeps the row chosen, its pin and your order', async ({ page }) => {
    await openDemo(page, { machines: 2 });
    const t = new Date().toISOString();
    // A third laptop session, asking something, that will be answered at the machine while it is away.
    await page.evaluate((t) => window.agentBridgeDemo.machines['demo-laptop'].upsert({
      id: 'laptop-gone-q', agent: 'copilot', title: 'Prune old branches', status: 'waiting', statusSince: t, startedAt: t, updatedAt: t, processId: 7400, activity: {},
      question: { id: 'toolu_gone', kind: 'form', message: 'Delete 12 branches?', askedAt: t, fields: [{ name: 'answer', type: 'choice', required: true, options: [{ value: 'yes', label: 'Yes' }, { value: 'no', label: 'No' }] }] },
    }), t);
    await expect(card(page, LAPTOP, 'laptop-gone-q')).toHaveCount(1);
    const v = await open(page, ASK, LAPTOP);
    await v.locator('.session-header .pin').click();
    await expect(card(page, LAPTOP, ASK)).toHaveAttribute('data-pinned', 'true');
    const before = await drawn(page);
    const address = await page.evaluate(() => location.hash);

    await setOnline(page, false);
    await expect(card(page, LAPTOP, IDLE)).toHaveAttribute('data-stale', 'offline');
    // Meanwhile at the laptop: one session ends, and another's question is answered there.
    await laptop(page, 'remove', IDLE);
    await page.evaluate(() => { const m = window.agentBridgeDemo.machines['demo-laptop']; const s = m.get('laptop-gone-q'); m.upsert({ ...s, status: 'idle', question: null }); });
    // Still as it was last sent, offline.
    await expect(card(page, LAPTOP, IDLE)).toHaveCount(1);
    await expect(sv(page, LAPTOP, 'laptop-gone-q').locator('.question:not(.resolved) .choice').first()).toBeDisabled();

    await laptop(page, 'holdSnapshot');
    await setOnline(page, true);
    await expect(card(page, LAPTOP, ASK)).toHaveAttribute('data-stale', 'confirming');
    // The question that ended goes with the session's own new state, never answerable on the way.
    await expect(sv(page, LAPTOP, 'laptop-gone-q').locator('.question:not(.resolved)')).toHaveCount(0);
    await laptop(page, 'releaseSnapshot');
    await expect(card(page, LAPTOP, IDLE)).toHaveCount(0);
    await expect(page.locator('.ended[data-id="laptop-copilot-1"]')).toHaveCount(1);
    await expect(page.locator('.session[data-stale]')).toHaveCount(0);

    const after = await drawn(page);
    expect(new Set(after).size).toBe(after.length);
    expect(after).toEqual(before.filter((k) => k !== `${LAPTOP}/${IDLE}`));
    await expect(card(page, LAPTOP, ASK)).toHaveClass(/selected/);
    await expect(card(page, LAPTOP, ASK)).toHaveAttribute('data-pinned', 'true');
    expect(await page.evaluate(() => location.hash)).toBe(address);
    expect(await page.evaluate(() => window.agentBridgeDemo.machines['demo-laptop'].answerLog)).toEqual([]);
  });
});

test('with every machine shown, the launch panel asks which machine to launch on, and starts from the one last used', async ({ page }) => {
  await openDemo(page);
  const panel = page.locator('#launch');
  await go(page, 'launch');
  const which = panel.locator('select[name="machine"]');
  await expect(which).toBeVisible();
  // Every machine is listed: the shadow machine takes no launches, so it comes last, saying why,
  // and can still be picked for a folder-trust question waiting there.
  await expect(which.locator('option')).toHaveText(['Demo machine', 'Laptop', 'DEV-VM1 (shadow) — View only']);
  await expect(which.locator('option').last()).toHaveJSProperty('disabled', false);
  await expect(which).toHaveValue('demo');
  await which.selectOption(LAPTOP);
  await expect(panel.locator('.launch-title')).toHaveText('Start a session on Laptop');
  await expect(panel.locator('[name="agent"]')).toBeVisible();
  await panel.locator('[name="prompt"]').fill('Check the laptop backups');
  await panel.getByRole('button', { name: 'Launch' }).click();
  await expect(panel.locator('.launch-status')).toHaveText('Session started in a new worktree.');
  expect((await machine(page, LAPTOP, 'launchLog')).length).toBe(1);
  expect(await machine(page, 'demo', 'launchLog')).toEqual([]);
  const started = (await machine(page, LAPTOP, 'launchLog'))[0];
  expect(started.prompt).toBe('Check the laptop backups');
  // The new session arrives on the laptop's list, and is jumped to.
  await expect(page.locator(`.session[data-host-id="${LAPTOP}"].linked`)).toHaveCount(1);

  await page.reload();
  await page.waitForSelector('html[data-demo-ready]');
  await go(page, 'launch');
  await expect(page.locator('#launch select[name="machine"]')).toHaveValue(LAPTOP);

  // One machine chosen: its panel still names it, the one entry, and asks nothing.
  await go(page, 'sessions');
  await tab(page, 'demo').click();
  await go(page, 'launch');
  await expect(page.locator('#launch select[name="machine"] option')).toHaveText(['Demo machine']);
  await expect(page.locator('#launch select[name="machine"]')).toHaveValue('demo');
  await expect(page.locator('#launch .launch-title')).toHaveText('Start a session on Demo machine');
});

test('with every machine shown, a machine only the roster keeps offline is listed last, disabled, saying when it was last seen', async ({ page }) => {
  await page.goto('?demo=1&static=1&machines=2&offline=1');
  await page.waitForSelector('html[data-demo-ready]');
  await go(page, 'launch');
  const which = page.locator('#launch select[name="machine"]');
  await expect(which.locator('option')).toHaveText(['Demo machine', 'Laptop', 'Travel laptop — Offline · last seen 3d ago']);
  await expect(which.locator('option').last()).toHaveJSProperty('disabled', true);
  await expect(which).toHaveValue('demo');
});

test('with no machine able to launch, Launch still lists every machine with its reason, and has no form to send from (#7949)', async ({ page }) => {
  await page.goto('?demo=1&static=1&offline=1&launch=0');
  await page.waitForSelector('html[data-demo-ready]');
  await go(page, 'launch');
  const which = page.locator('#launch select[name="machine"]');
  await expect(which).toBeVisible();
  await expect(which.locator('option')).toHaveText(["Demo machine — Can't take launches", 'Travel laptop — Offline · last seen 3d ago']);
  await expect(which.locator('option:not([disabled])')).toHaveCount(0);
  await expect(page.locator('#launch .launch-note')).toHaveText('None of your machines can start a session now.');
  await expect(page.locator('#launch .launch-form')).toBeHidden();
});

test('a session chosen is named by its machine and session, so a session of the same id elsewhere is not chosen with it', async ({ page }) => {
  await openDemo(page);
  await open(page, 'laptop-copilot-1', LAPTOP);
  expect(await page.evaluate(() => location.hash)).toBe(`#/sessions/${LAPTOP}/laptop-copilot-1`);
  await expect(page.locator('.session.selected')).toHaveCount(1);
  await expect(page.locator(`.session.selected[data-host-id="${LAPTOP}"][data-id="laptop-copilot-1"]`)).toHaveCount(1);
  // And it comes back so after a reload.
  await page.reload();
  await page.waitForSelector('html[data-demo-ready]');
  await expect(sv(page, LAPTOP, 'laptop-copilot-1')).toBeVisible();
});

test('the launch machine picked holds even where the device cannot store it', async ({ page }) => {
  await page.addInitScript(() => {
    const set = Storage.prototype.setItem;
    Storage.prototype.setItem = function (k, v) { if (String(k).endsWith('launchHost')) { throw new DOMException('full', 'QuotaExceededError'); } return set.call(this, k, v); };
  });
  await openDemo(page);
  const panel = page.locator('#launch');
  await go(page, 'launch');
  await panel.locator('select[name="machine"]').selectOption(LAPTOP);
  await expect(panel.locator('select[name="machine"]')).toHaveValue(LAPTOP);
  await expect(panel.locator('.launch-title')).toHaveText('Start a session on Laptop');
});

test('a machine remembered from a demo with more machines says it is offline, and the demo still starts', async ({ page }) => {
  await openDemo(page);
  await tab(page, LAPTOP).click();
  await page.goto('?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  await expect(page.locator('#host-state')).toBeHidden();
  // Still chosen while it is away, and said to be.
  await expect(tab(page, LAPTOP)).toHaveAttribute('aria-selected', 'true');
  await expect(tab(page, LAPTOP)).toHaveAccessibleName(/, offline$/);
  await tab(page, 'demo').click();
  await expect(page.locator('.session')).toHaveCount(4);
});

test('a launch resent when its machine comes back does not take the picker from a machine picked since', async ({ page }) => {
  await openDemo(page, { machines: 2 });
  const panel = page.locator('#launch');
  await go(page, 'launch');
  const which = panel.locator('select[name="machine"]');
  await which.selectOption(LAPTOP);
  await expect(panel.locator('[name="agent"]')).toBeVisible();
  // The laptop drops away just after Launch is pressed, its outcome not yet back: the launch
  // waits for it, and Launch takes nothing more while the laptop is away (#269).
  await page.evaluate(() => window.agentBridgeDemo.machines['demo-laptop'].holdResponses());
  await panel.getByRole('button', { name: 'Launch' }).click();
  await expect.poll(() => machine(page, LAPTOP, 'launchLog').then((l) => l.length)).toBe(1);
  await page.evaluate(() => {
    const laptop = window.agentBridgeDemo.machines['demo-laptop'];
    laptop.failOpen = 'the handshake timed out';
    laptop.disconnect();
  });
  await expect(page.locator('#return-slot')).toContainText("Couldn't reach Laptop");
  await expect(panel).toHaveAttribute('data-launch', 'waiting');
  await expect(panel.getByRole('button', { name: 'Launch' })).toBeDisabled();
  await which.selectOption('demo');
  await expect(panel.locator('.launch-title')).toHaveText('Start a session on Demo machine');

  await page.evaluate(() => { window.agentBridgeDemo.machines['demo-laptop'].failOpen = null; });
  await go(page, 'sessions');
  await tab(page, 'all').click();
  // Resent, with the same request, once the laptop's new channel has sent its whole list.
  await expect.poll(() => machine(page, LAPTOP, 'launchLog').then((l) => l.length)).toBe(2);
  const log = await machine(page, LAPTOP, 'launchLog');
  expect(log[1].request).toBe(log[0].request);
  await page.evaluate(() => window.agentBridgeDemo.machines['demo-laptop'].releaseResponses());
  await go(page, 'launch');
  // Drawn again, as any later change in the machines would.
  await page.evaluate(() => window.agentBridgeDemo.retarget());
  await expect(which).toHaveValue('demo');
  await expect(panel.locator('.launch-title')).toHaveText('Start a session on Demo machine');
});

// The Machines page on a phone (#213): a read-only machine, one with an update and one offline
// together. Each row is two lines, its icon and state on the first; what more it has sits inside
// it, in its text column; one button style, at the start of that column; no sentence and no id.
test('on a phone the Machines page keeps every row to two aligned lines, with its updates and actions inside it in one column', async ({ page }) => {
  await page.goto('?demo=1&static=1&machines=3&updates=1&offline=1#/machines');
  await page.waitForSelector('html[data-demo-ready]');
  const rowOf = (id) => page.locator(`#machine-list > li[data-device-id="${id}"]`);
  await expect(rowOf('demo').locator('.machine-update-line')).toHaveText('Update available · 0.2.0 (running 0.1.0)');
  await expect(page.locator('#machine-list .machine.offline')).toHaveCount(1);
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);

  const box = async (l) => (await l.boundingBox());
  for (const id of ['demo', LAPTOP, SHADOW, 'd0e1f2a3b4c5d6e7f8091a2b3c4d5e6f']) {
    const row = rowOf(id);
    const name = await box(row.locator('.machine-name'));
    const icon = await box(row.locator('svg.icon').first());
    const state = await box(row.locator('.machine-state'));
    const sub = await box(row.locator('.machine-sub'));
    // Icon and state on line 1, with the name, never on the row's middle.
    expect(Math.abs(icon.y + icon.height / 2 - (name.y + name.height / 2))).toBeLessThanOrEqual(2);
    expect(Math.abs(state.y + state.height - (name.y + name.height))).toBeLessThanOrEqual(3);
    // Line 2 is one line: at most two facts, no sentence.
    expect(sub.height).toBeLessThanOrEqual(20);
    expect(sub.y).toBeGreaterThan(name.y);
  }
  // A read-only machine says so in two words; the host's reason is the line's tooltip.
  await expect(rowOf(SHADOW).locator('.machine-flag')).toContainText('View only');
  await expect(rowOf(SHADOW).locator('.machine-status')).toHaveAttribute('title', /view only: agent-ha-bridge is running/);
  // No id on any row.
  await expect(page.locator('#machine-list .machine-id')).toHaveCount(0);
  for (const id of ['demo', LAPTOP, SHADOW]) { await expect(rowOf(id).locator('.machine-sub')).not.toContainText(id.slice(0, 8)); }

  // The update is inside its machine's row, and every action starts at the rows' text column.
  const row = await box(rowOf('demo'));
  const update = await box(rowOf('demo').locator('.machine-update'));
  expect(update.y + update.height).toBeLessThanOrEqual(row.y + row.height);
  const column = (await box(rowOf('demo').locator('.machine-name'))).x;
  const buttons = [rowOf('demo').locator('.machine-update-check'), page.locator('.machine-forget'), page.locator('.machine-check-all')];
  const sizes = [];
  for (const b of buttons) {
    const r = await box(b);
    expect(Math.abs(r.x - column)).toBeLessThanOrEqual(1);
    sizes.push(Math.round(r.height));
    await expect(b).toHaveClass(/\bbutton secondary small\b/);
  }
  expect(new Set(sizes).size).toBe(1);
  expect(sizes[0]).toBeGreaterThanOrEqual(44);

  // The sessions page's title row: the heading and the sort menu on one line.
  await go(page, 'sessions');
  const heading = await box(page.locator('#sessions-h'));
  const sort = await box(page.locator('#session-sort'));
  expect(Math.abs(heading.y + heading.height / 2 - (sort.y + sort.height / 2))).toBeLessThanOrEqual(8);
  expect(sort.x + sort.width).toBeLessThanOrEqual(390);
});

// #972 slice 2 (ui.md §6.6): who can sign Copilot in on a machine that has it on, inside its row
// like its updates, read-only: more than three folded, all of them in the line's tooltip and its
// accessible text, and no button. A machine without it says nothing of it.
test('a machine that lets devices sign Copilot in lists who can, read-only, inside its row', async ({ page }) => {
  await page.goto('?demo=1&static=1&machines=2&signin=1#/machines');
  await page.waitForSelector('html[data-demo-ready]');
  const rowOf = (id) => page.locator(`#machine-list > li[data-device-id="${id}"]`);
  const line = rowOf(LAPTOP).locator('.machine-signin-line');
  await expect(line).toHaveText('Can sign Copilot in: This browser (this device), iPhone and 2 more: This browser (this device), iPhone, Work laptop, Kitchen tablet');
  await expect(line).toHaveAttribute('title', 'This browser (this device), iPhone, Work laptop, Kitchen tablet');
  await expect(line.locator('.sr-only')).toHaveCount(1);
  await expect(rowOf(LAPTOP).locator('.machine-signin-note')).toHaveText('Removing a single device comes later.');
  await expect(rowOf(LAPTOP).locator('.machine-signin button')).toHaveCount(0);
  await expect(rowOf('demo').locator('.machine-signin')).toHaveCount(0);
});
for (const width of [320, 390, 759]) {
  test(`at ${width}px the machine tabs fit the bar, the rest wait under an "N more" menu, and choosing one there shows it`, async ({ page }) => {
    await page.setViewportSize({ width, height: 800 });
    await openDemo(page);
    const bar = page.locator('#machine-tabs');
    await bar.evaluate((el) => new Promise((resolve) => {
      const resized = new ResizeObserver(() => { resized.disconnect(); resolve(); });
      resized.observe(el);
      el.style.maxWidth = '280px';
    }));
    const more = bar.locator('.machine-more');
    const fits = () => bar.evaluate((el) => el.scrollWidth <= el.clientWidth);
    expect(await fits()).toBe(true);
    const shown = await bar.locator('[role="tab"]').count();
    await expect(more).toHaveText(`${4 - shown} more`);
    await expect(more).toHaveAttribute('aria-haspopup', 'menu');
    await expect(more).toHaveAttribute('aria-expanded', 'false');
    // A name is the whole name and state, whatever is cut.
    const tabs = bar.locator('[role="tab"]');
    expect(await tabs.evaluateAll((els) => els.every((e) => e.title && e.title === e.getAttribute('aria-label')))).toBe(true);

    await more.click();
    await expect(more).toHaveAttribute('aria-expanded', 'true');
    const items = bar.locator('.row-menu [role="menuitem"]');
    await expect(items).toHaveCount(4 - shown);
    await page.keyboard.press('Escape');
    await expect(more).toHaveAttribute('aria-expanded', 'false');

    await more.click();
    await items.first().click();
    await expect(bar.locator('[role="tab"][aria-selected="true"]')).not.toHaveText('All');
    expect(await fits()).toBe(true);
  });
}
