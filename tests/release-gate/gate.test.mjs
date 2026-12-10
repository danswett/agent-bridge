import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { EventEmitter } from 'node:events';
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { homedir, tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { bounded, runGate, validateManifest, validateVm, childEnvironment, sessionReachedClient } from './gate.mjs';
import { assertAbsent, assertRegistryClean, assertShortcutsClean, downloadInstaller, observeSession,
  runUninstallers, startChild, startSession, waitForHost, windowsSteps } from './windows.mjs';

function fixture(fail, advance = () => {}) {
  const calls = [];
  const actions = Object.fromEntries([
    'preflight', 'download', 'install', 'hook', 'session-relay', 'uninstall', 'verify-cleanup', 'dispose',
  ].map((name) => [name, async () => {
    calls.push(name);
    advance(name);
    if (name === fail) { throw new Error('private child output must not be reported'); }
  }]));
  return { actions, calls };
}

test('the non-help CLI reaches preflight and writes its refusal evidence', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'release-gate-cli-test-'));
  try {
    const out = path.join(dir, 'evidence');
    const child = spawnSync(process.execPath, [fileURLToPath(new URL('./gate.mjs', import.meta.url)),
      '--manifest', 'https://example.invalid/beta-release.json',
      '--vm-id', '01234567-89ab-cdef-0123-456789abcdef', '--relay-dll', path.join(dir, 'missing.dll'),
      '--out', out, '--copilot-permissions', 'allow-all'],
    { env: childEnvironment(process.env), encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'], timeout: 10000 });
    assert.ifError(child.error);
    assert.equal(child.status, 1, child.stderr);
    const result = JSON.parse(await readFile(path.join(out, 'result.json'), 'utf8'));
    assert.deepEqual(JSON.parse(child.stdout), result);
    assert.equal(result.result, 'FAIL');
    assert.equal(result.reason, 'windows-and-lab-account-required');
    assert.equal(result.steps[0].result, 'FAIL');
    assert.ok(result.steps.slice(1, -1).every((s) => s.result === 'NOT RUN'));
    assert.equal(result.steps.at(-1).result, 'PASS');
  } finally { await rm(dir, { recursive: true }); }
});

test('one result times every step and passes only after uninstall and verification', async () => {
  let time = 0;
  const f = fixture(null, () => { time += 20; });
  const result = await runGate(f.actions, { now: () => time });
  assert.equal(result.result, 'PASS');
  assert.equal(result.elapsedMs, 160);
  assert.equal(result.steps.length, 8);
  assert.ok(result.steps.every((s) => s.result === 'PASS' && s.elapsedMs === 20));
});

for (const failed of ['download', 'install', 'hook', 'session-relay', 'uninstall', 'verify-cleanup', 'dispose']) {
  test(`${failed} failure stays red, sanitizes output and attempts applicable cleanup`, async () => {
    const f = fixture(failed);
    const result = await runGate(f.actions);
    assert.equal(result.result, 'FAIL');
    assert.ok(!JSON.stringify(result).includes('private child output'));
    assert.equal(result.steps.find((s) => s.name === failed).result, 'FAIL');
    assert.ok(f.calls.includes('dispose'));
    assert.equal(f.calls.includes('uninstall'), failed !== 'download');
    if (failed === 'install') { assert.ok(!f.calls.includes('hook')); }
  });
}

test('a preflight refusal performs no installs, uninstalls or other product actions', async () => {
  const f = fixture('preflight');
  const result = await runGate(f.actions);
  assert.equal(result.result, 'FAIL');
  assert.deepEqual(f.calls, ['preflight', 'dispose']);
  assert.equal(result.steps.find((s) => s.name === 'install').result, 'NOT RUN');
});

test('the ten-minute limit uses elapsed time, not the wall clock or just step success', async () => {
  let time = 0;
  const f = fixture(null, (step) => { if (step === 'session-relay') { time = 600001; } });
  const result = await runGate(f.actions, { now: () => time });
  assert.equal(result.result, 'FAIL');
  assert.equal(result.reason, 'deadline');
  assert.ok(f.calls.includes('uninstall'));
});

test('cleanup time is included in the ten-minute budget', async () => {
  let time = 0;
  const f = fixture(null, (step) => { if (step === 'verify-cleanup') { time = 600001; } });
  assert.equal((await runGate(f.actions, { now: () => time })).result, 'FAIL');
});

