// An installed iPhone's phone layout (#1682): the session pane ends at the screen's bottom edge
// (never past it), the reply box sits only the home indicator's band above that
// edge, and the header sits under the status bar with no blur or filter over it.
// #1627 extended the pane past the viewport to chase a gap measured from a faked screen; the
// owner's phone then showed the box too low and the header blurred. This pins the layout that works.
// The platform and safe areas are set as the platform layer sets them (data-platform,
// data-standalone, --env-safe-*), because a desktop browser has no real safe area.
import { test, expect } from '@playwright/test';
import { open } from './nav.mjs';

const IDLE = '8c4e1f20-5a7b-4d3c-9e61-0b2f7d9a1c35';
const later = (ms = 1000) => new Date(Date.now() + ms).toISOString();
const LONG = Array.from({ length: 60 }, (_, i) => `Line ${i + 1} of a long answer.`).join('\n\n');
const SAFE_TOP = 47;
const SAFE_BOTTOM = 34;

test.use({
  viewport: { width: 390, height: 844 },
  deviceScaleFactor: 3,
  isMobile: true,
  hasTouch: true,
  userAgent: 'Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1',
});

async function installed(page, { long }) {
  await page.addInitScript(() => {
    Object.defineProperty(navigator, 'standalone', { value: true });
    // iOS standalone can lay the page out a status bar short of the screen; the layout must not chase that gap (#1627 did).
    Object.defineProperty(window.screen, 'width', { value: 390 });
    Object.defineProperty(window.screen, 'height', { value: 891 });
  });
  await page.goto('?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  if (long) {
    await page.evaluate(({ id, response, at }) => {
      const d = window.agentBridgeDemo;
      const s = d.host.get(id) ?? { id };
      d.upsert({ ...s, id, activity: { ...(s.activity ?? {}), response, reasoning: null, userMessage: null, currentTool: null }, question: null, updatedAt: at });
    }, { id: IDLE, response: LONG, at: later() });
  }
  const v = await open(page, IDLE);
  await expect(v.locator('form.reply').getByRole('textbox', { name: 'Reply' })).toBeVisible();
  await page.evaluate(([top, bottom]) => {
    const h = document.documentElement;
    h.dataset.platform = 'ios';
    h.dataset.standalone = 'true';
    h.style.setProperty('--env-safe-top', `${top}px`);
    h.style.setProperty('--env-safe-bottom', `${bottom}px`);
  }, [SAFE_TOP, SAFE_BOTTOM]);
  await frame(page);
}

const frame = (page) => page.evaluate(() => new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r))));

const geometry = (page) => page.evaluate(() => {
  const pane = document.querySelector('.session-pane').getBoundingClientRect();
  const box = [...document.querySelectorAll('.reply-box')].map((e) => e.getBoundingClientRect()).find((r) => r.width > 0 && r.height > 0);
  const top = document.querySelector('.session-top');
  const bar = [...document.querySelectorAll('.session-bar > .icon-button')].map((e) => e.getBoundingClientRect()).find((r) => r.width > 0);
  const blurred = [top, ...top.querySelectorAll('*'), document.querySelector('.session-pane')].filter((el) => {
    const cs = getComputedStyle(el);
    return [cs.backdropFilter, cs.webkitBackdropFilter, cs.filter].some((f) => f && f !== 'none');
  }).length;
  return {
    paneBottomGap: innerHeight - pane.bottom,
    paneTop: pane.top,
    docOverflow: document.documentElement.scrollHeight - innerHeight,
    boxGap: innerHeight - box.bottom,
    barTop: bar.top,
    blurred,
  };
});

test.afterEach(async ({ page }) => {
  expect(await page.evaluate(() => window.__cspViolations ?? [])).toEqual([]);
});

