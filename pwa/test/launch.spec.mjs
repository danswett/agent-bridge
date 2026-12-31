// Starting and resuming a session from the phone, in demo mode: the simulated host launches as
// a real one does (session.launch): it refuses what it does not offer, in its words, and a
// started session arrives as any other, with the panel jumping to its card.
import { test, expect } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import { go, row, view } from './nav.mjs';

const RESUMABLE = '7d3c1a2e-5b6f-4c8d-9e0a-1b2c3d4e5f60';
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;

const panel = (page) => page.locator('#launch');
const field = (page, name) => panel(page).locator(`[name="${name}"]`);
const status = (page) => panel(page).locator('.launch-status');
const launchButton = (page) => panel(page).getByRole('button', { name: 'Launch' });
const log = (page) => page.evaluate(() => window.agentBridgeDemo.host.launchLog);
const script = (page, ...outcomes) => page.evaluate((o) => window.agentBridgeDemo.scriptLaunches(...o), outcomes);

// More options starts open here, as these tests pick what is in it; the short form's own tests start it closed (more: false).
async function openDemo(page, query = '', { more = true } = {}) {
  await page.addInitScript(() => {
    window.__cspViolations = [];
    document.addEventListener('securitypolicyviolation', (e) => window.__cspViolations.push(`${e.violatedDirective} ${e.blockedURI}`));
  });
  if (more) { await page.addInitScript(() => { if (!localStorage.getItem('agent-bridge.app.launchMoreOpen')) { localStorage.setItem('agent-bridge.app.launchMoreOpen', 'open'); } }); }
  await page.goto(`?demo=1&static=1&answerDelay=300${query}`);
  await page.waitForSelector('html[data-demo-ready]');
}

// The Launch page (#179): from the rail, or New on a phone, its title saying what it is for.
async function openTitled(page, title) {
  await go(page, 'launch');
  await expect(panel(page).locator('.launch-title')).toHaveText(title);
}

async function openPanel(page) {
  await openTitled(page, 'Start a session on Demo machine');
  await expect(field(page, 'agent')).toBeVisible();
}

// The background ask made when the machine appears has answered, so what a test then changes at
// the host is not overtaken by an answer already on its way (#1527).
async function settled(page) {
  await expect.poll(() => page.evaluate(() => {
    const d = window.agentBridgeDemo;
    return !!d.page.launchOptions.get(d.host.machine.id)?.options;
  })).toBe(true);
}

test.afterEach(async ({ page }) => {
  expect(await page.evaluate(() => window.__cspViolations ?? [])).toEqual([]);
});

