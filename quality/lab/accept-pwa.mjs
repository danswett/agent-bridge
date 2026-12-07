// Fake-only step-5 driver. This is not installed-host or clean-VM acceptance evidence.
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { buildSite } from '../../pwa/tools/build-site.mjs';
import { startStaticServer } from '../../pwa/test/serve.mjs';
import { startFixtureHost } from '../../pwa/test/e2e/fixture-host.mjs';

const SESSION = 'accept-pwa-session';
const QUESTION = 'accept-pwa-question';
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;

export function loopbackOrigin(value) {
  if (typeof value !== 'string' || !/^http:\/\/127\.0\.0\.1:[1-9]\d{0,4}\/?$/.test(value)) {
    throw new Error('relay must be an explicit HTTP 127.0.0.1 origin with a port');
  }
  return new URL(value).origin;
}

export function deliveredAtHost(host) {
  const sent = host.answers.filter((a) => a.id === SESSION);
  const typed = host.typed.filter((a) => a.id === SESSION);
  return sent.length === 1 && typed.length === 1 &&
    UUID.test(sent[0].request) && sent[0].request === typed[0].request &&
    [sent[0], typed[0]].every((a) => a.question === QUESTION &&
      a.fields?.answer === 'yes' && Object.keys(a.fields).length === 1);
}

async function fakeAccount(relay) {
  const request = (route, options) => fetch(`${relay}${route}`, {
    ...options, redirect: 'error', signal: AbortSignal.timeout(15000),
  });
  const started = await request('/v1/auth/device', { method: 'POST' });
  if (!started.ok) { throw new Error('fake sign-in unavailable'); }
  const flow = await started.json();
  const verification = new URL(flow.verificationUri);
  loopbackOrigin(verification.origin);
  if (verification.username || verification.password || verification.pathname !== '/login/device' ||
      verification.search || verification.hash) {
    throw new Error('not the acceptance fake GitHub');
  }
  const finished = await request('/v1/auth/token', {
    method: 'POST', headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ deviceCode: flow.deviceCode }),
  });
  if (finished.status !== 200) { throw new Error('fake GitHub must auto-approve'); }
  const account = await finished.json();
  if (typeof account.token !== 'string' || !account.token) { throw new Error('fake sign-in returned no account'); }
  return account;
}

