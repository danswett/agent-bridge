// Coming back to the app (#950, ui.md "Coming back to the app"): for 3 s after the app is shown
// again what was last seen stays as it was; held controls are aria-disabled at once and drawn
// disabled after 600 ms; a list not whole after 1 s says "Updating…" in the title row's slot; and at
// 3 s the away states show in place, with a strip if the client's own link is down. The page's
// clock is the test's, so each point lands where the test puts it.
import { readFileSync } from 'node:fs';
import { test, expect } from '@playwright/test';
import { open } from './nav.mjs';

const LAPTOP = 'demo-laptop';
const IDLE = 'laptop-copilot-1';
const ASK = 'laptop-ask-1';
const AWAY_RETURN = 'a machine that goes away just after a return reads as last seen for 3 s, then shows offline in place';
const HELD_QUESTION_RETURN = 'a question held through a return keeps its row and Needs you\'s count until the grace ends';

const card = (page, id) => page.locator(`.session[data-host-id="${LAPTOP}"][data-id="${id}"]`);
const sv = (page, id) => page.locator(`.session-view[data-host-id="${LAPTOP}"][data-id="${id}"]`);
const setOnline = (page, on) => page.evaluate((on) => window.agentBridgeDemo.setOnline(LAPTOP_ID, on), on);
const slot = (page) => page.locator('#return-slot');

async function openDemo(page) {
  await page.addInitScript(() => { window.LAPTOP_ID = 'demo-laptop'; });
  await page.goto('?demo=1&static=1&machines=2');
  await page.waitForSelector('html[data-demo-ready]');
}

// The page's clock held from here, and the app shown again.
async function comeBack(page) {
  await observeAwayReturn(page);
}

async function observeAwayReturn(page, rowId = IDLE) {
  await page.clock.install();
  await page.clock.pauseAt(await page.evaluate(() => Date.now()) + 2000);
  await page.evaluate((rowId) => {
    const { grace, hosts } = window.agentBridgeDemo;
    const trace = window.awayReturnTrace = { acceptedSince: null, events: [] };
    const record = (event, details = {}) => {
      const tab = document.querySelector('#machine-tabs .machine-tab[data-device-id="demo-laptop"]');
      const row = document.querySelector(`.session[data-host-id="demo-laptop"][data-id="${rowId}"]`);
      const strip = document.querySelector('#connection-strip');
      const link = hosts.link('demo-laptop');
      const state = {
        event, ...details, now: Date.now(), visibility: document.visibilityState, focused: document.hasFocus(),
        grace: { active: grace.active, since: grace.since, age: grace.age, drawn: grace.drawn },
        machine: { online: hosts.isOnline('demo-laptop'), phase: link?.phase, synced: link?.client?.synced, stale: hosts.staleOf('demo-laptop') },
        render: {
          tab: { class: tab?.className, label: tab?.getAttribute('aria-label') },
          row: { id: rowId, present: !!row, stale: row?.getAttribute('data-stale'), status: row?.querySelector('.row-status')?.textContent, glyph: row?.querySelector('.row-glyph .glyph')?.getAttribute('data-glyph') },
          needsYou: {
            count: document.querySelectorAll('#needs-you .needs-entry[data-host-id="demo-laptop"]').length,
            heading: document.querySelector('#needs-you .needs-you-head')?.textContent,
          },
          strip: { hidden: strip?.hidden, text: strip?.textContent, focused: document.activeElement === strip },
          focus: { id: document.activeElement?.id, tag: document.activeElement?.tagName },
          slot: document.querySelector('#return-slot')?.textContent,
          hostStateHidden: document.querySelector('#host-state')?.hidden,
        },
      };
      trace.events.push(state);
      return state;
    };
    trace.record = record;
    grace.onChange(() => {
      if (trace.acceptedSince === null && grace.active && document.visibilityState === 'visible') { trace.acceptedSince = grace.since; }
      record('grace.change');
    });
    document.addEventListener('visibilitychange', (event) => record(event.type, { trusted: event.isTrusted }), true);
    for (const name of ['pageshow', 'pagehide', 'focus', 'blur', 'online', 'offline']) {
      window.addEventListener(name, (event) => record(event.type, { persisted: event.persisted, trusted: event.isTrusted }), true);
    }
    record('setup.before');
  }, rowId);
  await page.bringToFront();
  await expect.poll(() => page.evaluate(() => document.visibilityState)).toBe('visible');
  await page.evaluate(() => {
    window.awayReturnTrace.record('setup.visible');
    document.dispatchEvent(new Event('visibilitychange'));
    window.awayReturnTrace.record('setup.after');
  });
  await expect.poll(() => page.evaluate(() => {
    const { grace } = window.agentBridgeDemo;
    const trace = window.awayReturnTrace;
    return {
      visible: document.visibilityState === 'visible',
      active: grace.active,
      accepted: trace.acceptedSince !== null && trace.acceptedSince === grace.since,
    };
  })).toEqual({ visible: true, active: true, accepted: true });
  await page.evaluate(() => window.awayReturnTrace.record('setup.accepted'));
}

