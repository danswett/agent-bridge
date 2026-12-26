import { test, expect } from '@playwright/test';
import { go } from '../nav.mjs';
import { eachLook, openDemo, shoot } from './shoot.mjs';

// The Launch page's states (#7717, part of #7716), from the demo's fake hosts, so a reviewer sees
// each state without a signed-in desktop or a real machine. launch-current-* are the baseline;
// launch-approved-* are the approved Launch slices (docs/design/ui.md, Launch) that have landed:
// the short form with More options closed and open (L11), an offline machine listed but not
// pickable, with why (L7), and a launch that starts opening its session. Each later slice adds its
// own here as it lands, never before. Not drawn yet: remembered per-machine choices, a suggested
// Fleet name, Account with credits, Role and May start agents. Captures, not a pixel gate: nothing
// compares them. Nothing here reaches a real host, account or folder; the demo's approved folders
// are strings in the page. The Windows app draws its own in its self-test (docs/app-windows.md,
// Launch gallery); those pictures stay on the runner (CI publishes only their counts).
const RESUMABLE = '7d3c1a2e-5b6f-4c8d-9e0a-1b2c3d4e5f60';
const STUDIO = '3f9a2c71b0de4a5f8c6d7e8f9a0b1c2d';
const AWAY = '2b4e6f80-1a3c-4d5e-8f70-9a0b1c2d3e4f';
const LATE = '3e9a7c51-0b2d-4f6e-8a1c-5d7e9f0b2c4a';

const panel = (page) => page.locator('#launch');
const field = (page, name) => panel(page).locator(`[name="${name}"]`);
const status = (page) => panel(page).locator('.launch-status');
const press = (page) => panel(page).getByRole('button', { name: 'Launch' }).click();
const script = (page, ...outcomes) => page.evaluate((o) => window.agentBridgeDemo.scriptLaunches(...o), outcomes);
const offer = (page, changes) => page.evaluate((c) => {
  const h = window.agentBridgeDemo.host;
  h.launchOptions = { ...h.launchOptions, ...c };
}, changes);
// Resume and Headless sit in More options, closed by default (L11b).
const openMore = (page) => panel(page).locator('details.launch-more').evaluate((el) => { el.open = true; });
const launches = (page) => page.evaluate(() => window.agentBridgeDemo.host.launchLog.length);

// The demo's first ask for this machine's choices has answered and been kept.
async function settled(page) {
  await expect.poll(() => page.evaluate(() => {
    const d = window.agentBridgeDemo;
    return !!d.page.launchOptions.get(d.host.machine.id)?.options;
  })).toBe(true);
}

async function openLaunch(page, query = '') {
  await openDemo(page, query);
  await go(page, 'launch');
  await panel(page).locator('.launch-title').waitFor();
}

// The whole panel, however tall: a phone's form runs past the window, so its fixed tab bar, which
// would be drawn over the panel's foot, is hidden for the capture alone.
async function take(page, state, theme, width, kind = 'current') {
  const nav = page.locator('#nav');
  await nav.evaluate((el) => { el.style.visibility = 'hidden'; });
  await shoot(page, `launch-${kind}-${state}`, theme, width, panel(page));
  await nav.evaluate((el) => { el.style.visibility = ''; });
}

// First open with nothing kept: the machine has not answered yet, and may not.
eachLook(test, 'Launch, first open with no kept choices', async ({ page, theme, width }) => {
  await openLaunch(page);
  await page.evaluate(() => {
    const d = window.agentBridgeDemo;
    d.launchPanel.setTarget(null);
    d.launchPanel.setTarget({ ...d.target(), cached: () => null, load: () => new Promise(() => {}) });
  });
  await take(page, 'cold-waiting', theme, width);
  await page.evaluate(() => {
    const d = window.agentBridgeDemo;
    d.launchPanel.setTarget(null);
    d.launchPanel.setTarget({ ...d.target(), cached: () => null, load: () => Promise.reject(new Error('the channel closed')) });
  });
  await expect(panel(page).locator('.launch-note')).toContainText("hasn't given its choices yet");
  await take(page, 'cold-failed', theme, width);
});

// First open from kept choices while the machine is slow to answer again.
eachLook(test, 'Launch, first open from kept choices', async ({ page, theme, width }) => {
  await openDemo(page);
  await settled(page);
  await page.evaluate(() => { window.agentBridgeDemo.client.launchOptions = () => new Promise(() => {}); });
  await go(page, 'launch');
  await expect(panel(page).locator('.launch-age')).toContainText('Choices as of');
  await take(page, 'cached', theme, width);
});

// A refresh that fails keeps the old choices and says why.
eachLook(test, 'Launch, a refresh that fails', async ({ page, theme, width }) => {
  await openLaunch(page);
  await settled(page);
  await page.evaluate(() => { window.agentBridgeDemo.client.launchOptions = () => Promise.reject(new Error('the channel closed')); });
  await panel(page).getByRole('button', { name: 'Reload choices' }).click();
  await expect(panel(page).locator('.launch-age')).toContainText("Couldn't get newer ones");
  await take(page, 'refresh-failed', theme, width);
});

eachLook(test, 'Launch, one machine', async ({ page, theme, width }) => {
  await openLaunch(page);
  await expect(field(page, 'agent')).toBeVisible();
  await take(page, 'one-machine', theme, width);
});

// Several machines, one of them offline and one watching only (agent-ha-bridge still runs there).
eachLook(test, 'Launch, several machines', async ({ page, theme, width }) => {
  await openLaunch(page, '&machines=3&offline=1');
  await expect(field(page, 'machine')).toBeVisible();
  await take(page, 'several-machines', theme, width);
});

