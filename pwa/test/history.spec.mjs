// The conversation before the latest exchange (#1285 S2a): a session with turns shows the earlier
// ones read-only above its latest exchange, and opens at the latest.
import { test, expect } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import { motionsDone, open, view } from './nav.mjs';

const GROUPED = 'grouped-turns';
const OWNER_ANSWER = 'The answer to your question stays here. '.repeat(22);
const AUTOMATIC_PROMPT = 'Check the pending work and report what changed.\n'.repeat(8);
const groupedTurns = () => [
  { id: 'owner', kind: 'person', at: '2026-12-05T20:00:00Z', prompt: { from: 'person', text: 'What should I do next?' },
    parts: [{ id: 'owner-1', kind: 'response', text: OWNER_ANSWER }] },
  { id: 'schedule', kind: 'scheduled', at: '2026-12-05T20:00:03Z', prompt: { from: 'schedule', label: '4', text: AUTOMATIC_PROMPT },
    parts: [{ id: 'schedule-1', kind: 'response', text: 'The scheduled run checked the work.' }] },
  { id: 'notice', kind: 'notification', at: '2026-12-05T20:00:08Z', prompt: { from: 'other', text: AUTOMATIC_PROMPT },
    parts: [{ id: 'notice-1', kind: 'response', text: 'The background command finished.' }] },
  { id: 'latest', kind: 'person', at: '2026-12-05T20:00:10Z', prompt: { from: 'person', text: 'Keep all the answers.' },
    parts: [{ id: 'latest-1', kind: 'response', text: 'All four replies are kept.' }] },
];

async function groupedHistory(page) {
  await page.goto('?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  await page.evaluate(({ id, turns }) => {
    const d = window.agentBridgeDemo;
    const t = turns[0];
    d.host.historyTurns.set(id, [t]);
    d.upsert({ id, agent: 'copilot', title: 'Grouped turns', status: 'idle', updatedAt: t.at,
      activity: { turn: t.id, kind: t.kind, responseTurn: t.id, responseId: t.parts[0].id,
        userMessage: t.prompt.text, userMessageFrom: t.prompt.from, response: t.parts[0].text, turnCount: 1 } });
  }, { id: GROUPED, turns: groupedTurns() });
  const v = await open(page, GROUPED);
  await expect(v.locator('.response')).toHaveText(OWNER_ANSWER);
  for (const t of groupedTurns().slice(1)) {
    await page.evaluate(({ id, turn }) => {
      const d = window.agentBridgeDemo;
      d.host.historyTurns.get(id).push(turn);
      const s = d.host.get(id);
      d.upsert({ ...s, updatedAt: turn.at, activity: { ...s.activity, turn: turn.id, kind: turn.kind,
        responseTurn: turn.id, responseId: turn.parts[0].id, response: turn.parts[0].text,
        userMessage: turn.prompt.text, userMessageFrom: turn.prompt.from, userMessageLabel: turn.prompt.label ?? null,
        turnCount: d.host.historyTurns.get(id).length } });
    }, { id: GROUPED, turn: t });
    await expect(v.locator('.response')).toHaveText(t.parts[0].text);
    if (t.kind === 'scheduled' || t.kind === 'notification') {
      const prompt = v.locator('.prompt-origin:not(.history-turn *)');
      await expect(prompt.locator('.prompt-full')).toBeHidden();
      await compactLine(prompt);
    }
  }
  await expect(v.locator('.history-turn')).toHaveCount(3);
  return v;
}

async function compactLine(prompt) {
  const label = await prompt.locator('.prompt-label').boundingBox();
  const toggle = await prompt.locator('.prompt-toggle').boundingBox();
  expect(label.y).toBeLessThan(toggle.y + toggle.height);
  expect(toggle.y).toBeLessThan(label.y + label.height);
  expect(toggle.x).toBeGreaterThanOrEqual(label.x + label.width);
  const preview = await prompt.locator('.prompt-preview').boundingBox();
  expect(preview.y).toBeGreaterThanOrEqual(Math.max(label.y + label.height, toggle.y + toggle.height));
}