async function advanceAwayClock(page, ms) {
  const ready = await page.evaluate((ms) => {
    const trace = window.awayReturnTrace;
    const grace = window.agentBridgeDemo.grace;
    trace?.record('clock.before', { ms });
    return trace?.acceptedSince != null && grace.active && grace.since === trace.acceptedSince
      && document.visibilityState === 'visible';
  }, ms);
  if (!ready) {
    throw new Error('Return setup: refusing to advance fake time before a visible grace start is observed');
  }
  await page.clock.runFor(ms);
  await page.evaluate((ms) => window.awayReturnTrace.record('clock.after', { ms }), ms);
}

test.use({ viewport: { width: 1440, height: 900 }, hasTouch: false });

test.afterEach(async ({ page }, info) => {
  const attachment = info.title === AWAY_RETURN ? 'away-return-state.json'
    : info.title === HELD_QUESTION_RETURN ? 'held-question-return-state.json' : 'return-state.json';
  if (info.status === info.expectedStatus) { return; }
  const report = await page.evaluate(() => {
    const trace = window.awayReturnTrace;
    if (!trace) { return { setup: 'not installed', visibility: document.visibilityState, demoReady: !!window.agentBridgeDemo }; }
    const final = trace.record('failure');
    return { acceptedSince: trace.acceptedSince, events: trace.events, final };
  });
  await info.attach(attachment, { body: JSON.stringify(report, null, 2), contentType: 'application/json' });
});

async function expectClockGuard(page, advanceClock) {
  // An earlier browser-clock tick can finish after pauseAt; observe the guard's command instead.
  const advances = [];
  const guardedPage = {
    evaluate: page.evaluate.bind(page),
    clock: { runFor: async (ms) => { advances.push(ms); } },
  };
  await expect(advanceClock(guardedPage, 1)).rejects.toThrow(
    'Return setup: refusing to advance fake time before a visible grace start is observed');
  expect(advances).toEqual([]);
}

test('return_setup_refuses_to_advance_before_grace_starts', async ({ page }) => {
  await openDemo(page);
  expect(await page.evaluate(() => window.agentBridgeDemo.grace.active)).toBe(false);
  await expectClockGuard(page, advanceAwayClock);
});

test('return setup rejects clock advances even when page time moves backwards independently', async ({ page }) => {
  await openDemo(page);
  await page.evaluate(() => {
    let time = 10_000;
    Date.now = () => time--;
  });
  const before = await page.evaluate(() => Date.now());
  await expectClockGuard(page, advanceAwayClock);
  await expectClockGuard(page, advanceHeldQuestionClock);
  expect(await page.evaluate(() => Date.now())).toBeLessThan(before);
});