test.describe('on a phone', () => {
  test.use({ viewport: { width: 390, height: 664 }, hasTouch: true });

  // Only a receipt keeps two lines' room in a narrow box: Launch's status is the line it says
  // (#941 review: the receipt's room had spread to it, 20.6 px to 41.2 px).
  test('a one-line launch status takes one line', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    const lines = await status(page).evaluate((el) => {
      el.textContent = 'Session started.';
      return el.getBoundingClientRect().height / parseFloat(getComputedStyle(el).fontSize);
    });
    expect(lines).toBeGreaterThan(1);
    expect(lines).toBeLessThan(2);
  });

  test('a launch sends every setting and the whole prompt, then jumps to the new session\'s card', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    // The machine's defaults are what is picked to begin with.
    await expect(field(page, 'agent')).toHaveValue('copilot');
    await expect(field(page, 'workspace')).toHaveValue('agent-bridge');
    await expect(field(page, 'model')).toHaveValue('claude-opus-5.5');
    await expect(field(page, 'effort')).toHaveValue('');
    // Allow all unless Ask was picked (ui.md 6.15 rule 4), whatever the host's default.
    await expect(field(page, 'permissions')).toHaveValue('allowAll');
    await expect(field(page, 'resume')).toHaveValue('');

    await field(page, 'model').selectOption('gpt-6-sol');
    await field(page, 'effort').selectOption('high');
    await field(page, 'permissions').selectOption('ask');
    // Far past the old card's 255 characters, with a line break the machine flattens.
    const prompt = `Read docs/design.md first.\n${'Then implement the next slice carefully. '.repeat(20)}`;
    await field(page, 'prompt').fill(prompt);
    await launchButton(page).tap();

    await expect(status(page)).toHaveText('Session started in a new worktree.');
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    const [sent] = await log(page);
    expect(sent).toEqual({
      request: expect.stringMatching(UUID), agent: 'copilot', workspace: 'agent-bridge',
      model: 'gpt-6-sol', effort: 'high', context: '', permissions: 'ask', prompt, fleetName: 'Copilot agent-bridge',
    });
    const id = await page.evaluate(() => window.agentBridgeDemo.launches.get('demo').detail.session);
    // Jumped to: its session's view, pushed on a phone (#179).
    const card = view(page, id);
    await expect(card).toBeInViewport();
    await expect(card).toHaveAttribute('data-status', 'working');
    await expect(field(page, 'prompt')).toHaveValue('');
  });

  // The short form (ui.md 6.15 rule 1, #7719): More options is closed the first time, and what in it differs from the defaults is named
  // beside it; open or closed is kept for the next visit.
  test('More options starts closed and names what in it differs from the defaults', async ({ page }) => {
    await openDemo(page, '', { more: false });
    await openPanel(page);
    const more = panel(page).locator('.launch-more');
    const summary = panel(page).locator('.launch-more-summary');
    await expect(more).not.toHaveAttribute('open');
    await expect(field(page, 'model')).toBeHidden();
    await expect(summary).toBeHidden();
    const order = await panel(page).locator('.launch-form > *:not([hidden])').evaluateAll((els) => els.map((el) => (el.matches('.launch-field') ? el.querySelector('[name]').getAttribute('name') : el.className)));
    expect(order).toEqual(['agent', 'workspace', 'launch-resume-link', 'prompt', 'fleetName', 'launch-more', 'row']);

    await panel(page).locator('.launch-more > summary').tap();
    await field(page, 'model').selectOption('gpt-6-sol');
    await field(page, 'permissions').selectOption('ask');
    await panel(page).locator('.launch-more > summary').tap();
    // Closed is kept on the toggle event too, and the summary's words come from the form's change events, not that toggle: wait for
    // closed to be kept before the reload, as for open below.
    await expect(more).not.toHaveAttribute('open');
    await expect.poll(() => page.evaluate(() => localStorage.getItem('agent-bridge.app.launchMoreOpen'))).toBe('closed');
    await expect(summary).toHaveText('Model gpt-6-sol · Ask permission');
    await expect(panel(page).locator('#launch-more-description')).toHaveText('Model gpt-6-sol · Ask permission');
    await field(page, 'model').evaluate((s) => { s.value = 'claude-opus-5.5'; s.dispatchEvent(new Event('change', { bubbles: true })); });
    await expect(summary).toHaveText('Ask permission');

    await page.reload();
    await page.waitForSelector('html[data-demo-ready]');
    await go(page, 'launch');
    await expect(more).not.toHaveAttribute('open');
    await panel(page).locator('.launch-more > summary').tap();
    // Open is kept on the details' toggle event, which comes as a task a few milliseconds after the tap's click: a reload sent at
    // once got in first on a loaded runner, so nothing was kept and it came back closed. The tap opened it, and it was kept; then reload.
    await expect(more).toHaveAttribute('open');
    await expect.poll(() => page.evaluate(() => localStorage.getItem('agent-bridge.app.launchMoreOpen'))).toBe('open');
    await page.reload();
    await page.waitForSelector('html[data-demo-ready]');
    await go(page, 'launch');
    await expect(more).toHaveAttribute('open');
  });

  // ui.md 6.15 rule 4 (#7711): what is picked is remembered on the machine, tuning by agent; one no longer offered falls back to the
  // default with a note at its control, and is never sent.
  test('Launch remembers what was picked on the machine and says when a remembered choice is gone', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await field(page, 'model').selectOption('gpt-6-sol');
    await field(page, 'effort').selectOption('high');
    await field(page, 'permissions').selectOption('ask');
    const reopen = async () => { await page.reload(); await page.waitForSelector('html[data-demo-ready]'); await openPanel(page); };
    await reopen();
    await expect(field(page, 'model')).toHaveValue('gpt-6-sol');
    await expect(field(page, 'effort')).toHaveValue('high');
    await expect(field(page, 'permissions')).toHaveValue('ask');
    await expect(panel(page).locator('.launch-gone:not([hidden])')).toHaveCount(0);

    await page.evaluate(() => {
      const all = JSON.parse(localStorage.getItem('agent-bridge.app.launchChoices'));
      const [id] = Object.keys(all);
      all[id].workspace = 'retired-folder';
      all[id].agents.copilot.model = 'retired-model';
      localStorage.setItem('agent-bridge.app.launchChoices', JSON.stringify(all));
    });
    await reopen();
    await expect(field(page, 'workspace')).toHaveValue('agent-bridge');
    await expect(panel(page).locator('.launch-gone:not([hidden])')).toHaveText([
      'retired-folder is no longer offered on Demo machine. Using the default.',
      'retired-model is no longer offered on Demo machine. Using the default.',
    ]);
    await field(page, 'model').selectOption('gpt-6-sol');
    await expect(panel(page).locator('.launch-gone:not([hidden])')).toHaveCount(1);
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    const [sent] = await log(page);
    expect(sent).toMatchObject({ workspace: 'agent-bridge', model: 'gpt-6-sol', effort: 'high', permissions: 'ask' });
  });

  // #7711 L7e (Q6): the Profile picked is remembered on the machine for that agent; another agent starts from its own, and one no longer
  // offered falls back to the default with its note and is never sent.
  test('Launch remembers the profile picked for each agent and says when it is gone', async ({ page }) => {
    await page.addInitScript(() => {
      let demo;
      Object.defineProperty(window, 'agentBridgeDemo', { configurable: true, get: () => demo, set: (v) => {
        demo = v;
        const profiles = JSON.parse(sessionStorage.getItem('profiles') ?? '["work","home"]');
        const agents = v.host.launchOptions.agents.map((a) => (a.id === 'copilot' ? { ...a, profiles, defaults: { ...a.defaults, profile: 'home' } } : { ...a, profiles: ['home'] }));
        v.host.launchOptions = { ...v.host.launchOptions, agents };
      } });
    });
    await openDemo(page);
    await openPanel(page);
    await expect(field(page, 'profile')).toHaveValue('home');
    await field(page, 'profile').selectOption('work');
    await field(page, 'agent').selectOption('codex');
    await expect(field(page, 'profile')).toHaveValue('');
    const reopen = async () => { await page.reload(); await page.waitForSelector('html[data-demo-ready]'); await openPanel(page); };
    await reopen();
    await field(page, 'agent').selectOption('copilot');
    await expect(field(page, 'profile')).toHaveValue('work');
    await expect(panel(page).locator('.launch-gone:not([hidden])')).toHaveCount(0);

    await page.evaluate(() => sessionStorage.setItem('profiles', '["home"]'));
    await reopen();
    await expect(field(page, 'profile')).toHaveValue('home');
    await expect(panel(page).locator('.launch-gone:not([hidden])')).toHaveText(['work is no longer offered on Demo machine. Using the default.']);
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    expect((await log(page))[0]).toMatchObject({ agent: 'copilot', profile: 'home' });
  });

  // #7711 L7e: an agent with no profiles between leaves no old scope behind, so a remembered profile offered again meanwhile comes back.
  test('A remembered profile offered again while an agent without profiles is picked comes back', async ({ page }) => {
    await page.addInitScript(() => {
      let demo;
      Object.defineProperty(window, 'agentBridgeDemo', { configurable: true, get: () => demo, set: (v) => {
        demo = v;
        const profiles = JSON.parse(sessionStorage.getItem('profiles') ?? '["work","home"]');
        const agents = v.host.launchOptions.agents.map((a) => (a.id === 'copilot' ? { ...a, profiles, defaults: { ...a.defaults, profile: 'home' } } : { ...a, profiles: undefined }));
        v.host.launchOptions = { ...v.host.launchOptions, agents };
      } });
    });
    await openDemo(page);
    await openPanel(page);
    await field(page, 'profile').selectOption('work');
    await page.evaluate(() => sessionStorage.setItem('profiles', '["home"]'));
    await page.reload();
    await page.waitForSelector('html[data-demo-ready]');
    await openPanel(page);
    await expect(field(page, 'profile')).toHaveValue('home');
    await field(page, 'agent').selectOption('codex');
    await page.evaluate(() => {
      const h = window.agentBridgeDemo.host;
      h.launchOptions = { ...h.launchOptions, agents: h.launchOptions.agents.map((a) => (a.id === 'copilot' ? { ...a, profiles: ['work', 'home'] } : a)) };
    });
    await panel(page).getByRole('button', { name: 'Reload choices' }).click();
    await expect(panel(page).getByRole('button', { name: 'Reload choices' })).toBeEnabled();
    await field(page, 'agent').selectOption('copilot');
    await expect(field(page, 'profile')).toHaveValue('work');
  });
  // ui.md 6.15 rule 9 and 9.1 A6 (#7714): a control is named by its label alone, its note is its description, and a failure is said
  // assertively, once.
  test('a note at a control is its description, not its name, and a failed launch is said once, on the alert line (#7714)', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await expect(field(page, 'prompt')).toHaveAccessibleName('First message');
    await expect(field(page, 'fleetName')).toHaveAccessibleName('Fleet name');
    await field(page, 'workspace').selectOption('notes');
    await page.evaluate(() => {
      const all = JSON.parse(localStorage.getItem('agent-bridge.app.launchChoices'));
      for (const id of Object.keys(all)) { all[id].workspace = 'retired-folder'; }
      localStorage.setItem('agent-bridge.app.launchChoices', JSON.stringify(all));
    });
    await page.reload();
    await page.waitForSelector('html[data-demo-ready]');
    await openPanel(page);
    await expect(field(page, 'workspace')).toHaveAccessibleName('Workspace');
    await expect(field(page, 'workspace')).toHaveAccessibleDescription('retired-folder is no longer offered on Demo machine. Using the default.');

    await script(page, { outcome: 'refused', reason: 'the headless launch store has no room' });
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'refused');
    const said = await status(page).textContent();
    expect(said).toMatch(/\S/);
    await expect(page.locator('.receipt-alert')).toHaveText(said);
    await expect(status(page)).toHaveAttribute('aria-live', 'off');
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    await expect(status(page)).toHaveAttribute('aria-live', 'polite');
  });

  // #8002: a failure is said once per launch attempt or press, not each time it is shown again.
  test('a failed launch shown again is not said again, and a new failure or local complaint is', async ({ page }) => {
    const alertLine = page.locator('.receipt-alert');
    const hush = () => page.evaluate(() => { document.querySelector('.receipt-alert').textContent = ''; });
    await openDemo(page, '&machines=2');
    await openPanel(page);
    await script(page, { outcome: 'refused', reason: 'the headless launch store has no room' });
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'refused');
    const failed = await status(page).textContent();
    await expect(alertLine).toHaveText(failed);
    // Another machine picked and back: the same failure, shown again, is not said again.
    await hush();
    await field(page, 'machine').selectOption('demo-laptop');
    await expect(panel(page)).not.toHaveAttribute('data-launch', 'refused');
    await field(page, 'machine').selectOption('demo');
    await expect(panel(page)).toHaveAttribute('data-launch', 'refused');
    await page.waitForTimeout(300);
    await expect(alertLine).toHaveText('');
    // The form's own complaint is said; when it is cleared, the launch failure under it is not said again.
    await field(page, 'agent').selectOption('codex');
    await launchButton(page).tap();
    await expect(alertLine).toHaveText('Not launched: Codex starts its session only on a first message; give it a prompt.');
    await hush();
    await field(page, 'prompt').fill('Add pagination.');
    await expect(panel(page)).not.toHaveAttribute('data-launch', 'invalid');
    await page.waitForTimeout(300);
    await expect(alertLine).toHaveText('');
    // The same complaint on a new press is said again, and so is a new launch's failure.
    await field(page, 'prompt').fill('');
    await launchButton(page).tap();
    await expect(alertLine).toHaveText('Not launched: Codex starts its session only on a first message; give it a prompt.');
    await field(page, 'prompt').fill('Add pagination.');
    await hush();
    await script(page, { outcome: 'refused', reason: 'the headless launch store has no room' });
    await launchButton(page).tap();
    await expect(alertLine).not.toHaveText('');
  });

  test('a machine\'s failed launch is not said again however many local complaints came after it', async ({ page }) => {
    const alertLine = page.locator('.receipt-alert');
    const hush = () => page.evaluate(() => { document.querySelector('.receipt-alert').textContent = ''; });
    await openDemo(page);
    await openPanel(page);
    await script(page, { outcome: 'refused', reason: 'the headless launch store has no room' });
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'refused');
    await field(page, 'agent').selectOption('codex');
    for (let i = 0; i < 65; i++) { await launchButton(page).click(); }
    await expect(alertLine).toHaveText('Not launched: Codex starts its session only on a first message; give it a prompt.');
    await hush();
    await field(page, 'prompt').fill('Add pagination.');
    await expect(panel(page)).toHaveAttribute('data-launch', 'refused');
    await page.waitForTimeout(300);
    await expect(alertLine).toHaveText('');
  });

  test('a remembered workspace no longer offered falls back to the configured default, not the first offered (#7961)', async ({ page }) => {
    await page.addInitScript(() => {
      let demo;
      Object.defineProperty(window, 'agentBridgeDemo', { configurable: true, get: () => demo, set: (v) => {
        demo = v;
        v.host.launchOptions = { ...v.host.launchOptions, defaults: { ...v.host.launchOptions.defaults, workspace: 'notes' } };
      } });
    });
    await openDemo(page);
    await openPanel(page);
    await expect(field(page, 'workspace')).toHaveValue('notes');
    await field(page, 'workspace').selectOption('agent-bridge');
    await page.evaluate(() => {
      const all = JSON.parse(localStorage.getItem('agent-bridge.app.launchChoices'));
      for (const id of Object.keys(all)) { all[id].workspace = 'retired-folder'; }
      localStorage.setItem('agent-bridge.app.launchChoices', JSON.stringify(all));
    });
    await page.reload();
    await page.waitForSelector('html[data-demo-ready]');
    await openPanel(page);
    await expect(field(page, 'workspace')).toHaveValue('notes');
    await expect(panel(page).locator('.launch-gone:not([hidden])')).toHaveText(['retired-folder is no longer offered on Demo machine. Using the default.']);
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    expect((await log(page))[0]).toMatchObject({ workspace: 'notes' });
  });

  // Checked every time the form is drawn (rule 4), not only when the machine is picked: choices that change while it is open say so.
  test('a remembered choice the machine stops offering while the form is open is named at its control', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await settled(page);
    await field(page, 'workspace').selectOption('notes');
    await field(page, 'model').selectOption('gpt-6-sol');
    await page.evaluate(() => {
      const h = window.agentBridgeDemo.host;
      const agents = h.launchOptions.agents.map((a) => (a.id === 'copilot' ? { ...a, models: a.models.filter((m) => m !== 'gpt-6-sol') } : a));
      h.launchOptions = { ...h.launchOptions, agents, workspaces: h.launchOptions.workspaces.filter((w) => w.label !== 'notes') };
    });
    await panel(page).getByRole('button', { name: 'Reload choices' }).click();
    await expect(field(page, 'workspace')).toHaveValue('agent-bridge');
    await expect(field(page, 'model')).toHaveValue('claude-opus-5.5');
    await expect(panel(page).locator('.launch-gone:not([hidden])')).toHaveText([
      'notes is no longer offered on Demo machine. Using the default.',
      'gpt-6-sol is no longer offered on Demo machine. Using the default.',
    ]);
    // Said once: the next draw keeps the note, and names nothing again.
    await panel(page).getByRole('button', { name: 'Reload choices' }).click();
    await expect(panel(page).locator('.launch-gone:not([hidden])')).toHaveCount(2);
  });

  // More options looks clickable (ui.md 6.15 rule 9): a bordered row whose chevron turns when it opens, not bare text.
  test('More options is drawn as a bordered row with a chevron that turns when it opens', async ({ page }) => {
    await openDemo(page, '', { more: false });
    await openPanel(page);
    const toggle = panel(page).locator('.launch-more > summary');
    const look = () => toggle.evaluate((el) => {
      const s = getComputedStyle(el); const c = getComputedStyle(el, '::after');
      return { cursor: s.cursor, border: s.borderTopStyle, chevron: c.content !== 'none' && c.borderRightStyle === 'solid', turn: c.transform };
    });
    const closed = await look();
    expect(closed).toMatchObject({ cursor: 'pointer', border: 'solid', chevron: true });
    await toggle.tap();
    await expect(panel(page).locator('.launch-more')).toHaveAttribute('open');
    await expect.poll(async () => (await look()).turn).not.toBe(closed.turn);
  });

  test('Resume a session opens More options at Resume, and a session picked is named beside it once closed', async ({ page }) => {
    await openDemo(page, '', { more: false });
    await openPanel(page);
    await panel(page).getByRole('button', { name: 'Resume a session' }).tap();
    await expect(panel(page).locator('.launch-more')).toHaveAttribute('open');
    await expect(field(page, 'resume')).toBeFocused();
    await field(page, 'resume').selectOption(RESUMABLE);
    const title = await field(page, 'resume').evaluate((s) => s.selectedOptions[0].textContent.split(' · ')[0]);
    await panel(page).locator('.launch-more > summary').tap();
    await expect(panel(page).locator('.launch-more-summary')).toHaveText(`Resume: ${title}`);
  });

  // The fleet name box (#7614): a new session's name, as typed; one the host would refuse is not sent; it clears once its session
  // started, as that session holds it; resuming has none.
  test('a fleet name goes with a new session, and a name the host would refuse or a resume sends none', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await field(page, 'fleetName').fill('SG (bad) name!');
    await launchButton(page).tap();
    await expect(status(page)).toContainText('a fleet name is 1 to 64');
    expect(await log(page)).toEqual([]);

    // Spaces at either end are refused, as the host refuses them, not trimmed away (#7713).
    await field(page, 'fleetName').fill(' SG Headless 1 ');
    await expect(panel(page).locator('.launch-name-error')).toHaveText('A fleet name has no space at either end.');
    await launchButton(page).tap();
    await expect(status(page)).toHaveText('Not launched: a fleet name has no space at either end.');
    expect(await log(page)).toEqual([]);

    await field(page, 'fleetName').fill('SG Headless 1');
    await launchButton(page).tap();
    await expect(status(page)).toHaveText('Session started in a new worktree.');
    expect((await log(page))[0].fleetName).toBe('SG Headless 1');
    await expect(field(page, 'fleetName')).toHaveValue('Copilot agent-bridge');

    await go(page, 'launch');
    await field(page, 'resume').selectOption(RESUMABLE);
    await expect(field(page, 'fleetName')).toBeHidden();
  });

  // ui.md 6.15 rule 5 (#7713): suggested from the agent and workspace, past a name a live session holds or this page launched with;
  // an edit or a clear outlives a redraw, and a clear sends none.
  test('the fleet name is suggested past a taken name, and an edit or a clear is kept', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    const name = field(page, 'fleetName');
    const error = panel(page).locator('.launch-name-error');
    await expect(name).toHaveValue('Copilot agent-bridge');
    await launchButton(page).tap();
    await expect(status(page)).toHaveText('Session started in a new worktree.');
    expect((await log(page))[0].fleetName).toBe('Copilot agent-bridge');
    await go(page, 'launch');
    await expect(name).toHaveValue('Copilot agent-bridge 2');

    await page.evaluate(() => { const at = new Date().toISOString(); window.agentBridgeDemo.upsert({ id: 'listed-1', agent: 'copilot', title: 'Codex agent-bridge', cwd: 'C:\\Users\\demo\\repos\\agent-bridge', status: 'idle', statusSince: at, startedAt: at, updatedAt: at, processId: 4300 }); });
    await field(page, 'agent').selectOption('codex');
    await expect(name).toHaveValue('Codex agent-bridge 2');
    await name.fill('Codex agent-bridge');
    await expect(error).toHaveText('A live session is already named Codex agent-bridge.');
    await expect(name).toHaveAttribute('aria-describedby', 'launch-fleet-name-error');
    await field(page, 'prompt').fill('Add pagination.');
    await launchButton(page).tap();
    await expect(status(page)).toContainText('a live session is already named Codex agent-bridge');

    // That session ends: once the choices are drawn again, the name is free, and the edit is kept.
    await page.evaluate(() => window.agentBridgeDemo.remove('listed-1'));
    await page.evaluate(() => window.agentBridgeDemo.launchPanel.refresh());
    await expect(error).toBeHidden();
    await expect(name).not.toHaveAttribute('aria-invalid', 'true');
    await expect(name).toHaveValue('Codex agent-bridge');

    await name.fill('');
    await expect(error).toBeHidden();
    await field(page, 'agent').selectOption('copilot');
    await expect(name).toHaveValue('');
    await launchButton(page).tap();
    await expect(status(page)).toHaveText('Session started in a new worktree.');
    expect((await log(page)).at(-1).fleetName).toBeUndefined();

    // That launch used the clear: the blank box is suggested afresh, as after a named launch (#7970).
    await expect(name).toHaveValue('Copilot agent-bridge 2');
    await openPanel(page);
    await field(page, 'agent').selectOption('codex');
    await expect(name).toHaveValue('Codex agent-bridge');
  });

  test('a clear made on one machine is suggested afresh once an unnamed launch on another starts', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    const name = field(page, 'fleetName');
    await name.fill('');
    await page.evaluate(() => window.agentBridgeDemo.host.holdResponses());
    await launchButton(page).tap();
    await expect.poll(async () => (await log(page)).length).toBe(1);
    expect((await log(page))[0].fleetName).toBeUndefined();
    await page.evaluate(() => window.agentBridgeDemo.launchPanel.setTarget(null));
    await page.evaluate(() => window.agentBridgeDemo.host.releaseResponses());
    // Settled while no machine is picked: one settled after retarget opens its session instead (#10207).
    await expect.poll(() => page.evaluate(() => window.agentBridgeDemo.launches.get('demo')?.state)).toBe('done');
    await page.evaluate(() => window.agentBridgeDemo.retarget());
    await field(page, 'agent').selectOption('codex');
    await expect(name).toHaveValue('Codex agent-bridge');
  });

  test('a session that takes the typed fleet name marks the box at once, before Launch is pressed', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    const name = field(page, 'fleetName');
    await name.fill('Taken later');
    await expect(name).not.toHaveAttribute('aria-invalid', 'true');
    await page.evaluate(() => { const at = new Date().toISOString(); window.agentBridgeDemo.upsert({ id: 'taker-1', agent: 'copilot', title: 'Taken later', cwd: 'C:\\Users\\demo\\repos\\agent-bridge', status: 'idle', statusSince: at, startedAt: at, updatedAt: at, processId: 4301 }); });
    await expect(panel(page).locator('.launch-name-error')).toHaveText('A live session is already named Taken later.');
    await expect(name).toHaveAttribute('aria-invalid', 'true');
  });

  test('a launch that starts after another machine was picked still holds its fleet name: it is not suggested again', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await expect(field(page, 'fleetName')).toHaveValue('Copilot agent-bridge');
    await page.evaluate(() => window.agentBridgeDemo.host.holdResponses());
    await launchButton(page).tap();
    await expect.poll(async () => (await log(page)).length).toBe(1);
    await page.evaluate(() => window.agentBridgeDemo.launchPanel.setTarget(null));
    await page.evaluate(() => window.agentBridgeDemo.host.releaseResponses());
    // Settled while no machine is picked: one settled after retarget opens its session instead (#10207).
    await expect.poll(() => page.evaluate(() => window.agentBridgeDemo.launches.get('demo')?.state)).toBe('done');
    await page.evaluate(() => window.agentBridgeDemo.retarget());
    await field(page, 'agent').selectOption('codex');
    await field(page, 'agent').selectOption('copilot');
    await expect(field(page, 'fleetName')).toHaveValue('Copilot agent-bridge 2');
  });

  test('a fleet name edited to differ only by spaces while its launch runs is kept, its problem shown, once it starts', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    const name = field(page, 'fleetName');
    await name.fill('Team');
    await page.evaluate(() => window.agentBridgeDemo.host.holdResponses());
    await launchButton(page).tap();
    await expect.poll(async () => (await log(page)).length).toBe(1);
    await name.fill(' Team ');
    await page.evaluate(() => window.agentBridgeDemo.host.releaseResponses());
    await expect(status(page)).toHaveText(/^Session started/);
    await expect(name).toHaveValue(' Team ');
    await expect(panel(page).locator('.launch-name-error')).toHaveText('A fleet name has no space at either end.');
  });

  test('resuming a session reopens it in its own folder: no workspace is sent, and it leaves the list', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await field(page, 'resume').selectOption(RESUMABLE);
    await expect(field(page, 'workspace')).toBeHidden();
    await expect(panel(page).locator('.launch-note')).toHaveText('A resumed session reopens in its own folder.');
    // A Copilot session resumes only in a launcher for Copilot sessions.
    await expect(field(page, 'agent').locator('option')).toHaveText(['Copilot']);
    await launchButton(page).tap();

    await expect(status(page)).toHaveText('Session started.');
    const [sent] = await log(page);
    expect(sent.resume).toBe(RESUMABLE);
    expect(sent.workspace).toBeUndefined();
    await expect(view(page, RESUMABLE)).toBeInViewport();
    await expect(field(page, 'resume').locator(`option[value="${RESUMABLE}"]`)).toHaveCount(0);
  });

  test('a start whose outcome names no session says to open it from the list, and opens nothing (#973)', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await script(page, { outcome: 'started', session: null });
    await field(page, 'prompt').fill('Add pagination.');
    await launchButton(page).tap();

    await expect(status(page)).toHaveText('Session started in a new worktree. Open it from the list.');
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    await expect(panel(page).locator('.launch-open')).toBeHidden();
    await expect(field(page, 'prompt')).toHaveValue('');
    await page.waitForTimeout(1000);
    await expect(page.locator('.session-view:visible')).toHaveCount(0);
  });

  test('an agent that starts only on a first message is not launched without one, and nothing is sent', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await field(page, 'agent').selectOption('codex');
    // Codex offers no context sizes, so there is nothing to pick.
    await expect(field(page, 'context')).toBeHidden();
    await expect(field(page, 'model')).toHaveValue('');
    await launchButton(page).tap();
    await expect(status(page)).toHaveText('Not launched: Codex starts its session only on a first message; give it a prompt.');
    await field(page, 'prompt').fill('/clear');
    await launchButton(page).tap();
    await expect(status(page)).toHaveText(/^Not launched: a prompt cannot start with \//);
    expect(await log(page)).toEqual([]);
  });

  test('the form\'s own complaint stays through the machine\'s lists and goes when a setting changes', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await field(page, 'agent').selectOption('codex');
    await launchButton(page).tap();
    await expect(status(page)).toHaveText('Not launched: Codex starts its session only on a first message; give it a prompt.');
    // The machine's list comes in again, redrawing the panel: nothing the person did has changed.
    await page.evaluate(() => window.agentBridgeDemo.retarget());
    await page.waitForTimeout(600);
    await expect(status(page)).toHaveText('Not launched: Codex starts its session only on a first message; give it a prompt.');
    // The prompt it asked for is typed: what the line was about has changed.
    await field(page, 'prompt').fill('Add pagination.');
    await expect(status(page)).toHaveText('');
    expect(await log(page)).toEqual([]);
  });

  test('"Try again in a moment" goes once the moment has passed', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await script(page, 'busy');
    await launchButton(page).tap();
    await expect(status(page)).toHaveText(/Try again in a moment\.$/);
    await page.waitForTimeout(1000);
    await expect(status(page)).toHaveText(/Try again in a moment\.$/);
    await expect(status(page)).toHaveText('', { timeout: 4000 });
    await expect(launchButton(page)).toBeEnabled();
  });

  test('busy says why and starts nothing, and the next press is a new launch', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await script(page, 'busy');
    await launchButton(page).tap();
    await expect(status(page)).toHaveText(/^Not launched: a session this machine launched is waiting at its folder trust prompt; answer it at the machine\. Try again in a moment\.$/);
    await expect(launchButton(page)).toBeEnabled();
    await launchButton(page).tap();
    await expect(status(page)).toHaveText('Session started in a new worktree.');
    const [first, second] = await log(page);
    expect(second.request).not.toBe(first.request);
  });

  test('a launch whose response is lost is resent with the same request, and starts once', async ({ page }) => {
    await openDemo(page, '&timeout=1000&retry=200');
    await openPanel(page);
    await script(page, { outcome: 'started', drop: true });
    await launchButton(page).tap();
    await expect(status(page)).toHaveText('Session started in a new worktree.', { timeout: 10000 });
    const sent = await log(page);
    expect(sent.length).toBeGreaterThan(1);
    expect(new Set(sent.map((s) => s.request)).size).toBe(1);
    expect(await page.evaluate(() => window.agentBridgeDemo.host.launches.size)).toBe(1);
  });

  test('a machine that does not admit a headless launch offers no Headless tick', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    const tick = field(page, 'headless');
    await expect(tick).toBeHidden();
  });

  // Owner decision (Dec 15): headless by default. The tick shows only while the machine admits it, for a new Copilot session in a plain
  // workspace, ticked; a new worktree hides it and launches a console session; it is ticked again after a launch starts.
  test('Headless is offered ticked only while the machine admits it, for a new Copilot session in a plain workspace', async ({ page }) => {
    await openDemo(page);
    await page.evaluate(() => { const h = window.agentBridgeDemo.host; h.launchOptions = { ...h.launchOptions, headless: true }; });
    await openPanel(page);
    const tick = field(page, 'headless');
    // The default workspace is a new worktree: no tick, and the launch goes as a console session.
    await expect(tick).toBeHidden();
    await expect(field(page, 'effort')).toBeVisible();
    await field(page, 'workspace').selectOption('notes');
    await expect(tick).toBeVisible();
    await expect(tick).toBeChecked();
    // Ticked or not, effort stays shown and is sent: a headless start applies it as a console one does (#8288, #8424).
    await expect(field(page, 'effort')).toBeVisible();
    await tick.uncheck();
    await expect(field(page, 'effort')).toBeVisible();
    await tick.check();
    await expect(field(page, 'effort')).toBeVisible();
    await field(page, 'agent').selectOption('codex');
    await expect(tick).toBeHidden();
    await field(page, 'agent').selectOption('copilot');
    await field(page, 'resume').selectOption(RESUMABLE);
    await expect(tick).toBeHidden();
    // Ticked but not shown: a resume goes without it.
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    expect((await log(page))[0].headless).toBeUndefined();
    await openPanel(page);
    await field(page, 'resume').selectOption('');
    await field(page, 'workspace').selectOption('agent-bridge');
    await expect(tick).toBeHidden();
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    expect((await log(page))[1].headless).toBeUndefined();
    await openPanel(page);
    await field(page, 'workspace').selectOption('notes');
    await expect(tick).toBeChecked();
    await field(page, 'effort').selectOption('high');
    await field(page, 'prompt').fill('Hello.');
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    const [, , sent] = await log(page);
    expect(sent).toMatchObject({ agent: 'copilot', workspace: 'notes', headless: true, effort: 'high', prompt: 'Hello.' });
    await expect(tick).toBeChecked();
  });

  // L1b: while the machine says the person's agents.headless.forms is off, a ticked Copilot Headless tick says its forms are cancelled.
  test('a ticked Headless tick says agent forms are off while the machine says so', async ({ page }) => {
    await openDemo(page);
    await page.evaluate(() => { const h = window.agentBridgeDemo.host; h.launchOptions = { ...h.launchOptions, headless: true, headlessForms: false }; });
    await openPanel(page);
    const tick = field(page, 'headless');
    const hint = panel(page).locator('.launch-forms-off');
    await field(page, 'workspace').selectOption('notes');
    await expect(tick).toBeChecked();
    await expect(hint).toBeVisible();
    await expect(hint).toHaveText("Agent forms are off on this machine: a headless session's forms are cancelled.");
    await tick.uncheck();
    await expect(hint).toBeHidden();
    await tick.check();
    await expect(hint).toBeVisible();
    await field(page, 'workspace').selectOption('agent-bridge');
    await expect(hint).toBeHidden();
  });

  test('a ticked Headless tick says nothing of forms while the machine leaves them on', async ({ page }) => {
    await openDemo(page);
    await page.evaluate(() => { const h = window.agentBridgeDemo.host; h.launchOptions = { ...h.launchOptions, headless: true }; });
    await openPanel(page);
    await field(page, 'workspace').selectOption('notes');
    await expect(field(page, 'headless')).toBeChecked();
    await expect(panel(page).locator('.launch-forms-off')).toBeHidden();
  });

  // #8558: a machine that says a headless launch needs Allow all (a headless session cannot answer permission prompts): with Ask picked the
  // tick hides, a note says why, and the launch goes as a console session; Allow all shows it again, ticked.
  test('Headless hides with Ask where the machine says it needs Allow all', async ({ page }) => {
    await openDemo(page);
    await page.evaluate(() => { const h = window.agentBridgeDemo.host; h.launchOptions = { ...h.launchOptions, headless: true, headlessPermissions: 'allowAll' }; });
    await openPanel(page);
    await field(page, 'workspace').selectOption('notes');
    const tick = field(page, 'headless');
    const needs = panel(page).locator('.launch-headless-needs');
    await field(page, 'permissions').selectOption({ label: 'Ask permission' });
    await expect(tick).toBeHidden();
    await expect(needs).toBeVisible();
    await field(page, 'permissions').selectOption({ label: 'Allow all' });
    await expect(tick).toBeVisible();
    await expect(tick).toBeChecked();
    await expect(needs).toBeHidden();
    await field(page, 'permissions').selectOption({ label: 'Ask permission' });
    await expect(tick).toBeHidden();
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    expect((await log(page))[0].headless).toBeUndefined();
  });

  // A headless Codex launch (#8089's desktop form): its own tick, unticked by default and after every launch; Plan mode under it, only
  // while ticked; and (#8558) only with Allow all picked, as nothing answers its approval requests yet: with Ask it hides and says so.
  test('Codex keeps its own Headless tick, with Plan mode under it, and asks for Allow all', async ({ page }) => {
    await openDemo(page);
    await page.evaluate(() => {
      const h = window.agentBridgeDemo.host;
      const agents = h.launchOptions.agents.map((a) => (a.id === 'codex' ? { ...a, headless: true, plan: true } : a));
      h.launchOptions = { ...h.launchOptions, headless: true, agents };
    });
    await openPanel(page);
    await field(page, 'workspace').selectOption('notes');
    const tick = field(page, 'headless');
    const plan = field(page, 'plan');
    const needs = panel(page).locator('.launch-headless-needs');
    await expect(tick).toBeChecked();
    await field(page, 'agent').selectOption('codex');
    await field(page, 'permissions').selectOption({ label: 'Ask permission' });
    await expect(tick).toBeHidden();
    await expect(needs).toBeVisible();
    await field(page, 'permissions').selectOption({ label: 'Allow all' });
    await expect(needs).toBeHidden();
    await expect(tick).toBeVisible();
    await expect(tick).not.toBeChecked();
    await expect(plan).toBeHidden();
    await tick.check();
    await expect(plan).toBeVisible();
    await expect(plan).not.toBeChecked();
    // Hidden unticks it: ticked again, it is an explicit choice again.
    await plan.check();
    await tick.uncheck();
    await expect(plan).toBeHidden();
    await tick.check();
    await expect(plan).not.toBeChecked();
    await plan.check();
    // Copilot's tick is its own, left as it was.
    await field(page, 'agent').selectOption('copilot');
    await expect(tick).toBeChecked();
    await expect(plan).toBeHidden();
    await field(page, 'agent').selectOption('codex');
    await expect(tick).toBeChecked();
    await plan.check();
    await field(page, 'prompt').fill('Plan it.');
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    const [sent] = await log(page);
    expect(sent).toMatchObject({ agent: 'codex', workspace: 'notes', headless: true, plan: true, prompt: 'Plan it.' });
    expect(sent.effort).toBeUndefined();
    await openPanel(page);
    await field(page, 'agent').selectOption('codex');
    await expect(tick).not.toBeChecked();
    await expect(plan).toBeHidden();
    await field(page, 'agent').selectOption('copilot');
    await expect(tick).toBeChecked();
  });

  test('a ticked launch whose send fails leaves Headless unticked, and Try again resends it headless', async ({ page }) => {
    await openDemo(page);
    await page.evaluate(() => { const h = window.agentBridgeDemo.host; h.launchOptions = { ...h.launchOptions, headless: true }; });
    await openPanel(page);
    await field(page, 'workspace').selectOption('notes');
    const tick = field(page, 'headless');
    await expect(tick).toBeChecked();
    // The machine answers the launch with an error, not an outcome: the send failed.
    const caps = await page.evaluate(() => {
      const h = window.agentBridgeDemo.host;
      const was = h.capabilities;
      h.capabilities = was.filter((c) => c !== 'sessions.launch');
      return was;
    });
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'failed');
    await expect(tick).not.toBeChecked();
    // Try again is the same launch, still headless: only a fresh press goes as a console session.
    await page.evaluate((was) => { window.agentBridgeDemo.host.capabilities = was; }, caps);
    await panel(page).getByRole('button', { name: 'Try again' }).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    const [sent] = await log(page);
    expect(sent).toMatchObject({ workspace: 'notes', headless: true });
  });

  test('a refusal naming a model no longer offered says so and focuses Model, in More options opened for it (#7712)', async ({ page }) => {
    await openDemo(page, '', { more: false });
    await openPanel(page);
    await expect(panel(page).locator('.launch-more')).not.toHaveAttribute('open');
    await page.evaluate(() => window.agentBridgeDemo.scriptLaunches({ outcome: 'refused', reason: "model not offered by Demo machine: 'gpt-x' for Copilot; it offers a" }));
    await launchButton(page).tap();
    await expect(status(page)).toHaveText("Not launched: Demo machine doesn't offer gpt-x.");
    await expect(panel(page).locator('.launch-more')).toHaveAttribute('open');
    await expect(field(page, 'model')).toBeFocused();
  });

  test('picking another value for the setting a refusal named ends "doesn\'t offer" there; another setting does not (ui.md §6.15 rule 8)', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await page.evaluate(() => window.agentBridgeDemo.scriptLaunches({ outcome: 'refused', reason: "model not offered by Demo machine: 'gpt-x' for Copilot; it offers a" }));
    await launchButton(page).tap();
    await expect(status(page)).toHaveText("Not launched: Demo machine doesn't offer gpt-x.");
    await field(page, 'prompt').fill('hello');
    await expect(status(page)).toHaveText("Not launched: Demo machine doesn't offer gpt-x.");
    const model = field(page, 'model');
    const other = await model.evaluate((s) => [...s.options].find((o) => !o.selected)?.value);
    await model.selectOption(other);
    await expect(status(page)).toHaveText('');
    await expect(panel(page)).toHaveAttribute('data-launch', 'refused');
    // A redraw from the machine's list does not bring it back.
    await page.evaluate(() => { const at = new Date().toISOString(); window.agentBridgeDemo.upsert({ id: 'redraw-7968', agent: 'copilot', title: 'Redraw.', cwd: 'C:\\Users\\demo\\repos\\notes', status: 'idle', statusSince: at, startedAt: at, updatedAt: at, processId: 4300, activity: { turnCount: 0 } }); });
    await expect(status(page)).toHaveText('');
  });
  test('a "doesn\'t offer" put away on one machine stays away once another machine\'s is put away too', async ({ page }) => {
    await openDemo(page, '&machines=2');
    await openPanel(page);
    const refuse = async (id, name, model) => {
      await page.evaluate(([id, name, model]) => window.agentBridgeDemo.machines[id].scriptLaunches([{ outcome: 'refused', reason: `model not offered by ${name}: '${model}' for Copilot; it offers a` }]), [id, name, model]);
      await launchButton(page).tap();
      await expect(status(page)).toHaveText(`Not launched: ${name} doesn't offer ${model}.`);
      const picker = field(page, 'model');
      await picker.selectOption(await picker.evaluate((s) => [...s.options].find((o) => !o.selected)?.value));
      await expect(status(page)).toHaveText('');
    };
    await refuse('demo', 'Demo machine', 'gpt-x');
    await field(page, 'machine').selectOption('demo-laptop');
    await refuse('demo-laptop', 'Laptop', 'gpt-y');
    await field(page, 'machine').selectOption('demo');
    await expect(field(page, 'model')).toBeVisible();
    await expect(status(page)).toHaveText('');
  });
  test('a refusal naming an effort the refreshed choices no longer list leaves focus on Launch, not on a hidden picker (#7712)', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await page.evaluate(() => {
      const h = window.agentBridgeDemo.host;
      h.launchOptions = { ...h.launchOptions, agents: h.launchOptions.agents.map((a) => ({ ...a, efforts: [] })) };
      window.agentBridgeDemo.scriptLaunches({ outcome: 'refused', reason: "Unknown effort 'high' for Copilot; it offers nothing" });
    });
    await expect(field(page, 'effort')).toBeVisible();
    await launchButton(page).tap();
    await expect(status(page)).toHaveText("Not launched: Demo machine doesn't offer high.");
    await expect(field(page, 'effort')).toBeHidden();
    await expect(launchButton(page)).toBeFocused();
  });

  test('a ticked launch the machine refuses leaves Headless unticked, so the next press is a console session', async ({ page }) => {
    await openDemo(page);
    await page.evaluate(() => { const h = window.agentBridgeDemo.host; h.launchOptions = { ...h.launchOptions, headless: true }; });
    await openPanel(page);
    await field(page, 'workspace').selectOption('notes');
    const tick = field(page, 'headless');
    await expect(tick).toBeChecked();
    await page.evaluate(() => window.agentBridgeDemo.scriptLaunches({ outcome: 'refused', reason: 'the headless launch store has no room' }));
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'refused');
    await expect(tick).not.toBeChecked();
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    const [, sent] = await log(page);
    expect(sent.workspace).toBe('notes');
    expect(sent.headless).toBeUndefined();
    await expect(tick).toBeChecked();
  });

  // #1008: Claude's Bypass Permissions warning, word for word, answered here before the launch where the machine takes this device's yes.
  const withClaude = (page, bypass) => page.evaluate((b) => {
    const h = window.agentBridgeDemo.host;
    const claude = { id: 'claude', label: 'Claude', kind: 'claude', models: [], efforts: [], contexts: [], profiles: null, defaults: {}, attachments: false, needsPrompt: false };
    h.launchOptions = { ...h.launchOptions, agents: [...h.launchOptions.agents, claude], ...(b ? { bypass: true } : {}) };
  }, bypass);
  const bypassSheet = (page) => page.getByRole('alertdialog', { name: "Claude's Bypass Permissions warning" });

  test("Claude with Allow all shows its Bypass Permissions warning first, and only Yes, I accept sends the launch with that yes", async ({ page }) => {
    await openDemo(page);
    await withClaude(page, true);
    await openPanel(page);
    await field(page, 'agent').selectOption('claude');
    await field(page, 'permissions').selectOption('allowAll');
    await field(page, 'prompt').fill('Tidy the docs.');
    await launchButton(page).tap();
    await expect(bypassSheet(page).locator('.bypass-warning')).toHaveText(/^WARNING: Claude Code running in Bypass Permissions mode\s+In Bypass Permissions mode,[\s\S]+running in Bypass Permissions mode\.$/);
    // #9519 Q35: the alert's description is the warning itself, so a screen reader reads it with the title.
    await expect(bypassSheet(page)).toHaveAccessibleDescription(/^WARNING: Claude Code running in Bypass Permissions mode\s+In Bypass Permissions mode,[\s\S]+running in Bypass Permissions mode\.$/);
    await expect(bypassSheet(page).getByRole('button', { name: 'No, exit' })).toBeFocused();
    await bypassSheet(page).getByRole('button', { name: 'No, exit' }).tap();
    await expect(status(page)).toHaveText("Not launched: Claude's Bypass Permissions warning was not accepted.");
    expect(await log(page)).toEqual([]);

    await launchButton(page).tap();
    await bypassSheet(page).getByRole('button', { name: 'Yes, I accept' }).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    const [sent] = await log(page);
    expect(sent).toMatchObject({ agent: 'claude', permissions: 'allowAll', prompt: 'Tidy the docs.' });
    const body = JSON.parse(Buffer.from(sent.bypass.body, 'base64url').toString('utf8'));
    expect(body).toMatchObject({ action: 'launch.bypass:accept', request: sent.request, target: { session: sent.request, shown: 'f393d5816894840d6761ac363bc00517e4167be73f44358bbda66b5053082f11' } });
  });

  test('a presence update for the same machine while the warning is open does not drop the accepted launch', async ({ page }) => {
    await openDemo(page);
    await withClaude(page, true);
    await openPanel(page);
    await field(page, 'agent').selectOption('claude');
    await field(page, 'permissions').selectOption('allowAll');
    await launchButton(page).tap();
    await expect(bypassSheet(page)).toHaveCount(1);
    await page.evaluate(() => window.agentBridgeDemo.retarget());
    await bypassSheet(page).getByRole('button', { name: 'Yes, I accept' }).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    const [sent] = await log(page);
    expect(sent).toMatchObject({ agent: 'claude', permissions: 'allowAll' });
    expect(sent.bypass).toBeTruthy();
  });

  test("a machine that would not take this device's yes shows no warning, and sends none", async ({ page }) => {
    await openDemo(page);
    await withClaude(page, false);
    await openPanel(page);
    await field(page, 'agent').selectOption('claude');
    await field(page, 'permissions').selectOption('allowAll');
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    await expect(bypassSheet(page)).toHaveCount(0);
    expect((await log(page)).map((l) => 'bypass' in l)).toEqual([false]);
  });

  for (const [agent, permissions] of [['claude', 'ask'], ['copilot', 'allowAll']]) {
    test(`${agent} with ${permissions} shows no warning even where the machine would take the yes`, async ({ page }) => {
      await openDemo(page);
      await withClaude(page, true);
      await openPanel(page);
      await field(page, 'agent').selectOption(agent);
      await field(page, 'permissions').selectOption(permissions);
      await launchButton(page).tap();
      await expect(panel(page)).toHaveAttribute('data-launch', 'started');
      await expect(bypassSheet(page)).toHaveCount(0);
      expect((await log(page)).map((l) => 'bypass' in l)).toEqual([false]);
    });
  }

  test('a machine with no approved folder says to approve one at it, never here', async ({ page }) => {
    await openDemo(page);
    await page.evaluate(() => { const h = window.agentBridgeDemo.host; h.launchOptions = { ...h.launchOptions, workspaces: [], resumable: [] }; });
    await openPanel(page);
    await expect(panel(page).locator('.launch-note')).toHaveText("No approved folders on Demo machine. Approve a folder at Demo machine, in the Slipgates app's Settings.");
    await launchButton(page).tap();
    await expect(status(page)).toHaveText("Not launched: no approved folder on Demo machine; approve a folder at Demo machine, in the Slipgates app's Settings.");
    await expect(panel(page).getByRole('button', { name: /approve/i })).toHaveCount(0);
    expect(await log(page)).toEqual([]);
  });

  test('a machine that cannot launch is still named on Launch with why, with no form to send from (#7949)', async ({ page }) => {
    await openDemo(page, '&launch=0');
    await expect(panel(page)).toHaveJSProperty('hidden', false);
    await expect(panel(page).locator('select[name="machine"] option')).toHaveText(["Demo machine — Can't take launches"]);
    await expect(panel(page).locator('.launch-form')).toBeHidden();
    expect(await page.evaluate(() => window.agentBridgeDemo.calls)).not.toContain('launch.options');
  });

  // Copilot review (#8484): a resume refused as still running headless while the choices are not in yet (a page reloaded with it on its
  // way) keeps its Open session in view, though the form is hidden, and it opens the session the reply names.
  test('a resume refused as still running headless before the choices arrive keeps Open session in view', async ({ page }) => {
    await openDemo(page, '&machines=2');
    await openPanel(page);
    await settled(page);
    const running = '02d9e5d5-6b35-49bd-b083-39572fbff648';
    await script(page, { outcome: 'refused', reason: 'unsupported:console-retired', session: running });
    await field(page, 'resume').selectOption(RESUMABLE);
    await page.evaluate(() => window.agentBridgeDemo.host.holdResponses());
    await launchButton(page).tap();
    // Picked again with nothing kept and its choices held: as a page reloaded with the launch on its way.
    await page.evaluate(() => {
      const p = window.agentBridgeDemo.page;
      const was = p.launchTarget.bind(p);
      window.__held = [];
      p.launchTarget = (id) => {
        const t = was(id);
        return id !== 'demo' ? t : { ...t, cached: () => null, load: () => t.load().then((o) => new Promise((go) => { window.__held.push(() => go(o)); })) };
      };
    });
    await field(page, 'machine').selectOption('demo-laptop');
    await field(page, 'machine').selectOption('demo');
    await expect(panel(page).locator('.launch-form')).toBeHidden();
    await page.evaluate(() => window.agentBridgeDemo.host.releaseResponses());
    await expect(status(page)).toHaveText('This session is still running headless. Open it instead.');
    await expect(panel(page)).toBeVisible();
    await expect(panel(page).locator('.launch-form')).toBeHidden();
    await panel(page).getByRole('button', { name: 'Open session' }).tap();
    await expect(view(page, running)).toBeInViewport();
    await page.evaluate(() => { for (const go of window.__held.splice(0)) { go(); } });
  });

  // #8484 review: Open session sits outside the form, so a switch to a machine whose choices are not in yet takes the last machine's away.
  test('a switch to a machine whose choices are not in yet hides the last machine\'s Open session', async ({ page }) => {
    await openDemo(page, '&machines=2');
    await openPanel(page);
    await settled(page);
    await script(page, { outcome: 'refused', reason: 'unsupported:console-retired', session: '02d9e5d5-6b35-49bd-b083-39572fbff648' });
    await field(page, 'resume').selectOption(RESUMABLE);
    await launchButton(page).tap();
    await expect(panel(page).getByRole('button', { name: 'Open session' })).toBeVisible();
    await page.evaluate(() => {
      const p = window.agentBridgeDemo.page;
      const was = p.launchTarget.bind(p);
      window.__held = [];
      p.launchTarget = (id) => {
        const t = was(id);
        return id !== 'demo-laptop' ? t : { ...t, cached: () => null, load: () => t.load().then((o) => new Promise((go) => { window.__held.push(() => go(o)); })) };
      };
    });
    await field(page, 'machine').selectOption('demo-laptop');
    await expect(panel(page).locator('.launch-form')).toBeHidden();
    await expect(panel(page).getByRole('button', { name: 'Open session' })).toBeHidden();
    await expect(status(page)).toHaveText('');
    await page.evaluate(() => { for (const go of window.__held.splice(0)) { go(); } });
  });

  // Copilot review (#8484), as the app's: the session a refused resume named, gone from the reloaded list, is not quietly swapped for New
  // session with its first message still there: Launch sends nothing until New session or another session is picked.
  test('a refused resume whose session leaves the list waits for a pick before launching again', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await settled(page);
    await script(page, { outcome: 'refused', reason: 'unsupported:console-retired', session: '02d9e5d5-6b35-49bd-b083-39572fbff648' });
    await field(page, 'prompt').fill('Carry on with the flaky test.');
    await field(page, 'resume').selectOption(RESUMABLE);
    await page.evaluate(() => { const h = window.agentBridgeDemo.host; h.launchOptions = { ...h.launchOptions, resumable: [] }; });
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'refused');
    await expect(field(page, 'resume').locator(`option[value="${RESUMABLE}"]`)).toHaveCount(0);
    await expect(field(page, 'resume')).toHaveJSProperty('selectedIndex', -1);

    await launchButton(page).tap();
    await expect(status(page)).toHaveText('Not launched: the session picked to resume is no longer offered; pick New session or another session to resume.');
    expect(await log(page)).toHaveLength(1);
    await field(page, 'resume').selectOption('');
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    expect((await log(page))[1]).toMatchObject({ prompt: 'Carry on with the flaky test.' });
  });

  // #8484 review: picking another session after the refused one left the list is the pick the next launch sends.
  test('a refused resume whose session leaves the list launches the session picked next', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await settled(page);
    const other = '3b9f6c1d-2e4a-4f7b-8c5d-6a1e2f3b4c5d';
    await script(page, { outcome: 'refused', reason: 'unsupported:console-retired', session: '02d9e5d5-6b35-49bd-b083-39572fbff648' });
    await field(page, 'resume').selectOption(RESUMABLE);
    await page.evaluate((id) => {
      const h = window.agentBridgeDemo.host;
      h.launchOptions = { ...h.launchOptions, resumable: [{ ...h.launchOptions.resumable[0], id, title: 'Tidy the docs' }] };
    }, other);
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'refused');
    await expect(field(page, 'resume')).toHaveJSProperty('selectedIndex', -1);

    await field(page, 'resume').selectOption(other);
    await expect(field(page, 'resume')).toHaveValue(other);
    await launchButton(page).tap();
    await expect.poll(async () => (await log(page)).length).toBe(2);
    expect((await log(page))[1]).toMatchObject({ resume: other });
  });

  // #8484 review: Reload choices can drop the session while its resume is still on its way. The pick is held from the press, not
  // only from the refusal, so the refusal arriving after it still leaves Resume unpicked.
  test('a resume whose session leaves a list reloaded before its refusal waits for a pick', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await settled(page);
    await script(page, { outcome: 'refused', reason: 'unsupported:console-retired', session: '02d9e5d5-6b35-49bd-b083-39572fbff648' });
    await field(page, 'prompt').fill('Carry on with the flaky test.');
    await field(page, 'resume').selectOption(RESUMABLE);
    await page.evaluate(() => window.agentBridgeDemo.host.holdResponses());
    await launchButton(page).tap();
    await page.evaluate(() => { const h = window.agentBridgeDemo.host; h.launchOptions = { ...h.launchOptions, resumable: [] }; });
    await panel(page).getByRole('button', { name: 'Reload choices' }).click();
    await expect(field(page, 'resume').locator(`option[value="${RESUMABLE}"]`)).toHaveCount(0);
    await expect(field(page, 'resume')).toHaveJSProperty('selectedIndex', -1);

    await page.evaluate(() => window.agentBridgeDemo.host.releaseResponses());
    await expect(panel(page)).toHaveAttribute('data-launch', 'refused');
    await expect(field(page, 'resume')).toHaveJSProperty('selectedIndex', -1);
    await launchButton(page).tap();
    await expect(status(page)).toHaveText('Not launched: the session picked to resume is no longer offered; pick New session or another session to resume.');
    expect(await log(page)).toHaveLength(1);
  });

  // A resume that started has left the list for that reason: the next launch is New session again, not held.
  test('a resume that started after its session left a reloaded list does not hold the next launch', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await settled(page);
    await field(page, 'resume').selectOption(RESUMABLE);
    await page.evaluate(() => window.agentBridgeDemo.host.holdResponses());
    await launchButton(page).tap();
    await page.evaluate(() => { const h = window.agentBridgeDemo.host; window.__offered = h.launchOptions.resumable; h.launchOptions = { ...h.launchOptions, resumable: [] }; });
    await panel(page).getByRole('button', { name: 'Reload choices' }).click();
    await expect(field(page, 'resume').locator(`option[value="${RESUMABLE}"]`)).toHaveCount(0);

    // The machine decides after the hold, against what it offers then: the session is there to resume.
    await page.evaluate(() => { const h = window.agentBridgeDemo.host; h.launchOptions = { ...h.launchOptions, resumable: window.__offered }; h.releaseResponses(); });
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    await openPanel(page);
    await expect(field(page, 'resume')).toHaveValue('');
    await field(page, 'prompt').fill('Next one.');
    await launchButton(page).tap();
    await expect.poll(async () => (await log(page)).length).toBe(2);
    expect((await log(page))[1]).toMatchObject({ prompt: 'Next one.' });
  });
});

