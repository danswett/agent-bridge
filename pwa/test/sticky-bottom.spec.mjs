import { test, expect } from '@playwright/test';
import { open, motionsDone } from './nav.mjs';
import { loadEarlierTo } from './history-fixture.mjs';

const ID = '8c4e1f20-5a7b-4d3c-9e61-0b2f7d9a1c35';
const paragraphs = (turn, lines) => Array.from({ length: lines }, (_, i) => `Turn ${turn}, paragraph ${i + 1} of the streaming reply.`).join('\n\n');

test.use({
  viewport: { width: 390, height: 844 },
  deviceScaleFactor: 1,
  // Mobile WebKit rejects wheel input; keep the phone viewport and standalone page.
  isMobile: false,
  hasTouch: true,
  reducedMotion: 'reduce',
  userAgent: 'Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1',
});

async function send(page, turn, lines, kind = null, prompt = `Message ${turn}`) {
  await page.evaluate(({ id, turn, response, kind, prompt }) => {
    const d = window.agentBridgeDemo;
    const s = d.host.get(id);
    if (kind === 'notification') {
      d.upsert({ ...s, activity: { ...s.activity, notice: {
        id: `${id}-turn-${turn}`, at: new Date().toISOString(), kind,
        prompt: { text: `Message ${turn}`, from: 'notification' },
        parts: [{ id: `${id}-reply-${turn}`, kind: 'response', text: response }],
        partsMore: 0, truncated: false, unreadable: false,
      } } });
      return;
    }
    d.upsert({
      ...s, status: 'working', question: null, updatedAt: new Date().toISOString(),
      activity: {
        ...s.activity, turnCount: turn, turn: `${id}-turn-${turn}`, responseTurn: `${id}-turn-${turn}`, kind,
        userMessageFrom: kind === 'scheduled' ? 'schedule' : 'person',
        userMessage: prompt, response, reasoning: null, currentTool: null,
        own: undefined, source: undefined,
      },
    });
  }, { id: ID, turn, response: paragraphs(turn, lines), kind, prompt });
}

async function shows(page, turn, lines) {
  await expect(page.locator(`.session-view[data-id="${ID}"] .stream-scroll`)).toContainText(lines ? `Turn ${turn}, paragraph ${lines} of the streaming reply.` : `Message ${turn}`);
  await motionsDone(page);
}

async function say(page, turn, lines, kind = null) {
  await send(page, turn, lines, kind);
  await shows(page, turn, lines);
}

const gap = (pane) => pane.evaluate((el) => el.scrollHeight - el.clientHeight - el.scrollTop);

async function wheel(page, pane, delta) {
  const box = await pane.boundingBox();
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.wheel(0, delta);
  // A resting mouse must not be mistaken for a request to stop following.
  await page.mouse.move(1, 1);
}