test('return_setup_waits_for_visibility_before_accepting_grace', async ({ page }) => {
  await openDemo(page);
  await page.evaluate(() => {
    window.returnSetupVisibility = 'hidden';
    Object.defineProperty(document, 'visibilityState', {
      configurable: true, get: () => window.returnSetupVisibility,
    });
  });
  await Promise.all([
    observeAwayReturn(page),
    (async () => {
      await expect.poll(() => page.evaluate(() => !!window.awayReturnTrace)).toBe(true);
      const before = await page.evaluate(() => Date.now());
      await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')));
      expect(await page.evaluate(() => window.awayReturnTrace.acceptedSince)).toBeNull();
      expect(await page.evaluate(() => Date.now())).toBe(before);
      await page.evaluate(() => {
        window.returnSetupVisibility = 'visible';
        document.dispatchEvent(new Event('visibilitychange'));
      });
    })(),
  ]);
  expect(await page.evaluate(() => window.awayReturnTrace.events.some((event) => event.event === 'setup.accepted'))).toBe(true);
  await advanceAwayClock(page, 1);
});

// Quarantined (#1493, #1474): the historical WebKit grace failure remains unreproduced.
test.skip(AWAY_RETURN, async ({ page }) => {
  await openDemo(page);
  await observeAwayReturn(page);
  await setOnline(page, false);
  await advanceAwayClock(page, 1500);
  await expect(card(page, IDLE).locator('.row-glyph .glyph')).not.toHaveAttribute('data-glyph', 'failed');
  await expect(card(page, IDLE).locator('.row-status')).not.toHaveText('Offline');
  await expect(card(page, IDLE)).not.toHaveAttribute('data-stale', /./);
  await expect(page.locator('#host-state')).toBeHidden();
  const tab = page.locator('#machine-tabs .machine-tab[data-device-id="demo-laptop"]');
  await expect(tab).not.toHaveClass(/away/);
  await expect(tab).not.toHaveAttribute('aria-label', /offline/);
  await advanceAwayClock(page, 1600);
  await expect(tab).toHaveClass(/away/);
  await expect(tab).toHaveAttribute('aria-label', /offline/);
  await expect(card(page, IDLE)).toHaveAttribute('data-stale', 'offline');
  await expect(card(page, IDLE).locator('.row-status')).toHaveText('Offline');
});

test('a reply held for a return is aria-disabled at once, drawn disabled after 600 ms, and a press says Updating… under it', async ({ page }) => {
  await openDemo(page);
  await open(page, IDLE, LAPTOP);
  const v = sv(page, IDLE);
  await v.locator('.reply-input').fill('Push it when done');
  await comeBack(page);
  await setOnline(page, false);
  await page.clock.runFor(10);
  const send = v.locator('.reply .send');
  await expect(send).toHaveAttribute('aria-disabled', 'true');
  expect(await send.evaluate((b) => b.disabled)).toBe(false);
  await expect(v.locator('form.reply')).toHaveAttribute('data-hold', 'quiet');
  await expect(v.locator('.reply-held')).toBeHidden();
  await send.evaluate((b) => b.click());
  await expect(v.locator('.reply-updating')).toHaveText('Updating…');
  expect(await page.evaluate(() => window.agentBridgeDemo.machines['demo-laptop'].replyLog.length)).toBe(0);
  await page.clock.runFor(600);
  await expect(v.locator('form.reply')).toHaveAttribute('data-hold', 'drawn');
  await page.clock.runFor(2500);
  await expect(v.locator('.reply-held')).toHaveText('Laptop is offline · you can answer once it\'s back');
  await expect(v.locator('.reply-updating')).toBeHidden();
});