// Bringing a session that ended on another machine (docs/protocol/v1-transfer.md): Studio PC, the
// demo's second machine, offers two; the launch carries a command this page signed for it.
test.describe('bringing a session from another machine', () => {
  test.use({ viewport: { width: 390, height: 664 }, hasTouch: true });

  const AWAY = '2b4e6f80-1a3c-4d5e-8f70-9a0b1c2d3e4f';
  const CODEX_AWAY = '5c6d7e8f-9a0b-4c1d-8e2f-3a4b5c6d7e8f';
  const STUDIO = '3f9a2c71b0de4a5f8c6d7e8f9a0b1c2d';
  const body = (b64) => JSON.parse(Buffer.from(b64, 'base64url').toString('utf8'));

  test('its sessions are listed by machine, and one opens here as a copy in the workspace picked', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await expect(field(page, 'resume').locator('option')).toHaveText(['New session', 'Fix the flaky relay test · agent-bridge', 'Draft the transfer docs · on Studio PC', 'Profile the relay under load · on Studio PC']);
    await field(page, 'resume').selectOption(`@${STUDIO}/${AWAY}`);
    // Its folder is on Studio PC: it opens in a workspace here, picked like a new session's.
    await expect(field(page, 'workspace')).toBeVisible();
    await expect(field(page, 'agent').locator('option')).toHaveText(['Copilot']);
    await expect(panel(page).locator('.launch-note')).toContainText('from Studio PC to Demo machine');
    await expect(panel(page).locator('.launch-note')).toContainText('It stays on Studio PC as it was.');
    await field(page, 'workspace').selectOption('notes');
    await launchButton(page).tap();

    await expect(status(page)).toHaveText('Session brought over and started. The original is still on its machine.');
    const [sent] = await log(page);
    expect(sent).toMatchObject({ agent: 'copilot', workspace: 'notes', transfer: { from: STUDIO, session: AWAY } });
    expect(sent.resume).toBeUndefined();
    const command = body(sent.transfer.command.body);
    expect(command).toMatchObject({ v: 1, action: 'session.transfer', request: expect.stringMatching(UUID), principal: { kind: 'user' }, target: { session: AWAY }, to: 'demo' });
    expect(command.expiresAt - command.issuedAt).toBe(300);
    expect(sent.transfer.command.mac).toMatch(/^[A-Za-z0-9_-]{43}$/);
    // A new session, under a new id, with the original's title.
    const id = await page.evaluate(() => window.agentBridgeDemo.launches.get('demo').detail.session);
    expect(id).not.toBe(AWAY);
    // Jumped to: its session's view, pushed on a phone (#179).
    const card = view(page, id);
    await expect(card).toBeInViewport();
    await expect(card).toContainText('Draft the transfer docs');
  });

  test("a machine slow to say what it offers does not hold up this one's choices", async ({ page }) => {
    await openDemo(page, '&machines=2');
    await openPanel(page);
    await field(page, 'machine').selectOption('demo-laptop');
    await page.evaluate(() => { window.agentBridgeDemo.host.remoteDelayMs = 2500; });
    // Picked back: its choices come from the cache at once, the other machine's sessions later.
    await field(page, 'machine').selectOption('demo');
    await expect(field(page, 'resume').locator('option')).toHaveText(['New session', 'Fix the flaky relay test · agent-bridge']);
    await field(page, 'resume').selectOption(RESUMABLE);
    // A presence update for the same machine meanwhile does not lose them.
    await page.evaluate(() => window.agentBridgeDemo.retarget());
    // They join the list when they come, and what was picked stays picked.
    await expect(field(page, 'resume').locator('option')).toHaveCount(4, { timeout: 10000 });
    await expect(field(page, 'resume')).toHaveValue(RESUMABLE);
  });

  test('a machine that did not answer for its sessions is named, not left looking like it has none', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await expect(field(page, 'resume').locator('option')).toHaveCount(4);
    await expect(panel(page).locator('.launch-unlisted')).toBeHidden();
    await page.evaluate(() => { window.agentBridgeDemo.host.remoteSilent = ['Den PC']; });
    await panel(page).getByRole('button', { name: 'Reload choices' }).click();
    await expect(panel(page).locator('.launch-unlisted')).toHaveText('Sessions on Den PC are not listed: it did not answer. Reload choices to try again.');
    // The machines that did answer stay listed.
    await expect(field(page, 'resume').locator('option')).toHaveCount(4);
  });

  test("a machine's sessions show as soon as it answers, not behind one that never does", async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await expect(field(page, 'resume').locator('option')).toHaveCount(4);
    // Studio PC has since ended one of its sessions; Den PC will not answer for 6 s.
    await page.evaluate(() => { const { host } = window.agentBridgeDemo; Object.assign(host, { remoteSilent: ['Den PC'], remoteSilentDelayMs: 6000 }); host.remote.resumable = host.remote.resumable.slice(0, 1); });
    await panel(page).getByRole('button', { name: 'Reload choices' }).click();
    await expect(field(page, 'resume').locator('option')).toHaveCount(3, { timeout: 3000 });
    await expect(panel(page).locator('.launch-unlisted')).toBeHidden();
    await expect(panel(page).locator('.launch-unlisted')).toHaveText(/^Sessions on Den PC are not listed/, { timeout: 10000 });
  });

  test('a session picked from a machine that then does not answer stays picked', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await field(page, 'resume').selectOption(`@${STUDIO}/${AWAY}`);
    await page.evaluate(() => { window.agentBridgeDemo.host.remoteSilent = ['Studio PC']; });
    await panel(page).getByRole('button', { name: 'Reload choices' }).click();
    await expect(panel(page).locator('.launch-unlisted')).toHaveText(/^Sessions on Studio PC are not listed/);
    await expect(field(page, 'resume')).toHaveValue(`@${STUDIO}/${AWAY}`);
    // Its other session goes: only the one picked, with its key, is kept until Studio PC says otherwise.
    await expect(field(page, 'resume').locator('option')).toHaveText(['New session', 'Fix the flaky relay test · agent-bridge', 'Draft the transfer docs · on Studio PC']);
  });

  for (const heard of ['noticed', 'cacheChanged', 'reopened']) {
    test(`a machine heard from again (${heard}) is listed again without Reload`, async ({ page }) => {
      await openDemo(page);
      await page.evaluate(() => { window.agentBridgeDemo.host.remoteSilent = ['Studio PC']; });
      await openPanel(page);
      await expect(panel(page).locator('.launch-unlisted')).toHaveText(/^Sessions on Studio PC are not listed/);
      await expect(field(page, 'resume').locator('option')).toHaveCount(2);
      await page.evaluate(([how, id]) => { window.agentBridgeDemo.host.remoteSilent = []; window.agentBridgeDemo.launchPanel[how](id); }, [heard, STUDIO]);
      await expect(panel(page).locator('.launch-unlisted')).toBeHidden();
      await expect(field(page, 'resume').locator('option')).toHaveCount(4);
    });
  }
  test('a resend after a lost response carries the same signed command', async ({ page }) => {
    await openDemo(page, '&timeout=1000&retry=200');
    await openPanel(page);
    await script(page, { outcome: 'started', drop: true });
    await field(page, 'resume').selectOption(`@${STUDIO}/${CODEX_AWAY}`);
    await field(page, 'prompt').fill('Carry on from the last profile.');
    await launchButton(page).tap();
    await expect(status(page)).toHaveText(/^Session brought over and started in a new worktree\./, { timeout: 10000 });
    const sent = await log(page);
    expect(sent.length).toBeGreaterThan(1);
    expect(new Set(sent.map((s) => JSON.stringify(s.transfer))).size).toBe(1);
    expect(sent[0].agent).toBe('codex');
  });

  test('a malformed signed command is refused locally before anything is sent', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await field(page, 'resume').selectOption(`@${STUDIO}/${AWAY}`);
    await page.evaluate(() => { crypto.subtle.sign = async () => new ArrayBuffer(0); });
    await launchButton(page).tap();
    await expect(status(page)).toHaveText('Not launched: the signed command is malformed.');
    expect(await log(page)).toEqual([]);
  });

  test("the other machine's refusal is shown in its words", async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await field(page, 'resume').selectOption(`@${STUDIO}/${AWAY}`);
    // Remove it only when the host receives the transfer: an in-flight choices refresh must
    // not see it disappear before the press and turn this into a new-session launch (#1909).
    await page.evaluate((id) => {
      const h = window.agentBridgeDemo.host;
      const receive = h.receive.bind(h);
      h.receive = (transport, message) => {
        if (message.op === 'session.launch') {
          h.remote.resumable = h.remote.resumable.filter((r) => r.id !== id);
        }
        return receive(transport, message);
      };
    }, AWAY);
    await page.evaluate(() => window.agentBridgeDemo.launchPanel.refresh());
    await expect(field(page, 'resume')).toHaveValue(`@${STUDIO}/${AWAY}`);
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'refused');
    await expect(status(page)).toHaveText('Not launched: the session could not be brought from the other machine: Studio PC refused: that session is not one its machine offers (it is not on its resume list).');
    expect(await log(page)).toEqual([expect.objectContaining({ transfer: expect.objectContaining({ from: STUDIO, session: AWAY }) })]);
  });

  test('a machine that takes no sessions from others lists only its own', async ({ page }) => {
    await openDemo(page, '&transfer=0');
    await openPanel(page);
    await expect(field(page, 'resume').locator('option')).toHaveText(['New session', 'Fix the flaky relay test · agent-bridge']);
  });
});