async function start(page) {
  await page.addInitScript(() => { Object.defineProperty(navigator, 'standalone', { value: true }); });
  await page.goto('?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  // Sent before the session is opened: its reply is drawn as the view opens.
  await send(page, 12, 30);
  const v = await open(page, ID);
  await shows(page, 12, 30);
  const pane = v.locator('.stream-scroll');
  await loadEarlierTo(pane, 11);
  await expect(pane.locator('.history-turn')).toHaveCount(11);
  await expect.poll(() => pane.evaluate((el) => el.scrollHeight - el.clientHeight)).toBeGreaterThan(400);
  // Opening at the bottom belongs to #1646; this slice starts with the person's wheel input.
  await wheel(page, pane, 100000);
  await expect.poll(() => gap(pane)).toBeLessThan(4);
  await motionsDone(page);
  return pane;
}

const position = (pane) => pane.evaluate((el) => {
  const box = el.getBoundingClientRect();
  const row = [...el.querySelectorAll('.history-reply p, .response p')].find((p) => {
    const r = p.getBoundingClientRect();
    return r.height > 0 && r.bottom > box.top && r.top < box.bottom;
  });
  if (!row) { throw new Error('No visible reply paragraph in the conversation'); }
  return { top: el.scrollTop, text: row.textContent, y: row.getBoundingClientRect().top - box.top };
});

async function scrollUp(page, pane) {
  const before = await pane.evaluate((el) => el.scrollTop);
  await wheel(page, pane, -40);
  await expect.poll(() => pane.evaluate((el) => el.scrollTop)).toBe(before - 40);
  await motionsDone(page);
  return position(pane);
}

test('a reader 40 px above the bottom stays on the same pixel and paragraph as rows arrive and the last row grows', async ({ page }) => {
  const pane = await start(page);
  const held = await scrollUp(page, pane);
  for (const [turn, lines] of [[13, 30], [13, 45], [14, 30], [14, 50]]) {
    await say(page, turn, lines);
    expect(await position(pane)).toEqual(held);
  }
});

test('a live turn at the bottom is followed all the way to its end (#1705)', async ({ page }) => {
  const pane = await start(page);
  for (const lines of [40, 55, 70, 90]) {
    await say(page, 12, lines);
    await expect.poll(() => gap(pane)).toBeLessThan(4);
  }
});

test('wheel input back to the bottom re-engages following for new rows and streaming growth', async ({ page }) => {
  const pane = await start(page);
  await scrollUp(page, pane);
  await wheel(page, pane, 100000);
  await expect.poll(() => gap(pane)).toBeLessThan(4);
  for (const [turn, lines] of [[13, 30], [13, 45], [14, 30]]) {
    await say(page, turn, lines);
    await expect.poll(() => gap(pane)).toBeLessThan(4);
  }
});

test('new reply turns keep the reader in place and jump to the first unread answer, not the latest notification', async ({ page }) => {
  const pane = await start(page);
  const held = await scrollUp(page, pane);
  const v = page.locator(`.session-view[data-id="${ID}"]`);
  const jump = v.getByRole('button', { name: /new · Jump to first unread/ });
  await say(page, 13, 0);
  await expect(jump).toHaveCount(0);
  await say(page, 13, 30);
  await expect(jump).toHaveText('1 new · Jump to first unread');
  await say(page, 14, 30, 'scheduled');
  await say(page, 15, 30, 'notification');
  await say(page, 15, 40, 'notification');
  await expect(jump).toHaveText('3 new · Jump to first unread');
  expect(await position(pane)).toEqual(held);
  const first = pane.locator(`.history-turn[data-turn="${ID}-turn-13"]`);
  await expect(first).toHaveAttribute('data-first-unread', '');
  await expect(pane.locator('[data-first-unread]')).toHaveCount(1);
  await expect(jump).toBeVisible();
  expect((await jump.boundingBox()).height).toBeGreaterThanOrEqual(44);
  await jump.click();
  await expect.poll(() => first.evaluate((el) => {
    const pane = el.closest('.stream-scroll').getBoundingClientRect();
    const reply = el.querySelector('.history-reply').getBoundingClientRect();
    return reply.bottom > pane.top && reply.top < pane.bottom;
  })).toBe(true);
  expect(await gap(pane)).toBeGreaterThan(844);
  await wheel(page, pane, 100000);
  await expect.poll(() => gap(pane)).toBeLessThan(4);
  await expect(jump).toHaveCount(0);
  await expect(pane.locator('[data-first-unread]')).toHaveCount(0);
});

test('the jump shows the first unread answer even when its prompt is taller than the conversation (#9101 review)', async ({ page }) => {
  const pane = await start(page);
  await scrollUp(page, pane);
  const v = page.locator(`.session-view[data-id="${ID}"]`);
  const prompt = Array.from({ length: 80 }, (_, i) => `Prompt line ${i + 1}.`).join('\n\n');
  await send(page, 13, 30, null, prompt);
  const jump = v.getByRole('button', { name: '1 new · Jump to first unread' });
  await expect(jump).toBeVisible();
  const first = pane.locator(`.history-turn[data-turn="${ID}-turn-13"]`);
  await expect(first).toHaveAttribute('data-first-unread', '');
  await jump.click();
  await expect.poll(() => first.evaluate((el) => {
    const pane = el.closest('.stream-scroll').getBoundingClientRect();
    const reply = el.querySelector('.history-reply').getBoundingClientRect();
    return reply.top >= pane.top - 1 && reply.top < pane.bottom;
  })).toBe(true);
});

test('a carried notification alone marks its reply unread without changing the owner turn or reading position', async ({ page }) => {
  const pane = await start(page);
  const held = await scrollUp(page, pane);
  await say(page, 13, 30, 'notification');
  await say(page, 13, 40, 'notification');
  const v = page.locator(`.session-view[data-id="${ID}"]`);
  const jump = v.getByRole('button', { name: '1 new · Jump to first unread' });
  await expect(jump).toBeVisible();
  await expect(pane.locator('[data-first-unread]')).toHaveAttribute('data-turn', `${ID}-turn-13`);
  expect(await position(pane)).toEqual(held);
});

for (const automatic of ['scheduled', 'notification']) {
  test(`an owner reply that arrives with a ${automatic} reply in one snapshot is announced as a new reply`, async ({ page }) => {
    await page.goto('?demo=1&static=1');
    await page.waitForSelector('html[data-demo-ready]');
    const text = await page.evaluate(async (automatic) => {
      const { ScrollFollow } = await import(new URL('js/ui/scroll-follow.js', location.href));
      const pane = document.createElement('div');
      pane.style.cssText = 'height: 200px; overflow: auto';
      document.body.append(pane);
      const at = new Date().toISOString();
      const turn = (n, from, kind = null) => ({
        id: `t${n}`, at, kind, prompt: { text: `Message ${n}`, from },
        parts: [{ id: `r${n}`, kind: 'response', at, text: `Reply ${n}` }], partsMore: 0, truncated: false, unreadable: false,
      });
      const follow = new ScrollFollow(pane, { canDefer: () => true });
      follow.display({ activity: { turn: 't1' } });
      follow.snapshot({ turns: [turn(1, 'person')] });
      follow.following = false;
      follow.display({ activity: { turn: 't3' } });
      follow.snapshot({ turns: [turn(1, 'person'), turn(2, 'person'), turn(3, automatic === 'scheduled' ? 'schedule' : 'notification', automatic)] });
      const line = document.querySelector('.conversation-unread-announce');
      const first = line.textContent;
      await new Promise((r) => setTimeout(r, 300));
      const announced = line.textContent;
      follow.dispose();
      return [first, announced];
    }, automatic);
    // #9101 review (r4998171396): filled as it is inserted, a live region's first words can go unsaid.
    expect(text).toEqual(['', 'New reply. 2 new replies.']);
  });
}

// #9101 review (HPq2g): an automatic reply in the next snapshot, before the first words are said, keeps the owner's.
test('an owner reply followed within 100 ms by a scheduled reply in another snapshot is announced as a new reply', async ({ page }) => {
  await page.goto('?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  const announced = await page.evaluate(async () => {
    const { ScrollFollow } = await import(new URL('js/ui/scroll-follow.js', location.href));
    const pane = document.createElement('div');
    pane.style.cssText = 'height: 200px; overflow: auto';
    document.body.append(pane);
    const at = new Date().toISOString();
    const turn = (n, from, kind = null) => ({
      id: `t${n}`, at, kind, prompt: { text: `Message ${n}`, from },
      parts: [{ id: `r${n}`, kind: 'response', at, text: `Reply ${n}` }], partsMore: 0, truncated: false, unreadable: false,
    });
    const follow = new ScrollFollow(pane, { canDefer: () => true });
    follow.display({ activity: { turn: 't1' } });
    follow.snapshot({ turns: [turn(1, 'person')] });
    follow.following = false;
    follow.display({ activity: { turn: 't2' } });
    follow.snapshot({ turns: [turn(1, 'person'), turn(2, 'person')] });
    follow.display({ activity: { turn: 't3' } });
    follow.snapshot({ turns: [turn(1, 'person'), turn(2, 'person'), turn(3, 'schedule', 'scheduled')] });
    await new Promise((r) => setTimeout(r, 300));
    const text = document.querySelector('.conversation-unread-announce').textContent;
    follow.dispose();
    return text;
  });
  expect(announced).toBe('New reply. 2 new replies.');
});