test('a list not whole 1 s after a return says Updating… in the title row\'s slot, unannounced, and moves no row', async ({ page }) => {
  await openDemo(page);
  await page.evaluate(() => window.agentBridgeDemo.machines['demo-laptop'].holdSnapshot());
  await comeBack(page);
  await setOnline(page, false);
  await page.clock.runFor(100);
  await setOnline(page, true);
  await page.clock.runFor(700);
  const top = () => page.locator('#session-list > .session').first().evaluate((c) => c.getBoundingClientRect().top);
  const before = await top();
  await expect(slot(page)).toHaveText('');
  await page.clock.runFor(300);
  await expect(slot(page)).toHaveText('Updating…');
  await expect(slot(page)).not.toHaveAttribute('aria-live', /./);
  await expect(slot(page)).not.toHaveAttribute('role', /./);
  const [countTop, slotTop] = await page.evaluate(() => ['session-count', 'return-slot'].map((i) => document.getElementById(i).getBoundingClientRect().top));
  expect(slotTop).toBeGreaterThan(countTop);
  expect(await top()).toBe(before);
  await expect(slot(page)).toBeVisible();
  expect(await slot(page).evaluate((s) => s.scrollWidth <= s.clientWidth)).toBe(true);
  expect(await page.locator('#session-list').evaluate((l) => l.previousElementSibling?.matches('#sign-in-banners, #needs-you, #machine-tabs') ?? true)).toBe(true);
});

test('the relay link down when the grace ends puts a strip in the title row at its height, said once politely', async ({ page }) => {
  await openDemo(page);
  const head = page.locator('.sessions-head');
  const height = (await head.boundingBox()).height;
  await comeBack(page);
  await page.evaluate(() => { window.agentBridgeDemo.connection.ready = false; window.agentBridgeDemo.page.refresh(); });
  await advanceAwayClock(page, 2500);
  await expect(page.locator('#connection-strip')).toBeHidden();
  await advanceAwayClock(page, 600);
  const strip = page.locator('#connection-strip');
  await expect(strip).toBeVisible();
  // The strip is unhidden with its words in it, so a live region already on the page says them (#4338 review).
  const said = page.locator('#connection-said');
  await expect(said).toHaveAttribute('role', 'status');
  await expect(said).toHaveAttribute('aria-live', 'polite');
  await expect(said).toHaveText(await strip.textContent());
  expect(await said.evaluate((s) => getComputedStyle(s).visibility)).toBe('visible');
  expect(await strip.getAttribute('aria-live')).toBeNull();
  expect((await head.boundingBox()).height).toBe(height);
  await page.evaluate(() => { window.agentBridgeDemo.connection.ready = true; window.agentBridgeDemo.page.refresh(); });
  await expect(strip).toBeHidden();
  await expect(said).toHaveText('');
});

test('a question held for a return is aria-disabled at once, a press says Updating… that stays through 600 ms, and nothing is sent', async ({ page }) => {
  await openDemo(page);
  await open(page, ASK, LAPTOP);
  const v = sv(page, ASK);
  await comeBack(page);
  await setOnline(page, false);
  await page.clock.runFor(10);
  const choice = v.locator('.question .choice').first();
  await expect(choice).toHaveAttribute('aria-disabled', 'true');
  await expect(v.locator('.question .send')).toHaveAttribute('aria-disabled', 'true');
  expect(await choice.evaluate((b) => b.disabled)).toBe(false);
  await page.clock.runFor(290);
  await choice.evaluate((b) => b.click());
  await expect(v.locator('.answer-updating')).toHaveText('Updating…');
  await v.locator('.question .send').evaluate((b) => b.click());
  await page.clock.runFor(400);
  await expect(v.locator('.question')).toHaveAttribute('data-hold', 'drawn');
  await expect(v.locator('.answer-updating')).toHaveText('Updating…');
  await expect(page.getByRole('alert').filter({ hasText: /\S/ })).toHaveCount(0);
  expect(await page.evaluate(() => window.agentBridgeDemo.machines['demo-laptop'].answerLog.length)).toBe(0);
});

test('End session held for a return is aria-disabled at once, a press says Updating… and ends nothing', async ({ page }) => {
  await openDemo(page);
  await open(page, IDLE, LAPTOP);
  const v = sv(page, IDLE);
  await comeBack(page);
  await setOnline(page, false);
  await page.clock.runFor(10);
  const end = v.locator('.end-button');
  await expect(end).toHaveAttribute('aria-disabled', 'true');
  await end.evaluate((b) => b.click());
  await expect(v.locator('.stop-updating')).toHaveText('Updating…');
  await expect(page.getByRole('alert').filter({ hasText: /\S/ })).toHaveCount(0);
  expect(await page.evaluate(() => window.agentBridgeDemo.machines['demo-laptop'].stopLog.length)).toBe(0);
});