test('a hung action is cancelled and cleanup receives a fresh bounded signal', async () => {
  const f = fixture();
  let operationSignal, cleanupSignal;
  f.actions.hook = (signal) => { operationSignal = signal; return new Promise(() => {}); };
  f.actions.uninstall = async (signal) => { cleanupSignal = signal; };
  const result = await runGate(f.actions, { budgetMs: 15 });
  assert.equal(result.result, 'FAIL');
  assert.equal(operationSignal.aborted, true);
  assert.equal(cleanupSignal.aborted, false);
});

test('a stalled uninstaller cannot skip verification or disposal', async () => {
  const f = fixture();
  f.actions.uninstall = () => new Promise(() => {});
  const result = await runGate(f.actions, { cleanupMs: 30 });
  assert.equal(result.result, 'FAIL');
  assert.equal(result.steps.find((s) => s.name === 'uninstall').reason, 'deadline');
  assert.ok(f.calls.includes('verify-cleanup') && f.calls.includes('dispose'));
});

test('relay proof requires this real agent prompt or response, not a title or a different agent', () => {
  assert.equal(sessionReachedClient([{ agent: 'copilot', title: 'nonce' }], 'nonce'), false);
  assert.equal(sessionReachedClient([{ agent: 'claude', activity: { response: 'nonce' } }], 'nonce'), false);
  for (const field of ['userMessage', 'response']) {
    assert.equal(sessionReachedClient([{ agent: 'copilot', activity: { [field]: 'Reply nonce' } }], 'nonce'), true);
  }
});

test('redirected Desktop and Start Menu root shortcuts both fail cleanup', async () => {
  const menu = path.join(tmpdir(), 'menu'), desktop = path.join(tmpdir(), 'Desktop'), calls = [];
  const query = async () => ({ output: `    Desktop    REG_EXPAND_SZ    %LAB%${path.sep}Desktop\r\n` });
  const list = async (dir) => { calls.push(dir); return dir === desktop ? ['Slipgates.lnk'] : []; };
  await assert.rejects(assertShortcutsClean(menu, query, list, { LAB: tmpdir() }), /shortcuts-remain/);
  assert.deepEqual(calls, [menu, desktop]);
  await assert.rejects(assertShortcutsClean(menu, query, async (dir) => dir === menu ? ['AgentBridge.lnk'] : [],
    { lab: tmpdir() }), /shortcuts-remain/);
  await assertShortcutsClean(menu, query, async () => [], { lab: tmpdir() });
  await assert.rejects(assertShortcutsClean(menu, query, async () => [], {}), /shortcut-folder-unreadable/);
});

test('session observation keeps the CLI alive until both its relay marker and hook spool arrive', async () => {
  const calls = [], agent = { finished: false, done: Promise.resolve(0), stop: async () => calls.push('stop') };
  await observeSession(agent, { listAll: async () => {
    calls.push('observed'); return { sessions: [{ agent: 'copilot', activity: { userMessage: 'nonce' } }] };
  } }, 'nonce', new AbortController().signal, async () => {
    calls.push('hook'); return calls.filter((c) => c === 'hook').length === 2;
  });
  assert.deepEqual(calls, ['observed', 'hook', 'observed', 'hook', 'stop']);
  let time = 0;
  await assert.rejects(bounded((s) => observeSession(agent, { listAll: async () => ({ sessions: [
    { agent: 'copilot', activity: { userMessage: 'nonce' } }] }) }, 'nonce', s, async () => false,
  { now: () => time += 60001 }), AbortSignal.timeout(1000)), /real-session-hook-not-observed/);
  await assert.rejects(observeSession({ finished: true }, {}, 'nonce', new AbortController().signal), /agent-failed/);
  await assert.rejects(observeSession(agent, { listAll: async () => {
    agent.finished = true; return { sessions: [{ agent: 'copilot', activity: { response: 'nonce' } }] };
  } }, 'nonce', new AbortController().signal), /agent-failed/);
});

test('a stalled product uninstaller still gives the CLI its own bounded attempt', async () => {
  let time = 0;
  const slices = [], signal = new AbortController().signal, action = async () => { time += 10; };
  await runUninstallers([action, action, action], signal, 90, {
    now: () => time, timeout: (ms) => { slices.push(ms); return signal; } });
  assert.deepEqual(slices, [30, 40, 70]);
  const calls = [], f = fixture();
  f.actions.uninstall = (signal, budget) => runUninstallers([
    () => new Promise(() => {}), async (s) => { s.throwIfAborted(); calls.push('cli'); },
  ], signal, budget / 2);
  assert.equal((await runGate(f.actions, { cleanupMs: 60 })).result, 'FAIL');
  assert.deepEqual(calls, ['cli']);
});

