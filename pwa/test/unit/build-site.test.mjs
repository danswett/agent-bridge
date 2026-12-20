import { test } from 'node:test';
import assert from 'node:assert/strict';
import { cpSync, existsSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync, appendFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { buildSite, builtAt, contentSecurityPolicy, shellFiles } from '../../tools/build-site.mjs';

const pwa = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const scratch = path.join(pwa, '.site', 'unit-build');
const out = (name) => path.join(scratch, name);
const sw = (dir) => readFileSync(path.join(dir, 'sw.js'), 'utf8');

// A copy of the app to change, so the real one is never touched.
function appCopy(name) {
  const root = out(name);
  for (const f of ['index.html', 'app.css', 'text-size-boot.js', 'design', 'sw.js', 'manifest.webmanifest', 'icon.svg', 'icons', 'js', 'fixtures']) {
    cpSync(path.join(pwa, f), path.join(root, f), { recursive: true });
  }
  return root;
}

test('the service worker changes whenever anything the site serves changes', () => {
  rmSync(scratch, { recursive: true, force: true });
  const root = appCopy('src');
  const a = buildSite({ root, out: out('a'), relay: 'https://relay.example' });
  const same = buildSite({ root, out: out('same'), relay: 'https://relay.example' });
  assert.equal(sw(a), sw(same), 'the same input builds the same worker');

  const relay = buildSite({ root, out: out('relay'), relay: 'https://other-relay.example' });
  assert.notEqual(sw(relay), sw(a), 'a new relay is a new version');

  appendFileSync(path.join(root, 'app.css'), '\n.x { color: red; }\n');
  const css = buildSite({ root, out: out('css'), relay: 'https://relay.example' });
  assert.notEqual(sw(css), sw(a), 'a stylesheet change is a new version');

  writeFileSync(path.join(root, 'js', 'demo.js'), `${readFileSync(path.join(root, 'js', 'demo.js'), 'utf8')}\n// changed\n`);
  const js = buildSite({ root, out: out('js'), relay: 'https://relay.example' });
  assert.notEqual(sw(js), sw(css), 'a script change is a new version');

  const worker = path.join(root, 'sw.js');
  const template = readFileSync(worker, 'utf8');
  const changed = template.replace("'./icons/maskable-512.png', ", '');
  assert.notEqual(changed, template, 'the fixture changes only the worker SHELL list');
  writeFileSync(worker, changed);
  const shell = buildSite({ root, out: out('shell'), relay: 'https://relay.example' });
  const sameShell = buildSite({ root, out: out('same-shell'), relay: 'https://relay.example' });
  const version = (dir) => /const VERSION = '([^']+)';/.exec(sw(dir))[1];
  assert.notEqual(version(shell), version(js), 'a worker-only SHELL edit must get a fresh cache, not retain removed entries');
  assert.equal(version(shell), version(sameShell), 'the hash uses the pre-stamp template, not its own substituted output');
  assert.equal(sw(shell), sw(sameShell), 'identical worker inputs produce identical releases');
  rmSync(scratch, { recursive: true, force: true });
});