export async function runAcceptance({ relay, out, sitePort }, startHost = startFixtureHost) {
  relay = loopbackOrigin(relay);
  if (typeof out !== 'string' || !out || !Number.isInteger(sitePort) || sitePort < 1 || sitePort > 65535) {
    throw new Error('out and an explicit site port (1-65535) are required');
  }
  out = path.resolve(out);
  mkdirSync(out, { recursive: true });
  const siteDir = mkdtempSync(path.join(out, 'pwa-site-'));
  const result = { result: 'FAIL', detail: '', screenshot: null };
  let site, host, browser, page, stage = 'build';
  const blocked = [];
  try {
    buildSite({ out: siteDir, relay });
    stage = 'site startup';
    site = await startStaticServer({ dir: siteDir, port: sitePort });
    stage = 'fake host sign-in';
    const account = await fakeAccount(relay);
    const at = new Date().toISOString();
    host = await startHost({
      base: relay, name: 'acceptance-host', account, connectTimeoutMs: 15000,
      sessions: [{
        id: SESSION, agent: 'copilot', title: 'Acceptance question', status: 'waiting',
        statusSince: at, updatedAt: at, activity: {},
        question: { id: QUESTION, kind: 'form', message: 'Proceed with the fake acceptance?',
          askedAt: at, fields: [{ name: 'answer', title: 'Proceed', type: 'choice', required: true,
            options: [{ value: 'yes', label: 'Yes' }, { value: 'no', label: 'No' }] }] },
      }],
    });
    stage = 'browser startup';
    const { chromium, expect } = createRequire(new URL('../../pwa/package.json', import.meta.url))('@playwright/test');
    const { open, view } = await import('../../pwa/test/nav.mjs');
    browser = await chromium.launch({ args: ['--disable-background-networking'] });
    const context = await browser.newContext({ serviceWorkers: 'block' });
    const app = `http://127.0.0.1:${sitePort}/`;
    const allowed = new Set([new URL(app).origin, relay]);
    await context.route('**/*', async (route) => {
      if (!allowed.has(new URL(route.request().url()).origin)) {
        blocked.push('HTTP');
        return route.abort();
      }
      try {
        const response = await route.fetch({ maxRedirects: 0, timeout: 15000 });
        if (response.status() >= 300 && response.status() < 400 && response.headers().location) {
          blocked.push('redirect');
          return route.abort();
        }
        await route.fulfill({ response });
      } catch {
        blocked.push('HTTP failure');
        await route.abort();
      }
    });
    await context.routeWebSocket(/.*/, (socket) => {
      if (new URL(socket.url()).origin === relay.replace(/^http:/, 'ws:')) { socket.connectToServer(); }
      else { blocked.push('WebSocket'); socket.close(); }
    });
    page = await context.newPage();
    page.setDefaultTimeout(30000);
    stage = 'PWA sign-in and pairing';
    await page.goto(`${app}?host=${host.deviceId}`);
    await page.locator('#signin-button').click();
    await expect(page.locator('#avatar')).not.toHaveAttribute('hidden', '', { timeout: 30000 });
    await expect(page.locator('#conn')).toHaveText('Connected', { timeout: 30000 });
    await expect(page.locator('#sessions-h')).toHaveText('Sessions on acceptance-host', { timeout: 30000 });
    stage = 'answer delivery';
    const card = await open(page, SESSION, host.deviceId);
    const question = card.locator('.question:not(.resolved)');
    await expect(question).toHaveAttribute('data-question', QUESTION);
    await expect(question).toHaveAttribute('data-answerable', 'true', { timeout: 30000 });
    await question.locator('.choice[data-value="yes"]').click();
    await expect(view(page, SESSION, host.deviceId).locator('.answer-receipt')).toHaveText('You answered \u00b7 Yes', { timeout: 30000 });
    await expect.poll(() => deliveredAtHost(host), { timeout: 15000 }).toBe(true);
    if (blocked.length || host.log.some((line) => /^(error|channel failed):? /.test(line))) {
      throw new Error('unexpected network or host error');
    }
    result.result = 'PASS';
    result.detail = 'fake host confirmed exactly one Yes answer for the current question';
  } catch {
    // Browser exceptions can include credential-bearing URLs; persist only the failed stage.
    result.detail = `failed at ${stage}`;
    if (page) {
      try {
        await page.screenshot({ path: path.join(out, 'pwa-failed.png'), fullPage: true,
          mask: [page.locator('#signin'), page.locator('#avatar')] });
        result.screenshot = 'pwa-failed.png';
      } catch { result.detail += '; failure screenshot unavailable'; }
    }
  } finally {
    const cleanup = await Promise.allSettled([
      Promise.resolve().then(() => browser?.close()),
      Promise.resolve().then(() => host?.close()),
      Promise.resolve().then(() => site && new Promise((resolve, reject) => site.close((e) => e ? reject(e) : resolve()))),
      Promise.resolve().then(() => rmSync(siteDir, { recursive: true })),
    ]);
    if (cleanup.some((r) => r.status === 'rejected')) {
      result.result = 'FAIL';
      result.detail += '; cleanup failed';
    }
  }
  writeFileSync(path.join(out, 'pwa-result.json'), `${JSON.stringify(result, null, 2)}\n`);
  return result;
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) {
  try {
    const args = process.argv.slice(2);
    const options = {};
    for (let i = 0; i < args.length; i += 2) {
      if (!['--relay', '--out', '--site-port'].includes(args[i]) || !args[i + 1] || options[args[i]]) {
        throw new Error('invalid arguments');
      }
      options[args[i]] = args[i + 1];
    }
    const result = await runAcceptance({ relay: options['--relay'], out: options['--out'], sitePort: Number(options['--site-port']) });
    console.log(JSON.stringify(result));
    process.exitCode = result.result === 'PASS' ? 0 : 1;
  } catch {
    console.error('accept-pwa: invalid arguments or evidence write failed; use --relay http://127.0.0.1:<port> --out <dir> --site-port <port>');
    process.exitCode = 2;
  }
}
