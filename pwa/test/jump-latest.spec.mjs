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
const INSTALLED = [['installed, 852 x 393', { width: 852, height: 393 }], ['installed, 852 x 600', { width: 852, height: 600 }], ['installed, 1024 x 768', { width: 1024, height: 768 }]];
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
      await v.locator('form.reply').getByRole('textbox', { name: 'Reply' }).fill(Array(16).fill('draft').join(String.fromCharCode(10)));
      await expect.poll(above).toEqual([true, true]);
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
    test('a draft grown at latest leaves the pill uncovered when it later appears', async ({ page }) => {
      const v = await session(page), input = v.locator('form.reply').getByRole('textbox', { name: 'Reply' });
      await input.fill(Array(16).fill('draft').join(String.fromCharCode(10)));
      await settle(v);
      await expect(pill(v)).toBeHidden();
      await pane(v).evaluate((el) => { el.tabIndex = -1; el.focus({ preventScroll: true }); });
      for (const part of [0.5, 1.5]) {
        await pane(v).evaluate((el, part) => { const dy = -Math.round(el.clientHeight * part); el.dispatchEvent(new WheelEvent('wheel', { bubbles: true, deltaY: dy })); el.scrollTop += dy; }, part);
        await settle(v);
      }
      await expect(pill(v)).toBeVisible();
      await expect.poll(() => pill(v).evaluate((el) => {
        const r = el.getBoundingClientRect();
        return [Math.abs(el.closest('.conversation').querySelector('.reply-slot').getBoundingClientRect().top - r.bottom - 8) < 2, el.contains(document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2))];
      })).toEqual([true, true]);
    });
    if (name === 'on a phone') test('the header moving does not refit the reply box outside an installed phone', async ({ page }) => {
      const v = await session(page), input = v.locator('form.reply').getByRole('textbox', { name: 'Reply' });
      await input.fill(Array(4).fill('draft').join(String.fromCharCode(10)));
      await settle(v);
      const writes = await v.evaluate((view) => new Promise((resolve) => {
        const t = view.querySelector('form.reply textarea'), top = view.querySelector('.session-top');
        let n = 0;
        const watch = new MutationObserver((c) => { n += c.length; });
        watch.observe(t, { attributes: true, attributeFilter: ['style'] });
        top.style.setProperty('--ty', '-12px');
        requestAnimationFrame(() => requestAnimationFrame(() => requestAnimationFrame(() => { watch.disconnect(); resolve(n); })));
      }));
      expect(writes, 'a header style change leaves the phone box as it was').toBe(0);
    });
    if (name === 'installed, 852 x 393') test('a long draft leaves the pill clear of a header that a focused control brings back', async ({ page }) => {
      const v = await session(page), input = v.locator('form.reply').getByRole('textbox', { name: 'Reply' });
      await input.fill(Array(16).fill('draft').join(String.fromCharCode(10)));
      await settle(v);
      await pane(v).evaluate((el) => { el.tabIndex = -1; el.focus({ preventScroll: true }); });
      for (const dy of [-1.5, -1.5, 0.3]) {
        await pane(v).evaluate((el, part) => { const d = Math.round(el.clientHeight * part); el.dispatchEvent(new WheelEvent('wheel', { bubbles: true, deltaY: d })); el.scrollTop += d; }, dy);
        await settle(v);
      }
      await page.waitForTimeout(600);
      await expect(pill(v)).toBeVisible();
      const hidden = () => v.locator('.session-top').evaluate((el) => Math.abs(parseFloat(el.style.getPropertyValue('--ty') || '0')));
      expect(await hidden(), 'the header is folded away before the focus').toBeGreaterThan(0);
      // The header coming back with motion, as the collapse draws it on a narrow phone: the fit must follow it to its end.
      await v.locator('.session-top').evaluate((el) => { el.style.transition = 'transform 400ms linear'; });
      await v.locator('.session-top button:visible').first().focus();
      await expect.poll(hidden).toBe(0);
      await v.locator('.session-top').evaluate((el) => Promise.all(el.getAnimations().map((a) => a.finished)));
      await settle(v);
      expect(await pill(v).evaluate((el) => {
        const r = el.getBoundingClientRect(), head = el.closest('.session-view').querySelector('.session-top').getBoundingClientRect();
        return [r.top >= head.bottom - 0.5, el.contains(document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2))];
      })).toEqual([true, true]);
    });
    if (name === 'installed, 852 x 393') test('a long draft keeps the pill clear of a header while it slides away', async ({ page }) => {
      const v = await session(page), input = v.locator('form.reply').getByRole('textbox', { name: 'Reply' });
      await input.fill(Array(16).fill('draft').join(String.fromCharCode(10)));
      await settle(v);
      await pane(v).evaluate((el) => { el.tabIndex = -1; el.focus({ preventScroll: true }); });
      for (const dy of [-1.5, -1.5, 0.3]) {
        await pane(v).evaluate((el, part) => { const d = Math.round(el.clientHeight * part); el.dispatchEvent(new WheelEvent('wheel', { bubbles: true, deltaY: d })); el.scrollTop += d; }, dy);
        await settle(v);
      }
      await page.waitForTimeout(600);
      await expect(pill(v)).toBeVisible();
      const head = v.locator('.session-top');
      await head.evaluate((el) => { el.style.transition = 'none'; el.style.setProperty('--ty', '0px'); });
      await page.waitForTimeout(300);
      // The header hiding with motion: until it is gone, the pill must stay below where it is now.
      await head.evaluate((el) => { el.style.transition = 'transform 400ms linear'; el.style.setProperty('--ty', `-${Math.ceil(el.getBoundingClientRect().height)}px`); });
      const clear = () => pill(v).evaluate((el) => {
        const r = el.getBoundingClientRect(), h = el.closest('.session-view').querySelector('.session-top').getBoundingClientRect();
        return [r.top >= h.bottom - 0.5, el.contains(document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2))];
      });
      await page.evaluate(() => new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r))));
      expect(await clear(), 'mid-slide').toEqual([true, true]);
      await head.evaluate((el) => Promise.all(el.getAnimations().map((a) => a.finished)));
      await page.waitForTimeout(100);
      expect(await clear(), 'at rest').toEqual([true, true]);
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
  });
}