for (const long of [true, false]) {
  test(`installed on an iPhone, a ${long ? 'long' : 'short'} conversation ends at the screen's edge, the reply box clears only the safe area and the header is clear and unblurred`, async ({ page }, info) => {
    await installed(page, { long });
    const at = await geometry(page);
    // The pane is the screen: not a pixel past its bottom edge, and the page does not scroll.
    expect(at.paneBottomGap).toBe(0);
    expect(at.paneTop).toBe(0);
    expect(at.docOverflow).toBeLessThanOrEqual(0);
    // #2037: only the home indicator's band; no additional slot gap.
    expect(at.boxGap).toBe(SAFE_BOTTOM);
    // The header starts under the status bar and nothing blurs it.
    expect(at.barTop).toBeGreaterThanOrEqual(SAFE_TOP);
    expect(at.blurred).toBe(0);
    await info.attach(`installed-iphone-${long ? 'long' : 'short'}.png`, { body: await page.screenshot(), contentType: 'image/png' });

    // The keyboard up: the viewport shrinks to the keyboard's top and no home indicator is cleared.
    await page.evaluate(() => document.documentElement.style.setProperty('--env-safe-bottom', '0px'));
    await page.setViewportSize({ width: 390, height: 500 });
    await frame(page);
    const up = await geometry(page);
    expect(up.paneBottomGap).toBe(0);
    expect(up.boxGap).toBe(0);
    expect(up.blurred).toBe(0);

    // Closed again: back to where it was.
    await page.setViewportSize({ width: 390, height: 844 });
    await page.evaluate((px) => document.documentElement.style.setProperty('--env-safe-bottom', `${px}px`), SAFE_BOTTOM);
    await frame(page);
    expect(await geometry(page)).toEqual(at);
  });
}

// The expanded box is three lines (92) wherever the installed layout treats the screen as a phone
// (the owner, Nov 23 about 23:30 PT), with less only where there is less room: never an empty box
// that scrolls, and never a first paint at one line that is raised to three after layout.
const textHeights = (page) => page.evaluate(() => {
  const t = [...document.querySelectorAll('form.reply textarea.reply-input')].find((e) => e.getClientRects().length);
  return { h: t.getBoundingClientRect().height, overflowY: getComputedStyle(t).overflowY, floor: getComputedStyle(t).minHeight, scrolls: t.scrollHeight > t.clientHeight };
});

test('installed on an iPhone, the box is three lines, in landscape too, and lower on a short screen without scrolling empty', async ({ page }) => {
  await installed(page, { long: true });
  expect(await textHeights(page)).toMatchObject({ h: 92, scrolls: false });

  // Landscape is wider than 760: the installed layout still draws the phone's box, at three lines from the stylesheet.
  await page.setViewportSize({ width: 852, height: 393 });
  await frame(page);
  expect((await textHeights(page)).h).toBeLessThanOrEqual(92);
  await page.setViewportSize({ width: 852, height: 600 });
  await frame(page);
  expect(await textHeights(page)).toMatchObject({ h: 92, floor: '92px' });

  // The keyboard up on a short screen: less room than three lines lowers the box to what is there, and an empty box does not scroll.
  await page.setViewportSize({ width: 390, height: 170 });
  await frame(page);
  const short = await textHeights(page);
  expect(short.h).toBeGreaterThanOrEqual(44);
  expect(short.h).toBeLessThan(92);
  expect(short).toMatchObject({ overflowY: 'hidden', scrolls: false });
});

// #10236: installed on an iPhone, a transcript holding long unbroken tokens (a session id on an agent
// message's origin line, a 40-hex SHA, a code span, a long URL) wraps inside the column; nothing pans sideways.
const sideways = (page) => page.evaluate(() => {
  const wide = [...document.querySelectorAll('.stream-scroll, .conversation, .session-pane')]
    .filter((e) => e.getClientRects().length)
    .map((e) => { e.scrollLeft = 1000; return { cls: e.className, over: e.scrollWidth - e.clientWidth, left: e.scrollLeft }; })
    .filter((r) => r.over > 0 || r.left > 0);
  const col = document.querySelector('.stream-scroll');
  const box = col.getBoundingClientRect();
  const out = [...col.querySelectorAll('*')]
    .filter((e) => e.getClientRects().length && !e.closest('.md-table, pre'))
    .filter((e) => { const r = e.getBoundingClientRect(); return r.width && (r.right > box.right + 0.5 || r.left < box.left - 0.5); })
    .map((e) => e.className || e.tagName);
  // A touch pan on iOS moves any box that can scroll; the transcript column scrolls up and down only.
  return { doc: document.documentElement.scrollWidth - innerWidth, wide, out, pan: getComputedStyle(col).overflowX };
});

