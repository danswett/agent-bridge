// The person's order (#164, ui.md §1 principle 2 and §6.1), in demo mode: rows never move on
// their own; Alt+Up/Down, a drag by the handle and the row menu (a long press on a phone, a
// right-click) move them and pin them, and every move survives a reload; a new session lands at
// the top once; a row not open with news gets the dot; ended sessions fold into Ended · N; and the
// sort menu offers Most recent and Machine.
import { test, expect } from '@playwright/test';
import { open, view, selectSort } from './nav.mjs';

const COPILOT = '02d9e5d5-6b35-49bd-b083-39572fbff648';
const CLAUDE = '6f1c2b7e-claude-example';
const CODEX = '019a1b2c-codex-example';
const DELEGATING = '8c4e1f20-5a7b-4d3c-9e61-0b2f7d9a1c35';
const FIRST = [COPILOT, CLAUDE, CODEX, DELEGATING];

// A session's row in the list (#179: rows, and the session's view beside them).
const card = (page, id) => page.locator(`.session[data-id="${id}"]`);
const order = (page) => page.locator('.session').evaluateAll((els) => els.map((e) => e.dataset.id));
let tick = 0;
const later = () => new Date(Date.now() + 1000 + 1000 * ++tick).toISOString();

async function openDemo(page, query = '', first = FIRST) {
  await page.addInitScript(() => {
    window.__cspViolations = [];
    document.addEventListener('securitypolicyviolation', (e) => window.__cspViolations.push(`${e.violatedDirective} ${e.blockedURI}`));
  });
  await page.goto(`?demo=1&static=1${query}`);
  await page.waitForSelector('html[data-demo-ready]');
  if (first) { await expect.poll(() => order(page)).toEqual(first); }
}

async function reload(page) {
  await page.reload();
  await page.waitForSelector('html[data-demo-ready]');
}

async function upsert(page, id, change) {
  await page.evaluate(({ id, change }) => {
    const d = window.agentBridgeDemo;
    const s = d.host.get(id) ?? { id };
    d.upsert({ ...s, ...change, activity: { ...(s.activity ?? {}), ...(change.activity ?? {}) } });
  }, { id, change });
}

test.afterEach(async ({ page }) => {
  expect(await page.evaluate(() => window.__cspViolations ?? [])).toEqual([]);
});

test('three sessions updating in turn never move a row', async ({ page }) => {
  await openDemo(page);
  for (const id of [DELEGATING, CODEX, CLAUDE, DELEGATING]) {
    await upsert(page, id, { updatedAt: later(), activity: { response: `News from ${id}` } });
    // Applied: a closed session's reply is held, not drawn (#7703 P12).
    await expect.poll(() => page.evaluate((s) => window.agentBridgeDemo.store.list().find((e) => e.session.id === s)?.session.activity.response, id)).toBe(`News from ${id}`);
    expect(await order(page)).toEqual(FIRST);
  }
});

test('a new session lands at the top once, and stays there as others update', async ({ page }) => {
  await openDemo(page);
  await upsert(page, 'demo-fresh', { agent: 'copilot', title: 'Fresh session', status: 'idle', startedAt: later(), updatedAt: later() });
  await expect.poll(() => order(page)).toEqual(['demo-fresh', ...FIRST]);
  await upsert(page, DELEGATING, { updatedAt: later() });
  await upsert(page, 'demo-fresh', { updatedAt: later(), status: 'working' });
  await expect(card(page, 'demo-fresh')).toHaveAttribute('data-status', 'working');
  expect(await order(page)).toEqual(['demo-fresh', ...FIRST]);
  // Once: moved down, it stays where it was put however often it updates.
  await card(page, 'demo-fresh').locator('.row-main').press('Alt+ArrowDown');
  await upsert(page, 'demo-fresh', { updatedAt: later() });
  await reload(page);
  await expect.poll(() => order(page)).toEqual([COPILOT, CLAUDE, CODEX, DELEGATING]);
});

test('Alt+Up and Alt+Down move a row from its title, keep focus on it, and the order survives a reload', async ({ page }) => {
  await openDemo(page);
  const fold = card(page, COPILOT).locator('.row-main');
  await fold.focus();
  await page.keyboard.press('Alt+ArrowDown');
  await page.keyboard.press('Alt+ArrowDown');
  expect(await order(page)).toEqual([CLAUDE, CODEX, COPILOT, DELEGATING]);
  await expect(fold).toBeFocused();
  // Not past either end.
  await card(page, CLAUDE).locator('.row-main').press('Alt+ArrowUp');
  await card(page, DELEGATING).locator('.row-main').press('Alt+ArrowUp');
  expect(await order(page)).toEqual([CLAUDE, CODEX, DELEGATING, COPILOT]);
  await expect(page.locator('#session-list + [role="status"]')).toHaveText('Moved up');
  await reload(page);
  await expect.poll(() => order(page)).toEqual([CLAUDE, CODEX, DELEGATING, COPILOT]);
});

