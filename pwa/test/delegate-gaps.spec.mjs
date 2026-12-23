// Delegate lines between messages (ui.md §6.4, #661 D1/D4): each sits in the gap its time puts it
// in, after an earlier message's turn rather than under the latest reply, and those older than
// the oldest message shown fold into the Earlier line at the top.
import { test, expect } from '@playwright/test';
import { open } from './nav.mjs';

const ID = 'gapped';

// count turns 10 minutes apart, the latest 10 minutes ago; delegates timed in minutes ago.
async function gapped(page, count, delegates) {
  await page.goto('?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  await page.evaluate(({ id, count, delegates }) => {
    const ago = (m) => new Date(Date.now() - m * 60000).toISOString();
    const turns = Array.from({ length: count }, (_, i) => ({ id: `t${i}`, kind: 'person', at: ago((count - i) * 10),
      prompt: { from: 'person', text: `Message ${i}` }, parts: [{ id: `t${i}-1`, kind: 'response', text: `Reply ${i}` }] }));
    const d = window.agentBridgeDemo;
    const t = turns.at(-1);
    d.host.historyTurns.set(id, turns);
    d.upsert({ id, agent: 'copilot', title: 'Gapped', status: 'idle', updatedAt: t.at,
      subagents: delegates.map((a) => ({ kind: 'background', shells: 0, ...a, startedAt: ago(a.startedAt), endedAt: a.endedAt ? ago(a.endedAt) : undefined })),
      activity: { turn: t.id, kind: t.kind, responseTurn: t.id, responseId: t.parts[0].id,
        userMessage: t.prompt.text, userMessageFrom: t.prompt.from, response: t.parts[0].text, turnCount: count } });
  }, { id: ID, count, delegates });
  return open(page, ID);
}

// The latest turn again with these delegates, and t (a turn after it, m minutes ago) if given.
async function update(page, delegates, m) {
  await page.evaluate(({ id, delegates, m }) => {
    const d = window.agentBridgeDemo;
    const ago = (x) => new Date(Date.now() - x * 60000).toISOString();
    if (m !== undefined) { const n = d.host.historyTurns.get(id).length; d.host.historyTurns.set(id, [...d.host.historyTurns.get(id), { id: `t${n}`, kind: 'person', at: ago(m), prompt: { from: 'person', text: `Message ${n}` }, parts: [{ id: `t${n}-1`, kind: 'response', text: `Reply ${n}` }] }]); }
    const turns = d.host.historyTurns.get(id);
    const t = turns.at(-1);
    d.upsert({ id, agent: 'copilot', title: 'Gapped', status: 'idle', updatedAt: t.at,
      subagents: delegates.map((a) => ({ kind: 'background', shells: 0, ...a, startedAt: ago(a.startedAt), endedAt: a.endedAt ? ago(a.endedAt) : undefined })),
      activity: { turn: t.id, kind: t.kind, responseTurn: t.id, responseId: t.parts[0].id,
        userMessage: t.prompt.text, userMessageFrom: t.prompt.from, response: t.parts[0].text, turnCount: turns.length } });
  }, { id: ID, delegates, m });
}

test('a delegate that started and reported back between two earlier messages is one line after the first of them, and one started since is under the latest reply', async ({ page }) => {
  const v = await gapped(page, 3, [
    { id: 'mid', name: 'Mid run', status: 'idle', outcome: 'done', startedAt: 25, endedAt: 22 },
    { id: 'now', name: 'Now run', status: 'working', startedAt: 5 },
  ]);
  const after = v.locator('.history > [data-turn="t0"] + .delegate-events');
  await expect(after.locator('li.delegate-event')).toHaveCount(1);
  await expect(after).toContainText('Mid run');
  await expect(after).toContainText('reported back');
  const live = v.locator('.agent-block .delegate-events li.delegate-event');
  await expect(live).toHaveCount(1);
  await expect(live).toContainText('Now run');
  await expect(v.locator('.history > [data-turn="t1"] + .delegate-events')).toHaveCount(0);
});