// A launched agent asking whether to trust its folder (launch.trust): shown in full, and answered
// from here with a command this device signs, only where the machine allows it.
test.describe('a folder-trust question', () => {
  test.use({ viewport: { width: 390, height: 664 }, hasTouch: true });

  const LONG = 'C:\\Users\\demo\\repos\\a-rather-long-folder-name-that-will-not-fit-on-one-phone-line\\and-a-subfolder\\web';
  const QUESTION = {
    id: '5d0c9f3e-2b1a-4c8d-9e7f-6a5b4c3d2e1f', agent: 'codex', kind: 'codex', label: 'Codex', workspace: 'agent-bridge', folder: LONG,
    root: 'c:\\users\\demo\\repos\\a-rather-long-folder-name-that-will-not-fit-on-one-phone-line',
    rootNote: 'Note: You’re in a subdirectory of a Git project. Trusting will apply to the repository root:',
    warning: 'Trust this folder? Codex can read, edit, and run files here, subject to your permission settings. Folder settings can run code automatically, even without a model request. Continue only if you trust these files. Your trust decision will be saved.',
    answerable: true,
  };
  const card = (page) => panel(page).locator('.trust-question');
  const trustLog = (page) => page.evaluate(() => window.agentBridgeDemo.host.trustLog);
  const ask = (page, q) => page.evaluate((x) => window.agentBridgeDemo.askTrust(x), q);

  test('a launch that meets one shows the agent, the whole folder, its repository root and its own words, and Trust starts the session', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await script(page, { outcome: 'unconfirmed', reason: 'Codex started, and is asking whether to trust agent-bridge. A person can answer that here or at the machine; the session appears here once they do', trust: QUESTION });
    await field(page, 'agent').selectOption('codex');
    await field(page, 'prompt').fill('Add pagination.');
    await launchButton(page).tap();

    await expect(card(page)).toHaveCount(1);
    await expect(card(page).locator('h3')).toHaveText('Codex on Demo machine is asking whether to trust a folder');
    await expect(card(page).locator('.trust-folder')).toHaveText(LONG);
    await expect(card(page).locator('.trust-root')).toHaveText(QUESTION.root);
    await expect(card(page).locator('.trust-root-note')).toHaveText(QUESTION.rootNote);
    await expect(card(page).locator('.trust-warning')).toHaveText(QUESTION.warning);
    // The whole path is on screen, wrapped, never cut short.
    const fits = await card(page).locator('.trust-folder').evaluate((e) => e.scrollWidth <= e.clientWidth + 1);
    expect(fits).toBe(true);

    await card(page).getByRole('button', { name: 'Trust' }).tap();
    await expect(card(page).locator('.trust-status')).toHaveText('Trusted. Codex started.');
    await expect(card(page).getByRole('button', { name: 'Trust' })).toHaveCount(0);
    // Its first message went with it, so it is not sent again with the next launch.
    await expect(field(page, 'prompt')).toHaveValue('');
    const [sent] = await trustLog(page);
    expect(sent.question).toBe(QUESTION.id);
    expect(sent.choice).toBe('trust');
    const body = JSON.parse(Buffer.from(sent.command.body, 'base64url').toString('utf8'));
    expect(body).toMatchObject({ v: 1, action: 'launch.trust:trust', principal: { kind: 'user' }, target: { session: QUESTION.id } });
  });

  test('a busy launch that names a question, trusted, leaves its first message, as does one changed after an unconfirmed launch', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await page.evaluate(() => { const h = window.agentBridgeDemo.host; h.launchOptions = { ...h.launchOptions, trust: [] }; });
    // Busy: the agent asking was launched earlier; this launch sent nothing.
    await script(page, { outcome: 'busy', reason: 'a session this machine launched is waiting at its folder trust prompt', trust: QUESTION });
    await field(page, 'agent').selectOption('codex');
    await field(page, 'prompt').fill('Add pagination.');
    await launchButton(page).tap();
    await card(page).getByRole('button', { name: 'Trust' }).tap();
    await expect(card(page).locator('.trust-status')).toHaveText('Trusted. Codex started.');
    await expect(field(page, 'prompt')).toHaveValue('Add pagination.');
    // The started session was shown on the sessions page: back to Launch.
    await go(page, 'launch');

    // Unconfirmed, and the message changed since: the change stays.
    const next = { ...QUESTION, id: '7f2e1b5a-4d3c-4e0f-9a8b-6c5d4e3f2a1b' };
    await script(page, { outcome: 'unconfirmed', reason: 'Codex started, and is asking whether to trust agent-bridge. A person can answer that here or at the machine; the session appears here once they do', trust: next });
    await launchButton(page).tap();
    await expect(panel(page).locator(`.trust-question[data-question="${next.id}"]`).getByRole('button', { name: 'Trust' })).toBeVisible();
    await field(page, 'prompt').fill('Add pagination, then tests.');
    await panel(page).locator(`.trust-question[data-question="${next.id}"]`).getByRole('button', { name: 'Trust' }).tap();
    await expect(panel(page).locator(`.trust-question[data-question="${next.id}"] .trust-status`)).toHaveText('Trusted. Codex started.');
    await expect(field(page, 'prompt')).toHaveValue('Add pagination, then tests.');
  });

  test('a launch pressed again and busy on the question the first one met still clears the message the first one sent', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await script(page,
      { outcome: 'unconfirmed', reason: 'Codex started, and is asking whether to trust agent-bridge. A person can answer that here or at the machine; the session appears here once they do', trust: QUESTION },
      { outcome: 'busy', reason: 'a session this machine launched is waiting at its folder trust prompt', trust: QUESTION });
    await field(page, 'agent').selectOption('codex');
    await field(page, 'prompt').fill('Add pagination.');
    await launchButton(page).tap();
    await expect(card(page).getByRole('button', { name: 'Trust' })).toBeVisible();
    await launchButton(page).tap();
    await expect(panel(page)).toHaveAttribute('data-launch', 'busy');
    await card(page).getByRole('button', { name: 'Trust' }).tap();
    await expect(card(page).locator('.trust-status')).toHaveText('Trusted. Codex started.');
    await expect(field(page, 'prompt')).toHaveValue('');
  });

  test('a launch trusted just as another machine is picked still clears the message it sent', async ({ page }) => {
    await openDemo(page, '&machines=2');
    await openTitled(page, 'Start a session on Demo machine');
    await expect(field(page, 'agent')).toBeVisible();
    await script(page, { outcome: 'unconfirmed', reason: 'Codex started, and is asking whether to trust agent-bridge. A person can answer that here or at the machine; the session appears here once they do', trust: QUESTION });
    await field(page, 'agent').selectOption('codex');
    await field(page, 'prompt').fill('Add pagination.');
    await launchButton(page).tap();
    await expect(card(page).getByRole('button', { name: 'Trust' })).toBeVisible();
    // The list asked for on that outcome is in before responses are held.
    await page.waitForTimeout(1000);
    await page.evaluate(() => window.agentBridgeDemo.host.holdResponses());
    await card(page).getByRole('button', { name: 'Trust' }).tap();
    // The laptop is picked while the answer is on its way.
    await field(page, 'machine').selectOption('demo-laptop');
    await expect(panel(page).locator('.launch-title')).toHaveText('Start a session on Laptop');
    await page.evaluate(() => window.agentBridgeDemo.host.releaseResponses());
    await expect.poll(() => page.evaluate(() => window.agentBridgeDemo.host.trustLog.length)).toBe(1);
    await expect(field(page, 'prompt')).toHaveValue('');
  });

  test('a Trust whose session started while the app was hidden opens its card only once the app is shown again (#973)', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await script(page, { outcome: 'unconfirmed', reason: 'Codex started, and is asking whether to trust agent-bridge. A person can answer that here or at the machine; the session appears here once they do', trust: QUESTION });
    await field(page, 'agent').selectOption('codex');
    await field(page, 'prompt').fill('Add pagination.');
    await launchButton(page).tap();
    await expect(card(page).getByRole('button', { name: 'Trust' })).toBeVisible();
    await page.waitForTimeout(1000);
    await page.evaluate(() => window.agentBridgeDemo.host.holdResponses());
    await card(page).getByRole('button', { name: 'Trust' }).tap();
    await page.evaluate(() => {
      Object.defineProperty(document, 'visibilityState', { get: () => 'hidden', configurable: true });
      Object.defineProperty(document, 'hidden', { get: () => true, configurable: true });
      document.dispatchEvent(new Event('visibilitychange'));
    });
    await page.evaluate(() => window.agentBridgeDemo.host.releaseResponses());
    await expect(card(page).locator('.trust-status')).toHaveText('Trusted. Codex started.');
    await page.waitForTimeout(1000);
    await expect(panel(page)).toBeVisible();
    await expect(page.locator('.session-view:visible')).toHaveCount(0);

    await page.evaluate(() => { delete document.visibilityState; delete document.hidden; document.dispatchEvent(new Event('visibilitychange')); });
    await expect(page.locator('.session-view:visible')).toHaveCount(1);
  });

  test('a Trust whose session started after Launch was left for Settings opens nothing there (#973)', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await script(page, { outcome: 'unconfirmed', reason: 'Codex started, and is asking whether to trust agent-bridge. A person can answer that here or at the machine; the session appears here once they do', trust: QUESTION });
    await field(page, 'agent').selectOption('codex');
    await field(page, 'prompt').fill('Add pagination.');
    await launchButton(page).tap();
    await expect(card(page).getByRole('button', { name: 'Trust' })).toBeVisible();
    await page.waitForTimeout(1000);
    await page.evaluate(() => window.agentBridgeDemo.host.holdResponses());
    await card(page).getByRole('button', { name: 'Trust' }).tap();
    await go(page, 'settings');
    await page.evaluate(() => window.agentBridgeDemo.host.releaseResponses());
    await expect.poll(() => page.evaluate(() => window.agentBridgeDemo.host.trustLog.length)).toBe(1);
    await page.waitForTimeout(1000);
    await expect(page.locator('[data-route="settings"]')).toBeVisible();
    await expect(page.locator('.session-view:visible')).toHaveCount(0);
  });

  test('a question this panel\'s launch did not meet, trusted, leaves the first message being written', async ({ page }) => {
    await openDemo(page);
    await ask(page, QUESTION);
    await openPanel(page);
    await field(page, 'prompt').fill('Add pagination.');
    await card(page).getByRole('button', { name: 'Trust' }).tap();
    await expect(card(page).locator('.trust-status')).toHaveText('Trusted. Codex started.');
    await expect(field(page, 'prompt')).toHaveValue('Add pagination.');
  });

  test('Quit says the agent was not trusted and closed', async ({ page }) => {
    await openDemo(page);
    await ask(page, { ...QUESTION, warning: null, root: null, rootNote: null });
    await openPanel(page);
    await expect(card(page).locator('.trust-root')).toHaveCount(0);
    await card(page).getByRole('button', { name: 'Quit' }).tap();
    await expect(card(page).locator('.trust-status')).toHaveText('Not trusted. Codex was not trusted with agent-bridge, and closed; nothing was launched.');
    expect((await trustLog(page))[0].choice).toBe('quit');
  });

  test('where the machine does not allow it, it is shown to answer at the machine, with how to allow it', async ({ page }) => {
    await openDemo(page);
    const atMachine = 'Answer at the machine. To answer from your devices, turn on "Answer folder-trust questions from my devices" in the Slipgates app\'s Settings on that machine, or run agent-bridge-host config set launch.remoteFolderTrust true there and restart the host.';
    await ask(page, { ...QUESTION, answerable: false, atMachine });
    await openPanel(page);
    await expect(card(page).locator('.trust-folder')).toHaveText(LONG);
    await expect(card(page).locator('.trust-at-machine')).toHaveText(atMachine);
    await expect(card(page).getByRole('button')).toHaveCount(0);
  });

  test('a launch left waiting at a question names the machine and when it was asking, and offers nothing to press', async ({ page }) => {
    await openDemo(page);
    await ask(page, { ...QUESTION, answerable: true, wasAskingAt: '2026-11-30T03:06:00Z' });
    await openPanel(page);
    await expect(card(page).locator('h3')).toHaveText('Codex is waiting at a question: answer at the machine Demo machine');
    await expect(card(page).locator('.trust-at-machine')).toHaveText(/^It was asking at .*\d:06.*\. Its window is no longer read, so it can't be answered from here\.$/);
    await expect(card(page).getByRole('button')).toHaveCount(0);
    await expect(card(page)).toHaveAttribute('aria-label', 'Codex waiting at a question');
  });

  test('a machine from before launch.trust shows it read-only', async ({ page }) => {
    await openDemo(page, '&trust=0');
    await ask(page, QUESTION);
    await openPanel(page);
    await expect(card(page).locator('.trust-at-machine')).toHaveText('Answer at the machine: this app cannot answer it on Demo machine.');
    await expect(card(page).getByRole('button')).toHaveCount(0);
  });

  test('an answer whose effect the machine could not see says to answer at the machine, and is not sent again', async ({ page }) => {
    await openDemo(page);
    await ask(page, QUESTION);
    await page.evaluate(() => window.agentBridgeDemo.scriptTrust('unconfirmed'));
    await openPanel(page);
    await card(page).getByRole('button', { name: 'Trust' }).tap();
    await expect(card(page).locator('.trust-status')).toHaveText('Not confirmed: answer at the machine. The question is still in Codex\'s window.');
    await expect(card(page).getByRole('button')).toHaveCount(0);
    expect(await trustLog(page)).toHaveLength(1);
    // Shown again after another machine, or none, was picked: still not offered.
    await page.evaluate(() => window.agentBridgeDemo.launchPanel.setTarget(null));
    await page.evaluate(() => window.agentBridgeDemo.retarget());
    await expect(card(page).locator('.trust-status')).toHaveText('Not confirmed: answer at the machine. The question is still in Codex\'s window.');
    await expect(card(page).getByRole('button')).toHaveCount(0);
  });

  test('an answer whose response was lost offers only that same command again, which gets the first outcome', async ({ page }) => {
    await openDemo(page, '&timeout=1000');
    await ask(page, QUESTION);
    await page.evaluate(() => window.agentBridgeDemo.scriptTrust({ outcome: 'started', drop: true }));
    await openPanel(page);
    await card(page).getByRole('button', { name: 'Trust' }).tap();
    await expect(card(page).getByRole('button', { name: 'Try again' })).toBeVisible({ timeout: 10000 });
    await expect(card(page).getByRole('button', { name: 'Trust' })).toHaveCount(0);
    await expect(card(page).getByRole('button', { name: 'Quit' })).toHaveCount(0);
    await card(page).getByRole('button', { name: 'Try again' }).tap();
    await expect(card(page).locator('.trust-status')).toHaveText('Trusted. Codex started.');
    const sent = await trustLog(page);
    expect(sent).toHaveLength(2);
    expect(sent[1]).toEqual(sent[0]);
  });

  test('a lost answer\'s Try again is off while its machine reconnects, and sends the same command once its list is whole', async ({ page }) => {
    await openDemo(page, '&timeout=1000');
    await ask(page, QUESTION);
    await page.evaluate(() => window.agentBridgeDemo.scriptTrust({ outcome: 'started', drop: true }));
    await openPanel(page);
    await card(page).getByRole('button', { name: 'Trust' }).tap();
    await expect(card(page).getByRole('button', { name: 'Try again' })).toBeVisible({ timeout: 10000 });
    await page.evaluate(() => {
      const host = window.agentBridgeDemo.host;
      host.failOpen = 'the handshake timed out';
      host.disconnect();
    });
    await expect(card(page).getByRole('button', { name: 'Try again' })).toBeDisabled();
    await page.evaluate(() => {
      const d = window.agentBridgeDemo;
      d.host.failOpen = null;
      // Picked again: tried now rather than at the next retry.
      d.hosts.select(d.hosts.selection);
    });
    await expect(card(page).getByRole('button', { name: 'Try again' })).toBeEnabled();
    await card(page).getByRole('button', { name: 'Try again' }).tap();
    await expect(card(page).locator('.trust-status')).toHaveText('Trusted. Codex started.');
    const sent = await trustLog(page);
    expect(sent).toHaveLength(2);
    expect(sent[1]).toEqual(sent[0]);
  });

  test('a lost answer keeps its Try again while the machine is asked for its choices again', async ({ page }) => {
    await openDemo(page, '&timeout=1000');
    await ask(page, QUESTION);
    await page.evaluate(() => window.agentBridgeDemo.scriptTrust({ outcome: 'started', drop: true }));
    await openPanel(page);
    await card(page).getByRole('button', { name: 'Trust' }).tap();
    await expect(card(page).getByRole('button', { name: 'Try again' })).toBeVisible({ timeout: 10000 });
    // Another machine picked and this one again, whose choices are slow to come.
    await page.evaluate(() => {
      const d = window.agentBridgeDemo;
      d.launchPanel.setTarget(null);
      d.client.launchOptions = () => new Promise(() => {});
      d.retarget();
    });
    // The earlier choices stay on screen, with a note that newer ones are being fetched.
    await expect(panel(page).locator('.launch-age')).toContainText('checking for newer ones');
    await expect(card(page).getByRole('button', { name: 'Try again' })).toBeVisible();
  });

  test('a resend refused because its command expired is not confirmed, and Trust is not offered again', async ({ page }) => {
    await openDemo(page, '&timeout=1000');
    await ask(page, QUESTION);
    await page.evaluate(() => window.agentBridgeDemo.scriptTrust({ outcome: 'started', drop: true, expire: true }));
    await openPanel(page);
    await card(page).getByRole('button', { name: 'Trust' }).tap();
    await card(page).getByRole('button', { name: 'Try again' }).tap({ timeout: 10000 });
    await expect(card(page).locator('.trust-status')).toHaveText('Not confirmed: answer at the machine. The first answer may have reached it, and the resend was refused (the command has expired).');
    await expect(card(page).getByRole('button')).toHaveCount(0);
  });

  test('a refused answer to a question that has since gone is not offered again, and says only that the machine no longer lists it, for 5 s', async ({ page }) => {
    await openDemo(page);
    await ask(page, QUESTION);
    await page.evaluate(() => window.agentBridgeDemo.scriptTrust({ outcome: 'refused', reason: 'that question is no longer waiting: it was answered, or the agent closed' }));
    await openPanel(page);
    // The question shows once the list the panel asked for is in. The host takes its list as it
    // is asked, so what is changed next cannot be overtaken by that ask (which, sent late on a
    // loaded runner, read the emptied list and left no Trust button to tap).
    await expect(card(page).getByRole('button', { name: 'Trust' })).toBeVisible();
    // Answered at the machine meanwhile: the machine no longer lists it.
    await page.evaluate(() => { const h = window.agentBridgeDemo.host; h.launchOptions = { ...h.launchOptions, trust: [] }; });
    await card(page).getByRole('button', { name: 'Trust' }).tap();
    const gone = card(page).locator('.trust-gone');
    await expect(gone).toHaveText('Demo machine no longer lists this question.');
    const at = Date.now();
    // One neutral line: no amber, no "Not answered", nothing to press.
    await expect(card(page).locator('.trust-status, .trust-at-machine, .warn')).toHaveCount(0);
    await expect(card(page).getByRole('button')).toHaveCount(0);
    await expect(card(page)).toHaveCount(0, { timeout: 9000 });
    expect(Date.now() - at).toBeGreaterThanOrEqual(4000);
  });

  test('a question a launch met is offered only until the list after it says it no longer waits', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await page.evaluate(() => window.agentBridgeDemo.scriptTrust({ outcome: 'refused', reason: 'that question is no longer waiting: it was answered, or the agent closed' }));
    await script(page, { outcome: 'unconfirmed', reason: 'Codex started, and is asking whether to trust agent-bridge. A person can answer that here or at the machine; the session appears here once they do', trust: QUESTION });
    await field(page, 'agent').selectOption('codex');
    await field(page, 'prompt').fill('Add pagination.');
    await launchButton(page).tap();
    await expect(card(page).getByRole('button', { name: 'Trust' })).toBeVisible();
    // The list asked for on that outcome is in.
    await page.waitForTimeout(1000);

    // Answered at the machine meanwhile: the machine's next list leaves it out, and the
    // outcome alone never offers it again.
    await page.evaluate(() => { const h = window.agentBridgeDemo.host; h.launchOptions = { ...h.launchOptions, trust: [] }; });
    await card(page).getByRole('button', { name: 'Trust' }).tap();
    await expect(card(page).locator('.trust-gone')).toHaveText('Demo machine no longer lists this question.');
    await expect(card(page).locator('.trust-status')).toHaveCount(0);
    await expect(card(page).getByRole('button')).toHaveCount(0);
  });

  test('a question a launch met is superseded only by its own machine\'s list, never another\'s', async ({ page }) => {
    await openDemo(page, '&machines=2');
    await openTitled(page, 'Start a session on Demo machine');
    await expect(field(page, 'agent')).toBeVisible();
    // This machine's list can no longer be read: nothing from it says the question has gone.
    await page.evaluate(() => { window.agentBridgeDemo.client.launchOptions = () => Promise.reject(new Error('the channel closed')); });
    await script(page, { outcome: 'unconfirmed', reason: 'Codex started, and is asking whether to trust agent-bridge. A person can answer that here or at the machine; the session appears here once they do', trust: QUESTION });
    await field(page, 'agent').selectOption('codex');
    await field(page, 'prompt').fill('Add pagination.');
    await launchButton(page).tap();
    await expect(card(page).getByRole('button', { name: 'Trust' })).toBeVisible();

    // The laptop's list comes in: it says nothing of this machine's question.
    const which = field(page, 'machine');
    await which.selectOption('demo-laptop');
    await expect(panel(page).locator('.launch-title')).toHaveText('Start a session on Laptop');
    await expect(field(page, 'agent')).toBeVisible();
    await expect(card(page)).toHaveCount(0);

    await which.selectOption('demo');
    await expect(card(page).getByRole('button', { name: 'Trust' })).toBeVisible();
  });
  test('a launch that finished while another machine was picked is superseded by its machine\'s next list', async ({ page }) => {
    await openDemo(page, '&machines=2');
    await openTitled(page, 'Start a session on Demo machine');
    await expect(field(page, 'agent')).toBeVisible();
    await script(page, { outcome: 'unconfirmed', reason: 'Codex started, and is asking whether to trust agent-bridge. A person can answer that here or at the machine; the session appears here once they do', trust: QUESTION });
    await page.evaluate(() => window.agentBridgeDemo.host.holdResponses());
    await field(page, 'agent').selectOption('codex');
    await field(page, 'prompt').fill('Add pagination.');
    await launchButton(page).tap();
    await expect.poll(() => page.evaluate(() => window.agentBridgeDemo.launches.get('demo')?.state ?? null)).not.toBeNull();
    // The laptop is picked while the launch is on its way, and its outcome comes meanwhile.
    await field(page, 'machine').selectOption('demo-laptop');
    await expect(panel(page).locator('.launch-title')).toHaveText('Start a session on Laptop');
    await page.evaluate(() => window.agentBridgeDemo.host.releaseResponses());
    await expect.poll(() => page.evaluate(() => window.agentBridgeDemo.launches.get('demo')?.state)).toBe('done');

    // Answered at the machine since: its list, asked for on coming back to it, says so.
    await page.evaluate(() => { const h = window.agentBridgeDemo.host; h.launchOptions = { ...h.launchOptions, trust: [] }; });
    await field(page, 'machine').selectOption('demo');
    await expect(field(page, 'agent')).toBeVisible();
    await expect(card(page)).toHaveCount(0);
  });

  test('a machine shown only for its questions, with none, is asked again when it reconnects', async ({ page }) => {
    await page.goto('?demo=1&static=1&ahb=1');
    await page.waitForSelector('html[data-demo-ready]');
    await expect(panel(page)).toHaveJSProperty('hidden', true);
    // A question begins there after its list was read; the channel to it drops and comes back.
    await ask(page, QUESTION);
    await page.evaluate(() => window.agentBridgeDemo.host.disconnect());
    await openTitled(page, 'Waiting on Demo machine');
    await expect(card(page).locator('.trust-folder')).toHaveText(LONG);
  });

  test('a machine shown only for its questions, with none, is asked again on an update once a while has passed', async ({ page }) => {
    await page.goto('?demo=1&static=1&ahb=1');
    await page.waitForSelector('html[data-demo-ready]');
    await expect(panel(page)).toHaveJSProperty('hidden', true);
    await ask(page, QUESTION);
    // Within the while, an update asks nothing.
    await page.evaluate(() => window.agentBridgeDemo.retarget());
    await page.waitForTimeout(300);
    await expect(panel(page)).toHaveJSProperty('hidden', true);
    await page.evaluate(() => { window.agentBridgeDemo.launchPanel.constructor.recheckMs = 0; window.agentBridgeDemo.retarget(); });
    await openTitled(page, 'Waiting on Demo machine');
    await expect(card(page).locator('.trust-folder')).toHaveText(LONG);
  });
  test('with every machine shown and none taking launches, the machine picker stays to reach another machine\'s question', async ({ page }) => {
    await page.goto('?demo=1&static=1&ahb=1&machines=3&answerDelay=200');
    await page.waitForSelector('html[data-demo-ready]');
    await page.evaluate(() => {
      const laptop = window.agentBridgeDemo.machines['demo-laptop'];
      laptop.machine = { ...laptop.machine, readOnly: 'this is a read-only comparison host (delivery.readOnly in its config); answer at the machine' };
      laptop.capabilities = laptop.capabilities.filter((c) => c !== 'sessions.launch');
      laptop.disconnect();
      window.agentBridgeDemo.machines['demo-shadow'].askTrust({ id: '6e1d0a4f-3c2b-4d9e-8f7a-5b4c3d2e1f0a', agent: 'claude', kind: 'claude', label: 'Claude Code', workspace: 'web', folder: 'C:\\Users\\demo\\untrusted\\web', warning: 'Do you trust the files in this folder?', answerable: false, atMachine: 'Answer at the machine.' });
    });
    await expect(panel(page).locator('.launch-title')).toHaveText('Nothing waiting on Laptop');
    await go(page, 'launch');
    await field(page, 'machine').selectOption('demo-shadow');
    await expect(panel(page).locator('.launch-title')).toHaveText('Waiting on DEV-VM1 (shadow)');
    await expect(card(page).locator('.trust-folder')).toHaveText('C:\\Users\\demo\\untrusted\\web');
  });
  test('with every machine shown and none taking launches, a question on a machine not picked lights the Launch way', async ({ page }) => {
    await page.goto('?demo=1&static=1&ahb=1&machines=3&answerDelay=200');
    await page.waitForSelector('html[data-demo-ready]');
    await page.evaluate(() => {
      const laptop = window.agentBridgeDemo.machines['demo-laptop'];
      laptop.machine = { ...laptop.machine, readOnly: 'this is a read-only comparison host (delivery.readOnly in its config); answer at the machine' };
      laptop.capabilities = laptop.capabilities.filter((c) => c !== 'sessions.launch');
      laptop.disconnect();
      window.agentBridgeDemo.machines['demo-shadow'].askTrust({ id: '6e1d0a4f-3c2b-4d9e-8f7a-5b4c3d2e1f0a', agent: 'claude', kind: 'claude', label: 'Claude Code', workspace: 'web', folder: 'C:\\Users\\demo\\untrusted\\web', warning: 'Do you trust the files in this folder?', answerable: false, atMachine: 'Answer at the machine.' });
    });
    await expect(panel(page).locator('.launch-title')).toHaveText('Nothing waiting on Laptop');
    const way = page.locator('#nav [data-nav="launch"]');
    await expect(way).toHaveClass(/attention/);
    await expect(way).toHaveAttribute('aria-label', 'Launch, a question is waiting');
    expect(await page.evaluate(() => window.agentBridgeDemo.launchPanel.hostId)).toBe('demo-laptop');
  });
  test('an older reading of a machine not picked, arriving after it was picked and left, does not take its dot away', async ({ page }) => {
    await page.goto('?demo=1&static=1&ahb=1&machines=3&answerDelay=200');
    await page.waitForSelector('html[data-demo-ready]');
    // The first reading of DEV-VM1 (shadow) as a machine not picked is held, with what it said then.
    await page.evaluate(() => {
      const p = window.agentBridgeDemo.page;
      const was = p.launchTarget.bind(p);
      window.__held = [];
      let first = true;
      p.launchTarget = (id) => {
        const t = was(id);
        if (id !== 'demo-shadow' || !first) { return t; }
        first = false;
        return { ...t, load: () => t.load().then((o) => new Promise((go) => { window.__held.push(() => go(o)); })) };
      };
      const laptop = window.agentBridgeDemo.machines['demo-laptop'];
      laptop.machine = { ...laptop.machine, readOnly: 'this is a read-only comparison host (delivery.readOnly in its config); answer at the machine' };
      laptop.capabilities = laptop.capabilities.filter((c) => c !== 'sessions.launch');
      laptop.disconnect();
    });
    await expect.poll(() => page.evaluate(() => window.__held.length)).toBe(1);
    // Then a question there, seen once it is picked; and another machine picked again.
    await page.evaluate(() => window.agentBridgeDemo.machines['demo-shadow'].askTrust({ id: '6e1d0a4f-3c2b-4d9e-8f7a-5b4c3d2e1f0a', agent: 'claude', kind: 'claude', label: 'Claude Code', workspace: 'web', folder: 'C:\\Users\\demo\\untrusted\\web', warning: 'Do you trust the files in this folder?', answerable: false, atMachine: 'Answer at the machine.' }));
    await go(page, 'launch');
    await field(page, 'machine').selectOption('demo-shadow');
    await expect(panel(page).locator('.launch-title')).toHaveText('Waiting on DEV-VM1 (shadow)');
    await field(page, 'machine').selectOption('demo-laptop');
    await expect(panel(page).locator('.launch-title')).toHaveText('Nothing waiting on Laptop');
    const way = page.locator('#nav [data-nav="launch"]');
    await expect(way).toHaveClass(/attention/);
    // The held reading, from before the question, arrives last.
    await page.evaluate(() => { for (const go of window.__held.splice(0)) { go(); } });
    await page.waitForTimeout(500);
    await expect(way).toHaveClass(/attention/);
  });
  test('a reading of a machine not picked, arriving after the machines shown leave it out, lights nothing', async ({ page }) => {
    await page.goto('?demo=1&static=1&ahb=1&machines=3&answerDelay=200');
    await page.waitForSelector('html[data-demo-ready]');
    // DEV-VM1 (shadow) has a question; its first reading as a machine not picked is held.
    await page.evaluate(() => {
      const p = window.agentBridgeDemo.page;
      const was = p.launchTarget.bind(p);
      window.__held = [];
      let first = true;
      p.launchTarget = (id) => {
        const t = was(id);
        if (id !== 'demo-shadow' || !first) { return t; }
        first = false;
        return { ...t, load: () => t.load().then((o) => new Promise((go) => { window.__held.push(() => go(o)); })) };
      };
      window.agentBridgeDemo.machines['demo-shadow'].askTrust({ id: '6e1d0a4f-3c2b-4d9e-8f7a-5b4c3d2e1f0a', agent: 'claude', kind: 'claude', label: 'Claude Code', workspace: 'web', folder: 'C:\\Users\\demo\\untrusted\\web', warning: 'Do you trust the files in this folder?', answerable: false, atMachine: 'Answer at the machine.' });
      const laptop = window.agentBridgeDemo.machines['demo-laptop'];
      laptop.machine = { ...laptop.machine, readOnly: 'this is a read-only comparison host (delivery.readOnly in its config); answer at the machine' };
      laptop.capabilities = laptop.capabilities.filter((c) => c !== 'sessions.launch');
      laptop.disconnect();
    });
    await expect.poll(() => page.evaluate(() => window.__held.length)).toBe(1);
    // Only Laptop shown now: DEV-VM1's question can't be reached from this Launch page.
    await page.locator('#machine-tabs [data-device-id="demo-laptop"]').click();
    await expect(panel(page).locator('.launch-title')).toHaveText('Nothing waiting on Laptop');
    await page.evaluate(() => { for (const go of window.__held.splice(0)) { go(); } });
    await page.waitForTimeout(500);
    await expect(page.locator('#nav [data-nav="launch"]')).not.toHaveClass(/attention/);
  });
  test('a question beginning or ending on a machine not picked lights or clears the Launch way with nothing else changing', async ({ page }) => {
    await page.goto('?demo=1&static=1&ahb=1&machines=3&answerDelay=200');
    await page.waitForSelector('html[data-demo-ready]');
    await page.evaluate(() => {
      window.agentBridgeDemo.launchPanel.constructor.recheckMs = 400;
      const laptop = window.agentBridgeDemo.machines['demo-laptop'];
      laptop.machine = { ...laptop.machine, readOnly: 'this is a read-only comparison host (delivery.readOnly in its config); answer at the machine' };
      laptop.capabilities = laptop.capabilities.filter((c) => c !== 'sessions.launch');
      laptop.disconnect();
    });
    await expect(panel(page).locator('.launch-title')).toHaveText('Nothing waiting on Laptop');
    const way = page.locator('#nav [data-nav="launch"]');
    await page.waitForTimeout(600);
    await expect(way).not.toHaveClass(/attention/);
    // Only DEV-VM1 (shadow)'s own list changes: no update reaches this page.
    await page.evaluate(() => window.agentBridgeDemo.machines['demo-shadow'].askTrust({ id: '6e1d0a4f-3c2b-4d9e-8f7a-5b4c3d2e1f0a', agent: 'claude', kind: 'claude', label: 'Claude Code', workspace: 'web', folder: 'C:\\Users\\demo\\untrusted\\web', warning: 'Do you trust the files in this folder?', answerable: false, atMachine: 'Answer at the machine.' }));
    await expect(way).toHaveClass(/attention/, { timeout: 5000 });
    await page.evaluate(() => { const m = window.agentBridgeDemo.machines['demo-shadow']; m.launchOptions = { ...m.launchOptions, trust: [] }; });
    await expect(way).not.toHaveClass(/attention/, { timeout: 5000 });
  });
  test('machines not picked are not asked for their lists while the tab is hidden', async ({ page }) => {
    await page.goto('?demo=1&static=1&ahb=1&machines=3&answerDelay=200');
    await page.waitForSelector('html[data-demo-ready]');
    await page.evaluate(() => {
      const d = window.agentBridgeDemo;
      d.launchPanel.constructor.recheckMs = 300;
      // Every reading of DEV-VM1 (shadow) as a machine not picked, counted.
      const was = d.page.launchTarget.bind(d.page);
      window.__reads = 0;
      d.page.launchTarget = (id) => {
        const t = was(id);
        return id === 'demo-shadow' ? { ...t, load: () => { window.__reads += 1; return t.load(); } } : t;
      };
      const laptop = d.machines['demo-laptop'];
      laptop.machine = { ...laptop.machine, readOnly: 'this is a read-only comparison host (delivery.readOnly in its config); answer at the machine' };
      laptop.capabilities = laptop.capabilities.filter((c) => c !== 'sessions.launch');
      laptop.disconnect();
    });
    await expect.poll(() => page.evaluate(() => window.__reads), { timeout: 5000 }).toBeGreaterThan(1);
    await page.evaluate(() => {
      Object.defineProperty(document, 'visibilityState', { get: () => 'hidden', configurable: true });
      document.dispatchEvent(new Event('visibilitychange'));
    });
    await page.waitForTimeout(400);
    const hidden = await page.evaluate(() => window.__reads);
    await page.waitForTimeout(1500);
    expect(await page.evaluate(() => window.__reads)).toBe(hidden);
    // Shown again, they are.
    await page.evaluate(() => { delete document.visibilityState; document.dispatchEvent(new Event('visibilitychange')); });
    await expect.poll(() => page.evaluate(() => window.__reads), { timeout: 5000 }).toBeGreaterThan(hidden);
  });
  test('with every machine shown, picking a machine with no question keeps the Launch dot for another machine\'s', async ({ page }) => {
    await page.goto('?demo=1&static=1&ahb=1&machines=3&answerDelay=200');
    await page.waitForSelector('html[data-demo-ready]');
    await page.evaluate(() => {
      const laptop = window.agentBridgeDemo.machines['demo-laptop'];
      laptop.machine = { ...laptop.machine, readOnly: 'this is a read-only comparison host (delivery.readOnly in its config); answer at the machine' };
      laptop.capabilities = laptop.capabilities.filter((c) => c !== 'sessions.launch');
      laptop.disconnect();
      window.agentBridgeDemo.machines['demo-shadow'].askTrust({ id: '6e1d0a4f-3c2b-4d9e-8f7a-5b4c3d2e1f0a', agent: 'claude', kind: 'claude', label: 'Claude Code', workspace: 'web', folder: 'C:\\Users\\demo\\untrusted\\web', warning: 'Do you trust the files in this folder?', answerable: false, atMachine: 'Answer at the machine.' });
    });
    await go(page, 'launch');
    await field(page, 'machine').selectOption('demo-shadow');
    await expect(panel(page).locator('.launch-title')).toHaveText('Waiting on DEV-VM1 (shadow)');
    const way = page.locator('#nav [data-nav="launch"]');
    await expect(way).toHaveClass(/attention/);
    await field(page, 'machine').selectOption('demo-laptop');
    await expect(panel(page).locator('.launch-title')).toHaveText('Nothing waiting on Laptop');
    await expect(way).toHaveClass(/attention/);
    await expect(way).toHaveAttribute('aria-label', 'Launch, a question is waiting');
    // Picked again, its list unreadable this time: what was last seen still holds.
    await page.evaluate(() => {
      const d = window.agentBridgeDemo;
      d.launchPanel.setTarget({ ...d.page.launchTarget('demo-shadow'), load: () => Promise.reject(new Error('the channel closed')) });
    });
    await page.waitForTimeout(200);
    await expect(way).toHaveClass(/attention/);
  });

  test('a machine shown for its question whose list could not be read is asked again when it reconnects', async ({ page }) => {
    await openDemo(page);
    await settled(page);
    await ask(page, QUESTION);
    const reason = 'this is a read-only comparison host (delivery.readOnly in its config); answer at the machine';
    await page.evaluate((why) => {
      const d = window.agentBridgeDemo;
      d.launchPanel.setTarget(null);
      d.launchPanel.setTarget({ ...d.target(), cached: () => null, transfers: null, trust: null, inspectOnly: true, readOnly: why, load: () => Promise.reject(new Error('the channel closed')) });
    }, reason);
    await expect(panel(page)).toHaveJSProperty('hidden', true);

    // The same machine again, as a reconnect hands it in: its question is asked for once more.
    // Nothing was kept from the failed read, so there are no choices to show in the meantime.
    await page.evaluate((why) => { const d = window.agentBridgeDemo; d.launchPanel.setTarget({ ...d.target(), cached: () => null, transfers: null, trust: null, inspectOnly: true, readOnly: why }); }, reason);
    await expect(card(page).locator('.trust-folder')).toHaveText(LONG);
  });

  test('a Trust button with focus keeps it when the machine is redrawn', async ({ page }) => {
    await openDemo(page);
    await ask(page, QUESTION);
    await openPanel(page);
    await card(page).getByRole('button', { name: 'Trust' }).focus();
    await page.evaluate(() => window.agentBridgeDemo.retarget());
    await expect(card(page).getByRole('button', { name: 'Trust' })).toBeFocused();
  });

  test('a machine that stops being read-only is asked again, and Trust is offered at once', async ({ page }) => {
    await openDemo(page);
    const reason = 'agent-ha-bridge is running for this user (AgentBridgeDaemon)';
    await ask(page, { ...QUESTION, answerable: false, atMachine: `Answer at the machine: ${reason}.` });
    await page.evaluate((why) => { const d = window.agentBridgeDemo; d.launchPanel.setTarget({ ...d.target(), transfers: null, trust: null, inspectOnly: true, readOnly: why }); }, reason);
    await openTitled(page, 'Waiting on Demo machine');
    await expect(card(page).locator('.trust-at-machine')).toHaveText(`Answer at the machine: ${reason}.`);

    // agent-ha-bridge stopped: the machine answers again, and says the question can be answered.
    await ask(page, QUESTION);
    await page.evaluate(() => window.agentBridgeDemo.retarget());
    await expect(card(page).getByRole('button', { name: 'Trust' })).toBeVisible();
  });

  test('a question answered here leaves the Launch dot once the machine no longer lists it, though its outcome stays shown', async ({ page }) => {
    await openDemo(page);
    await ask(page, QUESTION);
    await page.evaluate(() => { const d = window.agentBridgeDemo; d.launchPanel.setTarget({ ...d.target(), inspectOnly: true, readOnly: 'a read-only host' }); });
    const way = page.locator('#nav [data-nav="launch"]');
    await expect(way).toHaveClass(/attention/);
    await openTitled(page, 'Waiting on Demo machine');
    await card(page).getByRole('button', { name: 'Trust' }).tap();
    await expect(card(page).locator('.trust-status')).toHaveText('Trusted. Codex started.');
    await page.evaluate(() => window.agentBridgeDemo.launchPanel.refresh());
    await expect(card(page).locator('.trust-status')).toHaveText('Trusted. Codex started.');
    await expect(way).not.toHaveClass(/attention/);
    await expect(way).not.toHaveAttribute('aria-label', /waiting/);
  });

  test('a busy launch that names a question asks again, which may offer Trust now', async ({ page }) => {
    await openDemo(page);
    await ask(page, { ...QUESTION, answerable: false, atMachine: 'Answer at the machine. No device is approved yet.' });
    await openPanel(page);
    await expect(card(page).locator('.trust-at-machine')).toBeVisible();
    // Approved at the machine since: the busy launch's question, and the machine's list, say so.
    await script(page, { outcome: 'busy', reason: 'a session this machine launched is waiting at its folder trust prompt', trust: QUESTION });
    await field(page, 'prompt').fill('Go.');
    await launchButton(page).tap();
    await expect(card(page).getByRole('button', { name: 'Trust' })).toBeVisible();
  });

  test('a machine where agent-ha-bridge runs shows a waiting question read-only, and nothing to launch', async ({ page }) => {
    await page.addInitScript(() => { window.__cspViolations = []; });
    await page.goto('?demo=1&static=1&ahb=1');
    await page.waitForSelector('html[data-demo-ready]');
    await expect(panel(page)).toHaveJSProperty('hidden', true);
    const atMachine = 'Answer at the machine: agent-ha-bridge is running for this user (AgentBridgeDaemon).';
    await ask(page, { ...QUESTION, answerable: false, atMachine });
    await page.evaluate(() => window.agentBridgeDemo.retarget());
    await page.evaluate(() => window.agentBridgeDemo.launchPanel.refresh());
    // Away from the Launch page, its way in carries a needs dot while the question waits.
    await expect(page.locator('#nav [data-nav="launch"]')).toHaveClass(/attention/);
    await expect(page.locator('.new-session')).toHaveClass(/attention/);
    // And to a screen reader, in each way's name: the dot is only drawn.
    // (The rail's Launch is a desktop's; on a phone New is the way, and the rail's is hidden.)
    await expect(page.locator('#nav [data-nav="launch"]')).toHaveAttribute('aria-label', 'Launch, a question is waiting');
    await expect(page.locator('.new-session')).toHaveAccessibleName('New session, a question is waiting');
    await openTitled(page, 'Waiting on Demo machine');
    await expect(card(page).locator('.trust-folder')).toHaveText(LONG);
    await expect(card(page).locator('.trust-at-machine')).toHaveText(atMachine);
    await expect(card(page).getByRole('button')).toHaveCount(0);
    await expect(panel(page).locator('.launch-note')).toHaveText(/^Sessions can't be started on Demo machine now: agent-ha-bridge is running/);
    await expect(launchButton(page)).toBeHidden();
  });
});