test('installed on an iPhone, long unbroken tokens wrap and the transcript does not scroll sideways', async ({ page }) => {
  await installed(page, { long: false });
  const sha = 'd4c1e9a07b3f52c68e10a9f4b7d2c35e8a61f09b';
  await page.evaluate(({ id, sha, at }) => {
    const d = window.agentBridgeDemo;
    const s = d.host.get(id) ?? { id };
    d.upsert({
      ...s,
      id,
      activity: {
        ...(s.activity ?? {}),
        userMessage: `Merged at ${sha}; see https://github.com/danswett/agent-bridge/pull/10108/commits/${sha}${sha}`,
        userMessageFrom: 'agent',
        userMessageLabel: `session ${sha}-a6c4-44d08-on-DSWETT-HOME-${sha}`,
        response: `Head is \`${sha}${sha}\` and ${sha}${sha}${sha} after https://example.invalid/${sha}/${sha}/${sha}`,
        reasoning: null,
        currentTool: null,
      },
      question: null,
      updatedAt: at,
    });
  }, { id: IDLE, sha, at: later() });
  for (const width of [390, 1280]) {
    await page.setViewportSize({ width, height: 844 });
    await frame(page);
    await expect(page.locator('.stream').getByText(sha, { exact: false }).first()).toBeVisible();
    const seen = await sideways(page);
    expect({ ...seen, pan: ['hidden', 'clip'].includes(seen.pan) }, `at ${width}px`).toEqual({ doc: 0, wide: [], out: [], pan: true });
  }
});

// #10241: a short time ("9:41") keeps a 44px-wide target (ui.md §6.4, A11). The target grows inward from the
// time's anchored edge, so it never crosses the visible column.
const timeTargets = (page) => page.evaluate(() => {
  const col = [...document.querySelectorAll('.stream-scroll')].find((e) => e.getClientRects().length && e.getBoundingClientRect().width > 0);
  const box = col.getBoundingClientRect();
  return [...col.querySelectorAll('.msg-time')].filter((e) => e.getClientRects().length).map((el) => {
    el.scrollIntoView({ block: 'center' });
    const r = el.getBoundingClientRect();
    const y = r.top + r.height / 2;
    let lo = null; let hi = null;
    for (let x = Math.max(0, Math.floor(r.left - 60)); x <= Math.min(innerWidth - 1, Math.ceil(r.right + 60)); x += 1) {
      if (document.elementFromPoint(x, y)?.closest('.msg-time') === el) { lo ??= x; hi = x; }
    }
    return { text: el.textContent, w: Math.round(r.width), span: lo === null ? 0 : hi - lo + 1, inside: lo !== null && lo >= box.left - 0.5 && hi <= box.right + 0.5 };
  });
});

test('installed on an iPhone, a short message time keeps a 44px-wide target inside the column', async ({ page }) => {
  await installed(page, { long: false });
  for (const width of [390, 1280]) {
    await page.setViewportSize({ width, height: 844 });
    await frame(page);
    // Shorten the first visible time to a clock time ("9:41"), which renders narrower than 44px.
    const shortened = await page.evaluate(() => {
      const col = [...document.querySelectorAll('.stream-scroll')].find((e) => e.getClientRects().length && e.getBoundingClientRect().width > 0);
      const el = col && [...col.querySelectorAll('.msg-time')].find((e) => e.getClientRects().length);
      if (!el) return false;
      (el.querySelector('time') || el).textContent = '9:41';
      return true;
    });
    expect(shortened, `a visible time at ${width}px`).toBe(true);
    const seen = await timeTargets(page);
    expect(seen.length, `times at ${width}px`).toBeGreaterThan(0);
    expect(seen.some((t) => t.w < 44), `a short time at ${width}px: ${JSON.stringify(seen)}`).toBe(true);
    expect(seen.filter((t) => t.span < 44 || !t.inside), `at ${width}px`).toEqual([]);
  }
});