test('installer pipes cannot be inherited, and startup errors remain tracked until actual close', async () => {
  const children = new Set(), fake = new EventEmitter();
  const child = startChild('fake-installer', [], { children, capture: false,
    spawnProcess: (_file, _args, options) => { assert.equal(options.stdio, 'ignore'); return fake; } });
  fake.emit('error', new Error('fake startup failure'));
  await assert.rejects(child.done, /fake startup failure/);
  assert.equal(child.finished, true);
  assert.equal(children.size, 1);
  fake.emit('close', -1);
  await child.closed;
  assert.equal(children.size, 0);
});

test('excess command output stops the tracked child and releases its handles', async () => {
  const calls = [], fake = new EventEmitter();
  fake.stdout = new EventEmitter();
  fake.stdout.destroy = () => calls.push('stdout');
  fake.stderr = { resume() {}, destroy: () => calls.push('stderr') };
  fake.unref = () => { calls.push('unref'); fake.emit('close', 1); };
  fake.kill = () => { calls.push('direct-child'); fake.emit('close', 1); };
  const actions = windowsSteps({}, { spawnProcess: () => {
    queueMicrotask(() => fake.stdout.emit('data', Buffer.alloc(2 * 1024 * 1024 + 1))); return fake;
  } });
  await assert.rejects(actions.hook(new AbortController().signal), /command-output-limit/);
  assert.deepEqual(calls, ['stdout', 'stderr', 'unref']);
});

test('exited children never reuse stale PIDs and inherited pipes fail cleanup without hanging', async () => {
  for (const inherited of [false, true]) {
    const children = new Set(), fake = new EventEmitter(), calls = [];
    fake.pid = 42; fake.exitCode = 0;
    fake.stdout = { destroy: () => calls.push('stdout') };
    fake.stderr = { resume() {}, destroy: () => calls.push('stderr') };
    fake.unref = () => { calls.push('unref'); fake.emit('close', 0); };
    const child = startChild('fake', [], { children, spawnProcess: () => fake,
      killTree: async (pid) => { assert.equal(pid, 42); calls.push('tree'); } });
    fake.emit('exit', 0);
    if (!inherited) { queueMicrotask(() => fake.emit('close', 0)); }
    const stopping = child.stop(new AbortController().signal);
    if (inherited) { await assert.rejects(stopping, /child-tree-unavailable/); } else { await stopping; }
    assert.deepEqual(calls, ['stdout', 'stderr', 'unref']);
    assert.equal(children.size, inherited ? 1 : 0);
  }
});

test('cancellation stops owned trees and uninstall waits for the CLI before any product command', async () => {
  assert.throws(() => startSession('fake-copilot', 'nonce', { spawnProcess: () => assert.fail('unapproved launch') }),
    /explicit-copilot-permissions-required/);
  for (const abort of [true, false]) {
    const children = new Set(), fake = new EventEmitter(), calls = [], controller = new AbortController();
    fake.pid = 43; fake.exitCode = null; fake.unref = () => fake.emit('close', 1);
    const child = startSession('fake-copilot', 'nonce', { children, signal: controller.signal, permissions: 'allow-all',
      spawnProcess: (_file, args, options) => {
        assert.deepEqual(args, ['-i', 'Reply with exactly nonce. Do not use any tools.', '--no-ask-user', '--allow-all']);
        assert.equal(options.stdio[0], 'inherit'); return fake;
      },
      killTree: async () => { calls.push('stopping'); await new Promise(setImmediate); calls.push('stopped'); } });
    assert.equal(typeof child.stop, 'function');
    if (abort) { controller.abort(); await child.closed; }
    else {
      await assert.rejects(windowsSteps({}, { children, existsPath: async () => false, spawnProcess: () => {
        calls.push('product-command');
        const command = new EventEmitter();
        queueMicrotask(() => { command.emit('error', new Error('fake-query')); command.emit('close', 1); });
        return command;
      } }).uninstall(controller.signal), /uninstall-incomplete/);
    }
    assert.deepEqual(calls, abort ? ['stopping', 'stopped'] : ['stopping', 'stopped', 'product-command']);
  }
});

test('failed or stalled owned shutdown still attempts product shutdown and both uninstallers', async () => {
  for (const hung of [false, true]) {
    const calls = [], children = new Set([{ stop: () => hung ? new Promise(() => {}) : Promise.reject(new Error('shutdown')) }]);
    const actions = windowsSteps({}, { children, existsPath: async () => true, spawnProcess: (file) => {
      calls.push(file);
      const fake = new EventEmitter(); queueMicrotask(() => fake.emit('close', 1)); return fake;
    } });
    await assert.rejects(actions.hook(new AbortController().signal), /command-failed/);
    calls.length = 0;
    await assert.rejects(bounded((s) => actions.uninstall(s, 90), AbortSignal.timeout(1000)), /uninstall-incomplete/);
    assert.deepEqual(calls, ['tasklist.exe', path.join(process.env.LOCALAPPDATA ?? '', 'AgentBridgeApp', 'Update.exe'), 'winget.exe']);
  }
});