// A machine kept busy, and a launch it could not confirm, followed until they end (#896, as the
// Windows app does since #891): its busy listed again, and the launch said to have started once
// its session registers, with its first message gone and its card opened only on Launch.
test.describe('a launch followed after it was not confirmed', () => {
  test.use({ viewport: { width: 390, height: 664 }, hasTouch: true });

  const LATE = '3e9a7c51-0b2d-4f6e-8a1c-5d7e9f0b2c4a';
  const unconfirmed = { outcome: 'unconfirmed', reason: 'the session started, but it did not confirm it was ready within 60 seconds', session: LATE };
  // The launched session registering on the demo machine, as a host's session.upsert.
  const register = (page, agent) => page.evaluate(({ id, agent: a }) => {
    const at = new Date().toISOString();
    window.agentBridgeDemo.upsert({ id, agent: a, title: 'Add pagination.', cwd: 'C:\\Users\\demo\\repos\\agent-bridge', status: 'working', statusSince: at, startedAt: at, updatedAt: at, processId: 4200, activity: { userMessage: 'Add pagination.', turnCount: 1 } });
  }, { id: LATE, agent });
  const listings = (page) => page.evaluate(() => window.agentBridgeDemo.calls.filter((c) => c === 'launch.options').length);

  test('its session registering on Launch for that machine says it started, clears its first message and opens its card', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await script(page, unconfirmed);
    await field(page, 'agent').selectOption('codex');
    await field(page, 'prompt').fill('Add pagination.');
    await field(page, 'fleetName').fill('SG Late');
    await launchButton(page).tap();
    await expect(status(page)).toHaveText(/^Not confirmed whether the session started in a new worktree/);
    await expect(field(page, 'prompt')).toHaveValue('Add pagination.');

    await register(page, 'codex');
    await expect(view(page, LATE)).toBeInViewport();
    await expect(status(page)).toHaveText('Session started in a new worktree.');
    await expect(status(page)).toHaveClass(/\bok\b/);
    await expect(panel(page)).toHaveAttribute('data-launch', 'started');
    await expect(field(page, 'prompt')).toHaveValue('');
    await expect(field(page, 'fleetName')).toHaveValue('Codex agent-bridge');
    // Said once: the machine listed again redraws the status, but leaves its words alone.
    await page.evaluate(() => {
      window.__statusChanges = 0;
      new MutationObserver((m) => { window.__statusChanges += m.length; })
        .observe(document.querySelector('#launch .launch-status'), { childList: true, characterData: true, subtree: true });
    });
    await page.evaluate(() => window.agentBridgeDemo.launchPanel.refresh());
    await expect(status(page)).toHaveText('Session started in a new worktree.');
    expect(await page.evaluate(() => window.__statusChanges)).toBe(0);
  });

  test('its session registering while elsewhere changes its status and first message quietly, and opens nothing', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await script(page, unconfirmed);
    await field(page, 'agent').selectOption('codex');
    await field(page, 'prompt').fill('Add pagination.');
    await launchButton(page).tap();
    await expect(status(page)).toHaveText(/^Not confirmed whether the session started in a new worktree/);
    await go(page, 'sessions');

    await register(page, 'codex');
    await expect(row(page, LATE)).toBeVisible();
    // Still the list: no card was pushed over it.
    await expect(page.locator('[data-route="sessions"]')).toBeVisible();
    await expect(view(page, LATE)).toBeHidden();

    await go(page, 'launch');
    await expect(status(page)).toHaveText('Session started in a new worktree.');
    await expect(field(page, 'prompt')).toHaveValue('');
    await expect(view(page, LATE)).toBeHidden();
  });

  test('a Copilot session registering proves nothing: the launch stays not confirmed, with its first message', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await script(page, unconfirmed);
    await field(page, 'prompt').fill('Add pagination.');
    await launchButton(page).tap();
    await expect(status(page)).toHaveText(/^Not confirmed whether the session started in a new worktree/);

    await register(page, 'copilot');
    await expect(row(page, LATE)).toHaveCount(1);
    await expect(status(page)).toHaveText(/^Not confirmed whether the session started in a new worktree/);
    await expect(field(page, 'prompt')).toHaveValue('Add pagination.');
    await expect(view(page, LATE)).toBeHidden();
  });

  // Which session a launch naming none started is not guessed (#973): it waits for the host to
  // name it (#983).
  test('a Codex launch that named no session stays not confirmed when a new Codex session registers in its folder (#973)', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await script(page, { outcome: 'unconfirmed', reason: 'the session started, but it did not confirm it was ready within 60 seconds' });
    await field(page, 'agent').selectOption('codex');
    await field(page, 'workspace').selectOption('agent-bridge');
    await field(page, 'prompt').fill('Add pagination.');
    await launchButton(page).tap();
    await expect(status(page)).toHaveText(/^Not confirmed whether the session started in a new worktree/);

    await register(page, 'codex');
    await expect(row(page, LATE)).toHaveCount(1);
    await page.waitForTimeout(2000);
    await expect(status(page)).toHaveText(/^Not confirmed whether the session started in a new worktree/);
    await expect(field(page, 'prompt')).toHaveValue('Add pagination.');
    await expect(panel(page).locator('.launch-open')).toBeHidden();
    await expect(page.locator('.session-view:visible')).toHaveCount(0);
  });

  test('a busy machine is listed again when a session registers on it, and its busy goes', async ({ page }) => {
    await openDemo(page);
    await page.evaluate(() => { const h = window.agentBridgeDemo.host; h.launchOptions = { ...h.launchOptions, busy: 'a session this machine launched is still starting' }; });
    await openPanel(page);
    const busy = panel(page).locator('.launch-busy');
    await expect(busy).toHaveText('Demo machine is busy: a session this machine launched is still starting.');
    const before = await listings(page);

    await page.evaluate(() => { const h = window.agentBridgeDemo.host; h.launchOptions = { ...h.launchOptions, busy: null }; });
    await register(page, 'codex');
    await expect.poll(() => listings(page)).toBeGreaterThan(before);
    await expect(busy).toBeHidden();
  });
});

