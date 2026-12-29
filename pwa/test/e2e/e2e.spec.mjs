// End to end through a real relay: the spike dev stack (a fake GitHub, the relay and its
// S4 demo host) plus test/e2e/fixture-host.mjs, a Node host that speaks the sessions
// protocol. The PWA is served from its own origin, as on GitHub Pages, under its CSP, and
// the relay is told to allow that origin. Covered: sign-in, the key proof, presence,
// a Noise channel, hello, the subscription snapshot, live upserts and removes,
// session.get, reconnecting after the socket drops (with a session that ended meanwhile
// dropped by the new snapshot), returning to the last host, ?host= links, a host that
// predates the protocol, answering a question: delivered, resent with the same request
// after the socket drops mid-answer (typed once), and the host's own checks; replying:
// delivered as one line, resent after the socket drops mid-reply (typed once), refused while
// the session asks a question; and notifications: registering with the host (with a faked
// browser push subscription, as headless browsers have no push service) and opening a
// notification's session.
//
// Needs: dotnet build spikes/s4-relay/src/S4.DevStack -c Release
import { test, expect } from '@playwright/test';
import { go, open, view } from '../nav.mjs';
import { spawn } from 'node:child_process';
import { generateKeyPairSync } from 'node:crypto';
import { existsSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { buildSite } from '../../tools/build-site.mjs';
import { BRAND, UNSUPPORTED_SESSIONS } from '../../js/brand.js';
import { startStaticServer, APP_PATH } from '../serve.mjs';
import { startFixtureHost } from './fixture-host.mjs';

const pwa = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const dll = path.join(pwa, '..', 'spikes', 's4-relay', 'src', 'S4.DevStack', 'bin', 'Release', 'net10.0', 's4-devstack.dll');
const fixture = JSON.parse(readFileSync(path.join(pwa, 'fixtures', 'sessions-list.json'), 'utf8'));
const CLAUDE = '6f1c2b7e-claude-example';
const CODEX = '019a1b2c-codex-example';
const DELEGATING = '8c4e1f20-5a7b-4d3c-9e61-0b2f7d9a1c35';
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;

test.skip(!existsSync(dll), 'the dev stack is not built: dotnet build spikes/s4-relay/src/S4.DevStack -c Release');
test.describe.configure({ mode: 'serial' });

let stack, site, host, appUrl, relayUrl, siteDir;
let feedbackBuildConfigured = false;

const vapidKey = () => generateKeyPairSync('ec', { namedCurve: 'P-256' }).privateKey.export({ type: 'pkcs8', format: 'der' }).toString('base64');
const stackOut = [];

test.beforeAll(async ({}, info) => {
  test.setTimeout(120000);
  // PWA_E2E_PORT moves these, for a machine running another checkout's tests at once.
  const relayPort = (Number(process.env.PWA_E2E_PORT) || 8800) + info.parallelIndex * 2;
  const sitePort = relayPort + 1;
  const relay = `http://127.0.0.1:${relayPort}`;
  relayUrl = relay;
  siteDir = path.join(pwa, '.site', `e2e-${info.project.name}`);
  buildSite({ out: siteDir, relay });
  site = await startStaticServer({ dir: siteDir, port: sitePort });
  appUrl = `http://127.0.0.1:${sitePort}${APP_PATH}`;
  stack = spawn('dotnet', [dll, 'serve', '--port', String(relayPort)], {
    // The page's origin, which the relay must accept for sign-in (CORS) and the socket.
    // And a VAPID key, so it offers push (GET /v1/push/key) as the deployed relay does.
    env: { ...process.env, Relay__AllowedOrigins__0: `http://127.0.0.1:${sitePort}`, Relay__VapidPrivateKey: vapidKey() },
    stdio: ['ignore', 'pipe', 'pipe'],
  });
  stack.stdout.on('data', (d) => stackOut.push(d.toString()));
  stack.stderr.on('data', (d) => stackOut.push(d.toString()));
  await expect.poll(() => stackOut.join(''), { timeout: 60000 }).toContain('ready ');
  host = await startFixtureHost({ base: relay, name: 'fixture-host', sessions: structuredClone(fixture.sessions), signingIn: true });
});

test.afterAll(async () => {
  host?.close();
  stack?.kill();
  await new Promise((r) => (site ? site.close(r) : r()));
  expect(stackOut.join('')).not.toContain('LEAK');
});

test.afterEach(() => {
  if (!feedbackBuildConfigured) { return; }
  buildSite({ out: siteDir, relay: relayUrl });
  feedbackBuildConfigured = false;
});

// A machine's tab, or when it did not fit the bar (#1324), its place in the "N more" menu.
async function machineListed(page, name) {
  const tab = page.locator(`#machine-tabs [data-device-name="${name}"]`);
  const more = page.locator('#machine-tabs .machine-more');
  await expect(tab.or(more)).not.toHaveCount(0, { timeout: 30000 });
  if (await tab.count()) { await expect(tab).toBeVisible(); return; }
  await more.click();
  await expect(page.locator('#machine-tabs .row-menu [role="menuitem"]').filter({ hasText: name })).toBeVisible({ timeout: 30000 });
  await page.keyboard.press('Escape');
}

async function pickMachine(page, name) {
  await machineListed(page, name);
  const tab = page.locator(`#machine-tabs [data-device-name="${name}"]`);
  if (await tab.count()) { await tab.click(); return; }
  await page.locator('#machine-tabs .machine-more').click();
  await page.locator('#machine-tabs .row-menu [role="menuitem"]').filter({ hasText: name }).click();
}

async function signIn(page) {
  await page.goto(appUrl);
  await page.click('#signin-button');
  // Not shown on a phone, whose bar has no avatar: what unhides it is the sign-in.
  await expect(page.locator('#avatar')).not.toHaveAttribute('hidden', '', { timeout: 30000 });
  await expect(page.locator('#conn')).toHaveText('Connected', { timeout: 20000 });
  // Every machine is shown at first: settled once each has said what it is, so a tap on the
  // list that follows lands on the list it was aimed at.
  await expect(page.locator('[data-device-name="fixture-host"] .machine-status')).toContainText('0.0.0-fixture', { timeout: 30000 });
  await expect(page.locator('#return-slot')).toContainText('demo-host:', { timeout: 30000 });
}

// A session's view (#179); page.locator('.session') is its row.
const card = (page, id) => view(page, id);
const subscribes = () => host.log.filter((op) => op === 'sessions.subscribe').length;

// Neither a ring on what has focus nor one around the session's header (A12, #373).
async function expectNoRing(v) {
  const outline = await v.page().evaluate(() => {
    const s = getComputedStyle(document.activeElement);
    return s.outlineStyle !== 'none' && parseFloat(s.outlineWidth) >= 1;
  });
  expect(outline, 'a ring on what has focus').toBe(false);
  expect(await v.locator('.session-header').evaluate((e) => getComputedStyle(e).boxShadow), 'a ring around the header').toBe('none');
}

test('a signed-in phone sees a machine\'s live sessions over an end-to-end channel', async ({ page, context }) => {
  const violations = [];
  await page.exposeFunction('cspViolation', (v) => violations.push(v));
  await page.addInitScript(() => document.addEventListener('securitypolicyviolation', (e) => window.cspViolation(`${e.violatedDirective} ${e.blockedURI}`)));
  // Every relay socket goes through the test, so it can drop them the way a phone does
  // when it locks.
  const sockets = [];
  await context.routeWebSocket(/\/v1\/ws(\?|$)/, (ws) => { ws.connectToServer(); sockets.push(ws); });

  await signIn(page);
  await machineListed(page, 'fixture-host');
  await machineListed(page, 'demo-host');
  await pickMachine(page, 'fixture-host');
  await expect(page.locator('.session')).toHaveCount(fixture.sessions.length, { timeout: 30000 });
  await expect(page.locator('#sessions-h')).toHaveText('Sessions on fixture-host');
  await expect(page.locator('[data-device-name="fixture-host"] button.machine-button')).toHaveAttribute('aria-current', 'true');
  await expect(card(page, CLAUDE)).toHaveAttribute('data-status', 'working');
  // Idle, but waiting on work it started: background crosses the relay intact.
  await expect(card(page, DELEGATING)).toHaveAttribute('data-view', 'delegating');
  await expect(card(page, DELEGATING).locator('.status-text')).toHaveText('Delegating to 2 agents · details not reported');

  // Live changes, pushed by the host.
  const t = new Date(Date.now() + 1000).toISOString();
  await host.upsert({ id: 'live-1', agent: 'codex', title: 'Pushed live', status: 'working', statusSince: t, updatedAt: t, activity: { response: 'From the **host**.' } });
  await expect(page.locator('.session').first()).toHaveAttribute('data-id', 'live-1');
  // A card's reply is drawn as Markdown once its view is chosen (#8010).
  await open(page, 'live-1');
  await expect(card(page, 'live-1').locator('.response strong')).toHaveText('host');
  await host.remove(CLAUDE);
  await expect(card(page, CLAUDE)).toHaveCount(0);

  // session.get, for the tool history.
  await open(page, CODEX);
  await expect(card(page, CODEX).locator('.tools-panel')).toContainText('No tool calls yet.');
  expect(host.log).toContain('session.get');

  // The socket drops. While the phone is away a session ends; the new subscription's
  // snapshot must take it off the screen.
  const before = subscribes();
  for (const ws of sockets.splice(0)) { await ws.close({ code: 4000, reason: 'test drop' }); }
  await host.remove(CODEX);
  await expect(page.locator('#conn')).toHaveText('Connected', { timeout: 20000 });
  await expect.poll(subscribes, { timeout: 30000 }).toBeGreaterThan(before);
  await expect(card(page, CODEX)).toHaveCount(0, { timeout: 15000 });
  await expect(card(page, 'live-1')).toHaveCount(1);

  // Opened again later, it goes straight back to the same machine.
  await page.reload();
  await expect(page.locator('#sessions-h')).toHaveText('Sessions on fixture-host', { timeout: 30000 });
  await expect(card(page, 'live-1')).toHaveCount(1, { timeout: 30000 });
  expect(violations).toEqual([]);
});

test('feedback panel stays hidden until its build has a feedback key', async ({ page }) => {
  await signIn(page);
  await page.click('#nav [data-nav="settings"]');
  await expect(page.locator('#feedback')).toBeHidden();
  await expect(page.locator('#feedback-dialog')).toBeHidden();
});

test('feedback preview shows readable diagnostics and exact data before sending', async ({ page }) => {
  buildSite({
    out: siteDir,
    relay: relayUrl,
    feedbackKeyId: 'test-key',
    feedbackPublicKey: 'AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA',
  });
  feedbackBuildConfigured = true;
  await signIn(page);
  await page.click('#nav [data-nav="settings"]');
  await expect(page.locator('#feedback')).toBeVisible();
  await page.click('#feedback-open');
  await expect(page.locator('#feedback-dialog')).toBeVisible();
  await expect(page.locator('#feedback-dialog > .note').first()).toHaveText(
    "Your note and selected diagnostics are encrypted on this device before they're sent to the Slipgates feedback service, where they're processed automatically.",
  );
  await page.locator('#feedback-included > summary').click();
  await expect(page.locator('#feedback-platform')).not.toBeEmpty();
  await expect(page.locator('#feedback-app-version')).toHaveText('dev');
  await expect(page.locator('#feedback-browser')).not.toBeEmpty();
  await expect(page.locator('#feedback-protocol-version')).toHaveText('1');
  await expect(page.locator('#feedback-events-summary')).toHaveText(/^\d+ connection events?$/);
  await expect(page.locator('#feedback-error-codes-summary')).toHaveText(/^\d+ error codes?$/);
  await page.locator('#feedback-hosts > summary').click();
  await page.locator('#feedback-events > summary').click();
  await page.locator('#feedback-error-codes > summary').click();
  await expect(page.locator('#feedback-hosts-list')).toBeVisible();
  await expect(page.locator('#feedback-events-list')).toBeVisible();
  await expect(page.locator('#feedback-error-codes-list')).toBeVisible();
  await page.locator('#feedback-exact-data > summary').click();
  await expect(page.locator('#feedback-preview')).toBeVisible();
  const note = 'The app stopped after refresh.';
  await page.locator('#feedback-note').fill(note);
  const preview = await page.locator('#feedback-preview').textContent();
  const bundle = JSON.parse(preview);
  expect(bundle.schema).toBe('slipgates-feedback.v1');
  expect(bundle.versions.app).toBe('dev');
  expect(bundle.versions.protocol).toBe(1);
  expect(bundle.note).toBe(note);
  expect(bundle.events.length).toBeLessThanOrEqual(100);
  expect(bundle.logs.every((entry) => ['relay-message-error', 'relay-undeliverable', 'transport-error'].includes(entry.code))).toBe(true);
  expect(preview).not.toContain(CLAUDE);
  expect(preview).not.toContain(fixture.sessions[0].title);
  await expect(page.locator('#feedback-send')).toBeDisabled();
  await expect(page.locator('#feedback-error')).toContainText("doesn't accept feedback uploads yet");
  await page.locator('#feedback-note').fill('password=hunter2');
  await expect(page.locator('#feedback-warning')).toHaveText(
    'This looks like a password or token. Remove it to send.',
  );
});

test('feedback cannot be sent twice while an upload is in progress and can be retried after failure', async ({ page, context }) => {
  const { publicKey } = generateKeyPairSync('x25519');
  buildSite({
    out: siteDir,
    relay: relayUrl,
    feedbackKeyId: 'test-key',
    feedbackPublicKey: publicKey.export({ format: 'jwk' }).x,
  });
  feedbackBuildConfigured = true;
  const requests = [];
  let client;
  await context.routeWebSocket(/\/v1\/ws(\?|$)/, (ws) => {
    client = ws;
    const server = ws.connectToServer();
    server.onMessage((data) => {
      if (typeof data === 'string') {
        const message = JSON.parse(data);
        if (message.t === 'ready') {
          ws.send(JSON.stringify({ ...message, feedback: { max: 65536 } }));
          return;
        }
      }
      ws.send(data);
    });
    ws.onMessage((data) => {
      if (typeof data === 'string') {
        const message = JSON.parse(data);
        if (message.t === 'feedback-put') {
          requests.push(message);
          return;
        }
      }
      server.send(data);
    });
  });
  await signIn(page);
  await page.click('#nav [data-nav="settings"]');
  await page.click('#feedback-open');
  const canEncrypt = await page.evaluate(async () => {
    try { await crypto.subtle.generateKey({ name: 'X25519' }, false, ['deriveBits']); return true; } catch { return false; }
  });
  test.skip(!canEncrypt, 'This Playwright browser does not support WebCrypto X25519; verify real Safari separately.');
  const send = page.locator('#feedback-send');
  await expect(send).toBeEnabled();
  await send.click();
  await expect(send).toBeDisabled();
  await expect(send).toHaveText('Sending…');
  await expect.poll(() => requests.length).toBe(1);
  await page.evaluate(async () => {
    await document.querySelector('#feedback-send').onclick(new MouseEvent('click'));
  });
  expect(requests).toHaveLength(1);
  client.send(JSON.stringify({ t: 'feedback-result', id: requests[0].id, error: 'unavailable' }));
  await expect(send).toHaveText('Retry');
  await expect(send).toBeEnabled();
  await send.click();
  await expect(send).toBeDisabled();
  await expect.poll(() => requests.length).toBe(2);
  client.send(JSON.stringify({ t: 'feedback-result', id: requests[1].id, error: 'unavailable' }));
  await expect(send).toBeEnabled();
});

test('a machine from before the sessions protocol is reported, ?host= opens a machine directly, and a refused sign-in leaves nothing behind', async ({ page, context }) => {
  const sockets = [];
  await context.routeWebSocket(/\/v1\/ws(\?|$)/, (ws) => { ws.connectToServer(); sockets.push(ws); });
  await signIn(page);
  await pickMachine(page, 'demo-host');
  await expect(page.locator('#return-slot')).toContainText(`${UNSUPPORTED_SESSIONS} yet`, { timeout: 30000 });
  await expect(page.locator('.session')).toHaveCount(0);
  await page.close();

  // What a notification tap opens. The remembered machine is the demo host; the link wins.
  const opened = await context.newPage();
  await opened.goto(`${appUrl}?host=${host.deviceId}`);
  await expect(opened.locator('#sessions-h')).toHaveText('Sessions on fixture-host', { timeout: 30000 });
  await expect(opened.locator('.session').first()).toBeVisible();
  // A session chosen, so the address names it and its machine.
  await opened.locator('.session').first().locator('.row-main').click();
  await expect.poll(() => new URL(opened.url()).hash).toContain(`/sessions/${host.deviceId}/`);

  // The relay stops accepting this sign-in. Nothing from it may stay on screen or carry
  // over to the next account: not the sessions, nor the remembered machine.
  for (const ws of sockets.splice(0)) { await ws.close({ code: 4001, reason: 'auth' }); }
  await expect(opened.locator('#signin')).toBeVisible({ timeout: 15000 });
  await expect(opened.locator('#sessions')).toBeHidden();
  expect(await opened.evaluate(() => window.agentBridge.store.size)).toBe(0);
  expect(await opened.evaluate(() => localStorage.getItem('agent-bridge.app.lastHost'))).toBeNull();
  // Nor the session's address, which names the old account's machine.
  expect(new URL(opened.url()).hash).toBe('#/sessions');
  await opened.click('#signin-button');
  await expect(opened.locator('#conn')).toHaveText('Connected', { timeout: 30000 });
  await machineListed(opened, 'fixture-host');
  // The new sign-in starts where one with nothing remembered does, at every machine, not at
  // the machine the last one chose.
  await expect(opened.locator('[role="tab"][data-device-id="all"]')).toHaveAttribute('aria-selected', 'true');
  await expect(opened.locator('[data-device-name="fixture-host"] button.machine-button')).not.toHaveAttribute('aria-current', 'true');
  await expect(opened.locator('#sessions-h')).toHaveText('Sessions on all machines');
});

test('with every machine shown, a machine\'s sessions come over its own channel, labelled, and one that can\'t show them says so beside them', async ({ page }) => {
  await signIn(page);
  await expect(page.locator('[role="tab"][data-device-id="all"]')).toHaveAttribute('aria-selected', 'true');
  await expect(page.locator('#sessions-h')).toHaveText('Sessions on all machines');
  await expect(page.locator('.session').first()).toBeVisible({ timeout: 30000 });
  await expect(page.locator(`.session[data-host-id="${host.deviceId}"]`).first().locator('.machine-label')).toHaveText('fixture-host');
  // The S4 demo host predates the sessions protocol: it says so, and the fixture host's sessions stay.
  await expect(page.locator('#return-slot')).toContainText(`demo-host: This machine ${UNSUPPORTED_SESSIONS} yet`, { timeout: 30000 });
  await expect(page.locator(`.session:not([data-host-id="${host.deviceId}"])`)).toHaveCount(0);
});

test('a phone answers a question through the relay, and an answer in flight when the socket drops is resent and typed once', async ({ page, context }) => {
  const sockets = [];
  await context.routeWebSocket(/\/v1\/ws(\?|$)/, (ws) => { ws.connectToServer(); sockets.push(ws); });
  const ask = (id, question) => {
    const t = new Date().toISOString();
    return host.upsert({
      id, agent: 'copilot', title: `Asks ${question}`, status: 'waiting', statusSince: t, updatedAt: t, activity: {},
      question: { id: question, kind: 'form', message: 'Which one?', askedAt: t, fields: [{ name: 'answer', title: 'Pick', type: 'choice', required: true, options: [{ value: 'a', label: 'A' }, { value: 'b', label: 'B (Recommended)' }] }] },
    });
  };
  const sentFor = (id) => host.answers.filter((a) => a.id === id);
  const typedFor = (id) => host.typed.filter((a) => a.id === id);

  await ask('ask-1', 'q1');
  await signIn(page);
  await pickMachine(page, 'fixture-host');
  const q1 = card(page, 'ask-1').locator('.question:not(.resolved)');
  await expect(q1).toHaveAttribute('data-answerable', 'true', { timeout: 30000 });
  await open(page, 'ask-1');
  await expect(q1.locator('.choice[data-value]').first()).toHaveText('B (Recommended)');
  await q1.locator('.choice[data-value="a"]').click();
  await expect(card(page, 'ask-1').locator('.answer-receipt')).toHaveText('You answered · A', { timeout: 15000 });
  await expect(q1).toHaveCount(0);
  expect(sentFor('ask-1')).toEqual([{ id: 'ask-1', question: 'q1', request: expect.stringMatching(UUID), fields: { answer: 'a' } }]);
  expect(typedFor('ask-1')).toHaveLength(1);

  // The socket drops while the host is still delivering. The phone resends on the new
  // channel with the same request; the host returns the first outcome and types nothing more.
  host.scriptAnswers({ outcome: 'delivered', holdMs: 4000 });
  await ask('ask-2', 'q2');
  const q2 = card(page, 'ask-2').locator('.question');
  await expect(q2).toHaveAttribute('data-answerable', 'true', { timeout: 15000 });
  await open(page, 'ask-2');
  await q2.locator('.choice[data-value="b"]').click();
  await expect.poll(() => sentFor('ask-2').length, { timeout: 10000 }).toBe(1);
  for (const ws of sockets.splice(0)) { await ws.close({ code: 4000, reason: 'test drop' }); }
  await expect(card(page, 'ask-2').locator('.answer-receipt')).toHaveText('You answered · B (Recommended)', { timeout: 30000 });
  const sent = sentFor('ask-2');
  expect(sent).toHaveLength(2);
  expect(sent[1].request).toBe(sent[0].request);
  expect(typedFor('ask-2')).toHaveLength(1);

  // The host checks for itself, whatever a client sends: a question no longer asked is
  // stale, an answer that doesn't fit is refused with the reason, and neither is typed.
  await ask('ask-3', 'q3');
  await expect(card(page, 'ask-3').locator('.question')).toHaveAttribute('data-answerable', 'true', { timeout: 15000 });
  const direct = (data) => page.evaluate((d) => window.agentBridge.hosts.client.answer({ ...d, request: crypto.randomUUID() }), data);
  expect(await direct({ id: 'ask-3', question: 'q-old', fields: { answer: 'a' } })).toEqual({ outcome: 'stale', reason: 'the session is no longer asking that question', stage: null });
  expect(await direct({ id: 'ask-3', question: 'q3', fields: { answer: 'zzz' } })).toEqual({ outcome: 'refused', reason: '"Pick": not one of the choices', stage: null });
  expect(typedFor('ask-3')).toHaveLength(0);
  await expect(card(page, 'ask-3').locator('.question')).toHaveCount(1);
});

test('a phone replies to a session through the relay, and a reply in flight when the socket drops is resent and typed once', async ({ page, context }) => {
  const sockets = [];
  await context.routeWebSocket(/\/v1\/ws(\?|$)/, (ws) => { ws.connectToServer(); sockets.push(ws); });
  const t = new Date().toISOString();
  await host.upsert({ id: 'reply-1', agent: 'copilot', title: 'Takes replies', status: 'idle', statusSince: t, updatedAt: t, activity: { response: 'Done.' } });
  const sentFor = (id) => host.replies.filter((r) => r.id === id);
  const typedFor = (id) => host.typedReplies.filter((r) => r.id === id);

  await signIn(page);
  await pickMachine(page, 'fixture-host');
  await expect(page.locator('.session[data-id="reply-1"]')).toBeVisible({ timeout: 30000 });
  await open(page, 'reply-1');
  const reply = card(page, 'reply-1').locator('form.reply');
  const input = reply.getByRole('textbox', { name: 'Reply' });
  await expect(input).toBeEnabled({ timeout: 30000 });
  await input.fill('Ship it.\nThen tag v0.2 – 🚀');
  await reply.getByRole('button', { name: 'Send' }).click();
  await expect(reply).toHaveAttribute('data-reply', 'delivered', { timeout: 15000 });
  await expect(input).toHaveValue('');
  // A reply queues behind the session's turn unless Urgent is ticked (#6850).
  expect(sentFor('reply-1')).toEqual([{ id: 'reply-1', request: expect.stringMatching(UUID), text: 'Ship it.\nThen tag v0.2 – 🚀', mode: 'queue' }]);
  expect(typedFor('reply-1').map((r) => r.said)).toEqual(['Ship it. Then tag v0.2 – 🚀']);
  await expect(card(page, 'reply-1')).toHaveAttribute('data-status', 'working');

  // The socket drops while the host is still delivering: resent with the same request, and
  // the host returns the first outcome without typing it again.
  host.scriptReplies({ outcome: 'delivered', holdMs: 4000 });
  await input.fill('and the release notes');
  await reply.getByRole('button', { name: 'Send' }).click();
  await expect.poll(() => sentFor('reply-1').length, { timeout: 10000 }).toBe(2);
  for (const ws of sockets.splice(0)) { await ws.close({ code: 4000, reason: 'test drop' }); }
  await expect(reply).toHaveAttribute('data-reply', 'delivered', { timeout: 30000 });
  const sent = sentFor('reply-1');
  expect(sent).toHaveLength(3);
  expect(sent[2].request).toBe(sent[1].request);
  expect(sent[2].mode).toBe(sent[1].mode);
  expect(typedFor('reply-1')).toHaveLength(2);

  // A question arrives: the box is held, and the host refuses a reply sent anyway.
  const asked = new Date().toISOString();
  await host.upsert({ id: 'reply-1', agent: 'copilot', title: 'Takes replies', status: 'waiting', statusSince: asked, updatedAt: asked, activity: {}, question: { id: 'rq1', kind: 'form', message: 'Which?', fields: [], askedAt: asked } });
  await expect(input).toBeDisabled({ timeout: 15000 });
  const direct = await page.evaluate(() => window.agentBridge.hosts.client.reply({ id: 'reply-1', request: crypto.randomUUID(), text: 'not now' }));
  expect(direct).toEqual({ outcome: 'refused', reason: 'the session is waiting for an answer to its question; answer that first', stage: null });
  expect(typedFor('reply-1')).toHaveLength(2);
});

test.describe('notifications', () => {
  // The app needs its service worker for a push subscription.
  test.use({ serviceWorkers: 'allow' });

  // A browser that grants notifications and makes push subscriptions without a push service:
  // headless browsers have neither. The permission and the subscription outlive a reload, as
  // a real browser's do.
  async function fakePush(context) {
    await context.addInitScript(() => {
      if (typeof PushManager === 'undefined') { return; }
      const saved = () => JSON.parse(localStorage.getItem('test.push') ?? 'null');
      Object.defineProperty(Notification, 'permission', { configurable: true, get: () => localStorage.getItem('test.permission') ?? 'default' });
      Notification.requestPermission = async () => { localStorage.setItem('test.permission', 'granted'); return 'granted'; };
      const make = (s) => s && {
        endpoint: s.endpoint,
        options: { applicationServerKey: new Uint8Array(s.key).buffer },
        toJSON: () => ({ endpoint: s.endpoint, keys: { p256dh: 'BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4', auth: 'BTBZMqHH6r4Tts7J_aSIgg' } }),
        unsubscribe: async () => { localStorage.removeItem('test.push'); localStorage.setItem('test.unsubscribed', s.endpoint); return true; },
      };
      PushManager.prototype.getSubscription = async () => make(saved());
      PushManager.prototype.subscribe = async (o) => {
        const key = [...new Uint8Array(o.applicationServerKey.buffer ?? o.applicationServerKey)];
        localStorage.setItem('test.push', JSON.stringify({ endpoint: `https://web.push.apple.com/e2e-${Date.now()}`, key, visible: o.userVisibleOnly }));
        return make(saved());
      };
    });
  }

  test('turning notifications on registers this phone with the machine, again on every channel, and off takes it back', async ({ page, context, browserName }) => {
    await fakePush(context);
    await signIn(page);
    test.skip(await page.evaluate(() => typeof PushManager === 'undefined'), `${browserName} here has no PushManager`);
    await pickMachine(page, 'fixture-host');
    await expect(page.locator('.session').first()).toBeVisible({ timeout: 30000 });
    // Notifications are in Settings.
    await go(page, 'settings');
    const toggle = page.locator('#notify-toggle');
    await expect(toggle).toHaveText('Turn on notifications');
    await expect(toggle).toHaveAttribute('aria-pressed', 'false');
    const before = host.push.length;

    await toggle.click();
    await expect(toggle).toHaveText('Turn off notifications', { timeout: 15000 });
    await expect(toggle).toHaveAttribute('aria-pressed', 'true');
    await expect(page.locator('#notify-note')).toContainText('On for this device');
    await expect.poll(() => host.push.length).toBe(before + 1);
    const sub = host.push[before];
    const saved = await page.evaluate(() => JSON.parse(localStorage.getItem('test.push')));
    expect(sub.op).toBe('push.subscribe');
    expect(sub.data).toEqual({
      endpoint: saved.endpoint,
      keys: { p256dh: 'BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4', auth: 'BTBZMqHH6r4Tts7J_aSIgg' },
      app: appUrl,
      device: expect.stringContaining(BRAND.name),
      // This device's filters at their defaults, and the pinned set of this machine (none pinned).
      notify: { questions: true, pinned: true, all: false, deliveryFailures: false, pinnedSessions: [] },
    });
    // Subscribed with the relay's own VAPID key, for visible notifications only.
    const key = (await (await fetch(`${relayUrl}/v1/push/key`)).json()).key;
    expect(Buffer.from(saved.key).toString('base64url')).toBe(key);
    expect(saved.visible).toBe(true);

    // Opened again later: registered again on the new channel, with the same subscription.
    await page.reload();
    await expect(page.locator('.session').first()).toBeAttached({ timeout: 30000 });
    await expect.poll(() => host.push.length, { timeout: 15000 }).toBe(before + 2);
    expect(host.push[before + 1].data.endpoint).toBe(saved.endpoint);

    await page.locator('#notify-toggle').click();
    await expect(page.locator('#notify-toggle')).toHaveText('Turn on notifications', { timeout: 15000 });
    await expect.poll(() => host.push.length).toBe(before + 3);
    expect(host.push[before + 2]).toMatchObject({ op: 'push.unsubscribe', data: { endpoint: saved.endpoint } });
    expect(await page.evaluate(() => localStorage.getItem('test.unsubscribed'))).toBe(saved.endpoint);
  });

  test('a notification\'s link opens its machine and session with the question ready, and so does a tap while the app is open', async ({ page }) => {
    const t = new Date().toISOString();
    // A command in the message gets a Copy button; focus goes to neither it nor an answer, which
    // Enter or Space would send unread (#484), but to the question's heading.
    const question = (id) => ({ id: `q-${id}`, kind: 'form', message: 'Which one?\n\n```\ngit push\n```', askedAt: t, fields: [{ name: 'answer', type: 'choice', options: [{ value: 'a' }, { value: 'b' }] }] });
    for (const id of ['linked-1', 'linked-2']) {
      await host.upsert({ id, agent: 'copilot', title: id, status: 'waiting', statusSince: t, updatedAt: t, activity: {}, question: question(id) });
    }
    await signIn(page);
    await page.goto(`${appUrl}?host=${host.deviceId}&session=linked-1&question=q-linked-1`);
    await expect(card(page, 'linked-1')).toHaveClass(/linked/, { timeout: 30000 });
    await expect(card(page, 'linked-1').locator('.question-message .md-copy')).toHaveCount(1);
    await expect(card(page, 'linked-1').locator('.question-slot .question-head')).toBeFocused();
    expect(await page.evaluate(() => document.activeElement?.closest('button, input, textarea') ?? null)).toBeNull();
    expect(new URL(page.url()).search).toBe('');
    // Focus is on its question for a screen reader, with no ring drawn on it, or around the
    // session's header (A12, #373): nothing a key moved.
    await expectNoRing(card(page, 'linked-1'));

    // At two panes, where Tools is a tab: one left on Tools still opens on its question.
    await page.setViewportSize({ width: 900, height: 800 });
    await (await open(page, 'linked-2')).locator('.view-tab', { hasText: 'Tools' }).click();
    await open(page, 'linked-1');
    // A search that hides the session a notification is about gives way to it.
    await page.keyboard.press('Control+k');
    await page.keyboard.type('linked-1');
    await expect(page.locator('.session[data-id="linked-2"]')).toHaveCount(0);
    // What the worker tells an open app when one of its notifications is tapped.
    await page.evaluate((url) => navigator.serviceWorker.dispatchEvent(new MessageEvent('message', { data: { type: 'agent-bridge.open', url } })),
      `${appUrl}?host=${host.deviceId}&session=linked-2&question=q-linked-2`);
    await expect(card(page, 'linked-2')).toHaveClass(/linked/);
    await expect(card(page, 'linked-2').locator('.question-slot .question-head')).toBeFocused();
    await expect(page.locator('#search')).toHaveValue('');
    // Though keys were pressed (the search), what the tap brought draws no ring.
    await expectNoRing(card(page, 'linked-2'));
  });

  test.describe('startup push handoff', () => {
    const ids = ['early-push-1', 'early-push-2'];
    const tap = (page, id = ids[0], question = 'q-early') => page.evaluate((url) =>
      navigator.serviceWorker.dispatchEvent(new MessageEvent('message', { data: { type: 'agent-bridge.open', url } })),
    `${appUrl}?host=${host.deviceId}&session=${id}&question=${question}`);
    const release = (page) => page.evaluate(() => window.releaseDevice());
    const head = (page, id = ids[0]) => card(page, id).locator('.question-slot .question-head');
    const sent = () => host.answers.filter((a) => ids.includes(a.id));

    test.beforeEach(async ({ page }) => {
      const authRequests = [];
      page.on('request', (request) => {
        if (request.url().startsWith(`${relayUrl}/v1/auth/`)) { authRequests.push(request.url()); }
      });
      for (const id of ids) { await host.upsert(asking(id, 'q-early', 'Approve the startup change?')); }
      // These cases start with a remembered account, not five more device flows.
      await page.goto(`${appUrl}?demo=1&static=1`);
      await page.evaluate(async (account) => {
        const { accountStore } = await import('./js/signin.js');
        await accountStore.save(account);
      }, host.account);
      await page.addInitScript(() => {
        const get = IDBObjectStore.prototype.get;
        IDBObjectStore.prototype.get = function (key) {
          const request = get.call(this, key);
          if (this.name === 'kv' && key === 'device') {
            request.addEventListener('success', (event) => {
              event.stopImmediatePropagation();
              window.releaseDevice = () => request.onsuccess?.call(request, event);
            }, { once: true });
          }
          return request;
        };
      });
      await page.goto(appUrl);
      await page.waitForFunction(() => typeof window.releaseDevice === 'function');
      expect(await page.evaluate(() => !!window.agentBridge)).toBe(false);
      expect(authRequests, 'remembered-account startup must not spend the shared sign-in budget').toEqual([]);
    });

    test.afterEach(async () => {
      for (const id of ids) { await host.remove(id); }
    });

    test('the latest early tap opens its exact machine, session and question once identity is ready', async ({ page }) => {
      await tap(page);
      await tap(page, ids[1]);
      await release(page);
      await expect(head(page, ids[1])).toBeFocused({ timeout: 30000 });
      await expect(card(page, ids[1])).toHaveAttribute('data-host-id', host.deviceId);
      await expect(card(page, ids[0])).toBeHidden();
      expect(sent()).toEqual([]);
    });

    test('an early tap for a stale question opens the session but never focuses its replacement', async ({ page }) => {
      await tap(page);
      await host.upsert(asking(ids[0], 'q-replacement', 'Approve a different change?'));
      await release(page);
      await expect(card(page, ids[0])).toBeVisible({ timeout: 30000 });
      await expect(card(page, ids[0]).locator('.question:not(.resolved)')).toHaveAttribute('data-question', 'q-replacement');
      await expect(head(page)).not.toBeFocused();
      expect(sent()).toEqual([]);
    });

    for (const boundary of ['cleared', 'replaced']) {
      test(`credential-transition boundary: an account ${boundary} before ready never replays the old tap after sign-in`, async ({ page }) => {
        await tap(page);
        await page.evaluate((change) => {
          const key = 'agent-bridge.app.account';
          const account = JSON.parse(localStorage.getItem(key));
          if (change === 'cleared') { localStorage.removeItem(key); }
          else { localStorage.setItem(key, JSON.stringify({ ...account, token: `${account.token}-changed` })); }
        }, boundary);
        await release(page);
        if (boundary === 'replaced') {
          await expect(page.locator('#signin-error')).toContainText('no longer accepts', { timeout: 30000 });
        }
        await page.locator('#signin-button').click();
        await expect(page.locator('#conn')).toHaveText('Connected', { timeout: 30000 });
        await expect(page.locator(`.session[data-id="${ids[0]}"]`)).toBeVisible({ timeout: 30000 });
        await expect(card(page, ids[0])).toBeHidden();
        expect(sent()).toEqual([]);
      });
    }

    test('opening an early question and pressing Enter or Space submits nothing', async ({ page }) => {
      await tap(page);
      await release(page);
      await expect(head(page)).toBeFocused({ timeout: 30000 });
      await page.keyboard.press('Enter');
      await page.keyboard.press('Space');
      await expect(head(page)).toBeFocused();
      await expect(card(page, ids[0]).locator('.question:not(.resolved)')).toHaveAttribute('data-question', 'q-early');
      expect(sent()).toEqual([]);
    });
  });

  // A sign-in push links to ?host=&signin=<agent> and nothing more (v1-sessions.md Push signIn, #969).
  test('a sign-in notification\'s link opens its machine\'s banner for that agent with Sign in focused, and a stale one or an unknown agent only shows the machine', async ({ page, browserName }, testInfo) => {
    const t = new Date().toISOString();
    const needing = { id: 'signin-link', agent: 'copilot', title: 'Fix the relay', status: 'idle', statusSince: t, updatedAt: t, activity: {},
      attention: { kind: 'signInNeeded', since: t, agent: 'copilot', provider: 'github', signIn: 'phone' } };
    await host.upsert(needing);
    try {
      await signIn(page);
      const banner = page.locator('#sign-in-banners .sign-in-banner[data-agent="copilot"]');
      const signInButton = banner.getByRole('button', { name: 'Sign in to Copilot on fixture-host' });
      await page.goto(`${appUrl}?host=${host.deviceId}&signin=copilot`);
      await expect(signInButton).toBeFocused({ timeout: 30000 });
      await expect(banner.locator('.sign-in-line')).toHaveText('1 session affected: Fix the relay');
      expect(new URL(page.url()).search).toBe('');
      // For Creative (#969): the banner as the link leaves it, Sign in focused with no ring (A12: a
      // tap on a notification draws none), then with its ring once a key is pressed, each in light,
      // dark and forced colours; kept by CI as pwa-captures-e2e. In Chromium: WebKit draws a
      // screenshot with a style the CSP refuses.
      if (browserName === 'chromium') {
        for (const [name, key] of [['signin-link-focus', null], ['signin-link-focus-key', 'Shift']]) {
          if (key) { await page.keyboard.press(key); }
          for (const [suffix, media] of [['', { colorScheme: 'light', forcedColors: 'none' }], ['.dark', { colorScheme: 'dark', forcedColors: 'none' }], ['.forced-colors', { colorScheme: 'light', forcedColors: 'active' }]]) {
            await page.emulateMedia(media);
            await expect(signInButton).toBeFocused();
            const path = testInfo.outputPath(`${name}${suffix}.png`);
            await banner.screenshot({ path });
            await testInfo.attach(`${name}${suffix}.png`, { path, contentType: 'image/png' });
          }
        }
        await page.emulateMedia({ colorScheme: 'light', forcedColors: 'none' });
      }

      // An agent no push names: the link only shows its machine, and moves no focus.
      await page.goto(`${appUrl}?host=${host.deviceId}&signin=gemini`);
      await expect(signInButton).toBeVisible({ timeout: 30000 });
      await expect(page.locator('.session[data-id="signin-link"]')).toBeVisible();
      await expect(signInButton).not.toBeFocused();
      expect(new URL(page.url()).search).toBe('');

      // Signed in since the push: the machine as it is, with no banner, no error and focus left alone.
      await host.upsert({ ...needing, attention: undefined, updatedAt: new Date().toISOString() });
      await page.goto(`${appUrl}?host=${host.deviceId}&signin=copilot`);
      await expect(page.locator('.session[data-id="signin-link"] .row-status')).toHaveText('Idle', { timeout: 30000 });
      await expect(page.locator('#sign-in-banners .sign-in-banner')).toHaveCount(0);
      expect(await page.evaluate(() => document.activeElement === document.body)).toBe(true);

      // A tap while the app is open: needed again, and the worker's link focuses Sign in.
      await host.upsert({ ...needing, updatedAt: new Date().toISOString() });
      await expect(signInButton).toBeVisible({ timeout: 30000 });
      await page.evaluate((url) => navigator.serviceWorker.dispatchEvent(new MessageEvent('message', { data: { type: 'agent-bridge.open', url } })),
        `${appUrl}?host=${host.deviceId}&signin=copilot`);
      await expect(signInButton).toBeFocused();
    } finally {
      await host.remove('signin-link');
    }
  });

  // Tapped while the list isn't on screen (6692135282): Settings shows no banner, nor does a phone
  // with a session over the list, and focus() on a hidden banner does nothing. The link shows the
  // list first, then focuses the banner.
  test.describe('on a phone', () => {
    test.use({ viewport: { width: 390, height: 664 }, hasTouch: true });

    // A phone signed in, with a session that needs sign-in, and the tap that a push's link makes.
    const away = async (page, body) => {
      const t = new Date().toISOString();
      await host.upsert({ id: 'signin-away', agent: 'copilot', title: 'Fix the relay', status: 'idle', statusSince: t, updatedAt: t, activity: {},
        attention: { kind: 'signInNeeded', since: t, agent: 'copilot', provider: 'github', signIn: 'phone' } });
      try {
        await signIn(page);
        const signInButton = page.locator('#sign-in-banners .sign-in-banner[data-agent="copilot"]').getByRole('button', { name: 'Sign in to Copilot on fixture-host' });
        await expect(signInButton).toBeVisible({ timeout: 30000 });
        const tap = () => page.evaluate((url) => navigator.serviceWorker.dispatchEvent(new MessageEvent('message', { data: { type: 'agent-bridge.open', url } })),
          `${appUrl}?host=${host.deviceId}&signin=copilot`);
        await body(signInButton, tap);
        await expect(signInButton).toBeVisible();
        await expect(signInButton).toBeFocused();
      } finally {
        await host.remove('signin-away');
      }
    };

    test('a sign-in notification tapped from Settings shows the list with Sign in focused', async ({ page }) => {
      await away(page, async (signInButton, tap) => {
        await go(page, 'settings');
        await expect(signInButton).toBeHidden();
        await tap();
      });
    });

    test('a sign-in notification tapped from a session open over the list shows the list with Sign in focused', async ({ page }) => {
      await away(page, async (signInButton, tap) => {
        await open(page, 'signin-away');
        await expect(signInButton).toBeHidden();
        await tap();
        await expect(view(page, 'signin-away')).toBeHidden();
      });
    });
  });

  // A notification's session, opened while its machine's list is not yet whole (#269).
  const asking = (id, qid, message) => {
    const t = new Date().toISOString();
    return { id, agent: 'copilot', title: id, status: 'waiting', statusSince: t, updatedAt: t, activity: {},
      question: { id: qid, kind: 'form', message, askedAt: t, fields: [{ name: 'answer', type: 'choice', options: [{ value: 'yes' }, { value: 'no' }] }] } };
  };
  const heldOpen = async (page, id, qid) => {
    await signIn(page);
    const release = host.holdSnapshots();
    await page.goto(`${appUrl}?host=${host.deviceId}&session=${id}&question=${qid}`);
    await expect(card(page, id)).toHaveClass(/linked/, { timeout: 30000 });
    await expect(card(page, id)).toHaveAttribute('data-stale', 'confirming');
    return release;
  };

  test('a question answered at the machine and replaced while its list was held takes no focus once the list is whole', async ({ page }) => {
    await host.upsert(asking('held-1', 'q-held-a', 'Approve A?'));
    const release = await heldOpen(page, 'held-1', 'q-held-a');
    const live = card(page, 'held-1').locator('.question:not(.resolved)[data-question="q-held-b"]');
    const closed = card(page, 'held-1').locator('.question.resolved[data-question="q-held-a"]');
    try {
      await host.upsert(asking('held-1', 'q-held-b', 'Approve B?'));
      await expect(live).toHaveCount(1);
      await expect(live.locator('.question-message')).toContainText('Approve B?');
      await expect(closed).toHaveCount(1);
      await expect(closed.locator('.resolved-record')).toBeHidden();
      await expect(closed.locator('input, textarea, .choice')).toHaveCount(0);
    } finally {
      release();
    }
    const choice = live.locator('button:not(.md-copy)').first();
    await expect(card(page, 'held-1')).not.toHaveAttribute('data-stale', /./);
    await expect(choice).toBeEnabled();
    await expect(choice).not.toBeFocused();
    expect(await page.evaluate(() => !!document.activeElement?.closest('.question-slot'))).toBe(false);
  });

  test('focus moved elsewhere while its list was held stays there once the list is whole', async ({ page }) => {
    await host.upsert(asking('held-2', 'q-held-c', 'Approve C?'));
    const release = await heldOpen(page, 'held-2', 'q-held-c');
    try {
      await page.locator('#search').focus();
      await expect(page.locator('#search')).toBeFocused();
    } finally {
      release();
    }
    const choice = card(page, 'held-2').locator('.question-slot button:not(.md-copy)').first();
    await expect(card(page, 'held-2')).not.toHaveAttribute('data-stale', /./);
    await expect(choice).toBeEnabled();
    await expect(page.locator('#search')).toBeFocused();
  });

  test('focus moved into the question itself while its list was held is not moved to an answer when the panel is redrawn', async ({ page }) => {
    await host.upsert(asking('held-3', 'q-held-d', 'Run this?\n\n```\ngit push\n```'));
    const release = await heldOpen(page, 'held-3', 'q-held-d');
    const copy = card(page, 'held-3').locator('.question-slot .md-copy');
    try {
      await copy.focus();
      await expect(copy).toBeFocused();
    } finally {
      release();
    }
    const choice = card(page, 'held-3').locator('.question-slot button:not(.md-copy)').first();
    await expect(card(page, 'held-3')).not.toHaveAttribute('data-stale', /./);
    await expect(choice).toBeEnabled();
    await expect(choice).not.toBeFocused();
    expect(await page.evaluate(() => !!document.activeElement?.closest('.question-slot') && !document.activeElement.classList.contains('md-copy'))).toBe(false);
  });

  test('a click on a blank part of the page while its list was held keeps an answer from taking focus', async ({ page }) => {
    await host.upsert(asking('held-4', 'q-held-e', 'Approve E?'));
    const release = await heldOpen(page, 'held-4', 'q-held-e');
    try {
      // A click on a part of the page that takes no focus, nor has an ancestor that does:
      // focus goes to the page itself with no focusin, and only the press says anything.
      await page.evaluate(() => {
        document.activeElement?.blur();
        document.body.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, composed: true }));
      });
      expect(await page.evaluate(() => document.activeElement === document.body)).toBe(true);
    } finally {
      release();
    }
    const choice = card(page, 'held-4').locator('.question-slot button:not(.md-copy)').first();
    await expect(card(page, 'held-4')).not.toHaveAttribute('data-stale', /./);
    await expect(choice).toBeEnabled();
    await expect(choice).not.toBeFocused();
    expect(await page.evaluate(() => !!document.activeElement?.closest('.question-slot'))).toBe(false);
  });

  test('a notification\'s question, its list whole, takes no click for a moment as it takes focus', async ({ page }) => {
    await host.upsert(asking('held-5', 'q-held-f', 'Approve F?'));
    const release = await heldOpen(page, 'held-5', 'q-held-f');
    // Longer than the wait that opening it began, so what holds a click now began with the focus.
    try { await page.waitForTimeout(700); } finally { release(); }
    // Read on every frame: the moment its heading has focus, its question is holding clicks back.
    const at = await page.waitForFunction(() => {
      const a = document.activeElement;
      return a?.closest('.question-slot') ? { arriving: a.closest('.question')?.hasAttribute('data-arriving') ?? false } : null;
    }, null, { polling: 'raf', timeout: 30000 });
    expect(await at.jsonValue()).toEqual({ arriving: true });
  });

  test('a notification\'s question taller than the pane, opened scrolled midway through it, brings its focused heading into sight', async ({ page }) => {
    // Scrolled to the nearest edge of the whole question, one taller than the pane did not move,
    // and the heading that had focus stayed out of sight (#893 review, Copilot 4481392664).
    const message = ['Which one?', ...Array.from({ length: 150 }, (_, i) => `Line ${i + 1} of what the question says.`)].join('\n');
    await host.upsert(asking('tall-1', 'q-tall', message));
    await signIn(page);
    const v = await open(page, 'tall-1');
    const head = v.locator('.question-slot .question-head');
    await expect(head).toBeAttached();
    // Midway through it: its heading above the pane, its text filling the pane.
    const tall = await v.locator('.stream-scroll').evaluate((s) => {
      const q = s.querySelector('.question');
      s.scrollTop += q.getBoundingClientRect().top - s.getBoundingClientRect().top + 600;
      return q.getBoundingClientRect().height > s.getBoundingClientRect().height;
    });
    expect(tall).toBe(true);
    await expect(head).not.toBeInViewport();
    await page.evaluate(() => document.activeElement?.blur());
    await page.evaluate((url) => navigator.serviceWorker.dispatchEvent(new MessageEvent('message', { data: { type: 'agent-bridge.open', url } })),
      `${appUrl}?host=${host.deviceId}&session=tall-1&question=q-tall`);
    // Read on every frame: the moment its heading has focus, its question holds clicks back.
    const at = await page.waitForFunction(() => {
      const a = document.activeElement;
      return a?.classList.contains('question-head') ? { arriving: a.closest('.question')?.hasAttribute('data-arriving') ?? false } : null;
    }, null, { polling: 'raf', timeout: 30000 });
    expect(await at.jsonValue()).toEqual({ arriving: true });
    await expect(head).toBeFocused();
    await expect(head).toBeInViewport();
  });
});