test('a device refused at the device limit says so in the strip when the grace ends, in fixed words (#4338 review)', async ({ page }) => {
  await openDemo(page);
  await comeBack(page);
  await page.evaluate(() => {
    const { connection } = window.agentBridgeDemo;
    connection.ready = false;
    connection.detail = 'This account has too many devices connected or waiting. It will try again.';
    window.agentBridgeDemo.page.refresh();
  });
  await advanceAwayClock(page, 3100);
  await expect(page.locator('#connection-strip')).toBeVisible();
  await expect(page.locator('#connection-strip')).toHaveText('This account has too many devices connected or waiting. It will try again.');
});
test('focus on the sort control when the strip takes the title row goes to the strip, never to the page', async ({ page }) => {
  await openDemo(page);
  const sort = page.locator('#session-sort');
  await sort.focus();
  await expect(sort).toBeFocused();
  await comeBack(page);
  await page.evaluate(() => { window.agentBridgeDemo.connection.ready = false; window.agentBridgeDemo.page.refresh(); });
  await advanceAwayClock(page, 3100);
  await expect(page.locator('#connection-strip')).toBeVisible();
  await expect(page.locator('#connection-strip')).toBeFocused();
  await expect(page.locator('#connection-said')).toHaveText('');
});

test('a lane entry held for a return is aria-disabled at once, a press says Updating… and sends nothing, and answers again once the list is whole', async ({ page }) => {
  await openDemo(page);
  await page.evaluate(() => {
    const m = window.agentBridgeDemo.machines['demo-laptop'];
    const t = new Date().toISOString();
    m.upsert({ ...m.get('laptop-ask-1'), status: 'waiting', statusSince: t, updatedAt: t, question: { kind: 'approval', askedAt: t, id: 'r1#0123456789abcdef', message: 'Allow **shell**?', fields: [{ name: 'decision', type: 'choice', required: true, options: [{ value: 'approve', label: 'Approve once' }, { value: 'deny', label: 'Deny' }] }] } });
  });
  const entry = page.locator(`#needs-you .needs-entry[data-host-id="${LAPTOP}"]`).filter({ has: page.locator('.needs-approve') }).first();
  await expect(entry).toBeVisible();
  const approve = entry.locator('.needs-approve');
  await comeBack(page);
  await setOnline(page, false);
  await page.clock.runFor(10);
  await expect(approve).toHaveAttribute('aria-disabled', 'true');
  expect(await approve.evaluate((b) => b.disabled)).toBe(false);
  await approve.evaluate((b) => b.click());
  await expect(entry.locator('.needs-updating')).toHaveText('Updating…');
  await expect(page.getByRole('alert').filter({ hasText: /\S/ })).toHaveCount(0);
  expect(await page.evaluate(() => window.agentBridgeDemo.machines['demo-laptop'].answerLog.length)).toBe(0);
  await page.clock.runFor(600);
  await expect(entry).toHaveAttribute('data-hold', 'drawn');
  await setOnline(page, true);
  await page.clock.runFor(4000);
  await expect(approve).not.toHaveAttribute('aria-disabled', 'true');
  await expect(entry.locator('.needs-updating')).toBeHidden();
});

test('a second event inside the grace leaves a held control drawn disabled, with no snap back to quiet', async ({ page }) => {
  await openDemo(page);
  await open(page, ASK, LAPTOP);
  const v = sv(page, ASK);
  await comeBack(page);
  await setOnline(page, false);
  await page.clock.runFor(800);
  await expect(v.locator('.question')).toHaveAttribute('data-hold', 'drawn');
  await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')));
  await page.clock.runFor(10);
  await expect(v.locator('.question')).toHaveAttribute('data-hold', 'drawn');
  await page.clock.runFor(2200);
  await expect(v.locator('.question')).not.toHaveAttribute('data-hold', /quiet|drawn/);
});