test('right-click, or Shift+F10, opens the row menu: pin and unpin, with pinned rows above the rest', async ({ page }) => {
  await openDemo(page);
  await card(page, CODEX).locator('.row-main').click({ button: 'right' });
  const menu = card(page, CODEX).getByRole('menu');
  await expect(menu.getByRole('menuitem')).toHaveText(['Move up', 'Move down', 'Pin', 'Rename', 'Move to group']);
  await expect(menu.getByRole('menuitem', { name: 'Move up' })).toBeFocused();
  // With a pointer its rows are a desktop menu's 32px, not a finger's 44 (A11), and a click
  // draws no focus ring (A12).
  // boundingBox is fractional: a menu laid out at a subpixel offset reads 31.99994 (#1452).
  expect((await menu.getByRole('menuitem').first().boundingBox()).height).toBeCloseTo(32, 0);
  await expect(menu.getByRole('menuitem', { name: 'Move up' })).toHaveAttribute('data-focus-quiet', '');
  await menu.getByRole('menuitem', { name: 'Pin' }).click();
  await expect(menu).toHaveCount(0);
  await expect.poll(() => order(page)).toEqual([CODEX, COPILOT, CLAUDE, DELEGATING]);
  await expect(page.locator('.list-group')).toHaveText(['Pinned', 'Sessions']);
  await expect(card(page, CODEX)).toHaveAttribute('data-pinned', 'true');

  await reload(page);
  await expect.poll(() => order(page)).toEqual([CODEX, COPILOT, CLAUDE, DELEGATING]);
  await expect(card(page, CODEX)).toHaveAttribute('data-pinned', 'true');

  // From the keyboard: the context-menu key, arrows, Enter.
  await card(page, CODEX).locator('.row-main').focus();
  await page.keyboard.press('Shift+F10');
  const again = card(page, CODEX).getByRole('menu');
  await expect(again).toBeVisible();
  // A pinned row alone in its group can't move; only Unpin is offered.
  await expect(again.getByRole('menuitem', { name: 'Unpin' })).toBeFocused();
  await page.keyboard.press('Enter');
  await expect.poll(() => order(page)).toEqual([CODEX, COPILOT, CLAUDE, DELEGATING]);
  await expect(card(page, CODEX)).not.toHaveAttribute('data-pinned', 'true');
  await expect(page.locator('.list-group')).toHaveCount(0);
  await expect(card(page, CODEX).locator('.row-main')).toBeFocused();

  // Escape closes the menu and gives focus back.
  await page.keyboard.press('Shift+F10');
  await expect(card(page, CODEX).getByRole('menu')).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(card(page, CODEX).getByRole('menu')).toHaveCount(0);
  await expect(card(page, CODEX).locator('.row-main')).toBeFocused();
});

for (const width of [390, 1280]) {
  test.describe(`session rename at ${width}px`, () => {
    test.use({ viewport: { width, height: 800 } });
    const editor = (page) => page.locator('.group-editor').filter({ has: page.getByLabel('Session name', { exact: true }) });
    const rename = async (page) => {
      await card(page, CODEX).locator('.row-main').press('Shift+F10');
      await card(page, CODEX).getByRole('menuitem', { name: 'Rename', exact: true }).click();
    };

    test('Rename saves a new name, the card and the search show it, Reset restores the agent title', async ({ page }) => {
      await openDemo(page);
      const original = await card(page, CODEX).locator('.row-title').textContent();
      await rename(page);
      const form = editor(page), input = form.getByLabel('Session name', { exact: true });
      await expect(input).toHaveValue(original);
      await expect(input).toHaveAttribute('maxlength', '120');
      if (width === 390) { await expect(page.getByRole('dialog', { name: 'Rename session', exact: true })).toBeVisible(); }
      await input.fill('<b>Phone plan</b>');
      await form.getByRole('button', { name: 'Save', exact: true }).click();
      await expect(form).toHaveCount(0);
      await expect(card(page, CODEX).locator('.row-title')).toHaveText('<b>Phone plan</b>');
      await expect(card(page, CODEX).locator('.row-title b')).toHaveCount(0);
      if (width === 390) { await page.getByRole('button', { name: 'Search sessions', exact: true }).click(); }
      await page.locator('#search').fill('Phone plan');
      await expect.poll(() => order(page)).toEqual([CODEX]);
      await page.locator('#search').fill('');
      if (width === 390) { await page.locator('#search').press('Escape'); }
      await open(page, CODEX);
      await expect(view(page, CODEX).locator('.session-title')).toHaveText('<b>Phone plan</b>');
      if (width === 390) { await view(page, CODEX).locator('.session-bar .back').click(); }
      await rename(page);
      await expect(input).toHaveValue('<b>Phone plan</b>');
      await form.getByRole('button', { name: 'Reset to original', exact: true }).click();
      await expect(form).toHaveCount(0);
      await expect(card(page, CODEX).locator('.row-title')).toHaveText(original);
      if (width === 390) { await page.getByRole('button', { name: 'Search sessions', exact: true }).click(); }
      await page.locator('#search').fill('Phone plan');
      await expect(card(page, CODEX)).toBeHidden();
    });

    test('Rename refused by the host keeps the editor open with the error', async ({ page }) => {
      await openDemo(page);
      const original = await card(page, CODEX).locator('.row-title').textContent();
      await page.evaluate(() => {
        const host = window.agentBridgeDemo.host, receive = host.receive.bind(host);
        host.receive = (t, message) => message.op === 'session.title'
          ? t.deliver({ re: message.id, ok: false, error: 'Rename the session in Slipgates on that machine instead.' }) : receive(t, message);
      });
      await rename(page);
      const form = editor(page), input = form.getByLabel('Session name', { exact: true });
      await input.fill('Keep this text');
      await form.getByRole('button', { name: 'Save', exact: true }).click();
      // The host's words alone, without the protocol op in front (#6361).
      await expect(form.getByRole('alert')).toHaveText('Rename the session in Slipgates on that machine instead.');
      await expect(input).toHaveValue('Keep this text');
      await expect(card(page, CODEX).locator('.row-title')).toHaveText(original);
      await form.getByRole('button', { name: 'Cancel', exact: true }).click();
      await expect(form).toHaveCount(0);
      await expect(card(page, CODEX).locator('.row-main')).toBeFocused();
    });

    for (const [signal, composing] of [['isComposing', { isComposing: true }], ['legacy keyCode 229', { keyCode: 229 }]]) {
      test(`Rename keeps its draft on composition Escape with ${signal}, then ordinary Escape cancels`, async ({ page }) => {
        await openDemo(page);
        const original = await card(page, CODEX).locator('.row-title').textContent();
        await rename(page);
        const form = editor(page), input = form.getByLabel('Session name', { exact: true });
        await input.fill('Keep this draft');
        await input.dispatchEvent('keydown', { key: 'Escape', ...composing });
        await expect(form).toBeVisible();
        await expect(input).toHaveValue('Keep this draft');
        await expect(input).toBeFocused();
        await input.press('Escape');
        await expect(form).toHaveCount(0);
        await expect(card(page, CODEX).locator('.row-main')).toBeFocused();
        await expect(card(page, CODEX).locator('.row-title')).toHaveText(original);
        expect(await page.evaluate(() => window.agentBridgeDemo.host.calls.filter((op) => op === 'session.title'))).toEqual([]);
      });
    }

    test('Rename rechecks the route when Save is pressed and sends nothing to a stale machine', async ({ page }) => {
      await openDemo(page);
      await rename(page);
      await page.evaluate(() => { window.agentBridgeDemo.page.hosts.route = () => null; });
      const form = editor(page);
      await form.getByLabel('Session name', { exact: true }).fill('Not sent');
      await form.getByRole('button', { name: 'Save', exact: true }).click();
      await expect(form.getByRole('alert')).toHaveText('the machine is not connected or its session list is not current');
      expect(await page.evaluate(() => window.agentBridgeDemo.host.calls.filter((op) => op === 'session.title'))).toEqual([]);
      await expect(form.getByLabel('Session name', { exact: true })).toHaveValue('Not sent');
    });
  });
}