test('every machine shows its sessions and version, and its agents\' usage, merged, whether or not it is the one being viewed', async ({ page }) => {
  const at = (ms) => new Date(Date.now() + ms).toISOString();
  const copilot = (percent) => ({ agents: [{ agent: 'copilot', label: 'GitHub Copilot', account: 'octo', plan: 'enterprise', source: 'api', measuredAt: at(0), windows: [{ key: 'plan', label: 'Plan', percent, startsAt: at(-10 * 86400000), resetsAt: at(20 * 86400000) }] }] });
  const t = at(0);
  await signIn(page);
  // One machine shown on its own (one that shows nothing), so a machine that comes online is
  // looked at in passing rather than shown.
  await pickMachine(page, 'demo-host');
  const usageHost = await startFixtureHost({
    base: relayUrl, name: 'usage-host', usage: copilot(40),
    sessions: [{ id: 'u-1', agent: 'copilot', title: 'One', status: 'idle', statusSince: t, updatedAt: t, activity: {} }, { id: 'u-2', agent: 'claude', title: 'Two', status: 'idle', statusSince: t, updatedAt: t, activity: {} }],
  });
  try {
    // Not viewed: a short channel tells the list what it is and the panel what it has spent.
    const row = page.locator('[data-device-name="usage-host"]');
    await expect(row.locator('.machine-status')).toHaveText('2 sessions · 0.0.0-fixture (dev)', { timeout: 30000 });
    await expect(page.locator('#usage-line .usage-summary')).toHaveText('GitHub Copilot · octo 40%');
    await expect(page.locator('#usage .usage-account')).toHaveText('octo · enterprise');
    // A machine that offers no usage says only its version.
    await expect(page.locator('[data-device-name="fixture-host"] .machine-status')).toHaveText('0.0.0-fixture');
    expect(usageHost.log.filter((op) => op === 'usage.get').length).toBe(1);

    // Viewed: the usage comes on its own channel, as it changes.
    await pickMachine(page, 'usage-host');
    await expect(page.locator('.session')).toHaveCount(2, { timeout: 30000 });
    await expect.poll(() => usageHost.log.filter((op) => op === 'usage.subscribe').length, { timeout: 15000 }).toBe(1);
    await usageHost.setUsage(copilot(91));
    await expect(page.locator('#usage-line .usage-summary')).toHaveText('GitHub Copilot · octo 91%');
    await expect(page.locator('#usage-line .usage-figure')).toHaveClass(/crit/);
    await expect(page.locator('#usage .usage-verdict')).toHaveText('58% ahead of pace');
  } finally {
    usageHost.close();
  }
});