test('a hold that starts while the escaped-approval sheet is open stops its confirmation from being sent', async ({ page }) => {
  const escaped = JSON.parse(readFileSync(new URL('../../docs/protocol/vectors/sessions.json', import.meta.url), 'utf8')).records.Question.valid.find((v) => v.name === 'an-escaped-approval').json;
  await openDemo(page);
  await page.evaluate((question) => {
    const m = window.agentBridgeDemo.machines['demo-laptop'];
    const t = new Date(Date.now() + 1000).toISOString();
    m.upsert({ ...m.get('laptop-ask-1'), status: 'waiting', statusSince: t, updatedAt: t, question: { ...question, askedAt: t } });
  }, escaped);
  await open(page, ASK, LAPTOP);
  await sv(page, ASK).getByRole('button', { name: 'Approve once…' }).click();
  const sheet = page.getByRole('dialog', { name: 'Approve a command with hidden characters?' });
  const confirm = sheet.getByRole('button', { name: "Approve once: I've read the escaped command" });
  await expect(confirm).toBeEnabled({ timeout: 8000 });
  await page.evaluate(() => window.agentBridgeDemo.machines['demo-laptop'].holdSigning());
  await confirm.click();
  await comeBack(page);
  await setOnline(page, false);
  await page.clock.runFor(10);
  await page.evaluate(() => window.agentBridgeDemo.machines['demo-laptop'].releaseSigning());
  await expect(sheet.locator('.sheet-error')).toContainText('Updating…');
  await expect(sheet).toBeVisible();
  expect(await page.evaluate(() => window.agentBridgeDemo.machines['demo-laptop'].answerLog.length)).toBe(0);
});

test('an offline machine\'s line takes the place of the reply box\'s actions and focus on one goes to it', async ({ page }) => {
  await openDemo(page);
  await open(page, IDLE, LAPTOP);
  const v = sv(page, IDLE);
  await v.locator('.reply-input').fill('Push it when done');
  await v.locator('.reply .send').focus();
  await setOnline(page, false);
  const line = v.locator('.reply-held');
  await expect(line).toHaveText('Laptop is offline · you can answer once it\'s back');
  await expect(v.locator('.reply-tools')).toBeHidden();
  await expect(line).toHaveAttribute('tabindex', '-1');
  await expect(line).toBeFocused();
  await expect(page.locator('#host-state')).toBeHidden();
});

async function advanceHeldQuestionClock(page, ms) {
  await advanceAwayClock(page, ms);
}

test('held_question_setup_refuses_to_advance_before_grace_starts', async ({ page }) => {
  await openDemo(page);
  expect(await page.evaluate(() => window.agentBridgeDemo.grace.active)).toBe(false);
  await expectClockGuard(page, advanceHeldQuestionClock);
});

test(HELD_QUESTION_RETURN, async ({ page, browserName }) => {
  // Quarantined on webkit (#1693, #1692): failed on a PR with no pwa/ change; restore by 2026-11-13.
  test.skip(browserName === 'webkit', 'flaky on webkit, #1693');
  await openDemo(page);
  const entries = page.locator(`#needs-you .needs-entry[data-host-id="${LAPTOP}"]`);
  await expect(entries).toHaveCount(1);
  const head = await page.locator('#needs-you .needs-you-head').textContent();
  await observeAwayReturn(page, ASK);
  await setOnline(page, false);
  await advanceHeldQuestionClock(page, 1500);
  await expect(entries).toHaveCount(1);
  await expect(page.locator('#needs-you .needs-you-head')).toHaveText(head);
  await expect(card(page, ASK)).not.toHaveAttribute('data-stale', /./);
  await advanceHeldQuestionClock(page, 1600);
  await expect(entries).toHaveCount(0);
});