test('failed or stalled tree cleanup releases handles but cannot produce PASS', async () => {
  for (const hung of [false, true]) {
    const children = new Set(), fake = new EventEmitter(), f = fixture();
    let released = false;
    fake.pid = 44;
    fake.stdout = { destroy: () => { released = true; } };
    fake.unref = () => fake.emit('close', 1);
    const child = startChild('fake', [], { children, spawnProcess: () => fake,
      killTree: () => hung ? new Promise(() => {}) : Promise.reject(new Error('private cleanup failure')) });
    f.actions.dispose = (signal) => child.stop(signal);
    const result = await runGate(f.actions, { cleanupMs: 30 });
    assert.equal(result.result, 'FAIL');
    assert.equal(result.steps.at(-1).reason, hung ? 'deadline' : 'dispose-failed');
    assert.equal(released, true);
    assert.equal(children.size, 1);
  }
});

test('host presence fails promptly on child exit and times out without waiting ten minutes', async () => {
  const signal = new AbortController().signal;
  await assert.rejects(waitForHost(() => [], () => true, signal), /host-or-relay-exited/);
  let time = 0;
  await assert.rejects(waitForHost(() => [], () => false, signal,
    { now: () => time, pause: async () => { time += 60001; } }), /host-presence-timeout/);
  assert.equal((await waitForHost(() => [{ id: 'real-host' }], () => false, signal)).id, 'real-host');
});

test('registry checks reject every owned registration, not Windows execution history', async () => {
  const root = 'HKEY_CURRENT_USER\\Software', version = 'Microsoft\\Windows\\CurrentVersion';
  const clean = new Map([[root, ['Classes', 'Microsoft']],
    [`${root}\\Classes`, ['CLSID', 'AppUserModelId']], [`${root}\\Classes\\CLSID`, []],
    [`${root}\\Classes\\AppUserModelId`, []], [`${root}\\Microsoft`, ['Windows']],
    [`${root}\\Microsoft\\Windows`, ['CurrentVersion']], [`${root}\\${version}`, ['Run', 'Uninstall']],
    [`${root}\\${version}\\Run`, []], [`${root}\\${version}\\Uninstall`, []]]);
  const records = new Map([...clean].map(([key, children]) => [key, children.map((c) => `${key}\\${c}`).join('\r\n')]));
  records.set(root, `${records.get(root)}\r\nHistory REG_SZ C:\\AgentBridgeApp\\current\\AgentBridge.exe`);
  const query = async (key) => ({ code: 0, output: records.get(key) ?? assert.fail(`unexpected query ${key}`) });
  await assertRegistryClean(query);
  for (const [parent, leftover] of [[root, `${root}\\AgentBridge`],
    [`${root}\\Classes\\CLSID`, `${root}\\Classes\\CLSID\\{671F58D4-187E-47C8-BD8F-CA6103448929}`],
    [`${root}\\Classes\\AppUserModelId`, `${root}\\Classes\\AppUserModelId\\velopack.AgentBridgeApp`],
    [`${root}\\${version}\\Uninstall`, `${root}\\${version}\\Uninstall\\AgentBridgeApp`],
    [`${root}\\${version}\\Uninstall`, `${root}\\${version}\\Uninstall\\GitHub.Copilot_winget`],
    [`${root}\\${version}\\Run`, 'AgentBridgeApp    REG_SZ    "C:\\AgentBridgeApp\\current\\AgentBridge.exe"']]) {
    const saved = records.get(parent);
    records.set(parent, `${saved}\r\n${leftover}`);
    await assert.rejects(assertRegistryClean(query), /registry-remains-or-unreadable/);
    records.set(parent, saved);
  }
  await assertRegistryClean(async (key) => { assert.equal(key, root); return { code: 0, output: root }; });
  await assert.rejects(assertRegistryClean(async () => ({ code: 1, output: '' })), /registry-remains-or-unreadable/);
});

const vm = { vmId: '01234567-89ab-cdef-0123-456789abcdef', osType: 'Windows',
  tagsList: [{ name: 'slipgates-release-gate', value: 'disposable' }] };