// The choices are fetched in the background and kept, so the page never waits on the machine (#1527).
test.describe('the cached choices', () => {
  const age = (page) => panel(page).locator('.launch-age');

  for (const empty of [false, true]) {
    test(`unchecked resumable sessions show a quiet line that Reload choices clears${empty ? ' with no checked sessions' : ''}`, async ({ page }) => {
      await page.emulateMedia({ reducedMotion: 'reduce' });
      await openDemo(page);
      await settled(page);
      await page.evaluate((none) => {
        const h = window.agentBridgeDemo.host;
        if (none) { h.remote.resumable = []; }
        h.launchOptions = {
          ...h.launchOptions,
          ...(none ? { resumable: [] } : {}),
          resumableIncomplete: { omitted: 927, reason: 'private reason C:\\private\\session-title' },
        };
      }, empty);
      await openPanel(page);
      const reload = panel(page).getByRole('button', { name: 'Reload choices' });
      await reload.click();
      await expect(reload).toBeEnabled();
      const line = panel(page).locator('.launch-incomplete');
      await expect(line).toBeVisible();
      await expect(line).toHaveText("Some sessions weren't checked in time. Reload choices to try again.");
      await expect(panel(page)).not.toContainText('927');
      await expect(panel(page)).not.toContainText('private reason');
      if (empty) { await expect(field(page, 'resume')).toBeHidden(); }
      else { await expect(field(page, 'resume')).toBeVisible(); }
      expect(await field(page, 'resume').evaluate((el) =>
        el.closest('.launch-field').nextElementSibling.classList.contains('launch-incomplete'))).toBe(true);
      const { violations } = await new AxeBuilder({ page }).include('#launch')
        .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22a', 'wcag22aa', 'best-practice']).analyze();
      expect(violations).toEqual([]);

      await page.evaluate(() => { delete window.agentBridgeDemo.host.launchOptions.resumableIncomplete; });
      await reload.click();
      await expect(reload).toBeEnabled();
      await expect(line).toBeHidden();
      if (empty) { await expect(field(page, 'resume')).toBeHidden(); }
    });
  }

  test('held incomplete choices keep their quiet line when a reload fails', async ({ page }) => {
    await openDemo(page);
    await settled(page);
    await page.evaluate(() => {
      const h = window.agentBridgeDemo.host;
      h.launchOptions = { ...h.launchOptions, resumableIncomplete: { omitted: 1, reason: 'deadline' } };
    });
    await openPanel(page);
    const reload = panel(page).getByRole('button', { name: 'Reload choices' });
    await reload.click();
    // The opening refresh can already show the notice; finish this reload before changing the host.
    await expect(reload).toBeEnabled();
    const line = panel(page).locator('.launch-incomplete');
    await expect(line).toBeVisible();

    await page.evaluate(() => {
      delete window.agentBridgeDemo.host.launchOptions.resumableIncomplete;
      window.agentBridgeDemo.client.launchOptions = () => Promise.reject(new Error('the channel closed'));
    });
    await reload.click();
    await expect(age(page)).toContainText("Couldn't get newer ones");
    await expect(line).toBeVisible();
    await expect(field(page, 'agent')).toBeVisible();
  });

  test('the form shows at once from the kept choices, with their age, while the machine is slow to answer again', async ({ page }) => {
    await openDemo(page);
    await settled(page);
    await page.evaluate(() => { window.agentBridgeDemo.client.launchOptions = () => new Promise(() => {}); });
    await openPanel(page);
    await expect(age(page)).toContainText('Choices as of');
    await expect(field(page, 'model')).toBeVisible();
  });

  test('a refresh that fails keeps the old choices and says why, and Launch is still offered', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await page.evaluate(() => { window.agentBridgeDemo.client.launchOptions = () => Promise.reject(new Error('the channel closed')); });
    await panel(page).getByRole('button', { name: 'Reload choices' }).click();
    await expect(age(page)).toContainText("Couldn't get newer ones from Demo machine: the channel closed");
    await expect(field(page, 'model')).toBeVisible();
    await expect(launchButton(page)).toBeEnabled();
  });

  test('a machine that never gave its choices says so, with the reason', async ({ page }) => {
    await openDemo(page);
    await openPanel(page);
    await page.evaluate(() => {
      const d = window.agentBridgeDemo;
      d.launchPanel.setTarget(null);
      d.launchPanel.setTarget({ ...d.target(), cached: () => null, load: () => Promise.reject(new Error('the channel closed')) });
    });
    await expect(panel(page).locator('.launch-note')).toContainText("hasn't given its choices yet: the channel closed");
  });

  test('a machine whose events had a gap is asked for its choices again once its list is whole, with no other change', async ({ page }) => {
    await openDemo(page);
    await settled(page);
    await page.evaluate(() => {
      const d = window.agentBridgeDemo;
      window.__log = [];
      const lo = d.page.launchOptions;
      for (const k of ['stale', 'sync']) { const f = lo[k].bind(lo); lo[k] = (...a) => { window.__log.push(k); return f(...a); }; }
      const rf = d.page.refresh.bind(d.page);
      d.page.refresh = (...a) => { window.__log.push('refresh'); return rf(...a); };
      // A jump in seq holds the machine until a new snapshot is whole, with its channel open throughout.
      d.frame({ ev: 'session.upsert', seq: d.host.seq + 5, data: d.host.get('6f1c2b7e-claude-example') });
    });
    // The mark alone asks nothing: a sync has to follow it, or a machine that reconnects with no other change keeps its old choices.
    await expect.poll(() => page.evaluate(() => {
      const log = window.__log;
      return log.includes('stale') && log.slice(log.lastIndexOf('stale')).includes('sync');
    })).toBe(true);
  });

  test('a machine held while it reconnects cannot launch, though its form shows from the kept choices', async ({ page }) => {
    await openDemo(page, '&timeout=1000');
    await openPanel(page);
    await settled(page);
    await expect(launchButton(page)).toBeEnabled();
    await page.evaluate(() => {
      const host = window.agentBridgeDemo.host;
      host.failOpen = 'the handshake timed out';
      host.disconnect();
    });
    await expect(field(page, 'model')).toBeVisible();
    await expect(launchButton(page)).toBeDisabled();
  });

  // #7707: a host that announces changes is asked in full only when it names a change; #7697 H2: opening the page asks only whether
  // its answer changed (PATH, git, folders and profiles change with no notice).
  test.describe('from a host that announces changes', () => {
    const asks = (page) => page.evaluate(() => window.agentBridgeDemo.calls.filter((c) => c === 'launch.options').length);
    const unchanged = (page) => page.evaluate(() => window.agentBridgeDemo.host.unchangedAnswers);
    const add = (page) => page.evaluate(() => {
      const h = window.agentBridgeDemo.host;
      h.changeLaunchOptions({ workspaces: [...h.launchOptions.workspaces, { label: 'fresh', path: 'C:\\fresh' }] });
    });
    const offered = (page) => field(page, 'workspace').locator('option', { hasText: 'fresh' });

    test('opening Launch again asks only whether its choices changed, and shows no age, until the machine says they did', async ({ page }) => {
      await openDemo(page, '&notice=1');
      await settled(page);
      const [before, same] = [await asks(page), await unchanged(page)];
      await openPanel(page);
      await go(page, 'settings');
      await openPanel(page);
      await expect.poll(() => unchanged(page)).toBe(same + 2);
      expect(await asks(page)).toBe(before + 2);
      await expect(age(page)).toBeHidden();

      await go(page, 'settings');
      await add(page);
      await openPanel(page);
      await expect(offered(page)).toHaveCount(1);
      expect(await asks(page)).toBe(before + 3);
      expect(await unchanged(page)).toBe(same + 2);
    });

    // Copilot r5094629316: only opening asks again; a machine picked while Launch shows draws its held choices, as #7710 does.
    test('picking a machine while Launch shows draws its current choices without asking it again', async ({ page }) => {
      await openDemo(page, '&notice=1');
      await settled(page);
      await openPanel(page);
      await expect.poll(() => unchanged(page)).toBeGreaterThan(0);
      const before = await asks(page);
      await page.evaluate(() => { const d = window.agentBridgeDemo; d.launchPanel.setTarget(null); d.launchPanel.setTarget(d.target()); });
      await expect(field(page, 'workspace')).toBeVisible();
      expect(await asks(page)).toBe(before);
    });

    test('a change announced while Launch shows is asked for at once', async ({ page }) => {
      await openDemo(page, '&notice=1');
      await settled(page);
      await openPanel(page);
      const before = await asks(page);
      await add(page);
      await expect(offered(page)).toHaveCount(1);
      expect(await asks(page)).toBe(before + 1);
    });

    test('a host without the notice is still asked each time the page opens', async ({ page }) => {
      await openDemo(page);
      await settled(page);
      const before = await asks(page);
      await openPanel(page);
      await expect.poll(() => asks(page)).toBe(before + 1);
      await go(page, 'settings');
      await openPanel(page);
      await expect.poll(() => asks(page)).toBe(before + 2);
    });
  });
});