test('row menu keys describe the moves without changing their accessible names', async ({ page }) => {
  await openDemo(page);
  await card(page, CODEX).locator('.row-main').press('Shift+F10');
  const menu = card(page, CODEX).getByRole('menu');
  for (const [name, keys] of [['Move up', 'Alt+\u2191'], ['Move down', 'Alt+\u2193']]) {
    const item = menu.getByRole('menuitem', { name, exact: true });
    await expect(item).toHaveAccessibleDescription(keys);
    await expect(item.locator('..').locator('.row-menu-key')).toHaveText(keys);
    const label = await item.locator('.row-menu-label').boundingBox();
    const key = await item.locator('..').locator('.row-menu-key').boundingBox();
    expect(key.x).toBeGreaterThan(label.x + label.width);
  }
  await expect(menu.getByRole('menuitem', { name: 'Pin', exact: true })).toHaveAccessibleDescription('');
});

for (const { state, id = CODEX, sort, filter, needsOnly, direction = 'up', reason } of [
  { state: 'Most recent', sort: 'recent', reason: 'Switch to Your order to move sessions' },
  { state: 'Machine', sort: 'machine', reason: 'Switch to Your order to move sessions' },
  { state: 'search', filter: 'codex', reason: 'Clear the search or machine filter to move sessions' },
  { state: 'machine search', filter: 'Demo machine', reason: 'Clear the search or machine filter to move sessions' },
  { state: 'Needs you filter', id: COPILOT, needsOnly: true, reason: 'Clear the search or machine filter to move sessions' },
  { state: 'first in Sessions', id: COPILOT, reason: 'Already at the top' },
  { state: 'last in Sessions', id: DELEGATING, direction: 'down', reason: 'Already at the bottom' },
  { state: 'alone in Pinned', reason: 'Already at the top' },
]) {
  test(`row menu explains ${state}; disabled moves leave it open and do nothing`, async ({ page }) => {
    await openDemo(page);
    if (sort) { await selectSort(page, sort); }
    if (filter) { await page.locator('#search').fill(filter); }
    if (needsOnly) { await page.evaluate(() => window.agentBridgeDemo.page.view.setNeedsOnly(true)); }
    if (state === 'alone in Pinned') {
      await card(page, id).locator('.row-main').press('Shift+F10');
      await card(page, id).getByRole('menuitem', { name: 'Pin', exact: true }).click();
    }
    await card(page, id).locator('.row-main').press('Shift+F10');
    const menu = card(page, id).getByRole('menu');
    const item = menu.getByRole('menuitem', { name: `Move ${direction}`, exact: true });
    await expect(item).toHaveAttribute('aria-disabled', 'true');
    await expect(item.locator('..').locator('.row-menu-reason')).toHaveText(reason);
    await expect(item.locator('..').locator('.row-menu-reason')).toBeVisible();
    await expect(item).toHaveAccessibleDescription(`Alt+${direction === 'up' ? '\u2191' : '\u2193'} ${reason}`);
    const before = await order(page);
    await item.dispatchEvent('click');
    await expect(menu).toBeVisible();
    expect(await order(page)).toEqual(before);
    // Arrow navigation includes disabled items so their descriptions are discoverable.
    const itemCount = await menu.getByRole('menuitem').count();
    for (let n = 0; n < itemCount && !await item.evaluate((el) => el === document.activeElement); n++) {
      await page.keyboard.press('ArrowDown');
    }
    await expect(item).toBeFocused();
    for (const key of ['Enter', 'Space']) {
      await page.keyboard.press(key);
      await expect(menu).toBeVisible();
      expect(await order(page)).toEqual(before);
    }
    await page.keyboard.press('Escape');
    await expect(menu).toHaveCount(0);
    await expect(card(page, id).locator('.row-main')).toBeFocused();
  });
}