test('delegates older than the oldest message shown fold into one Earlier line at the top that opens to their lines', async ({ page }) => {
  const v = await gapped(page, 45, [
    { id: 'early', name: 'Early run', status: 'idle', outcome: 'done', startedAt: 500, endedAt: 490 },
  ]);
  const earlier = v.locator('.history > .delegate-events').first();
  const toggle = earlier.locator('.delegate-fold-toggle');
  await expect(toggle).toHaveText('Earlier · 1 delegate started, 1 reported back');
  await expect(toggle).toHaveAttribute('aria-expanded', 'false');
  expect(await earlier.evaluate((n) => n.previousElementSibling?.classList.contains('history-top') && n.nextElementSibling?.classList.contains('history-turn'))).toBe(true);
  await toggle.focus();
  await page.keyboard.press('Enter');
  await expect(toggle).toHaveAttribute('aria-expanded', 'true');
  await expect(toggle).toBeFocused();
  await expect(earlier.locator('.delegate-fold-lines li.delegate-event')).toHaveCount(1);
  await expect(earlier.locator('.delegate-fold-lines')).toContainText('Early run');
  await expect(v.locator('.agent-block .delegate-events')).toBeHidden();
});

test('a focused name keeps focus when a new message moves its line from under the latest reply into the gap after it', async ({ page }) => {
  const v = await gapped(page, 3, [{ id: 'now', name: 'Now run', status: 'working', startedAt: 5 }]);
  const live = v.locator('.agent-block .delegate-events li.delegate-event .delegate-link[data-id="now"]');
  await live.focus();
  await expect(live).toBeFocused();
  await page.evaluate((id) => {
    const d = window.agentBridgeDemo;
    const at = new Date(Date.now() - 2 * 60000).toISOString();
    const t = { id: 't3', kind: 'person', at, prompt: { from: 'person', text: 'Message 3' }, parts: [{ id: 't3-1', kind: 'response', text: 'Reply 3' }] };
    d.host.historyTurns.set(id, [...d.host.historyTurns.get(id), t]);
    d.upsert({ id, agent: 'copilot', title: 'Gapped', status: 'idle', updatedAt: at,
      subagents: [{ kind: 'background', shells: 0, id: 'now', name: 'Now run', status: 'working', startedAt: new Date(Date.now() - 5 * 60000).toISOString() }],
      activity: { turn: t.id, kind: t.kind, responseTurn: t.id, responseId: t.parts[0].id, userMessage: t.prompt.text, userMessageFrom: t.prompt.from, response: t.parts[0].text, turnCount: 4 } });
  }, ID);
  const moved = v.locator('.history > [data-turn="t2"] + .delegate-events .delegate-link[data-id="now"]');
  await expect(moved).toBeVisible();
  await expect(moved).toBeFocused();
});

