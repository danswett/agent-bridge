// #10499 (owner, phone): a tool call in the conversation is one collapsed line, its description (else
// its name, never its command) and status; a tap shows its name and whole description and another hides them, and a
// row's choice survives the turn being drawn again as new messages arrive.
import { test, expect } from '@playwright/test';

// An older host may still send the call's title as `detail`: history never shows it.
const COMMAND = 'gh api graphql -f query=\'query { repository(owner:"o", name:"r") { pullRequests(first: 50) { nodes { number title body author { login } } } } }\'';

async function draw(page, tools) {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto('/?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  await page.evaluate(async (tools) => {
    const { turnView } = await import('/js/ui/history-view.js');
    const at = '2026-12-28T22:00:00Z';
    const turn = { id: 'tool-turn', at, prompt: null, parts: tools.map((tool, i) => ({ id: `p${i}`, kind: 'tool', at, tool: { startedAt: at, ...tool } })) };
    const host = document.createElement('div');
    host.id = 'tool-host';
    host.style.width = '360px';
    document.body.replaceChildren(host);
    const opened = new Set();
    host.append(turnView(turn, null, null, null, opened));
    window.redraw = () => host.replaceChildren(turnView(turn, null, null, null, opened));
  }, tools);
  return page.locator('#tool-host .history-tool');
}

test('a tool call is one line with its description and status, never its command', async ({ page }) => {
  const row = (await draw(page, [{ id: 't1', name: 'execute', summary: 'List the open pull requests and their authors for the weekly report', status: 'done' }])).first();
  const toggle = row.getByRole('button', { expanded: false });
  await expect(toggle).toContainText('List the open pull requests');
  await expect(toggle).not.toContainText('gh api');
  await expect(row.locator('.glyph')).toHaveCount(1);
  await expect(row.locator('.history-tool-full')).toBeHidden();
  const label = row.locator('.history-tool-label');
  const { height, line } = await label.evaluate((el) => ({ height: el.getBoundingClientRect().height, line: parseFloat(getComputedStyle(el).lineHeight) }));
  expect(height).toBeLessThanOrEqual(line + 1);
  expect(await label.evaluate((el) => el.scrollWidth > el.clientWidth)).toBe(true);
});

test('tapping a tool call shows its name and whole description, never its command, and tapping again hides them', async ({ page }) => {
  const row = (await draw(page, [{ id: 't1', name: 'execute', summary: 'List open PRs', detail: COMMAND, status: 'done' }])).first();
  const toggle = row.locator('.history-tool-toggle');
  await toggle.click();
  await expect(toggle).toHaveAttribute('aria-expanded', 'true');
  await expect(row.locator('.history-tool-full')).toBeVisible();
  await expect(row.locator('.history-tool-name')).toHaveText('execute');
  await expect(row.locator('.history-tool-detail')).toHaveText('List open PRs');
  await expect(row).not.toContainText('gh api');
  await toggle.click();
  await expect(toggle).toHaveAttribute('aria-expanded', 'false');
  await expect(row.locator('.history-tool-full')).toBeHidden();
});

test('a tool call with no description reads as its tool name, never its command, even expanded', async ({ page }) => {
  const row = (await draw(page, [{ id: 't1', name: 'execute', detail: COMMAND, status: 'running' }])).first();
  await expect(row.locator('.history-tool-label')).toHaveText('execute');
  await expect(row.locator('.history-tool-toggle')).not.toContainText('gh api');
  await row.locator('.history-tool-toggle').click();
  await expect(row.locator('.history-tool-full')).toBeVisible();
  await expect(row).not.toContainText('gh api');
});

test('an expanded row stays open, and the others shut, when the turn is drawn again', async ({ page }) => {
  const rows = await draw(page, [
    { id: 'keep-open', name: 'execute', summary: 'First', status: 'done' },
    { id: 'keep-shut', name: 'view', summary: 'Second', status: 'failed' },
  ]);
  await rows.nth(0).locator('.history-tool-toggle').click();
  await page.evaluate(() => window.redraw());
  await expect(rows.nth(0).locator('.history-tool-toggle')).toHaveAttribute('aria-expanded', 'true');
  await expect(rows.nth(0).locator('.history-tool-full')).toBeVisible();
  await expect(rows.nth(1).locator('.history-tool-toggle')).toHaveAttribute('aria-expanded', 'false');
  await expect(rows.nth(1).locator('.history-tool-full')).toBeHidden();
});

test('a tool row is at least 32px tall, so a dense list is easy to tap (ui.md targets)', async ({ page }) => {
  const row = (await draw(page, [{ id: 't1', name: 'execute', summary: 'List open PRs', status: 'done' }])).first();
  const height = await row.locator('.history-tool-toggle').evaluate((el) => el.getBoundingClientRect().height);
  expect(height).toBeGreaterThanOrEqual(32);
});