for (const { state, sort, filter, needsOnly, only } of [
  { state: 'Your order' },
  { state: 'Most recent', sort: 'recent' },
  { state: 'Machine', sort: 'machine' },
  { state: 'search', filter: 'Loading session' },
  { state: 'machine filter', filter: 'Demo machine' },
  { state: 'Needs you filter', needsOnly: true },
  { state: 'a sole pending row', only: true },
]) {
  test(`row menu loading reason wins with ${state}, including both directions at an edge`, async ({ page }) => {
    await openDemo(page);
    await page.evaluate((ids) => {
      window.agentBridgeDemo.page.view.settled = () => false;
      for (const id of ids) { window.agentBridgeDemo.remove(id); }
    }, only ? FIRST : []);
    const pending = 'demo-pending-snapshot';
    const question = needsOnly ? await page.evaluate((id) => ({
      ...window.agentBridgeDemo.host.get(id).question, id: 'pending-snapshot-question',
    }), COPILOT) : null;
    await upsert(page, pending, { agent: 'copilot', title: 'Loading session', status: needsOnly ? 'waiting' : 'idle', question, startedAt: later(), updatedAt: later() });
    await expect.poll(() => order(page)).toEqual([pending, ...(only ? [] : FIRST)]);
    if (sort) { await selectSort(page, sort); }
    if (filter) { await page.locator('#search').fill(filter); }
    if (needsOnly) { await page.evaluate(() => window.agentBridgeDemo.page.view.setNeedsOnly(true)); }
    const moves = [[pending, 'up'], [pending, 'down'], ...(!sort && !filter && !needsOnly && !only ? [[COPILOT, 'up']] : [])];
    for (const [id, direction] of moves) {
      await card(page, id).locator('.row-main').press('Shift+F10');
      const item = card(page, id).getByRole('menuitem', { name: `Move ${direction}`, exact: true });
      await expect(item.locator('..').locator('.row-menu-reason')).toHaveText('Wait for the session list to finish loading');
      await expect(item).toHaveAttribute('aria-disabled', 'true');
      await expect(item).toHaveAccessibleDescription(`Alt+${direction === 'up' ? '\u2191' : '\u2193'} Wait for the session list to finish loading`);
      await page.keyboard.press('Escape');
    }
  });
}

for (const touch of [false, true]) {
  test.describe(`row menu key hints with ${touch ? 'touch only' : 'a pointer'} at phone width`, () => {
    test.use({ viewport: { width: 390, height: 664 }, hasTouch: touch });
    test('keys hide only on touch until a keydown, then stay visible after a pointer press', async ({ page }) => {
      await openDemo(page);
      const row = card(page, CODEX).locator('.row-main');
      await row.dispatchEvent('contextmenu');
      const key = card(page, CODEX).locator('.row-menu-key').first();
      const touchOnly = await page.evaluate(() => matchMedia('(hover: none) and (pointer: coarse)').matches);
      if (touchOnly) { await expect(key).toBeHidden(); } else { await expect(key).toBeVisible(); }
      await page.keyboard.press('Shift');
      await expect(key).toBeVisible();
      await page.locator('#session-sort').dispatchEvent('pointerdown');
      await row.dispatchEvent('contextmenu');
      await expect(key).toBeVisible();
    });
  });
}

test('Copilot, Claude and Codex rows get new message dots only for new response turns', async ({ page }) => {
  await openDemo(page);
  for (const id of [COPILOT, CLAUDE, CODEX]) {
    await open(page, DELEGATING);
    const row = card(page, id);
    await expect(row.locator('.unread-dot')).toHaveCount(0);
    await upsert(page, id, { updatedAt: later(), status: 'working', activity: { userMessage: 'Next prompt', currentTool: { name: 'test' } } });
    await expect(row).toHaveAttribute('data-status', 'working');
    await expect(row.locator('.unread-dot')).toHaveCount(0);
    await upsert(page, id, { activity: { turn: 'reply-z', response: 'A new reply', responseTurn: 'reply-z' } });
    await expect(row.locator('.unread-dot')).toBeVisible();
    await expect(row.locator('.row-main')).toHaveAccessibleName(/New message/);
    await expect(row.locator('.row-age')).toBeHidden();
    expect(await row.locator('.row-title').evaluate((e) => getComputedStyle(e).fontWeight)).toBe('600');
    await open(page, id);
    await expect(row.locator('.unread-dot')).toHaveCount(0);
    await open(page, DELEGATING);
    await upsert(page, id, { updatedAt: later() });
    await expect(row.locator('.unread-dot')).toHaveCount(0);
    await upsert(page, id, { activity: { turn: 'reply-a', responseTurn: 'reply-a' } });
    await expect(row.locator('.unread-dot')).toBeVisible();
    await page.evaluate((id) => window.agentBridgeDemo.page.showSession(id), id);
    await expect(row.locator('.unread-dot')).toHaveCount(0);
  }
  expect(await order(page)).toEqual(FIRST);
});

test('news that comes while another page shows is not marked seen until Sessions shows again', async ({ page }) => {
  await openDemo(page);
  await open(page, CLAUDE);
  const seen = () => page.evaluate((k) => JSON.parse(localStorage.getItem('demo:agent-bridge.app.order') ?? '{}').seenTurns?.[k], `demo\n${CLAUDE}`);
  await page.locator('#nav [data-nav="machines"]').click();
  await expect(page.locator('#sessions')).toBeHidden();
  const t = 'reply-offscreen';
  await upsert(page, CLAUDE, { updatedAt: later(), activity: { turn: t, responseTurn: t } });
  await page.waitForTimeout(100);
  expect(await seen()).not.toBe(t);
  await page.locator('#nav [data-nav="sessions"]').click();
  await expect.poll(seen).toBe(t);
});

test('ended sessions fold into Ended · N at the bottom', async ({ page }) => {
  await openDemo(page);
  await page.evaluate((ids) => { for (const id of ids) { window.agentBridgeDemo.remove(id); } }, [CLAUDE, DELEGATING]);
  await expect(page.locator('.session')).toHaveCount(2);
  const ended = page.locator('#session-list > details.ended-group');
  await expect(page.locator('#session-list > *').last()).toHaveClass(/ended-group/);
  await expect(ended.locator('summary')).toHaveText('Ended \u00b7 2');
  await expect(ended).not.toHaveAttribute('open', '');
  await expect(ended.locator('.ended-title').first()).toBeHidden();
  await ended.locator('summary').click();
  await expect(ended.locator('.ended-title')).toHaveText(['Land the P1 slices', 'Refactor the relay client']);
  expect((await ended.locator('.ended').evaluateAll((els) => els.map((e) => e.dataset.id)))).toEqual([DELEGATING, CLAUDE]);
  await expect(ended.locator('.ended-meta').first()).toHaveText(/^ended /);
});