const overlaps = (a, b) => a.x < b.x + b.width && b.x < a.x + a.width && a.y < b.y + b.height && b.y < a.y + a.height;

const ask = (page) => page.evaluate((id) => {
  const d = window.agentBridgeDemo;
  const until = new Date(Date.now() + 1000).toISOString();
  d.upsert({ ...d.host.get(id), status: 'waiting', statusSince: until, updatedAt: until, question: {
    id: 'q-unread', kind: 'form', message: 'Which?', askedAt: until,
    fields: [{ name: 'answer', type: 'choice', required: true, options: ['First', 'Second', 'Third'].map((label) => ({ value: label, label })) }],
  } });
}, ID);

// #9101 review (app.css): the unread button and Question waiting share the conversation's foot, at every width.
async function stacksAboveWaiting(page) {
  const pane = await start(page);
  await scrollUp(page, pane);
  await say(page, 13, 30);
  await ask(page);
  const v = page.locator(`.session-view[data-id="${ID}"]`);
  const jump = v.getByRole('button', { name: '1 new · Jump to first unread' });
  const waiting = v.locator('.question-waiting');
  await expect(jump).toBeVisible();
  // Within a screen of the end, the question still out of sight: Question waiting, not Jump to latest.
  await wheel(page, pane, await pane.evaluate((el) => Math.round(el.scrollHeight - el.clientHeight - el.scrollTop - el.clientHeight * 0.9)));
  await motionsDone(page);
  await expect(waiting).toBeVisible();
  await expect(v.locator('.jump-latest')).toBeHidden();
  await expect(jump).toBeVisible();
  await motionsDone(page);
  expect(overlaps(await jump.boundingBox(), await waiting.boundingBox())).toBe(false);
}