test('a focused name in the Earlier line keeps focus when loading earlier messages moves its line into a gap drawn in a later slice', async ({ page }) => {
  const v = await gapped(page, 160, [{ id: 'old', name: 'Old run', status: 'idle', outcome: 'done', startedAt: 1545, endedAt: 1542 }]);
  const earlier = v.locator('.history > .delegate-events').first();
  await earlier.locator('.delegate-fold-toggle').click();
  const name = earlier.locator('.delegate-fold-lines .delegate-link[data-id="old"]');
  await name.focus();
  await expect(name).toBeFocused();
  const moved = v.locator('.history > [data-turn="t5"] + .delegate-events .delegate-link[data-id="old"]');
  const load = v.locator('.history-top .history-load');
  // Loaded without moving focus, page by page, until the turn the line goes after is drawn.
  for (let i = 0; i < 10 && !(await moved.count()); i++) {
    const n = await v.locator('.history-turn').count();
    await load.evaluate((b) => b.click());
    await expect.poll(async () => (await v.locator('.history-turn').count()) > n || (await moved.count()) > 0, { timeout: 15000 }).toBe(true);
  }
  await expect(moved).toBeVisible();
  await expect(moved).toBeFocused();
});
test('a focused fold toggle goes with its fold when a new message moves the fold from under the latest reply into the gap after it', async ({ page }) => {
  const running = [{ id: 'a', name: 'A run', status: 'idle', outcome: 'done', startedAt: 9, endedAt: 8 }, { id: 'b', name: 'B run', status: 'working', startedAt: 4 }];
  const v = await gapped(page, 3, running);
  const live = v.locator('.agent-block .delegate-events .delegate-fold-toggle');
  await live.focus();
  await expect(live).toBeFocused();
  await page.evaluate(({ id, running }) => {
    const d = window.agentBridgeDemo;
    const ago = (m) => new Date(Date.now() - m * 60000).toISOString();
    const t = { id: 't3', kind: 'person', at: ago(1), prompt: { from: 'person', text: 'Message 3' }, parts: [{ id: 't3-1', kind: 'response', text: 'Reply 3' }] };
    d.host.historyTurns.set(id, [...d.host.historyTurns.get(id), t]);
    d.upsert({ id, agent: 'copilot', title: 'Gapped', status: 'idle', updatedAt: t.at,
      subagents: running.map((a) => ({ kind: 'background', shells: 0, ...a, startedAt: ago(a.startedAt), endedAt: a.endedAt ? ago(a.endedAt) : undefined })),
      activity: { turn: t.id, kind: t.kind, responseTurn: t.id, responseId: t.parts[0].id, userMessage: t.prompt.text, userMessageFrom: t.prompt.from, response: t.parts[0].text, turnCount: 4 } });
  }, { id: ID, running });
  const moved = v.locator('.history > [data-turn="t2"] + .delegate-events .delegate-fold-toggle');
  await expect(moved).toBeVisible();
  await expect(moved).toBeFocused();
});

// Loads earlier pages, without moving focus, until done() holds.
async function loadUntil(v, done) {
  const load = v.locator('.history-top .history-load');
  for (let i = 0; i < 10 && !(await done()); i++) {
    const n = await v.locator('.history-turn').count();
    await load.evaluate((b) => b.click());
    await expect.poll(async () => (await v.locator('.history-turn').count()) > n || (await done()), { timeout: 15000 }).toBe(true);
  }
}

test('a delegate line drawn below what is being read leaves what is being read where it is', async ({ page }) => {
  const v = await gapped(page, 30, []);
  const turn = v.locator('.history > [data-turn="t3"]');
  await loadUntil(v, async () => (await turn.count()) > 0);
  const top = () => turn.evaluate((n) => n.getBoundingClientRect().top - n.closest('.stream-scroll').getBoundingClientRect().top);
  await turn.evaluate((n) => { const sc = n.closest('.stream-scroll'); sc.scrollTop += n.getBoundingClientRect().top - sc.getBoundingClientRect().top; });
  await page.waitForTimeout(300);
  expect(await v.locator('.history > [data-turn="t25"]').evaluate((n) => n.getBoundingClientRect().top > n.closest('.stream-scroll').getBoundingClientRect().bottom)).toBe(true);
  const before = await top();
  await update(page, [{ id: 'late', name: 'Late run', status: 'idle', outcome: 'done', startedAt: 45, endedAt: 44 }]);
  await expect(v.locator('.history > [data-turn="t25"] + .delegate-events li.delegate-event')).toHaveCount(1);
  await page.waitForTimeout(300);
  expect(Math.abs((await top()) - before)).toBeLessThan(2);
});