test('notification and scheduled prompt headers form a small grouped line without folding or replacing any reply', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  const v = await groupedHistory(page);
  expect(await v.locator('.history-turn').evaluateAll((turns) => turns.map((t) => t.dataset.turn))).toEqual(['owner', 'schedule', 'notice']);
  const replies = v.locator('.history-reply, .response');
  await expect(replies).toHaveText(groupedTurns().map((t) => t.parts[0].text));
  expect(await replies.evaluateAll((nodes) => nodes.every((n) => !n.closest('[hidden], details:not([open])')))).toBe(true);
  const owner = v.locator('[data-turn="owner"]');
  await expect(owner.locator('.history-bubble')).toHaveText('What should I do next?');
  await expect(owner.locator('.prompt-toggle')).toHaveCount(0);
  for (const [id, label, name] of [['schedule', 'Scheduled \u00b7 #4', 'Scheduled 4'], ['notice', 'Notification', 'Notification']]) {
    const turn = v.locator(`[data-turn="${id}"]`);
    const prompt = turn.locator('.prompt-origin');
    await expect(prompt.locator('.prompt-facts')).toHaveText(label);
    await expect(prompt.locator('.prompt-full')).toBeHidden();
    await expect(prompt.getByRole('button', { name: `${name}, Show prompt` })).toHaveAttribute('aria-expanded', 'false');
    await expect(turn.locator('.history-bubble')).toHaveCount(0);
    await compactLine(prompt);
    expect(await turn.locator('.history-reply').evaluate((n) => getComputedStyle(n).fontSize))
      .toBe(await owner.locator('.history-reply').evaluate((n) => getComputedStyle(n).fontSize));
  }
});

test('opening a grouped history prompt survives a reply update while the next prompt stays collapsed', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  const v = await groupedHistory(page);
  const prompt = v.locator('[data-turn="schedule"] .prompt-origin');
  const toggle = prompt.locator('.prompt-toggle');
  await toggle.focus();
  await page.keyboard.press('Enter');
  await expect(toggle).toHaveAccessibleName('Scheduled 4, Hide prompt');
  await expect(prompt.locator('.prompt-full')).toHaveText(AUTOMATIC_PROMPT);
  await page.evaluate(async (id) => {
    const d = window.agentBridgeDemo;
    const turns = d.host.historyTurns.get(id);
    turns[1] = { ...turns[1], parts: [...turns[1].parts, { id: 'schedule-2', kind: 'response', text: 'A second scheduled reply.' }] };
    await d.view.history.open('demo', id);
  }, GROUPED);
  await expect(v.locator('[data-turn="schedule"] .history-reply')).toHaveCount(2);
  await expect(toggle).toBeFocused();
  await expect(toggle).toHaveAttribute('aria-expanded', 'true');
  await expect(prompt.locator('.prompt-full')).toBeVisible();
  await expect(prompt.locator('.prompt-label .msg-time')).toHaveCount(1);
  await expect(v.locator('[data-turn="notice"] .prompt-toggle')).toHaveAttribute('aria-expanded', 'false');
  await toggle.focus();
  await page.keyboard.press(' ');
  await expect(toggle).toHaveAccessibleName('Scheduled 4, Show prompt');
  await expect(toggle).toBeFocused();
  await expect(prompt.locator('.prompt-full')).toBeHidden();
  await expect(v.locator('[data-turn="owner"] .history-reply')).toHaveText(OWNER_ANSWER);
  await toggle.click();
  await page.evaluate(async (id) => {
    const d = window.agentBridgeDemo;
    const turns = d.host.historyTurns.get(id);
    turns[1] = { ...turns[1], prompt: { ...turns[1].prompt, text: 'A changed scheduled prompt.' } };
    await d.view.history.open('demo', id);
  }, GROUPED);
  await expect(prompt.locator('.prompt-preview')).toHaveText('A changed scheduled prompt.');
  await expect(toggle).toHaveAttribute('aria-expanded', 'false');
  await expect(prompt.locator('.prompt-full')).toBeHidden();
  await expect(v.locator('[data-turn="schedule"] .history-reply')).toHaveText(['The scheduled run checked the work.', 'A second scheduled reply.']);
});