// #9101 review (app.css): scrolled near a question's choices, the unread button must not lie over them.
async function clearOfQuestion(page) {
  const pane = await start(page);
  await scrollUp(page, pane);
  await say(page, 13, 30);
  await ask(page);
  const v = page.locator(`.session-view[data-id="${ID}"]`);
  const jump = v.getByRole('button', { name: '1 new · Jump to first unread' });
  await expect(jump).toBeVisible();
  await motionsDone(page);
  const at = await jump.boundingBox();
  const choice = await v.locator('.question-slot .choice').first().boundingBox();
  await wheel(page, pane, Math.round(choice.y + choice.height / 2 - (at.y + at.height / 2)));
  await motionsDone(page);
  expect(await gap(pane), 'still short of the end, so the reply stays unread').toBeGreaterThan(4);
  await expect(v.locator('.jump-latest')).toBeHidden();
  await expect(jump).toHaveCount(1);
  const covered = await jump.evaluate((el) => {
    if (getComputedStyle(el).visibility === 'hidden') { return []; }
    const r = el.getBoundingClientRect();
    return [...el.closest('.conversation').querySelectorAll('.question-slot :is(button, input, select, label, summary, a, textarea)')]
      .map((c) => c.getBoundingClientRect())
      .filter((c) => c.width && c.height && c.left < r.right && c.right > r.left && c.top < r.bottom && c.bottom > r.top)
      .map((c) => [c.top, c.bottom]);
  });
  expect(covered, 'no question control under the unread button').toEqual([]);
}

test('the unread button stacks above Question waiting on a phone', async ({ page }) => { await stacksAboveWaiting(page); });
test('the unread button keeps clear of a question\'s controls on a phone', async ({ page }) => { await clearOfQuestion(page); });

// #9101 review (scroll-follow.js): a carried notice drawn without a reply while following gets its first reply after the scroll back.
test('a carried notice that gets its first reply after the reader scrolls back is unread, in place', async ({ page, browserName }) => {
  // Quarantined on webkit until #9552 (P1, APPUI) fixes carried-notice unread-in-place on Safari.
  test.skip(browserName === 'webkit', 'webkit quarantine: #9552');
  const pane = await start(page);
  await say(page, 13, 0, 'notification');
  await expect.poll(() => gap(pane)).toBeLessThan(4);
  const held = await scrollUp(page, pane);
  await say(page, 13, 30, 'notification');
  const v = page.locator(`.session-view[data-id="${ID}"]`);
  await expect(v.getByRole('button', { name: '1 new · Jump to first unread' })).toBeVisible();
  await expect(pane.locator('[data-first-unread]')).toHaveAttribute('data-turn', `${ID}-turn-13`);
  await expect(v.locator('.conversation-unread-announce')).toHaveText('Scheduled run replied. 1 new reply.');
  // Earlier history may be drawn above meanwhile (scroll-anchored): the same paragraph stays at the same pixel.
  const { text, y } = await position(pane);
  expect({ text, y }).toEqual({ text: held.text, y: held.y });
});