test('Azure identity and the disposable VM tag must both match', () => {
  validateVm(vm, vm.vmId);
  for (const bad of [{ ...vm, vmId: 'other' }, { ...vm, osType: 'Linux' }, { ...vm, tagsList: [] }, null]) {
    assert.throws(() => validateVm(bad, vm.vmId));
  }
});

const manifest = { schemaVersion: 1, channel: 'beta', version: '0.1.600', tag: 'v0.1.600',
  downloads: { 'win-x64': { fileName: 'Slipgates-win-Setup.exe', sizeBytes: 123, sha256: 'a'.repeat(64),
    url: 'https://github.com/danswett/agent-bridge/releases/download/v0.1.600/Slipgates-win-Setup.exe' } } };
test('the download-page manifest binds the version, architecture, URL, size and digest', () => {
  assert.equal(validateManifest(manifest, 'x64').sizeBytes, 123);
  for (const bad of [{ ...manifest, channel: 'dev' }, { ...manifest, tag: 'v0.1.601' }]) {
    assert.throws(() => validateManifest(bad, 'x64'));
  }
  assert.throws(() => validateManifest(manifest, 'arm64'));
  for (const change of [{ fileName: '..\\Setup.exe' }, { sizeBytes: 0 }, { sha256: '' },
    { url: 'https://github.com/other/repo/releases/download/v0.1.600/Slipgates-win-Setup.exe' }]) {
    const bad = structuredClone(manifest);
    Object.assign(bad.downloads['win-x64'], change);
    assert.throws(() => validateManifest(bad, 'x64'));
  }
});

test('validated installer names cannot change through the original manifest object', () => {
  const input = structuredClone(manifest);
  input.downloads['win-x64'].shell = true;
  const checked = validateManifest(input, 'x64');
  input.downloads['win-x64'].fileName = '..\\outside.exe';
  assert.equal(checked.fileName, 'Slipgates-win-Setup.exe');
  assert.equal('shell' in checked, false);
});

test('children never inherit GitHub/CI secrets; only the real CLI receives its explicit lab token', () => {
  const source = { PATH: 'tools', COPILOT_HOME: 'unchecked-home', GH_TOKEN: 'user', GITHUB_TOKEN: 'user', COPILOT_GITHUB_TOKEN: 'user',
    RELEASE_GATE_COPILOT_TOKEN: 'lab', ACTIONS_RUNTIME_TOKEN: 'ci', AGENT_BRIDGE_TOKEN: 'caller-guard' };
  const product = childEnvironment(source);
  assert.equal(product.PATH, 'tools');
  assert.equal(product.AGENT_BRIDGE_TOKEN, 'caller-guard');
  assert.ok(!Object.values(product).some((v) => ['user', 'lab', 'ci'].includes(v)));
  assert.equal(childEnvironment(source, true).COPILOT_GITHUB_TOKEN, 'lab');
  assert.equal(childEnvironment(source, true).COPILOT_HOME, path.join(homedir(), '.copilot'));
  assert.equal(source.GH_TOKEN, 'user');
});

test('downloaded installer bytes must match both the page size and checksum before install', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'release-gate-test-'));
  try {
    const bytes = Buffer.from('fake installer; never executable');
    const download = { ...manifest.downloads['win-x64'], sizeBytes: bytes.length,
      sha256: createHash('sha256').update(bytes).digest('hex') };
    const request = async () => new Response(bytes);
    const target = path.join(dir, 'download');
    await downloadInstaller(download, target, AbortSignal.timeout(1000), request);
    assert.deepEqual(await readFile(target), bytes);
    for (const [name, change] of [['short', { sizeBytes: bytes.length + 1 }],
      ['long', { sizeBytes: 1 }], ['hash', { sha256: '0'.repeat(64) }]]) {
      await assert.rejects(downloadInstaller({ ...download, ...change }, path.join(dir, name),
        AbortSignal.timeout(1000), request));
    }
    let calls = 0;
    await assert.rejects(downloadInstaller(download, path.join(dir, 'redirect'), AbortSignal.timeout(1000),
      async () => { calls++; return new Response(null, { status: 302, headers: { location: 'https://untrusted.invalid/setup.exe' } }); }));
    assert.equal(calls, 1);
  } finally { await rm(dir, { recursive: true }); }
});

test('leftover file checks fail on an owned artifact instead of deleting it to manufacture green', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'release-gate-test-'));
  try {
    const file = path.join(dir, 'hook');
    await assertAbsent([file]);
    await writeFile(file, 'leftover');
    await assert.rejects(assertAbsent([file]), /files-remain/);
    assert.equal(await readFile(file, 'utf8'), 'leftover');
  } finally { await rm(dir, { recursive: true }); }
});