test('the sort menu offers Most recent and Machine, and remembers the choice', async ({ page }) => {
  await openDemo(page, '&machines=2', null);
  const sort = page.locator('#session-sort');
  await expect(sort).toHaveAttribute('title', 'Sort sessions: Your order');
  await sort.click();
  await expect(page.getByRole('menuitemradio')).toHaveText(['Your order', 'Most recent', 'Machine']);
  await page.getByRole('menuitemradio', { name: 'Machine', exact: true }).click();
  const hosts = await page.locator('.session').evaluateAll((els) => els.map((e) => e.dataset.hostId));
  // Demo machine, then Laptop: by name, each machine's rows together.
  expect(hosts).toEqual([...hosts].sort((a, b) => (a === 'demo' ? 0 : 1) - (b === 'demo' ? 0 : 1)));
  // Rows move only in your order: no handle, and the menu's moves are off.
  await card(page, CODEX).locator('.row-main').click({ button: 'right' });
  await expect(card(page, CODEX).getByRole('menuitem', { name: 'Move up' })).toBeDisabled();
  await page.keyboard.press('Escape');
  await reload(page);
  await expect(sort).toHaveAttribute('title', 'Sort sessions: Machine');
});

test('the sort icon opens by keyboard and session news leaves its menu usable', async ({ page }) => {
  await openDemo(page);
  const sort = page.getByRole('button', { name: 'Sort sessions', exact: true });
  await sort.focus();
  await sort.press('ArrowDown');
  const yours = page.getByRole('menuitemradio', { name: 'Your order, on this device' });
  await expect(yours).toBeFocused();
  await upsert(page, CODEX, { title: 'News while choosing a sort' });
  await expect(card(page, CODEX)).toContainText('News while choosing a sort');
  await expect(yours).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('Enter');
  await expect(sort).toHaveAttribute('title', 'Sort sessions: Most recent');
  await expect(sort).toBeFocused();
  await sort.click();
  await page.locator('#sessions-h').click();
  await expect(page.getByRole('menu', { name: 'Sort sessions' })).toHaveCount(0);
});

// The Move button (#1579, ui.md §6.1): grab, move, drop and cancel from the keyboard.
const mover = (page, id) => card(page, id).getByRole('button', { name: /^Move / });
const said = (page) => page.locator('#session-list + [role="status"]');
const titleOf = async (page, id) => (await mover(page, id).getAttribute('aria-label')).replace(/^Move /, '');

test('Move button: Space grabs, Down moves one place, Space drops; focus stays on the button', async ({ page }) => {
  await openDemo(page);
  const title = await titleOf(page, COPILOT);
  const move = mover(page, COPILOT);
  await card(page, COPILOT).locator('.row-main').focus();
  await page.keyboard.press('Tab');
  await expect(move).toBeFocused();
  await expect(move).toBeVisible();
  await page.keyboard.press('Space');
  await expect(said(page)).toHaveText(`Grabbed ${title}. Position 1 of 4 in Sessions. Use Up and Down to move, Space to drop, Escape to cancel.`);
  await page.keyboard.press('ArrowDown');
  expect(await order(page)).toEqual([CLAUDE, COPILOT, CODEX, DELEGATING]);
  await expect(said(page)).toHaveText('Position 2 of 4.');
  await expect(move).toBeFocused();
  await page.keyboard.press('Space');
  await expect(said(page)).toHaveText(`Dropped ${title} at position 2 of 4 in Sessions.`);
  await expect(move).toBeFocused();
  await reload(page);
  await expect.poll(() => order(page)).toEqual([CLAUDE, COPILOT, CODEX, DELEGATING]);
});

test('Move button: Enter grabs, Escape puts the row back, and an edge is said once', async ({ page }) => {
  await openDemo(page);
  const title = await titleOf(page, CODEX);
  const move = mover(page, CODEX);
  await move.focus();
  await page.keyboard.press('Enter');
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('ArrowDown');
  expect(await order(page)).toEqual([COPILOT, CLAUDE, DELEGATING, CODEX]);
  await expect(said(page)).toHaveText('Last in Sessions.');
  await page.keyboard.press('ArrowUp');
  await expect(said(page)).toHaveText('Position 3 of 4.');
  await page.keyboard.press('Escape');
  expect(await order(page)).toEqual(FIRST);
  await expect(said(page)).toHaveText(`Move cancelled. ${title} is back at position 3 of 4.`);
  await expect(move).toBeFocused();
  await reload(page);
  await expect.poll(() => order(page)).toEqual(FIRST);
});

test('Move button: a grab holds off remote changes until the drop', async ({ page }) => {
  await openDemo(page);
  await mover(page, CLAUDE).focus();
  await page.keyboard.press('Space');
  await upsert(page, 'demo-fresh', { agent: 'copilot', title: 'Fresh session', status: 'idle', startedAt: later(), updatedAt: later() });
  await page.waitForTimeout(200);
  expect(await order(page)).toEqual(FIRST);
  await page.keyboard.press('Space');
  await expect.poll(() => order(page)).toEqual(['demo-fresh', ...FIRST]);
});

test('a mouse drag holds off remote changes until the drop, like a grab (#9544 review)', async ({ page }) => {
  await openDemo(page);
  await card(page, DELEGATING).hover();
  const from = await card(page, DELEGATING).locator('.drag-handle').boundingBox();
  const target = await card(page, CLAUDE).boundingBox();
  await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
  await page.mouse.down();
  await page.mouse.move(target.x + target.width / 2, target.y + 10, { steps: 6 });
  await expect(card(page, CLAUDE)).toHaveClass(/\bdrop-before\b/);
  await upsert(page, 'demo-fresh', { agent: 'copilot', title: 'Fresh session', status: 'idle', startedAt: later(), updatedAt: later() });
  await page.waitForTimeout(200);
  expect(await order(page)).toEqual(FIRST);
  await page.mouse.up();
  await expect.poll(() => order(page)).toEqual(['demo-fresh', COPILOT, DELEGATING, CLAUDE, CODEX]);
});