for (const colorScheme of ['light', 'dark']) {
  test(`grouped automatic history prompts remain accessible collapsed and open in ${colorScheme}`, async ({ page }) => {
    await page.setViewportSize({ width: 320, height: 844 });
    await page.emulateMedia({ colorScheme, reducedMotion: 'reduce' });
    const v = await groupedHistory(page);
    const scan = async () => {
      await motionsDone(page);
      return (await new AxeBuilder({ page }).include('.session-view:not([hidden]) .history')
        .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22a', 'wcag22aa', 'best-practice']).analyze()).violations;
    };
    expect(await scan()).toEqual([]);
    for (const id of ['schedule', 'notice']) {
      const prompt = v.locator(`[data-turn="${id}"] .prompt-origin`);
      await compactLine(prompt);
      await prompt.locator('.prompt-toggle').click();
      await expect(prompt.locator('.prompt-full')).toHaveText(AUTOMATIC_PROMPT);
      expect(await prompt.evaluate((n) => n.scrollWidth <= n.clientWidth)).toBe(true);
    }
    expect(await scan()).toEqual([]);
  });
}

test('earlier turns are drawn above the latest exchange, which is drawn once', async ({ page }) => {
  await page.goto('?demo=1&static=1&signin=1&name=Desktop#/sessions');
  await page.waitForSelector('html[data-demo-ready]');
  await open(page, 'signin-1');
  const v = view(page, 'signin-1');
  // signin-1 has three turns: two earlier, and the latest the card draws live.
  await expect(v.locator('.history-turn')).toHaveCount(2);
  await expect(v.locator('.history-turn').first()).toContainText('Demo prompt 1');
  await expect(v.getByText('Demo prompt 3')).toHaveCount(0);
  await expect(v.locator('.history-turn textarea')).toHaveCount(0);
  // Read-only: nothing acts on the session; a tool row's toggle only shows or hides its call (#10499).
  await expect(v.locator('.history-turn button:not(.msg-time):not(.history-tool-toggle)')).toHaveCount(0);
  const scroll = v.locator('.stream-scroll');
  await expect.poll(() => scroll.evaluate((el) => el.scrollHeight - el.scrollTop - el.clientHeight)).toBeLessThan(4);
});

test('an earlier prompt an agent sent is collapsed with its title and a preview, and opens on Show prompt', async ({ page }) => {
  await page.goto('?demo=1&static=1&signin=1&name=Desktop#/sessions');
  await page.waitForSelector('html[data-demo-ready]');
  await open(page, 'error-quota');
  const turn = view(page, 'error-quota').locator('.history-turn').first();
  const prompt = turn.locator('.prompt-origin');
  await expect(prompt.locator('.prompt-facts')).toHaveText('Sent by an agent');
  await expect(prompt.locator('.prompt-preview')).toHaveText('Demo prompt 1');
  await expect(prompt.locator('.prompt-full')).toBeHidden();
  await expect(turn.locator('.history-origin-label')).toHaveCount(0);
  const toggle = prompt.getByRole('button', { name: 'Prompt sent by an agent, Show prompt' });
  await expect(toggle).toHaveAttribute('aria-expanded', 'false');
  await toggle.click();
  await expect(prompt.getByRole('button', { name: 'Prompt sent by an agent, Hide prompt' })).toHaveAttribute('aria-expanded', 'true');
  await expect(prompt.locator('.prompt-full')).toHaveText('Demo prompt 1');
  await expect(prompt.locator('.prompt-preview')).toBeHidden();
});

test('verified history uses the host sender, legacy is explicitly unverified, and owner-literal envelopes stay unchanged', async ({ page }) => {
  await page.goto('/?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  const envelope = '[Slipgates \u00b7 from an agent on BUILD-HOST-A \u00b7 session s-9 \u00b7 request r-1 \u00b7 not typed by your user] ';
  const report = Array.from({ length: 40 }, (_, i) => `Line ${i + 1} of the report.`).join('\n');
  const drawn = await page.evaluate(async ({ envelope, report }) => {
    const { turnView } = await import('/js/ui/history-view.js');
    const out = {};
    for (const [name, prompt] of [['agent', { text: envelope + report, from: 'agent', label: 'Verified host sender' }], ['absent', { text: envelope + report }], ['person', { text: envelope + report, from: 'person' }], ['own', { text: 'Please rebase.', from: 'person' }]]) {
      const el = turnView({ id: name, at: null, prompt, parts: [] });
      out[name] = { bubble: !!el.querySelector('.history-bubble'), facts: el.querySelector('.prompt-facts')?.textContent ?? null, full: el.querySelector('.prompt-full')?.textContent ?? null, text: el.querySelector('.history-bubble .plain')?.textContent ?? el.textContent, name: el.querySelector('.prompt-toggle')?.getAttribute('aria-label') };
    }
    return out;
  }, { envelope, report });
  expect(drawn.agent.bubble).toBe(false);
  expect(drawn.agent.facts).toBe('From: Verified host sender');
  expect(drawn.agent.full).toBe(report);
  expect(drawn.absent.bubble).toBe(false);
  expect(drawn.absent.facts).toBe('Unverified sender: s-9 on BUILD-HOST-A');
  expect(drawn.absent.name).toContain('Unverified');
  expect(drawn.absent.full).toBe(envelope + report);
  expect(drawn.person.bubble).toBe(true);
  expect(drawn.person.facts).toBeNull();
  expect(drawn.person.text).toBe(envelope + report);
  expect(drawn.own.bubble).toBe(true);
  expect(drawn.own.facts).toBeNull();
});

test('a drawn history prompt names its sender machine once that name is known, keeping its disclosure open', async ({ page }) => {
  await page.goto('/?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  const id = 'ab'.repeat(16);
  const text = `[Slipgates \u00b7 from an agent on ${id} \u00b7 session s-9 \u00b7 request r-1 \u00b7 not typed by your user] Report.`;
  const drawn = await page.evaluate(async ({ id, text }) => {
    const { HistoryView } = await import('/js/ui/history-view.js');
    const v = new HistoryView();
    document.body.append(v.element);
    const names = new Map();
    v.machineName = (m) => names.get(m) ?? null;
    const turn = { id: 't1', at: null, prompt: { text, from: 'agent', label: `s-9 on ${id}`.slice(0, 64) }, parts: [] };
    const snapshot = (t) => ({ phase: 'ready', turns: [t], complete: true });
    v.render(snapshot(turn));
    const before = v.element.querySelector('.prompt-facts').textContent;
    const toggle = v.element.querySelector('.prompt-toggle');
    toggle.click();
    names.set(id, 'BUILD-HOST-B');
    v.render(snapshot({ ...turn }));
    const after = v.element.querySelector('.prompt-toggle');
    return { before, facts: v.element.querySelector('.prompt-facts').textContent, same: after === toggle, expanded: after.getAttribute('aria-expanded'), name: after.getAttribute('aria-label') };
  }, { id, text });
  expect(drawn.before).toContain(`s-9 on ${id.slice(0, 8)}`);
  expect(drawn.facts).toBe('From: s-9 on BUILD-HOST-B');
  expect(drawn.same).toBe(true);
  expect(drawn.expanded).toBe('true');
  expect(drawn.name).toBe('From: s-9 on BUILD-HOST-B, Hide prompt');
});

// #4581: a turn's replies after a notice the agent woke to (no prompt of its own) stay apart in the live exchange, each
// earlier one ended by its time and a rule under it, where they used to run together.
test('replies in the latest turn are kept apart by a rule with the time each was sent', async ({ page }) => {
  await page.goto('?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  const id = 'apart-replies';
  const replies = ['The watcher is running again.', 'Here is where things stand.'];
  await page.evaluate(({ id, replies }) => {
    const d = window.agentBridgeDemo;
    const parts = replies.map((text, i) => ({ id: `r${i}`, kind: 'response', text, at: `2026-12-05T20:0${i * 5}:00Z` }));
    d.host.historyTurns.set(id, [{ id: 't1', kind: 'person', at: '2026-12-05T19:59:00Z', prompt: { from: 'person', text: 'Watch it.' }, parts }]);
    d.upsert({ id, agent: 'copilot', title: 'Apart replies', status: 'idle', updatedAt: parts[1].at,
      activity: { turn: 't1', kind: 'person', responseTurn: 't1', responseId: 'r1', userMessage: 'Watch it.', response: replies[1], turnCount: 1 } });
  }, { id, replies });
  const v = await open(page, id);
  const breaks = v.locator('.response .reply-break');
  await expect(breaks).toHaveCount(1);
  await expect(breaks.locator('.msg-time time')).toHaveAttribute('datetime', '2026-12-05T20:00:00Z');
  const order = await v.locator('.response').evaluate((r) => [...r.children].map((n) => (n.classList.contains('reply-break') ? '|' : n.textContent)));
  expect(order).toEqual([replies[0], '|', replies[1]]);
  expect(await breaks.evaluate((n) => getComputedStyle(n).borderBottomStyle)).toBe('solid');
});

// #4581 review: a streaming reply redraws the live replies, and an earlier reply's time the person
// has focused (its exact time showing) stays that same button, still focused, with its popover open.
test('a focused earlier reply time keeps its focus and popover while a later reply streams', async ({ page }) => {
  await page.goto('?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  const id = 'streaming-replies';
  const stored = ['The watcher is running again.', 'Here is where things stand.'];
  await page.evaluate(({ id, stored }) => {
    const d = window.agentBridgeDemo;
    const parts = stored.map((text, i) => ({ id: `r${i}`, kind: 'response', text, at: `2026-12-05T20:0${i * 5}:00Z` }));
    d.host.historyTurns.set(id, [{ id: 't1', kind: 'person', at: '2026-12-05T19:59:00Z', prompt: { from: 'person', text: 'Watch it.' }, parts }]);
    d.upsert({ id, agent: 'copilot', title: 'Streaming replies', status: 'running', updatedAt: parts[1].at,
      activity: { turn: 't1', kind: 'person', responseTurn: 't1', responseId: 'r1', userMessage: 'Watch it.', response: stored[1], turnCount: 1 } });
  }, { id, stored });
  const v = await open(page, id);
  const first = v.locator('.response .reply-break').first().locator('.msg-time');
  await expect(v.locator('.response .reply-break')).toHaveCount(1);
  // Focused, not clicked: WebKit, like Safari, does not focus a button on a click.
  await first.focus();
  await expect(first).toBeFocused();
  await expect(page.locator('.msg-time-pop')).toBeVisible();
  await first.evaluate((b) => { window.heldTime = b; });
  for (const response of ['Still', 'Still streaming', 'Still streaming, nearly done.']) {
    await page.evaluate(({ id, response }) => window.agentBridgeDemo.upsert({ id, agent: 'copilot', title: 'Streaming replies', status: 'running',
      updatedAt: '2026-12-05T20:06:00Z', activity: { turn: 't1', kind: 'person', responseTurn: 't1', responseId: 'r2', userMessage: 'Watch it.', response, turnCount: 1 } }), { id, response });
    await page.waitForTimeout(250);
  }
  await expect(v.locator('.response .reply-break')).toHaveCount(2);
  await expect(v.locator('.response')).toContainText('Still streaming, nearly done.');
  expect(await page.evaluate(() => window.heldTime.isConnected && document.activeElement === window.heldTime)).toBe(true);
  await expect(page.locator('.msg-time-pop')).toBeVisible();
});

// #4581 review: replies past the 50 kept drop the oldest, so the rest move up. A rule follows the
// reply whose time it shows, by id, not by place: the focused one keeps its node and its instant.
test('a focused reply time stays with its reply when an older reply is dropped', async ({ page }) => {
  await page.goto('?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  const held = await page.evaluate(async () => {
    const { drawReplies } = await import('/js/ui/history-view.js');
    const div = document.createElement('div');
    document.body.append(div);
    const at = (i) => `2026-12-05T20:0${i}:00Z`;
    const reply = (i) => ({ id: `r${i}`, text: `Reply ${i}`, at: at(i) });
    drawReplies(div, [reply(0), reply(1), reply(2)]);
    const time = (iso) => [...div.querySelectorAll('.reply-break .msg-time')].find((b) => b.dataset.at === iso);
    const before = time(at(1));
    drawReplies(div, [reply(1), reply(2)]);
    const after = time(at(1));
    return { same: before === after, connected: before.isConnected, at: before.dataset.at, rules: div.querySelectorAll('.reply-break').length };
  });
  expect(held).toEqual({ same: true, connected: true, at: '2026-12-05T20:01:00Z', rules: 1 });
});

// #8869: the latest turn holds a question, so the history draws its streaming reply. Each update
// is drawn through the card's pacing (#2736), and a draw still waiting is dropped with the view.
test('the latest question turn\'s streaming reply is paced, and dropped with the view', async ({ page }) => {
  await page.goto('/?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  const drawn = await page.evaluate(async () => {
    const { HistoryView } = await import('/js/ui/history-view.js');
    const c = { now: 0, timers: [], frames: [], ids: 0 };
    const pace = {
      now: () => c.now,
      later: (fn, ms) => { const id = ++c.ids; c.timers.push({ fn, at: c.now + ms, id }); return id; },
      clearLater: (id) => { c.timers = c.timers.filter((t) => t.id !== id); },
      frame: (fn) => { const id = ++c.ids; c.frames.push({ fn, id }); return id; },
      clearFrame: (id) => { c.frames = c.frames.filter((f) => f.id !== id); },
    };
    const advance = (ms) => {
      c.now += ms;
      for (const t of c.timers.filter((x) => x.at <= c.now)) { c.timers.splice(c.timers.indexOf(t), 1); t.fn(); }
      for (const f of c.frames.splice(0)) { f.fn(); }
    };
    const v = new HistoryView({ pace });
    document.body.append(v.element);
    const question = { id: 'q1', kind: 'form', askedAt: '2026-12-05T20:00:00Z', message: 'Which one?', fields: [] };
    const snapshot = (text) => ({ phase: 'ready', complete: true, turns: [{ id: 't1', at: null, prompt: { text: 'go', from: 'person' },
      parts: [{ kind: 'question', question, at: null }, { id: 'r1', kind: 'response', text, at: null }] }] });
    const reply = () => v.element.querySelector('.history-reply')?.textContent ?? null;
    const seen = [];
    v.render(snapshot('one'), 't1');
    seen.push(reply());
    advance(200);
    const host = v.element.querySelector('.history-reply');
    v.render(snapshot('one two'), 't1');
    seen.push(reply());
    advance(30);
    v.render(snapshot('one two three'), 't1');
    seen.push(reply());
    advance(150);
    seen.push(reply());
    const kept = v.element.querySelector('.history-reply') === host;
    advance(200);
    v.render(snapshot('one two three four'), 't1');
    advance(30);
    v.render(snapshot('one two three four five'), 't1');
    v.dispose();
    advance(500);
    seen.push(reply());
    return { seen, kept, waiting: c.timers.length + c.frames.length };
  });
  expect(drawn.seen).toEqual(['one', 'one two', 'one two', 'one two three', 'one two three four']);
  expect(drawn.kept).toBe(true);
  expect(drawn.waiting).toBe(0);
});