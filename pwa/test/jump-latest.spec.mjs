// "Jump to latest" (ui.md §6.4 H3, H3a, #1720): a pill above the reply box, more than a screen up, that counts what
// arrived, says so of a question, and scrolls smoothly to the end. In no layout: a wheel moves exactly as far as it says (#4243).
import { test, expect } from '@playwright/test';
import { open } from './nav.mjs';

const ID = 'jump-latest';
const N = 12; // turns; only the latest few are drawn at first, and they are tall enough that nothing loads above the reader
const later = (ms = 1000) => new Date(Date.now() + ms).toISOString();

const turn = (i) => ({
  id: `${ID}-${i}`, at: new Date(Date.UTC(2026, 0, 1, 0, i)).toISOString(),
  prompt: { text: `Prompt ${i}`, from: 'person' },
  parts: [{ kind: 'response', text: `Reply ${i}.\n\n${'A paragraph of the answer, long enough to take a line or two.\n\n'.repeat(40)}` }],
  partsMore: 0, truncated: false, unreadable: false,
});

async function session(page, preload = true, count = N) {
  await page.goto('?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  await page.evaluate(({ ID, turns }) => {
    const demo = window.agentBridgeDemo;
    const latest = turns.at(-1);
    demo.host.historyTurns.set(ID, turns);
    demo.upsert({
      id: ID, agent: 'copilot', title: 'Jump to latest fixture', status: 'idle',
      startedAt: turns[0].at, updatedAt: latest.at, statusSince: latest.at,
      activity: { turn: latest.id, responseTurn: latest.id, turnCount: turns.length, userMessage: latest.prompt.text, response: latest.parts[0].text },
    });
  }, { ID, turns: Array.from({ length: count }, (_, i) => turn(i + 1)) });
  const v = await open(page, ID);
  await expect(v.locator('.history-turn').nth(2)).toBeVisible();
  if (!preload) { await settle(v); return v; }
  // Older history loads (by a wheel) as the reader nears the top and moves the view: load it first.
  for (let i = 0; i < 3; i += 1) { await wheel(page, v, -100000); await page.waitForTimeout(600); }
  await wheel(page, v, 100000);
  await expect.poll(() => gap(v)).toBeLessThan(4);
  await settle(v);
  return v;
}

// A turn arrives: the host's history gains it and the session's latest turn is it.
const arrive = (page, n) => page.evaluate(({ ID, t }) => {
  const demo = window.agentBridgeDemo;
  const turns = demo.host.historyTurns.get(ID);
  turns.push(t);
  const s = demo.host.get(ID);
  demo.upsert({ ...s, updatedAt: new Date(Date.now() + 1000).toISOString(), activity: { ...s.activity, turn: t.id, responseTurn: t.id, turnCount: turns.length, userMessage: t.prompt.text, response: t.parts[0].text } });
}, { ID, t: turn(n) });

const choices = { id: 'q-jump', kind: 'form', message: 'Which?', askedAt: later(60_000), fields: [{ name: 'answer', type: 'choice', required: true, options: [{ value: 'a', label: 'First' }] }] };

const pane = (v) => v.locator('.stream-scroll');
const pill = (v) => v.locator('.jump-latest');
const top = (v) => pane(v).evaluate((el) => el.scrollTop);
const gap = (v) => pane(v).evaluate((el) => el.scrollHeight - el.clientHeight - el.scrollTop);
const client = (v) => pane(v).evaluate((el) => el.clientHeight);

// The conversation not moving.
const settle = (v) => pane(v).evaluate((sc) => new Promise((resolve) => {
  let at = sc.scrollTop;
  let still = 0;
  const tick = () => { still = sc.scrollTop === at ? still + 1 : 0; at = sc.scrollTop; if (still >= 15) { resolve(); } else { requestAnimationFrame(tick); } };
  requestAnimationFrame(tick);
}));

const recordScrolls = (v) => pane(v).evaluate((el) => {
  const scrollTo = el.scrollTo.bind(el);
  window.__scrolls = [];
  el.scrollTo = (o) => { window.__scrolls.push(o); return scrollTo(o); };
});

// A person's wheel over the conversation.
async function wheel(page, v, dy) {
  const box = await pane(v).boundingBox();
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.wheel(0, dy);
  await settle(v);
}