test('a mouse drag is put back when the window loses focus, and live changes draw again (#9545 review)', async ({ page }) => {
  await openDemo(page);
  await card(page, DELEGATING).hover();
  const from = await card(page, DELEGATING).locator('.drag-handle').boundingBox();
  const target = await card(page, CLAUDE).boundingBox();
  await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
  await page.mouse.down();
  await page.mouse.move(target.x + target.width / 2, target.y + 10, { steps: 6 });
  await expect(card(page, CLAUDE)).toHaveClass(/\bdrop-before\b/);
  await page.evaluate(() => window.dispatchEvent(new Event('blur')));
  await expect(page.locator('.drop-before, .drop-after, .dragging')).toHaveCount(0);
  await upsert(page, 'demo-fresh', { agent: 'copilot', title: 'Fresh session', status: 'idle', startedAt: later(), updatedAt: later() });
  await expect.poll(() => order(page)).toEqual(['demo-fresh', ...FIRST]);
  await page.mouse.up();
  expect(await order(page)).toEqual(['demo-fresh', ...FIRST]);
});

test('Move button: the grabbed session ending cancels the grab and focus goes to the next row', async ({ page }) => {
  await openDemo(page);
  await mover(page, CLAUDE).focus();
  await page.keyboard.press('Space');
  await page.evaluate((id) => window.agentBridgeDemo.remove(id), CLAUDE);
  await expect(said(page)).toHaveText('Move cancelled.');
  await expect(card(page, CLAUDE)).toHaveCount(0);
  await expect(card(page, CODEX).locator('.row-main')).toBeFocused();
});

test('Move button: with one row, Up says First in Sessions', async ({ page }) => {
  await openDemo(page, '', null);
  await page.evaluate((ids) => { for (const id of ids) { window.agentBridgeDemo.remove(id); } }, [CLAUDE, CODEX, DELEGATING]);
  await expect(page.locator('.session')).toHaveCount(1);
  await mover(page, COPILOT).focus();
  await page.keyboard.press('Space');
  await page.keyboard.press('ArrowUp');
  await expect(said(page)).toHaveText('First in Sessions.');
});

test('Move button: absent in Most recent, Machine and while a search filters', async ({ page }) => {
  await openDemo(page, '&machines=2', null);
  await expect(page.getByRole('button', { name: /^Move / }).first()).toBeAttached();
  await selectSort(page, 'recent');
  await expect(page.locator('.drag-handle').first()).toBeHidden();
  await selectSort(page, 'machine');
  await expect(page.locator('.drag-handle').first()).toBeHidden();
  await selectSort(page, 'yours');
  await page.getByRole('searchbox', { name: 'Search sessions' }).fill('a');
  await expect(page.locator('.session[data-id]').first()).toBeVisible();
  await expect(page.locator('.drag-handle').first()).toBeHidden();
  await page.getByRole('searchbox', { name: 'Search sessions' }).fill('');

  await page.locator('.session').first().locator('.row-main').focus();
  await expect(page.locator('.session').first().locator('.drag-handle')).toBeVisible();
});

test.describe('on a touch phone', () => {
  test.use({ hasTouch: true, isMobile: true, viewport: { width: 390, height: 844 } });

  test('a row opened by a tap and returned to by Back shows no Move grip over its glyph (#1641)', async ({ page }) => {
    await openDemo(page);
    await card(page, CLAUDE).locator('.row-main').tap();
    await view(page, CLAUDE).locator('.session-bar .back').tap();
    await expect(card(page, CLAUDE)).toBeVisible();
    await expect(card(page, CLAUDE).locator('.drag-handle')).toHaveCSS('display', 'none');
  });
});

test('Move button: with reduced motion a move is instant', async ({ page }) => {
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await openDemo(page);
  await mover(page, COPILOT).focus();
  await page.keyboard.press('Space');
  await page.keyboard.press('ArrowDown');
  expect(await page.evaluate(() => document.getAnimations().length)).toBe(0);
  expect(await order(page)).toEqual([CLAUDE, COPILOT, CODEX, DELEGATING]);
});