eachLook(test, 'Launch, no approved workspace', async ({ page, theme, width }) => {
  await openDemo(page);
  await offer(page, { workspaces: [], resumable: [] });
  await go(page, 'launch');
  await expect(panel(page).locator('.launch-note')).toContainText('No approved folders on Demo machine.');
  await take(page, 'no-workspace', theme, width);
});

// Resume: this machine's session, then one that ended on another, brought over as a copy.
eachLook(test, 'Launch, resume and transfer', async ({ page, theme, width }) => {
  await openLaunch(page);
  await openMore(page);
  await expect(field(page, 'resume').locator('option')).toHaveCount(4);
  await field(page, 'resume').selectOption(RESUMABLE);
  await expect(panel(page).locator('.launch-note')).toHaveText('A resumed session reopens in its own folder.');
  await take(page, 'resume-local', theme, width);
  await field(page, 'resume').selectOption(`@${STUDIO}/${AWAY}`);
  await expect(panel(page).locator('.launch-note')).toContainText('from Studio PC to Demo machine');
  await take(page, 'resume-transfer', theme, width);
});

eachLook(test, 'Launch, Headless offered', async ({ page, theme, width }) => {
  await openDemo(page);
  await offer(page, { headless: true });
  await go(page, 'launch');
  await field(page, 'workspace').selectOption('notes');
  await openMore(page);
  await expect(field(page, 'headless')).toBeVisible();
  await take(page, 'headless', theme, width);
});

eachLook(test, 'Launch, a Fleet name the host would refuse', async ({ page, theme, width }) => {
  await openLaunch(page);
  await field(page, 'fleetName').fill('SG (bad) name!');
  await press(page);
  await expect(status(page)).toContainText('a fleet name is 1 to 64');
  await take(page, 'fleet-name-invalid', theme, width);
});

// The machine's answers to a press: in its words, each starting nothing but what it says.
const OUTCOMES = [
  ['refused', { outcome: 'refused', reason: 'the headless launch store has no room' }, /^Not launched/],
  ['busy', 'busy', /Try again in a moment\.$/],
  ['busy-listed', null, null],
];
for (const [state, outcome, said] of OUTCOMES) {
  eachLook(test, `Launch, ${state}`, async ({ page, theme, width }) => {
    await openDemo(page);
    if (state === 'busy-listed') { await offer(page, { busy: 'a session this machine launched is still starting' }); }
    await go(page, 'launch');
    if (outcome) {
      await script(page, outcome);
      await press(page);
      await expect(status(page)).toHaveText(said);
    } else {
      await expect(panel(page).locator('.launch-busy')).toBeVisible();
    }
    await take(page, state, theme, width);
  });
}

// Launched but not confirmed: one launch only, its first message kept; then its session registers
// late, which confirms it and opens its card.
eachLook(test, 'Launch, not confirmed, then confirmed late', async ({ page, theme, width }) => {
  await openLaunch(page);
  await script(page, { outcome: 'unconfirmed', reason: 'the session started, but it did not confirm it was ready within 60 seconds', session: LATE });
  await field(page, 'agent').selectOption('codex');
  await field(page, 'prompt').fill('Add pagination.');
  await press(page);
  await expect(status(page)).toHaveText(/^Not confirmed whether the session started in a new worktree/);
  await page.waitForTimeout(500);
  expect(await launches(page), 'an unconfirmed launch is never sent again').toBe(1);
  await take(page, 'unconfirmed', theme, width);
  await page.evaluate((id) => {
    const at = new Date().toISOString();
    window.agentBridgeDemo.upsert({ id, agent: 'codex', title: 'Add pagination.', cwd: 'C:\\Users\\demo\\repos\\agent-bridge', status: 'working', statusSince: at, startedAt: at, updatedAt: at, processId: 4200, activity: { userMessage: 'Add pagination.', turnCount: 1 } });
  }, LATE);
  await expect(page.locator(`.session-view[data-id="${LATE}"]`)).toBeVisible();
  expect(await launches(page)).toBe(1);
  await shoot(page, 'launch-current-confirmed-late', theme, width);
});

// The short form (L11, ui.md 6.15 rule 1) on a machine list with one offline (L7, rule 2): More
// options closed, what in it differs from the defaults named beside it; then open, that line gone.
// The offline machine is in the picker, not pickable, saying why (a closed select draws only the
// one picked, so this is checked, not drawn).
eachLook(test, 'Launch, approved: More options and an offline machine', async ({ page, theme, width }) => {
  await openLaunch(page, '&machines=3&offline=1');
  await settled(page);
  const offline = field(page, 'machine').locator('option[disabled]');
  await expect(offline).toHaveCount(1);
  await expect(offline).toHaveText(/ — \S/);
  const more = panel(page).locator('details.launch-more');
  await more.evaluate((el) => { el.open = true; });
  await field(page, 'permissions').selectOption({ label: 'Ask permission' });
  await more.evaluate((el) => { el.open = false; });
  await expect(panel(page).locator('.launch-more-summary')).toContainText('Ask permission');
  await take(page, 'more-closed', theme, width, 'approved');
  await more.evaluate((el) => { el.open = true; });
  await expect(panel(page).locator('.launch-more-summary')).toBeHidden();
  await expect(field(page, 'permissions')).toBeVisible();
  await take(page, 'more-open', theme, width, 'approved');
});

// A launch that starts opens its session (L11): the page drawn is the new session's.
eachLook(test, 'Launch, approved: started opens the session', async ({ page, theme, width }) => {
  await openLaunch(page);
  await settled(page);
  const before = await launches(page);
  await field(page, 'prompt').fill('Add pagination.');
  await press(page);
  await expect(page.locator('.session-view:visible')).toHaveCount(1);
  await expect(panel(page)).toBeHidden();
  expect(await launches(page)).toBe(before + 1);
  await shoot(page, 'launch-approved-started', theme, width);
});