test('two sessions with the same call id keep their own open rows', async ({ page }) => {
  await page.goto('/?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  const shown = await page.evaluate(async () => {
    const { HistoryView } = await import('/js/ui/history-view.js');
    const at = '2026-12-28T22:00:00Z';
    const turn = { id: 'turn-1', at, prompt: null, parts: [{ id: 't1', kind: 'tool', at, tool: { id: 't1', name: 'execute', summary: 'Same id', status: 'done', startedAt: at } }] };
    const snapshot = (t) => ({ phase: 'ready', turns: [t], complete: true });
    const a = new HistoryView();
    const b = new HistoryView();
    document.body.replaceChildren(a.element, b.element);
    a.render(snapshot(turn));
    b.render(snapshot(turn));
    a.element.querySelector('.history-tool-toggle').click();
    a.render(snapshot({ ...turn }));
    b.render(snapshot({ ...turn }));
    return [a, b].map((v) => v.element.querySelector('.history-tool-toggle').getAttribute('aria-expanded'));
  });
  expect(shown).toEqual(['true', 'false']);
});

test('a tool row opened in an older turn, drawn after the first few, stays open when that turn is drawn again', async ({ page }) => {
  await page.goto('/?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  const shown = await page.evaluate(async () => {
    const { HistoryView, FIRST_DRAW } = await import('/js/ui/history-view.js');
    const at = '2026-12-28T22:00:00Z';
    const turn = (n) => ({ id: `turn-${n}`, at, prompt: null, parts: [{ id: `t${n}`, kind: 'tool', at, tool: { id: `t${n}`, name: 'execute', summary: `Run ${n}`, status: 'done', startedAt: at } }] });
    const turns = Array.from({ length: FIRST_DRAW + 2 }, (_, i) => turn(i + 1));
    const v = new HistoryView();
    document.body.replaceChildren(v.element);
    v.render({ phase: 'ready', turns, complete: true });
    const toggle = () => v.element.querySelector('[data-turn="turn-1"] .history-tool-toggle');
    while (!toggle()) { await new Promise((r) => requestAnimationFrame(r)); }
    toggle().click();
    v.render({ phase: 'ready', turns: [{ ...turns[0] }, ...turns.slice(1)], complete: true });
    return toggle().getAttribute('aria-expanded');
  });
  expect(shown).toBe('true');
});

test('a focused tool row keeps keyboard focus when its turn is drawn again', async ({ page }) => {
  await page.goto('/?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  const focus = await page.evaluate(async () => {
    const { HistoryView } = await import('/js/ui/history-view.js');
    const at = '2026-12-28T22:00:00Z';
    const tool = (status) => ({ id: 't1', name: 'execute', summary: 'Run it', status, startedAt: at });
    const turn = (status) => ({ id: 'turn-1', at, prompt: null, parts: [{ id: 't1', kind: 'tool', at, tool: tool(status) }] });
    const v = new HistoryView();
    document.body.replaceChildren(v.element);
    v.render({ phase: 'ready', turns: [turn('running')], complete: true });
    const before = v.element.querySelector('.history-tool-toggle');
    before.click();
    before.focus();
    v.render({ phase: 'ready', turns: [turn('done')], complete: true });
    const after = document.activeElement;
    return { replaced: after !== before, isToggle: after.classList.contains('history-tool-toggle'), expanded: after.getAttribute('aria-expanded'), status: after.closest('.history-tool')?.dataset.status };
  });
  expect(focus).toEqual({ replaced: true, isToggle: true, expanded: 'true', status: 'done' });
});

for (const live of [false, true]) {
  test(`a tool row opened in turns held below the reader stays open, and focus stays in the conversation, when the reader rejoins the latest${live ? ' drawn live' : ''}`, async ({ page }) => {
  await page.goto('/?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  const after = await page.evaluate(async (live) => {
    const { HistoryView } = await import('/js/ui/history-view.js');
    const { ScrollFollow } = await import('/js/ui/scroll-follow.js');
    const at = '2026-12-28T22:00:00Z';
    const turn = (n) => ({ id: `turn-${n}`, at, prompt: null, parts: [{ id: `t${n}`, kind: 'tool', at, tool: { id: `t${n}`, name: 'execute', summary: `Run ${n}`, status: 'done', startedAt: at } }] });
    const scroller = document.createElement('div');
    const main = new HistoryView();
    scroller.append(main.element);
    document.body.replaceChildren(scroller);
    let all = [turn(1)];
    const follow = new ScrollFollow(scroller, { openTools: main.openTools, onFollow: () => main.render({ phase: 'ready', turns: all, complete: true }, live ? 'turn-2' : null) });
    const show = (n) => { follow.display({ activity: { turn: `turn-${n}` } }); main.render(follow.snapshot({ phase: 'ready', turns: all, complete: true }, null)); };
    follow.following = false;
    show(1);
    all = [turn(1), turn(2)];
    show(2);
    const held = [...scroller.querySelectorAll('.history-tool-toggle')].find((b) => !main.element.contains(b));
    held.click();
    held.focus();
    follow.open();
    const now = document.activeElement;
    return { open: main.openTools.size, onScroller: now === scroller, turn: now.closest('.history-turn')?.dataset.turn, expanded: now.getAttribute?.('aria-expanded') };
  }, live);
  expect(after).toEqual(live ? { open: 1, onScroller: true, turn: undefined, expanded: null } : { open: 1, onScroller: false, turn: 'turn-2', expanded: 'true' });
  });
}