test('blocked storage lists sessions most recent first, and Your order cannot be picked', async ({ page }) => {
  await page.addInitScript(() => {
    const get = Storage.prototype.getItem;
    Storage.prototype.getItem = function getItem(k) {
      if (String(k).endsWith('agent-bridge.app.order')) { throw new DOMException('blocked', 'SecurityError'); }
      return get.call(this, k);
    };
  });
  await page.goto('?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  const sort = page.locator('#session-sort');
  await expect(sort).toHaveAttribute('title', 'Sort sessions: Most recent');
  await sort.click();
  await expect(page.getByRole('menuitemradio', { name: 'Your order, on this device' })).toBeDisabled();
  await page.keyboard.press('Escape');
  const at = await page.evaluate(() => new Date(Date.now() + 60000).toISOString());
  await upsert(page, CODEX, { updatedAt: at, activity: { userMessage: at, userMessageAt: at } });
  await expect.poll(() => order(page), { timeout: 10000 }).toEqual([CODEX, COPILOT, CLAUDE, DELEGATING]);
});

test('storage that fills up while a row is drawn turns the list to Most recent at once', async ({ page }) => {
  await page.addInitScript(() => {
    window.__full = false;
    const set = Storage.prototype.setItem;
    Storage.prototype.setItem = function setItem(k, v) {
      if (window.__full && String(k).endsWith('agent-bridge.app.order')) { throw new DOMException('full', 'QuotaExceededError'); }
      return set.call(this, k, v);
    };
  });
  await openDemo(page);
  await open(page, CODEX);
  await page.evaluate(() => { window.__full = true; });
  // An open session's reply marks it seen, and that write is the one that fails.
  await upsert(page, CODEX, { updatedAt: later(), activity: { turn: 'reply-full-storage', userMessage: 'A new prompt', responseTurn: 'reply-full-storage' } });
  await expect(page.locator('#session-sort')).toHaveAttribute('title', 'Sort sessions: Most recent');
  await expect.poll(() => order(page)).toEqual([CODEX, COPILOT, CLAUDE, DELEGATING]);
});

test.describe('on a phone', () => {
  test.use({ viewport: { width: 390, height: 664 }, hasTouch: true });

  async function longPress(page, id, holdMs = 650) {
    const fold = card(page, id).locator('.row-main');
    const box = await fold.boundingBox();
    const at = { clientX: box.x + box.width / 2, clientY: box.y + box.height / 2, pointerId: 7, pointerType: 'touch', isPrimary: true, bubbles: true };
    await fold.dispatchEvent('pointerdown', at);
    await page.waitForTimeout(holdMs);
    await fold.dispatchEvent('pointerup', at);
  }

  test('a press held long after the menu opens still does not open the session when the finger lifts', async ({ page }) => {
    await openDemo(page);
    await longPress(page, CODEX, 1800);
    await expect(card(page, CODEX).getByRole('menu')).toBeVisible();
    // The click a real finger's release brings.
    await card(page, CODEX).locator('.row-main').dispatchEvent('click');
    await expect(view(page, CODEX)).toBeHidden();
    await expect(card(page, CODEX).getByRole('menu')).toBeVisible();
  });

  test('a long press opens Move up, Move down and Pin, and the moves survive a reload', async ({ page }) => {
    await openDemo(page);
    await longPress(page, CODEX);
    const menu = card(page, CODEX).getByRole('menu');
    await expect(menu.locator('.row-menu-label')).toHaveText(['Move up', 'Move down', 'Pin', 'Rename', 'Move to group']);
    // The press doesn't open the session, and the menu fits on the screen with a finger-sized row.
    await expect(view(page, CODEX)).toBeHidden();
    const box = await menu.boundingBox();
    expect(box.x).toBeGreaterThanOrEqual(0);
    expect(box.x + box.width).toBeLessThanOrEqual(390);
    expect((await menu.getByRole('menuitem').first().boundingBox()).height).toBeGreaterThanOrEqual(44);
    await menu.getByRole('menuitem', { name: 'Move up' }).tap();
    await expect.poll(() => order(page)).toEqual([COPILOT, CODEX, CLAUDE, DELEGATING]);
    await longPress(page, DELEGATING);
    await card(page, DELEGATING).getByRole('menuitem', { name: 'Pin' }).tap();
    await expect.poll(() => order(page)).toEqual([DELEGATING, COPILOT, CODEX, CLAUDE]);
    await reload(page);
    await expect.poll(() => order(page)).toEqual([DELEGATING, COPILOT, CODEX, CLAUDE]);
    // A short tap still opens the session.
    await card(page, CODEX).locator('.row-main').tap();
    await expect(view(page, CODEX)).toBeVisible();
    await expect(card(page, CODEX).getByRole('menu')).toHaveCount(0);
  });

  test('a row menu by the bottom navigation opens above its row, clear of the bar, and Pin is pressed there', async ({ page }) => {
    await openDemo(page);
    const fold = card(page, DELEGATING).locator('.row-main');
    // The last row's title just above the bar, where a menu below it would be under the bar.
    await fold.evaluate((el) => { window.scrollBy(0, el.getBoundingClientRect().bottom - document.getElementById('nav').getBoundingClientRect().top + 4); });
    const barTop = await page.locator('#nav').evaluate((el) => el.getBoundingClientRect().top);
    expect((await fold.boundingBox()).y + (await fold.boundingBox()).height).toBeLessThanOrEqual(barTop);
    await longPress(page, DELEGATING);
    const menu = card(page, DELEGATING).getByRole('menu');
    await expect(menu.getByRole('menuitem', { name: 'Pin' })).toBeVisible();
    const box = await menu.boundingBox();
    expect(box.y).toBeGreaterThanOrEqual(0);
    expect(box.y + box.height).toBeLessThanOrEqual(barTop);
    await menu.getByRole('menuitem', { name: 'Pin' }).tap();
    await expect.poll(() => order(page)).toEqual([DELEGATING, COPILOT, CLAUDE, CODEX]);
  });

  test('the sort menu sits in the sessions header without crowding it', async ({ page }) => {
    await openDemo(page);
    const head = await page.locator('.sessions-head').boundingBox();
    const sort = await page.locator('#session-sort').boundingBox();
    expect(sort.x + sort.width).toBeLessThanOrEqual(head.x + head.width + 0.5);
    expect(sort.height).toBeGreaterThanOrEqual(44);
    await expect(page.locator('.drag-handle').first()).toBeHidden();
  });
});

for (const width of [900, 1440]) {
  test.describe(`at ${width} px`, () => {
    test.use({ viewport: { width, height: 900 } });

    test('a row dragged by its handle goes where it is dropped, and stays there after a reload', async ({ page }) => {
      await openDemo(page);
      // Rows are two lines (#179): every one fits on the screen at once.
      const handle = card(page, DELEGATING).locator('.drag-handle');
      await card(page, DELEGATING).hover();
      await expect(handle).toBeVisible();
      const from = await handle.boundingBox();
      const target = await card(page, CLAUDE).boundingBox();
      await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
      await page.mouse.down();
      await page.mouse.move(target.x + target.width / 2, target.y + 10, { steps: 6 });
      await expect(card(page, CLAUDE)).toHaveClass(/\bdrop-before\b/);
      await page.mouse.up();
      await expect.poll(() => order(page)).toEqual([COPILOT, DELEGATING, CLAUDE, CODEX]);
      await expect(page.locator('.drop-before, .drop-after, .dragging')).toHaveCount(0);
      // The row dropped slides into its place (ui.md §5.3): measured once it is there.
      await page.waitForFunction(() => !document.getAnimations().some((a) => a.id === 'ab-motion-reorder' && a.playState === 'running'));

      // Escape puts a drag back.
      await card(page, CLAUDE).hover();
      const again = await card(page, CLAUDE).locator('.drag-handle').boundingBox();
      const onto = await card(page, DELEGATING).boundingBox();
      await page.mouse.move(again.x + again.width / 2, again.y + again.height / 2);
      await page.mouse.down();
      await page.mouse.move(onto.x + onto.width / 2, onto.y + 10, { steps: 6 });
      await expect(card(page, DELEGATING)).toHaveClass(/\bdrop-before\b/);
      await page.keyboard.press('Escape');
      await page.mouse.up();
      expect(await order(page)).toEqual([COPILOT, DELEGATING, CLAUDE, CODEX]);

      await reload(page);
      await expect.poll(() => order(page)).toEqual([COPILOT, DELEGATING, CLAUDE, CODEX]);
    });

    test('the sort menu sits at the end of the sessions header', async ({ page }) => {
      await openDemo(page);
      const head = await page.locator('.sessions-head').boundingBox();
      const sort = await page.locator('#session-sort').boundingBox();
      expect(sort.x + sort.width).toBeLessThanOrEqual(head.x + head.width + 0.5);
      const actions = await page.locator('.sessions-head .head-actions').boundingBox();
      expect(sort.x + sort.width).toBeLessThanOrEqual(actions.x + 0.5);
    });

    test('in high contrast the grip and the drop line keep system colours', async ({ page, browserName }) => {
      test.skip(browserName !== 'chromium', 'forced colours are emulated in Chromium only');
      await page.emulateMedia({ forcedColors: 'active' });
      await openDemo(page);
      await card(page, CLAUDE).hover();
      const grip = card(page, CLAUDE).locator('.drag-handle');
      expect(await grip.evaluate((e) => getComputedStyle(e).forcedColorAdjust)).toBe('none');
      const ink = await page.evaluate(() => {
        const probe = document.createElement('i');
        probe.style.color = 'CanvasText';
        document.body.append(probe);
        const color = getComputedStyle(probe).color;
        probe.remove();
        return color;
      });
      await expect(grip).toHaveCSS('color', ink);
      await card(page, CLAUDE).evaluate((e) => e.classList.add('drop-before'));
      expect(await card(page, CLAUDE).evaluate((e) => getComputedStyle(e, '::before').forcedColorAdjust)).toBe('none');
    });

    test('group headings and Ended span the whole list, never sharing a line with a row', async ({ page }) => {
      await openDemo(page);
      await card(page, CODEX).locator('.row-main').click({ button: 'right' });
      await card(page, CODEX).getByRole('menuitem', { name: 'Pin' }).click();
      await page.evaluate((id) => window.agentBridgeDemo.remove(id), CLAUDE);
      await expect(page.locator('.ended-group')).toBeVisible();
      const list = await page.locator('#session-list').boundingBox();
      for (const el of [page.locator('.list-group').first(), page.locator('.list-group').last(), page.locator('.ended-group')]) {
        const box = await el.boundingBox();
        expect(Math.abs(box.width - list.width)).toBeLessThan(1);
      }
    });
  });
}

test('the sort menu names the order for this device, with no sync item', async ({ page }) => {
  await openDemo(page, '', null);
  const sort = page.locator('#session-sort');
  await sort.click();
  await expect(page.getByRole('menuitemradio')).toHaveCount(3);
  await expect(page.getByRole('menuitemradio', { name: 'Your order, on this device' })).toHaveCount(1);
});

for (const width of [390, 1440]) {
test.describe(`reading at ${width} px`, () => {
test.use({ viewport: { width, height: 900 } });
test('news on the open session is read after it has been on screen for a second, and a read does not move a row', async ({ page }) => {
  await page.clock.install();
  await openDemo(page);
  await page.clock.pauseAt(new Date(Date.now() + 10_000));
  await selectSort(page, 'recent');
  await open(page, CLAUDE);
  await page.clock.runFor(1500);
  await upsert(page, CLAUDE, { updatedAt: later(), activity: { turn: 'reply-on-screen', responseTurn: 'reply-on-screen' } });
  await page.clock.runFor(50);
  await expect(card(page, CLAUDE).locator('.unread-dot')).toHaveCount(1);
  const before = await order(page);
  await page.clock.runFor(900);
  await expect(card(page, CLAUDE).locator('.unread-dot')).toHaveCount(1);
  await page.clock.runFor(100);
  await expect(card(page, CLAUDE).locator('.unread-dot')).toHaveCount(0);
  expect(await order(page)).toEqual(before);
});
});
}

test('news that comes while the window is not focused is not read until it is focused again', async ({ page }) => {
  await page.clock.install();
  await openDemo(page);
  await page.clock.pauseAt(new Date(Date.now() + 10_000));
  await open(page, CLAUDE);
  await page.clock.runFor(1500);
  await page.evaluate(() => { document.hasFocus = () => false; window.dispatchEvent(new Event('blur')); });
  await upsert(page, CLAUDE, { updatedAt: later(), activity: { turn: 'reply-unfocused', responseTurn: 'reply-unfocused' } });
  await page.clock.runFor(3000);
  await expect(card(page, CLAUDE).locator('.unread-dot')).toHaveCount(1);
  await page.evaluate(() => { document.hasFocus = () => true; window.dispatchEvent(new Event('focus')); });
  await page.clock.runFor(1100);
  await expect(card(page, CLAUDE).locator('.unread-dot')).toHaveCount(0);
});
