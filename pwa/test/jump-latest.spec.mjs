import { test, expect } from '@playwright/test';
import { open } from './nav.mjs';
const ID = 'jump-latest', N = 12;
const later = (ms = 1000) => new Date(Date.now() + ms).toISOString();
const turn = (i) => ({
  id: `${ID}-${i}`, at: new Date(Date.UTC(2026, 0, 1, 0, i)).toISOString(),
  prompt: { text: `Prompt ${i}`, from: 'person' },
  parts: [{ kind: 'response', text: `Reply ${i}.\n\n${'A paragraph of the answer, long enough to take a line or two.\n\n'.repeat(40)}` }],
  partsMore: 0, truncated: false, unreadable: false,
});
const publish = (page, turns, append = false) => page.evaluate(({ ID, turns, append }) => {
  const demo = window.agentBridgeDemo;
  if (append) { turns = [...demo.host.historyTurns.get(ID), ...turns]; }
  const latest = turns.at(-1), previous = demo.host.get(ID);
  demo.host.historyTurns.set(ID, turns);
  demo.upsert({
    id: ID, agent: 'copilot', title: 'Jump to latest fixture', status: 'idle', startedAt: turns[0].at, statusSince: latest.at, ...previous,
    updatedAt: new Date(Date.now() + 1000).toISOString(),
    activity: { ...previous?.activity, turn: latest.id, responseTurn: latest.id, turnCount: turns.length, userMessage: latest.prompt.text, response: latest.parts[0].text },
  });
}, { ID, turns, append });
async function session(page, preload = true, count = N) {
  await page.goto('?demo=1&static=1'); await page.waitForSelector('html[data-demo-ready]');
  await publish(page, Array.from({ length: count }, (_, i) => turn(i + 1)));
  const v = await open(page, ID);
  await expect(v.locator('.history-turn').nth(2)).toBeVisible();
  if (preload) {
    for (let i = 0; i < 3; i += 1) { await wheel(page, v, -100000); await page.waitForTimeout(600); }
    await wheel(page, v, 100000);
    await expect.poll(() => gap(v)).toBeLessThan(4);
  }
  await settle(v);
  return v;
}
const arrive = (page, n) => publish(page, [turn(n)], true);
const choices = { id: 'q-jump', kind: 'form', message: 'Which?', askedAt: later(60_000), fields: [{ name: 'answer', type: 'choice', required: true, options: [{ value: 'a', label: 'First' }] }] };
const ask = (page, q = choices) => page.evaluate(({ ID, q, until }) => {
  const d = window.agentBridgeDemo;
  d.upsert({ ...d.host.get(ID), status: 'waiting', statusSince: until, updatedAt: until, question: q });
}, { ID, q, until: later() });
const pane = (v) => v.locator('.stream-scroll');
const pill = (v) => v.locator('.jump-latest');
const top = (v) => pane(v).evaluate((el) => el.scrollTop);
const gap = (v) => pane(v).evaluate((el) => el.scrollHeight - el.clientHeight - el.scrollTop);
const client = (v) => pane(v).evaluate((el) => el.clientHeight);
const settle = (v) => pane(v).evaluate((sc) => new Promise((resolve) => {
  let at = sc.scrollTop, still = 0;
  const tick = () => { still = sc.scrollTop === at ? still + 1 : 0; at = sc.scrollTop; if (still >= 15) { resolve(); } else { requestAnimationFrame(tick); } };
  requestAnimationFrame(tick);
}));
const recordScrolls = (v, stallSmooth = false) => pane(v).evaluate((el, stallSmooth) => {
  const scrollTo = el.scrollTo.bind(el);
  window.__scrolls = [];
  el.scrollTo = (o) => { window.__scrolls.push(o); if (stallSmooth && o.behavior === 'smooth') { el.scrollTop = (el.scrollTop + o.top) / 2; } else { scrollTo(o); } };
}, stallSmooth);
async function wheel(page, v, dy) {
  await pane(v).hover();
  await page.mouse.wheel(0, dy);
  await settle(v);
}
const emitWheel = (target, options) => target.evaluate((el, options) => el.dispatchEvent(new WheelEvent('wheel', { bubbles: true, cancelable: true, ...options })), options);
async function tracksFoot(target, question = false) {
  const gaps = await target.evaluate(async (button, question) => {
    const root = button.closest('.conversation'), sc = root.querySelector('.stream-scroll'), slot = root.querySelector('.reply-slot'), gaps = [];
    for (const delta of question ? [-40, 80] : [80, -40]) {
      sc.dispatchEvent(new WheelEvent('wheel', { bubbles: true, deltaY: delta })); sc.scrollTop += delta;
      await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)));
      const animations = [slot, button].flatMap((el) => el.getAnimations().filter((a) => ['transform', 'bottom'].includes(a.transitionProperty)));
      for (const progress of [0.5, 1]) {
        for (const a of animations) { a.pause(); a.currentTime = a.effect.getTiming().duration * progress; }
        await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)));
        const r = button.getBoundingClientRect();
        const clear = getComputedStyle(button).visibility !== 'hidden' && [...root.querySelectorAll('.question-slot button, .question-slot input, .question-slot textarea')].every((el) => { const c = el.getBoundingClientRect(); return !c.width || !c.height || c.left >= r.right || c.right <= r.left || c.top >= r.bottom || c.bottom <= r.top; });
        gaps.push([animations.length, slot.getBoundingClientRect().top - r.bottom, clear]);
      }
      for (const a of animations) { a.finish(); }
    }
    return gaps;
  }, question);
  for (const [transitions, gap, clear] of gaps) {
    expect(transitions, `the footer and indicator both animate in each direction: ${JSON.stringify(gaps)}`).toBe(2);
    if (!question) { expect(gap, 'the indicator tracks the reply area during and after unfolding and folding').toBeCloseTo(8, 0); }
    expect(clear, 'spaced answers leave room for a visible indicator clear of every answer').toBe(true);
  }
}
const swipes = (target, sequences) => target.evaluate((el, sequences) => sequences.map((events) => {
  const sc = el.closest('.conversation').querySelector('.stream-scroll');
  const at = sc.scrollTop;
  const accepted = events.map(([type, points]) => el.dispatchEvent(Object.assign(new Event(type, { bubbles: true, cancelable: true }), { touches: points.map(([clientX, clientY]) => ({ clientX, clientY })) }))).every(Boolean);
  return [accepted, sc.scrollTop - at];
}), sequences);
const swipe = (y) => [['touchstart', [[100, 100]]], ['touchmove', [[100, y]]], ['touchend', []]];
const NATIVE_PANS = [
  [['touchstart', [[100, 100]]], ['touchmove', [[102, 103]]], ['touchend', []]],
  [['touchstart', [[100, 100]]], ['touchmove', [[120, 101]]], ['touchmove', [[120, 200]]], ['touchend', []]],
  [['touchstart', [[100, 100], [200, 100]]], ['touchmove', [[100, 200]]]],
  [['touchstart', [[100, 100]]], ['touchmove', [[100, 200], [200, 200]]], ['touchmove', [[100, 300]]]],
  [['touchstart', [[100, 100]]], ['touchend', []], ['touchmove', [[100, 200]]]],
  [['touchstart', [[100, 100]]], ['touchcancel', []], ['touchmove', [[100, 200]]]],
];
const INSTALLED = [['installed, 852 x 393', { width: 852, height: 393 }], ['installed, 852 x 600', { width: 852, height: 600 }], ['installed, 1024 x 768', { width: 1024, height: 768 }]];
test('a destroyed reply box cannot jump when its pending submit resolves', async ({ page }) => {
  await page.goto('?demo=1&static=1');
  expect(await page.evaluate(async () => {
    const { ReplyBox } = await import('/js/ui/reply-view.js');
    const calls = [];
    for (const destroyed of [false, true]) {
      let resolve, sent = 0;
      const service = { watch: () => () => {}, get: () => null, submit: () => new Promise((done) => { resolve = done; }) };
      const box = new ReplyBox({ replying: { service, hostId: 'host', sessionId: 'session' }, onSend: () => { sent++; } });
      box.els.input.value = 'draft'; box.els.form.dispatchEvent(new Event('submit', { cancelable: true }));
      if (destroyed) { box.destroy(); }
      resolve({ request: 'request', answer: { text: 'draft', attachments: [] } }); await Promise.resolve();
      calls.push(sent); if (!destroyed) { box.destroy(); }
    }
    return calls;
  })).toEqual([1, 0]);
});
for (const [name, viewport] of [['on a phone', { width: 390, height: 844 }], ['from 760 px up', { width: 1280, height: 800 }], ...INSTALLED]) {
  test.describe(name, () => {
    test.use({ viewport, hasTouch: name === 'on a phone' });
    test.beforeEach(async ({ page }) => {
      if (!name.startsWith('installed')) { return; }
      await page.addInitScript(() => Object.defineProperties(navigator, { standalone: { value: true }, userAgentData: { value: null }, userAgent: { value: 'iPhone' } }));
    });
    for (const action of ['Enter', 'Send']) test(`${action} returns to latest without submitting a keyboard jump's draft or losing focus`, async ({ page }) => {
      const v = await session(page), reply = v.locator('form.reply'), input = reply.getByRole('textbox', { name: 'Reply' });
      await input.fill('kept draft');
      await wheel(page, v, -Math.round((await client(v)) * 3));
      await expect(pill(v)).toBeVisible();
      if (action === 'Enter') { await pill(v).focus(); await pill(v).press('Enter'); } else {
        await recordScrolls(v, true);
        await reply.getByRole('button', { name: 'Send' }).click();
        await expect(reply).toHaveAttribute('data-reply', 'delivered');
        await input.pressSequentially('next draft');
        await arrive(page, N + 1);
        expect(await page.evaluate(() => window.__scrolls)).toMatchObject([{ behavior: 'auto' }]);
      }
      await expect.poll(() => gap(v)).toBeLessThan(4);
      await expect(pill(v)).toBeHidden();
      if (action === 'Enter') { await expect(pane(v)).toBeFocused(); await expect(input).toHaveValue('kept draft'); }
      expect(await page.evaluate(() => window.agentBridgeDemo.host.replyLog.length)).toBe(action === 'Enter' ? 0 : 1);
    });
    test('it shows only more than a screen above the end, above the reply box, a 44 px target; scroll and resize swaps retain focus', async ({ page }) => {
      const v = await session(page);
      await expect(pill(v)).toBeHidden();
      const screen = await client(v);
      await wheel(page, v, -Math.round(screen / 2));
      await expect(pill(v)).toBeHidden();
      await wheel(page, v, -Math.round(screen * 1.5));
      await expect(v.getByRole('button', { name: 'Jump to latest' })).toBeVisible();
      expect(await client(v), 'the pill takes no room from the conversation').toBe(screen);
      const p = await pill(v).boundingBox(), at = await pane(v).boundingBox();
      expect(p.height, 'a 44 px touch target').toBeGreaterThanOrEqual(44);
      expect(Math.abs(p.x + p.width / 2 - (at.x + at.width / 2))).toBeLessThan(2);
      const above = (target = pill(v)) => target.evaluate((el) => {
        const r = el.getBoundingClientRect();
        return [Math.abs(el.closest('.conversation').querySelector('.reply-slot').getBoundingClientRect().top - r.bottom - 8) < 2, el.contains(document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2))];
      });
      expect(await above()).toEqual([true, true]);
      if (name === 'on a phone') { await tracksFoot(pill(v)); }
      if (name !== 'from 760 px up') { await expect(v).toHaveAttribute('data-foot', 'compact'); }
      await v.locator('form.reply').getByRole('textbox', { name: 'Reply' }).fill(Array(6).fill('draft').join(String.fromCharCode(10)));
      await expect.poll(above).toEqual([true, true]);
      await pill(v).hover();
      const before = await top(v);
      await page.mouse.wheel(0, -120); await settle(v);
      expect(before - (await top(v))).toBe(120);
      const lineAt = await top(v);
      await emitWheel(pill(v), { deltaY: -3, deltaMode: 1 }); await settle(v);
      expect(lineAt - (await top(v)), 'three lines match the floating header').toBe(48);
      const position = await top(v);
      for (const extra of [{ ctrlKey: true }, { deltaX: 240 }]) {
        expect(await emitWheel(pill(v), { deltaY: 120, ...extra })).toBe(true);
      }
      expect(await top(v)).toBe(position);
      await v.locator('form.reply').getByRole('textbox', { name: 'Reply' }).fill('');
      await settle(v);
      await ask(page);
      await wheel(page, v, 100000);
      await pane(v).evaluate((el) => { el.tabIndex = -1; el.focus({ preventScroll: true }); });
      const questionScreen = await client(v);
      await wheel(page, v, -Math.round(questionScreen * 0.9));
      await expect(v.locator('.question-waiting')).toBeVisible();
      await expect.poll(() => above(v.locator('.question-waiting'))).toEqual([true, true]);
      if (name === 'on a phone') { await tracksFoot(v.locator('.question-waiting')); }
      if (name !== 'from 760 px up') { await expect(v).toHaveAttribute('data-foot', 'compact'); }
      await expect(pill(v)).toBeHidden();
      expect(await client(v)).toBe(questionScreen);
      const waitingAt = await top(v);
      await emitWheel(v.locator('.question-waiting'), { deltaY: 3, deltaMode: 1 });
      await swipes(v.locator('.question-waiting'), [swipe(124)]);
      await settle(v);
      expect((await top(v)) - waitingAt, 'wheel and touch pass through the waiting indicator').toBe(24);
      await wheel(page, v, -24);
      for (const dy of [-Math.round(questionScreen * 0.2), Math.round(questionScreen * 0.2), 0]) {
        const resizing = dy === 0;
        if (dy <= 0) { await v.locator('.question-waiting').focus(); }
        const before = await top(v);
        if (resizing) { await page.setViewportSize({ ...viewport, height: viewport.height - Math.round(questionScreen * 0.2) }); } else { await wheel(page, v, dy); }
        await expect(pill(v))[dy <= 0 ? 'toBeVisible' : 'toBeHidden']();
        await expect(v.locator('.question-waiting'))[dy <= 0 ? 'toBeHidden' : 'toBeVisible']();
        if (dy <= 0) { await expect(pane(v)).toBeFocused(); }
        expect(await client(v), 'swapping indicators takes no space beyond the viewport resize').toBe(questionScreen - (resizing ? Math.round(questionScreen * 0.2) : 0));
        expect((await top(v)) - before).toBe(dy);
      }
    });
    test('a tall question keeps its visible answer buttons clear of the pill', async ({ page }) => {
      const v = await session(page), fields = [{ ...choices.fields[0], options: Array.from({ length: 60 }, (_, i) => ({ value: `${i}`, label: `Answer ${i}` })) }];
      await ask(page, { ...choices, fields });
      await wheel(page, v, 100000);
      await pane(v).evaluate((el) => { el.scrollTop = 0; }); await settle(v);
      await expect(pill(v)).toBeVisible();
      const answer = v.locator('.question-slot .choice').nth(30);
      if (name === 'on a phone') {
        await answer.evaluate((el) => {
          const root = el.closest('.conversation'), sc = el.closest('.stream-scroll');
          for (const c of root.querySelectorAll('.choice')) { c.style.marginBottom = '100px'; }
          sc.scrollTop += el.getBoundingClientRect().top - (root.querySelector('.jump-latest').getBoundingClientRect().bottom - el.offsetHeight - 54);
        });
        await wheel(page, v, 80); await tracksFoot(pill(v), true);
        await answer.evaluate((el) => { for (const c of el.closest('.question').querySelectorAll('.choice')) { c.style.marginBottom = ''; } el.closest('.stream-scroll').scrollTop = 0; });
        await settle(v);
      }
      await pill(v).focus();
      await answer.evaluate((el) => {
        const sc = el.closest('.stream-scroll'), r = el.getBoundingClientRect();
        sc.scrollTop += r.top + r.height / 2 - (sc.getBoundingClientRect().top + sc.clientHeight / 2);
      });
      await settle(v);
      await expect(pill(v)).toBeHidden();
      await expect(pane(v)).toBeFocused();
      await expect.poll(() => answer.evaluate((el) => { const r = el.getBoundingClientRect(); return el.contains(document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2)); })).toBe(true);
      await expect(v.locator('.question-slot .question[data-arriving]')).toHaveCount(0);
      await answer.click();
      await expect.poll(() => page.evaluate(() => window.agentBridgeDemo.host.answerLog.length)).toBe(1);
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
      await ask(page);
      await expect(pill(v)).toHaveText('Question · Jump to latest');
      await expect(v.locator('.question-waiting'), 'one pill, not two').toBeHidden();
      expect(await top(v), 'nothing moved under the reader').toBe(at);
      await recordScrolls(v); await pill(v).click(); // headless Chromium does not animate a smooth scroll
      await expect.poll(() => gap(v)).toBeLessThan(4);
      await expect(pane(v).getByText(`Reply ${N + 2}.`)).toBeVisible();
      await expect(v.locator('.question-slot .answer')).toBeVisible();
      await expect(pill(v)).toBeHidden();
      expect(await page.evaluate(() => window.__scrolls)).toMatchObject([{ behavior: reducedMotion === 'reduce' ? 'auto' : 'smooth' }]);
      await expect(v.locator('.question-slot .question[data-arriving]')).toHaveCount(0);
      await wheel(page, v, -Math.round((await client(v)) * 3)); await page.waitForTimeout(1100);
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

    for (const indicator of ['.jump-latest', '.question-waiting']) for (const input of ['wheel', 'touch']) test(`a ${input} over ${indicator} scrolls and loads older history after a quiet interval`, async ({ page }) => {
      const v = await session(page, false, N * 3);
      if (indicator === '.question-waiting') { await ask(page); await wheel(page, v, 100000); }
      await wheel(page, v, -Math.round((await client(v)) * (indicator === '.question-waiting' ? 0.9 : 3)));
      const target = v.locator(indicator);
      await expect(target).toBeVisible();
      const before = await v.locator('.history-turn').count();
      await page.waitForTimeout(1100);
      if (input === 'wheel') { await emitWheel(target, { deltaY: -100000 }); } else {
        expect(await swipes(target, NATIVE_PANS), 'taps, horizontal and multiple touches stay native; end and cancel reset the pan').toEqual(Array(6).fill([true, 0]));
        await swipes(target, [swipe(100000)]);
      }
      await expect.poll(() => v.locator('.history-turn').count()).toBeGreaterThan(before);
    });
  });
}