// Installed on an iPhone or iPad (platform ios, standalone) the reply area lies over the conversation's foot at every width.
const INSTALLED = [['installed, 852 x 393', { width: 852, height: 393 }], ['installed, 852 x 600', { width: 852, height: 600 }], ['installed, 1024 x 768', { width: 1024, height: 768 }]];
for (const [name, viewport] of [['on a phone', { width: 390, height: 844 }], ['from 760 px up', { width: 1280, height: 800 }], ...INSTALLED]) {
  test.describe(name, () => {
    test.use({ viewport, hasTouch: name === 'on a phone' });
    test.beforeEach(async ({ page }) => {
      if (!name.startsWith('installed')) { return; }
      await page.addInitScript(() => Object.defineProperties(navigator, { standalone: { value: true }, userAgentData: { value: null }, userAgent: { value: 'iPhone' } }));
    });

    test('it shows only more than a screen above the end, above the reply box, a 44 px target, in no layout', async ({ page }) => {
      const v = await session(page);
      await expect(pill(v)).toBeHidden();
      const screen = await client(v);
      await wheel(page, v, -Math.round(screen / 2));
      await expect(pill(v)).toBeHidden();
      await wheel(page, v, -Math.round(screen * 1.5));
      await expect(v.getByRole('button', { name: 'Jump to latest' })).toBeVisible();
      expect(await client(v), 'the pill takes no room from the conversation').toBe(screen);
      const p = await pill(v).boundingBox();
      const at = await pane(v).boundingBox();
      expect(p.height, 'a 44 px touch target').toBeGreaterThanOrEqual(44);
      expect(Math.abs(p.x + p.width / 2 - (at.x + at.width / 2))).toBeLessThan(2);
      // Above the reply area, and what is under its own centre (not hidden behind it: unseen and untappable).
      const above = () => pill(v).evaluate((el) => {
        const r = el.getBoundingClientRect();
        return [r.bottom <= el.closest('.conversation').querySelector('.reply-slot').getBoundingClientRect().top + 1, el.contains(document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2))];
      });
      expect(await above()).toEqual([true, true]);
      // A reply area of another height (a six-line draft): the pill follows it, with no offset fixed in the stylesheet.
      await v.locator('form.reply').getByRole('textbox', { name: 'Reply' }).fill(Array(6).fill('draft').join(String.fromCharCode(10)));
      await expect.poll(above).toEqual([true, true]);
      // A wheel over the pill is a wheel over the conversation behind it.
      const q = await pill(v).boundingBox();
      await page.mouse.move(q.x + q.width / 2, q.y + q.height / 2);
      const before = await top(v);
      await page.mouse.wheel(0, -120);
      await settle(v);
      expect(before - (await top(v))).toBe(120);
      const position = await top(v);
      for (const extra of [{ ctrlKey: true }, { deltaX: 240 }]) {
        expect(await pill(v).evaluate((el, extra) => el.dispatchEvent(new WheelEvent('wheel', { deltaY: 120, cancelable: true, ...extra })), extra)).toBe(true);
      }
      expect(await top(v)).toBe(position);
    });

    test('an existing question swaps indicators across the threshold without resizing or moving the conversation', async ({ page }) => {
      const v = await session(page);
      await page.evaluate(({ ID, q, until }) => {
        const d = window.agentBridgeDemo;
        d.upsert({ ...d.host.get(ID), status: 'waiting', statusSince: until, updatedAt: until, question: q });
      }, { ID, q: choices, until: later() });
      await wheel(page, v, 100000);
      const screen = await client(v);
      await wheel(page, v, -Math.round(screen * 0.9));
      await expect(v.locator('.question-waiting')).toBeVisible();
      await expect(pill(v)).toBeHidden();
      expect(await client(v)).toBe(screen);
      for (const dy of [-Math.round(screen * 0.2), Math.round(screen * 0.2)]) {
        const before = await top(v);
        await wheel(page, v, dy);
        await expect(pill(v))[dy < 0 ? 'toBeVisible' : 'toBeHidden']();
        await expect(v.locator('.question-waiting'))[dy < 0 ? 'toBeHidden' : 'toBeVisible']();
        expect(await client(v), 'swapping the indicators takes no transcript space').toBe(screen);
        expect((await top(v)) - before).toBe(dy);
      }
    });

    for (const reducedMotion of ['no-preference', 'reduce']) test(`a message or a question arriving meanwhile is counted or said, without moving the view; choosing the pill scrolls to the end and guards an existing question (${reducedMotion})`, async ({ page }) => {
      await page.emulateMedia({ reducedMotion });
      const v = await session(page);
      await wheel(page, v, -Math.round((await client(v)) * 3));
      const at = await top(v);
      await arrive(page, N + 1);
      await expect(pill(v)).toHaveText('1 new · Jump to latest');
      await arrive(page, N + 2);
      await expect(pill(v)).toHaveText('2 new · Jump to latest');
      await page.evaluate(({ ID, q, until }) => {
        const d = window.agentBridgeDemo;
        d.upsert({ ...d.host.get(ID), status: 'waiting', statusSince: until, updatedAt: until, question: q });
      }, { ID, q: choices, until: later() });
      await expect(pill(v)).toHaveText('Question · Jump to latest');
      await expect(v.locator('.question-waiting'), 'one pill, not two').toBeHidden();
      expect(await top(v), 'nothing moved under the reader').toBe(at);
      await recordScrolls(v); // the call is what is seen: headless Chromium does not animate a smooth scroll
      await pill(v).click();
      await expect.poll(() => gap(v)).toBeLessThan(4);
      await expect(pane(v).getByText(`Reply ${N + 2}.`)).toBeVisible();
      await expect(v.locator('.question-slot .answer')).toBeVisible();
      await expect(pill(v)).toBeHidden();
      expect(await page.evaluate(() => window.__scrolls)).toMatchObject([{ behavior: reducedMotion === 'reduce' ? 'auto' : 'smooth' }]);
      await expect(v.locator('.question-slot .question[data-arriving]')).toHaveCount(0);
      await wheel(page, v, -Math.round((await client(v)) * 3));
      await page.waitForTimeout(1100);
      expect(await pill(v).evaluate((el) => new Promise((resolve) => {
        el.click();
        requestAnimationFrame(() => {
          const q = el.closest('.conversation').querySelector('.question-slot .question');
          q.querySelector('.choice').dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, detail: 1 }));
          resolve({ guarded: q.hasAttribute('data-arriving'), answers: window.agentBridgeDemo.host.answerLog.length });
        });
      }))).toEqual({ guarded: true, answers: 0 });
      await expect(v.locator('.question-slot .question[data-arriving]')).toHaveCount(0);
      await v.locator('.question-slot .choice').evaluate((el) => el.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, detail: 1 })));
      await expect.poll(() => page.evaluate(() => window.agentBridgeDemo.host.answerLog.length)).toBe(1);
    });

    for (const input of ['wheel', 'touch']) test(`a ${input} over the pill scrolls and loads older history after a quiet interval`, async ({ page }) => {
      const v = await session(page, false, N * 3);
      await wheel(page, v, -Math.round((await client(v)) * 3));
      await expect(pill(v)).toBeVisible();
      const before = await v.locator('.history-turn').count();
      await page.waitForTimeout(1100);
      const preserved = await pill(v).evaluate((el, input) => {
        if (input === 'wheel') { el.dispatchEvent(new WheelEvent('wheel', { deltaY: -100000, bubbles: true, cancelable: true })); return []; }
        const sc = el.closest('.conversation').querySelector('.stream-scroll');
        const native = [];
        const gesture = (type, points) => el.dispatchEvent(Object.assign(new Event(type, { bubbles: true, cancelable: true }), { touches: points.map(([clientX, clientY]) => ({ clientX, clientY })) }));
        for (const events of [
          [['touchstart', [[100, 100]]], ['touchmove', [[102, 103]]], ['touchend', []]],
          [['touchstart', [[100, 100]]], ['touchmove', [[120, 101]]], ['touchmove', [[120, 200]]], ['touchend', []]],
          [['touchstart', [[100, 100], [200, 100]]], ['touchmove', [[100, 200]]]],
          [['touchstart', [[100, 100]]], ['touchmove', [[100, 200], [200, 200]]], ['touchmove', [[100, 300]]]],
          [['touchstart', [[100, 100]]], ['touchend', []], ['touchmove', [[100, 200]]]],
          [['touchstart', [[100, 100]]], ['touchcancel', []], ['touchmove', [[100, 200]]]],
        ]) {
          const at = sc.scrollTop;
          native.push(events.every(([type, points]) => gesture(type, points)) && sc.scrollTop === at);
        }
        const touch = (type, y) => el.dispatchEvent(Object.assign(new Event(type, { bubbles: true, cancelable: true }), { touches: type === 'touchend' ? [] : [{ clientX: 100, clientY: y }] }));
        touch('touchstart', 100); touch('touchmove', 100000); touch('touchend', 100000);
        return native;
      }, input);
      expect(preserved, 'taps, horizontal and multiple touches stay native; end and cancel reset the pan').toEqual(input === 'touch' ? Array(6).fill(true) : []);
      await expect.poll(() => v.locator('.history-turn').count()).toBeGreaterThan(before);
    });

    test('a wheel moves the conversation exactly as far as it says, the pill appearing or not (#4243)', async ({ page }) => {
      const v = await session(page);
      const box = await pane(v).boundingBox();
      await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
      const shown = [];
      // Eight steps up: past the pill's threshold, short of the top (where older history draws above and moves the view).
      for (const dy of [...Array(8).fill(-120), ...Array(8).fill(120)]) {
        const before = await top(v);
        await page.mouse.wheel(0, dy);
        await settle(v);
        expect((await top(v)) - before).toBe(dy);
        shown.push(await pill(v).isVisible());
      }
      expect(shown.includes(true) && shown.includes(false), 'it came and went during the run').toBe(true);
    });
  });
}