// Scrolled more than a screen up with an unread reply, both pills show; neither may cover the other.
async function bothJumps(page) {
  const pane = await start(page);
  await wheel(page, pane, -1200);
  await expect.poll(() => gap(pane)).toBeGreaterThan(1000);
  await motionsDone(page);
  await say(page, 13, 30);
  const v = page.locator(`.session-view[data-id="${ID}"]`);
  const unread = v.getByRole('button', { name: '1 new · Jump to first unread' });
  const latest = v.locator('.jump-latest');
  await expect(unread).toBeVisible();
  await expect(latest).toBeVisible();
  await motionsDone(page);
  const boxes = { unread: await unread.boundingBox(), latest: await latest.boundingBox() };
  expect(overlaps(boxes.unread, boxes.latest)).toBe(false);
}

test('the unread button and Jump to latest do not cover each other on a phone', async ({ page }) => { await bothJumps(page); });

// #9101 review (r4998171365): a carried notice must not freeze the owner's turn while that turn is still live.
test('the held owner turn keeps updating while it is still the live turn after a carried notice', async ({ page }) => {
  await page.goto('?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  const texts = await page.evaluate(async () => {
    const { ScrollFollow } = await import(new URL('js/ui/scroll-follow.js', location.href));
    const pane = document.createElement('div');
    pane.style.cssText = 'height: 200px; overflow: auto';
    document.body.append(pane);
    const at = new Date().toISOString();
    const turn = (id, text, from = 'person') => ({
      id, at, kind: null, prompt: { text: `Message ${id}`, from },
      parts: [{ id: `r-${id}`, kind: 'response', at, text }], partsMore: 0, truncated: false, unreadable: false,
    });
    const follow = new ScrollFollow(pane, { canDefer: () => true });
    follow.display({ activity: { turn: 't1' } });
    follow.snapshot({ turns: [turn('t1', 'Draft')] });
    follow.following = false;
    follow.display({ activity: { turn: 't1' } });
    follow.snapshot({ turns: [turn('t1', 'Draft'), turn('n2', 'Notice', 'notification')] });
    follow.display({ activity: { turn: 't1' } });
    const live = follow.snapshot({ turns: [turn('t1', 'Draft, then more'), turn('n2', 'Notice', 'notification')] });
    follow.display({ activity: { turn: 't3' } });
    const moved = follow.snapshot({ turns: [turn('t1', 'Draft, then more and more'), turn('n2', 'Notice', 'notification'), turn('t3', 'Next')] });
    follow.dispose();
    return [live, moved].map((s) => s.turns.find((t) => t.id === 't1').parts[0].text);
  });
  expect(texts).toEqual(['Draft, then more', 'Draft, then more']);
});

test.describe('on a desktop', () => {
  test.use({
    viewport: { width: 1280, height: 800 }, hasTouch: false,
    userAgent: 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36',
  });

  // #9101 review (r4998171274): from 760 the reply area is in flow under the conversation; the button must stay over the transcript.
  test('the unread button sits over the transcript, not the reply box', async ({ page }) => {
    const pane = await start(page);
    await scrollUp(page, pane);
    await say(page, 13, 30);
    const v = page.locator(`.session-view[data-id="${ID}"]`);
    const jump = v.getByRole('button', { name: '1 new · Jump to first unread' });
    await expect(jump).toBeVisible();
    const box = await jump.boundingBox();
    const scroller = await pane.boundingBox();
    expect(box.y + box.height).toBeLessThanOrEqual(scroller.y + scroller.height);
    const reply = await v.locator('.reply-slot').boundingBox();
    if (reply) { expect(overlaps(box, reply)).toBe(false); }
  });

  test('the unread button and Jump to latest do not cover each other', async ({ page }) => { await bothJumps(page); });
  test('the unread button stacks above Question waiting', async ({ page }) => { await stacksAboveWaiting(page); });
  test('the unread button keeps clear of a question\'s controls', async ({ page }) => { await clearOfQuestion(page); });
});