test('the page loads the app as one minified bundle without the demo, preloads what it imports, and keeps all of it offline', () => {
  const site = buildSite({ out: out('bundle') });
  const html = readFileSync(path.join(site, 'index.html'), 'utf8');
  const scripts = [...html.matchAll(/<script type="module" src="([^"]+)"/g)].map((m) => m[1]);
  assert.equal(scripts.length, 1);
  assert.match(scripts[0], /^bundle\/main-\w+\.js$/, 'the entry, under a name that carries its content\'s hash');
  const files = readdirSync(path.join(site, 'bundle')).map((f) => `bundle/${f}`);
  assert.ok(!html.includes('design/brand.js') && !html.includes('fixtures/sessions-list.json'));
  for (const file of files) {
    assert.ok(!readFileSync(path.join(site, file), 'utf8').includes('design/brand.js'), 'the source brand import is bundled, never fetched separately');
  }
  const shell = new Set([...sw(site).matchAll(/'\.\/([^']+)'/g)].map((m) => m[1]));
  const demo = files.filter((f) => /^bundle\/demo-\w+\.js$/.test(f));
  assert.equal(demo.length, 1, 'the demo is a chunk of its own, fetched only when the demo starts');
  assert.ok(!shell.has(demo[0]), 'and never precached');
  assert.deepEqual(files.filter((f) => !demo.includes(f) && !shell.has(f)), [], 'everything else the app may ask for works offline');
  assert.deepEqual([...shell].filter((f) => f.startsWith('js/')), [], 'the source layout is served, but nothing loads it');
  const preloaded = [...html.matchAll(/<link rel="modulepreload" href="([^"]+)">/g)].map((m) => m[1]);
  assert.deepEqual(preloaded.filter((f) => !shell.has(f) || demo.includes(f)), []);
  const size = (dir, list) => list.reduce((n, f) => n + statSync(path.join(dir, f)).size, 0);
  const sources = readdirSync(path.join(site, 'js'), { recursive: true }).filter((f) => f.endsWith('.js'));
  const bundled = size(site, files.filter((f) => !demo.includes(f)));
  assert.ok(bundled < size(path.join(site, 'js'), sources) / 2, `the bundle (${bundled} bytes) is minified`);
  rmSync(scratch, { recursive: true, force: true });
});
// Every file the page names, its icons and iOS splash screens among them, is in the site: a
// folder left out of the copy (#808's splash/) is a 404 the page shows nobody.
test('every file the built page links or loads is in the built site', () => {
  const site = buildSite({ out: out('linked') });
  const html = readFileSync(path.join(site, 'index.html'), 'utf8');
  const named = [...html.matchAll(/\s(?:href|src)="([^"]+)"/g)].map((m) => m[1]).filter((u) => !/^(?:[a-z]+:|\/\/|#)/i.test(u));
  assert.ok(named.some((u) => u.startsWith('splash/')), 'the page names its splash screens');
  assert.deepEqual(named.filter((u) => !existsSync(path.join(site, u.split(/[?#]/)[0]))), []);
  rmSync(scratch, { recursive: true, force: true });
});
test('a shell file the site lacks fails the build, so no release goes out that no app could install', () => {
  rmSync(scratch, { recursive: true, force: true });
  const root = appCopy('lacking');
  const worker = path.join(root, 'sw.js');
  writeFileSync(worker, readFileSync(worker, 'utf8').replace("'./app.css',", "'./app.css', './gone.css',"));
  assert.throws(() => buildSite({ root, out: out('lacking-site') }), /sw\.js keeps files the site lacks.*gone\.css/);
  rmSync(scratch, { recursive: true, force: true });
});

test('the page may reach the relay and the one storage account its blob store uses, and nothing else', () => {
  const csp = contentSecurityPolicy('https://relay.example', ['https://abblobprodwus2.blob.core.windows.net']);
  assert.match(csp, /connect-src 'self' https:\/\/relay\.example wss:\/\/relay\.example https:\/\/abblobprodwus2\.blob\.core\.windows\.net;/);
  for (const bad of ['https://evil.example', 'http://acct.blob.core.windows.net', 'https://acct.blob.core.windows.net/path', "https://acct.blob.core.windows.net; script-src *"]) {
    assert.throws(() => contentSecurityPolicy('https://relay.example', [bad]), /--blob-origin must be an origin/);
  }
});

test('the built PWA publishes only validated feedback recipient configuration and its build version', () => {
  const site = buildSite({
    out: out('feedback-config'),
    version: 'a'.repeat(40),
    feedbackKeyId: 'feedback-v1',
    feedbackPublicKey: 'A'.repeat(43),
  });
  const config = readFileSync(path.join(site, 'config.js'), 'utf8');
  assert.match(config, /APP_VERSION = "a{40}"/);
  assert.match(config, /FEEDBACK_KEY_ID = "feedback-v1"/);
  assert.match(config, /FEEDBACK_PUBLIC_KEY = "A{43}"/);
  assert.throws(() => buildSite({ out: out('partial-feedback-config'), feedbackKeyId: 'v1' }), /feedback-public-key/);
  assert.throws(() => buildSite({ out: out('invalid-feedback-config'), feedbackKeyId: 'v1', feedbackPublicKey: 'invalid' }), /base64url-encoded/);
  assert.throws(() => buildSite({ out: out('noncanonical-feedback-config'), feedbackKeyId: 'v1', feedbackPublicKey: `${'A'.repeat(42)}B` }), /base64url-encoded/);
  rmSync(scratch, { recursive: true, force: true });
});

test('the built site carries both families\' WOFF2s and each one\'s OFL licence, and keeps every shell file offline', (t) => {
  const site = buildSite({ out: out('fonts') });
  const fonts = readdirSync(path.join(site, 'design', 'fonts')).sort();
  // Slipgates Sans' variable pair, and Slipgates Mono's four weights, each with an italic.
  assert.equal(fonts.filter((f) => f.endsWith('.woff2')).length, 10);
  assert.deepEqual(fonts.filter((f) => f.endsWith('.txt')), ['SlipgatesMono-OFL.txt', 'SlipgatesSans-OFL.txt'], 'each licence travels with its fonts');
  const shell = [...sw(site).matchAll(/'\.\/([^']*)'/g)].map((m) => m[1]).filter(Boolean);
  const after = [...new Set(shellFiles(sw(site)).map((file) => file || 'index.html'))];
  const before = [...new Set([...after,
    'design/fonts/SlipgatesMono-Medium.woff2', 'design/fonts/SlipgatesMono-MediumItalic.woff2',
    'design/brand.js', 'fixtures/sessions-list.json',
  ])];
  const bytes = (files) => files.reduce((total, file) => total + statSync(path.join(site, file)).size, 0);
  t.diagnostic(JSON.stringify({ measurement: 'built file-size sum; unique shell; not HTTP bytes', before: bytes(before), after: bytes(after), saved: bytes(before) - bytes(after) }));
  // A shell file the site lacks fails the worker's install, so the app never works offline.
  assert.deepEqual(shell.filter((f) => !existsSync(path.join(site, f))), []);
  assert.deepEqual(fonts.filter((f) => f.endsWith('.woff2') && !shell.includes(`design/fonts/${f}`)), ['SlipgatesMono-Medium.woff2', 'SlipgatesMono-MediumItalic.woff2']);
  // Every face tokens.css asks for is there.
  const css = readFileSync(path.join(site, 'design', 'tokens.css'), 'utf8');
  const faces = [...css.matchAll(/url\("(fonts\/[^"]+)"\)/g)].map((m) => m[1]);
  assert.equal(faces.length, 10);
  assert.deepEqual(faces.filter((f) => !existsSync(path.join(site, 'design', f))), []);
  rmSync(scratch, { recursive: true, force: true });
});

test('the build stamp is a validated ISO time, written to config.js and version.json, and a build with none says dev with no date', () => {
  assert.equal(builtAt('2026-11-07T12:30:00-08:00'), '2026-11-07T20:30:00.000Z');
  assert.equal(builtAt(''), '');
  for (const bad of ['yesterday', '2026-11-07', '2026-13-45T00:00:00Z', '2026-11-07T20:30:00', '"; evil']) {
    assert.throws(() => builtAt(bad), /--built-at/, bad);
  }
  const stamped = buildSite({ out: out('stamped'), version: 'a'.repeat(40), builtAt: '2026-11-07T20:30:00Z' });
  assert.match(readFileSync(path.join(stamped, 'config.js'), 'utf8'), /BUILT_AT = "2026-11-07T20:30:00.000Z"/);
  assert.deepEqual(JSON.parse(readFileSync(path.join(stamped, 'version.json'), 'utf8')), { version: 'a'.repeat(40), builtAt: '2026-11-07T20:30:00.000Z' });
  const plain = buildSite({ out: out('unstamped') });
  assert.match(readFileSync(path.join(plain, 'config.js'), 'utf8'), /BUILT_AT = ""/);
  assert.deepEqual(JSON.parse(readFileSync(path.join(plain, 'version.json'), 'utf8')), { version: 'dev', builtAt: '' });
  rmSync(scratch, { recursive: true, force: true });
});

test('a shell list that names version.json fails the build, since a kept copy would hide a newer release', () => {
  rmSync(scratch, { recursive: true, force: true });
  const root = appCopy('kept-version');
  const worker = path.join(root, 'sw.js');
  writeFileSync(worker, readFileSync(worker, 'utf8').replace("'./app.css',", "'./app.css', './version.json',"));
  assert.throws(() => buildSite({ root, out: out('kept-version-site') }), /version\.json/);
  rmSync(scratch, { recursive: true, force: true });
});