test('a focused name in a shared Earlier line keeps focus when loading earlier messages splits the line into two gaps', async ({ page }) => {
  // Started 36 s apart, either side of t6: one shared line while t6 isn't drawn, one line each in t5's and t6's gaps once it is.
  const v = await gapped(page, 160, [{ id: 'a', name: 'A run', status: 'working', startedAt: 1540.4 }, { id: 'b', name: 'B run', status: 'working', startedAt: 1539.8 }]);
  const earlier = v.locator('.history > .delegate-events').first();
  await earlier.locator('.delegate-fold-toggle').click();
  const name = earlier.locator('.delegate-fold-lines .delegate-link[data-id="b"]');
  await expect(earlier.locator('.delegate-fold-lines .delegate-link[data-id="a"]')).toHaveCount(1);
  await name.focus();
  await expect(name).toBeFocused();
  const moved = v.locator('.history > [data-turn="t6"] + .delegate-events .delegate-link[data-id="b"]');
  await loadUntil(v, async () => (await moved.count()) > 0);
  await expect(v.locator('.history > [data-turn="t5"] + .delegate-events .delegate-link[data-id="a"]')).toBeVisible();
  await expect(moved).toBeVisible();
  await expect(moved).toBeFocused();
});

test('a delegate line drawn below what is being read but above an open question guards the answers it moved', async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 1100 });
  const early = { id: 'early', name: 'Early run', status: 'idle', outcome: 'done', startedAt: 200, endedAt: 199 };
  const v = await gapped(page, 30, [early]);
  await page.evaluate(({ id }) => {
    const d = window.agentBridgeDemo;
    d.upsert({ ...d.host.get(id), status: 'waiting', question: { id: 'q-gap', kind: 'form', message: 'Which?', askedAt: new Date().toISOString(),
      fields: [{ name: 'answer', type: 'choice', required: true, options: [{ value: 'a', label: 'First' }] }] } });
  }, { id: ID });
  const choice = v.locator('.question-slot .choice');
  await expect(choice).toHaveCount(1);
  await v.locator('.stream-scroll').evaluate((sc) => { sc.scrollTop = sc.scrollHeight - sc.clientHeight - 60; });
  await expect(v.locator('.question-slot .question[data-arriving]')).toHaveCount(0);
  await page.waitForTimeout(1100);
  await expect(choice, 'the answer is on screen to be clicked').toBeInViewport();
  await expect(v.locator('.history > [data-turn="t28"]'), 'what is being read is on screen').toBeInViewport();
  // The line goes in t28's gap: below t28, which is read and stays put, and above the question, which it moves down.
  expect(await page.evaluate(({ id, early }) => new Promise((resolve) => {
    const d = window.agentBridgeDemo;
    const ago = (m) => new Date(Date.now() - m * 60000).toISOString();
    const q = document.querySelector('.session-view[data-id="gapped"] .question-slot .question');
    const read = document.querySelector('.session-view[data-id="gapped"] .history > [data-turn="t28"]');
    const at = read.getBoundingClientRect().top;
    const was = q.querySelector('.choice').getBoundingClientRect().top;
    d.upsert({ ...d.host.get(id), subagents: [{ kind: 'background', shells: 0, ...early, startedAt: ago(early.startedAt), endedAt: ago(early.endedAt) }, { kind: 'background', shells: 0, id: 'late', name: 'Late run', status: 'idle', outcome: 'done', startedAt: ago(15), endedAt: ago(14) }] });
    const tick = () => {
      if (!read.parentElement.querySelector('[data-turn="t28"] + .delegate-events li.delegate-event')) { requestAnimationFrame(tick); return; }
      const c = q.querySelector('.choice');
      const r = c.getBoundingClientRect();
      const kept = Math.abs(read.getBoundingClientRect().top - at) < 2;
      const moved = r.top - was > 1;
      c.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, detail: 1, clientX: r.left + 2, clientY: r.top + 2 }));
      resolve({ kept, moved, guarded: q.hasAttribute('data-arriving'), answers: d.host.answerLog.length });
    };
    tick();
  }), { id: ID, early })).toEqual({ kept: true, moved: true, guarded: true, answers: 0 });
  await page.waitForTimeout(300);
  expect(await page.evaluate(() => window.agentBridgeDemo.host.answerLog.length), 'the click on the moved answer is not taken').toBe(0);
});

test('an open fold below what is read growing in the same update that draws a gap above it guards the answers it moved', async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 1100 });
  const done = (id, startedAt, endedAt) => ({ id, name: `${id} run`, status: 'idle', outcome: 'done', startedAt, endedAt });
  const before = [done('early', 200, 199), done('f1', 18, 17), done('f2', 16, 15)];
  const v = await gapped(page, 30, before);
  await page.evaluate(({ id }) => {
    const d = window.agentBridgeDemo;
    d.upsert({ ...d.host.get(id), status: 'waiting', question: { id: 'q-fold', kind: 'form', message: 'Which?', askedAt: new Date().toISOString(),
      fields: [{ name: 'answer', type: 'choice', required: true, options: [{ value: 'a', label: 'First' }] }] } });
  }, { id: ID });
  const choice = v.locator('.question-slot .choice');
  await expect(choice).toHaveCount(1);
  await v.locator('.history > [data-turn="t28"] + .delegate-events .delegate-fold-toggle').click();
  await expect(v.locator('.history > [data-turn="t28"] + .delegate-events .delegate-fold-lines li.delegate-event')).toHaveCount(2);
  await v.locator('.stream-scroll').evaluate((sc) => { sc.scrollTop = sc.scrollHeight - sc.clientHeight - 30; });
  await expect(v.locator('.question-slot .question[data-arriving]')).toHaveCount(0);
  await page.waitForTimeout(1100);
  await expect(choice, 'the answer is on screen to be clicked').toBeInViewport();
  // In one update: a third line in the open fold below what is read, and a first line in t25's gap above it.
  expect(await page.evaluate(({ id, before }) => new Promise((resolve) => {
    const d = window.agentBridgeDemo;
    const ago = (m) => new Date(Date.now() - m * 60000).toISOString();
    const sc = document.querySelector('.session-view[data-id="gapped"] .stream-scroll');
    const view = sc.getBoundingClientRect().top;
    const read = [...sc.querySelector('.history').children].find((n) => n.getClientRects().length && n.getBoundingClientRect().bottom > view);
    const at = read.getBoundingClientRect().top;
    const q = sc.querySelector('.question-slot .question');
    const was = q.querySelector('.choice').getBoundingClientRect().top;
    const late = [...before, { id: 'f3', name: 'f3 run', status: 'idle', outcome: 'done', startedAt: 13, endedAt: 12 }, { id: 'up', name: 'up run', status: 'idle', outcome: 'done', startedAt: 45, endedAt: 44 }];
    d.upsert({ ...d.host.get(id), subagents: late.map((a) => ({ kind: 'background', shells: 0, ...a, startedAt: ago(a.startedAt), endedAt: ago(a.endedAt) })) });
    const tick = () => {
      if (!sc.querySelector('.history > [data-turn="t25"] + .delegate-events li.delegate-event')) { requestAnimationFrame(tick); return; }
      const c = q.querySelector('.choice');
      const r = c.getBoundingClientRect();
      const below = read.compareDocumentPosition(sc.querySelector('.history > [data-turn="t25"]')) & Node.DOCUMENT_POSITION_PRECEDING;
      const grown = sc.querySelectorAll('.history > [data-turn="t28"] + .delegate-events .delegate-fold-lines li.delegate-event').length;
      const kept = Math.abs(read.getBoundingClientRect().top - at) < 2;
      const moved = r.top - was > 1;
      c.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, detail: 1, clientX: r.left + 2, clientY: r.top + 2 }));
      resolve({ above: !!below, grown, kept, moved, guarded: q.hasAttribute('data-arriving'), answers: d.host.answerLog.length });
    };
    tick();
  }), { id: ID, before })).toEqual({ above: true, grown: 3, kept: true, moved: true, guarded: true, answers: 0 });
  await page.waitForTimeout(300);
  expect(await page.evaluate(() => window.agentBridgeDemo.host.answerLog.length), 'the click on the moved answer is not taken').toBe(0);
});