import { execFile, spawn } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import { access, lstat, mkdtemp, readFile, readdir, rm } from 'node:fs/promises';
import { createWriteStream } from 'node:fs';
import { tmpdir, homedir } from 'node:os';
import path from 'node:path';
import { Readable, Transform } from 'node:stream';
import { pipeline } from 'node:stream/promises';
import { setTimeout as delay } from 'node:timers/promises';
import { createInterface } from 'node:readline';
import { bounded, childEnvironment, sessionReachedClient, validateManifest, validateVm } from './gate.mjs';
import { loopbackOrigin } from '../../quality/lab/accept-pwa.mjs';
import { P256KeyPair } from '../../pwa/js/noise-p256.js';
import { deviceIdOf } from '../../pwa/js/identity.js';
import { Relay } from '../../pwa/js/relay.js';
import { ChannelSet } from '../../pwa/js/channels.js';
import { HostClient } from '../../pwa/js/host-client.js';

async function exists(file) {
  try { await lstat(file); return true; }
  catch (e) { if (e.code === 'ENOENT') { return false; } throw e; }
}

export async function assertAbsent(paths) {
  for (const file of paths) { if (await exists(file)) { throw new Error('files-remain'); } }
}

export async function downloadInstaller(download, target, signal, request = fetch) {
  let url = download.url, response;
  for (let redirects = 0; redirects < 6; redirects++) {
    const u = new URL(url);
    if (u.protocol !== 'https:' || u.username || u.password || u.port ||
        !['github.com', 'release-assets.githubusercontent.com', 'objects.githubusercontent.com'].includes(u.hostname)) {
      throw new Error('installer-redirect');
    }
    response = await request(url, { signal, redirect: 'manual' });
    if (![301, 302, 303, 307, 308].includes(response.status)) { break; }
    await response.body?.cancel();
    url = new URL(response.headers.get('location'), url).href;
  }
  if (!response?.ok || !response.body) { throw new Error('installer-download'); }
  let size = 0;
  const hash = createHash('sha256');
  const measure = new Transform({ transform(chunk, _, done) {
    size += chunk.length;
    if (size > download.sizeBytes) { done(new Error('installer-size')); return; }
    hash.update(chunk); done(null, chunk);
  } });
  await pipeline(Readable.fromWeb(response.body), measure, createWriteStream(target, { flags: 'wx' }), { signal });
  if (size !== download.sizeBytes || hash.digest('hex') !== download.sha256) { throw new Error('installer-integrity'); }
}

export function startChild(file, args, { signal, env, cwd, children, capture = true, interactive = false, spawnProcess = spawn,
  killTree = (pid, deadline) => new Promise((resolve, reject) => execFile('taskkill.exe',
    ['/PID', String(pid), '/T', '/F'], { windowsHide: true, timeout: 1000, signal: deadline,
      env: childEnvironment(env ?? process.env) }, (error) => error ? reject(error) : resolve())) }) {
  signal?.throwIfAborted();
  const p = spawnProcess(file, args, { env, cwd, windowsHide: true,
    stdio: capture ? [interactive ? 'inherit' : 'ignore', 'pipe', 'pipe'] : 'ignore' });
  children.add(p);
  p.finished = false;
  p.once('exit', () => { p.finished = true; });
  p.closed = new Promise((resolve) => p.once('close', resolve));
  p.done = new Promise((resolve, reject) => {
    p.once('error', (e) => { p.finished = true; reject(e); });
    p.once('close', (code) => { if (!p.stopping) { children.delete(p); } resolve(code); });
  });
  p.stop = (deadline) => {
    const release = () => { p.stdout?.destroy(); p.stderr?.destroy(); p.unref(); };
    deadline?.addEventListener('abort', release, { once: true });
    if (deadline?.aborted) { release(); }
    p.stopping ??= (async () => {
      try {
        if (p.finished && !await Promise.race([p.closed.then(() => true), delay(100, false, { signal: deadline })])) {
          throw new Error('child-tree-unavailable');
        }
        if (p.pid && !p.finished) { await killTree(p.pid, deadline); }
      }
      finally { release(); }
      await p.closed;
      children.delete(p);
    })();
    return p.stopping.finally(() => deadline?.removeEventListener('abort', release));
  };
  const abort = () => { p.stop(AbortSignal.timeout(1000)).catch((error) => { p.cleanupError = error; }); };
  signal?.addEventListener('abort', abort, { once: true });
  p.once('close', () => signal?.removeEventListener('abort', abort));
  p.done.catch(() => {});
  p.stderr?.resume();
  return p;
}

export function startSession(file, marker, options) {
  if (options.permissions !== 'allow-all') { throw new Error('explicit-copilot-permissions-required'); }
  return startChild(file, ['-i', `Reply with exactly ${marker}. Do not use any tools.`, '--no-ask-user', '--allow-all'],
    { ...options, interactive: true });
}

export async function waitForHost(peers, exited, signal, { now = () => performance.now(),
  pause = () => delay(100, null, { signal }) } = {}) {
  const started = now();
  while (true) {
    signal.throwIfAborted();
    if (exited()) { throw new Error('host-or-relay-exited'); }
    const hosts = peers();
    if (hosts.length === 1) { return hosts[0]; }
    if (now() - started >= 60000) { throw new Error('host-presence-timeout'); }
    await pause();
  }
}

export async function assertRegistryClean(query, signal) {
  const root = 'HKEY_CURRENT_USER\\Software', cache = new Map();
  async function read(key) {
    if (!cache.has(key)) {
      const r = await query(key, signal);
      if (r.code !== 0) { throw new Error('registry-remains-or-unreadable'); }
      cache.set(key, r.output.split(/\r?\n/).map((line) => line.trim().toLowerCase()));
    }
    return cache.get(key);
  }
  async function listing(parts) {
    let key = root;
    for (const part of parts) {
      const next = `${key}\\${part}`;
      // Infer optional-key absence only from a successfully read ancestor, never exit 1.
      if (!(await read(key)).includes(next.toLowerCase())) { return []; }
      key = next;
    }
    return read(key);
  }
  const software = await listing([]);
  const clsids = await listing(['Classes', 'CLSID']);
  const appIds = await listing(['Classes', 'AppUserModelId']);
  const version = ['Microsoft', 'Windows', 'CurrentVersion'];
  const uninstall = await listing([...version, 'Uninstall']);
  const run = await listing([...version, 'Run']);
  if (software.includes(`${root}\\AgentBridge`.toLowerCase()) ||
      clsids.includes(`${root}\\Classes\\CLSID\\{671F58D4-187E-47C8-BD8F-CA6103448929}`.toLowerCase()) ||
      appIds.includes(`${root}\\Classes\\AppUserModelId\\velopack.AgentBridgeApp`.toLowerCase()) ||
      uninstall.some((line) => line.startsWith(`${root}\\${version.join('\\')}\\Uninstall\\`.toLowerCase()) &&
        (line.includes('agentbridgeapp') || line.includes('github.copilot'))) ||
      run.some((line) => /^agentbridgeapp\s+reg_/i.test(line) || /\\agentbridgeapp\\/i.test(line))) {
    throw new Error('registry-remains-or-unreadable');
  }
}

export async function assertShortcutsClean(menu, query, list = readdir, source = process.env) {
  const { output } = await query('HKEY_CURRENT_USER\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\User Shell Folders');
  const vars = Object.fromEntries(Object.entries(source).map(([k, v]) => [k.toLowerCase(), v]));
  const desktop = /^\s*Desktop\s+REG_(?:EXPAND_)?SZ\s+(.+)$/mi.exec(output)?.[1]?.trim()
    .replace(/%([^%]+)%/g, (match, name) => vars[name.toLowerCase()] ?? match);
  if (!desktop || desktop.includes('%') || !path.isAbsolute(desktop)) { throw new Error('shortcut-folder-unreadable'); }
  for (const dir of [menu, desktop]) {
    if ((await list(dir, { recursive: true })).some((p) => /Slipgates|AgentBridge/i.test(p))) {
      throw new Error('shortcuts-remain');
    }
  }
}

export async function observeSession(agent, client, marker, signal, hookObserved, { now = () => performance.now() } = {}) {
  let observedAt;
  while (true) {
    signal.throwIfAborted();
    if (agent.finished) { throw new Error('agent-failed'); }
    const { sessions } = await client.listAll();
    if (agent.finished) { throw new Error('agent-failed'); }
    if (sessionReachedClient(sessions, marker)) {
      observedAt ??= now();
      if (await hookObserved()) {
        await bounded((s) => agent.stop(s), AbortSignal.any([signal, AbortSignal.timeout(1000)])); return;
      }
    }
    if (observedAt !== undefined && now() - observedAt >= 60000) { throw new Error('real-session-hook-not-observed'); }
    await delay(200, null, { signal });
  }
}

export async function runUninstallers(actions, signal, budgetMs = 30000,
  { now = () => performance.now(), timeout = AbortSignal.timeout } = {}) {
  const started = now();
  let failed = false;
  for (const [index, action] of actions.entries()) {
    const part = AbortSignal.any([signal, timeout(Math.max(1, Math.floor((budgetMs - now() + started) / (actions.length - index))))]);
    try { await bounded(action, part); } catch { failed = true; }
  }
  if (failed) { throw new Error('uninstall-incomplete'); }
}

export function windowsSteps(options, { children = new Set(), spawnProcess = spawn, existsPath = exists } = {}) {
  let scratch, env, host, setup, download, cliAttempted = false, client, relay, channels;
  const base = childEnvironment(process.env);
  const install = path.join(process.env.LOCALAPPDATA ?? '', 'AgentBridgeApp');
  const data = path.join(process.env.LOCALAPPDATA ?? '', 'AgentBridge');
  const homes = ['.copilot', '.claude', '.codex'].map((name) => path.join(homedir(), name));
  const cli = path.join(process.env.LOCALAPPDATA ?? '', 'Microsoft', 'WinGet', 'Links', 'copilot.exe');
  async function agentPackageAbsent() {
    const packages = path.join(process.env.LOCALAPPDATA, 'Microsoft', 'WinGet', 'Packages');
    if (await exists(packages) && (await readdir(packages)).some((name) => /^GitHub\.Copilot_/i.test(name))) {
      throw new Error('files-remain');
    }
  }
  function start(file, args, signal, childEnv = env ?? base, extra = {}) {
    return startChild(file, args, { signal, env: childEnv, cwd: scratch, children, ...extra, spawnProcess });
  }
  async function command(file, args, signal, { allowed = [0], childEnv, capture = true } = {}) {
    const p = start(file, args, signal, childEnv, { capture });
    let output = '', overflow = false;
    p.stdout?.on('data', (b) => {
      if (!overflow && output.length + b.length <= 2 * 1024 * 1024) { output += b.toString(); }
      else if (!overflow) {
        overflow = true; p.stop(AbortSignal.timeout(1000)).catch((error) => { p.cleanupError = error; });
      }
    });
    const code = await p.done;
    if (overflow) { throw new Error('command-output-limit'); }
    if (!allowed.includes(code)) { throw new Error('command-failed'); }
    return { output, code };
  }
  async function productProcesses(signal) {
    const { output } = await command('tasklist.exe', ['/FO', 'CSV', '/NH'], signal);
    return output.split(/\r?\n/).flatMap((line) => {
      const m = /^"(AgentBridge|agent-bridge-host|agent-bridge-hostw|agent-bridge-host-hook)\.exe","(\d+)"/i.exec(line);
      return m ? [m[2]] : [];
    });
  }
  async function stopProduct(signal) {
    // Preflight proved this disposable account had no product processes before installation.
    for (let pass = 0; pass < 3; pass++) {
      const pids = await productProcesses(signal);
      if (!pids.length && pass > 0) { return; }
      for (const pid of pids) {
        await command('taskkill.exe', ['/PID', pid, '/F'], signal, { allowed: [0, 128] });
      }
      await delay(250, null, { signal });
    }
    if ((await productProcesses(signal)).length) { throw new Error('product-processes-remain'); }
  }
  async function registrations(signal) {
    const tasks = await command('schtasks.exe', ['/Query', '/FO', 'CSV', '/NH'], signal);
    if (/AgentBridgeHost_|Slipgates|AgentBridgeApp/i.test(tasks.output)) { throw new Error('tasks-remain'); }
    await assertRegistryClean((key, s) => command('reg.exe', ['query', key], s, { allowed: [0, 1] }), signal);
  }
  async function shortcuts(signal) {
    await assertShortcutsClean(path.join(process.env.APPDATA, 'Microsoft', 'Windows', 'Start Menu'),
      (key) => command('reg.exe', ['query', key, '/v', 'Desktop'], signal));
  }
  const homeArgs = () => ['--copilot-home', homes[0], '--claude-home', homes[1], '--codex-home', homes[2]];
  return {
    async preflight(signal) {
      if (process.platform !== 'win32' || !['x64', 'arm64'].includes(process.arch) ||
          !process.stdin.isTTY || !process.env.LOCALAPPDATA || !process.env.APPDATA || !process.env.RELEASE_GATE_COPILOT_TOKEN) {
        throw new Error('windows-and-lab-account-required');
      }
      const metadata = await fetch('http://169.254.169.254/metadata/instance/compute?api-version=2021-02-01', {
        headers: { Metadata: 'true' }, redirect: 'error', signal: AbortSignal.any([signal, AbortSignal.timeout(3000)]),
      });
      if (!metadata.ok) { throw new Error('azure-metadata'); }
      validateVm(await metadata.json(), options['--vm-id']);
      await assertAbsent([install, data, ...homes, cli, path.join(homedir(), '.agent-ha-bridge')]);
      await agentPackageAbsent();
      if ((await productProcesses(signal)).length) { throw new Error('existing-product-process'); }
      if ((await command('where.exe', ['copilot'], signal, { allowed: [0, 1] })).code !== 1) { throw new Error('existing-agent'); }
      await registrations(signal);
      await shortcuts(signal);
      await access(options['--relay-dll']);
      scratch = await mkdtemp(path.join(tmpdir(), 'release-gate-'));
      env = { ...base, AGENT_BRIDGE_PROFILE_ROOT: path.join(scratch, 'profiles'),
        DOTNET_CLI_HOME: path.join(scratch, 'dotnet-home'), DOTNET_ADD_GLOBAL_TOOLS_TO_PATH: '0',
        DOTNET_GENERATE_ASPNET_CERTIFICATE: 'false', DOTNET_NOLOGO: '1', DOTNET_SKIP_FIRST_TIME_EXPERIENCE: '1',
        PATH: `${path.dirname(cli)};${base.PATH ?? base.Path ?? ''}` };
    },
    async download(signal) {
      const r = await fetch(options['--manifest'], { signal, redirect: 'error' });
      if (!r.ok) { throw new Error('manifest-unavailable'); }
      const text = await r.text();
      if (text.length > 65536) { throw new Error('manifest-too-large'); }
      const manifest = JSON.parse(text);
      download = validateManifest(manifest, process.arch);
      setup = path.join(scratch, download.fileName);
      await downloadInstaller(download, setup, signal);
    },
    async install(signal) {
      // Setup starts the app: do not inherit pipes that can outlive the installer.
      await command(setup, ['--silent'], signal, { capture: false });
      await delay(3000, null, { signal });
      await stopProduct(signal);
      host = path.join(install, 'current', 'agent-bridge-host.exe');
      await access(host);
      const version = await readFile(path.join(install, 'current', 'sq.version'), 'utf8');
      if (!version.includes(`<version>${/\/v([^/]+)\//.exec(download.url)[1]}</version>`)) {
        throw new Error('installed-version');
      }
    },
    async hook(signal) {
      cliAttempted = true;
      // Same package, source, scope and noninteractive policy as AgentInstallService.
      await command('winget.exe', ['install', '--id', 'GitHub.Copilot', '--exact', '--source', 'winget',
        '--dependency-source', 'winget', '--scope', 'user', '--silent', '--disable-interactivity', '--no-upgrade',
        '--accept-package-agreements', '--accept-source-agreements'], signal);
      await command(cli, ['--version'], signal);
      await command(host, ['hooks', 'install', 'copilot', ...homeArgs()], signal);
      await access(path.join(homes[0], 'agent-bridge-owner.json'));
      await access(path.join(homes[0], 'hooks', 'agent-bridge.json'));
    },
    async 'session-relay'(signal) {
      const server = start('dotnet', [options['--relay-dll'], 'serve', '--port', '0'], signal);
      let endpoint;
      for await (const line of createInterface({ input: server.stdout })) {
        if (!line.startsWith('READY relay=')) { throw new Error('relay-not-ready'); }
        endpoint = loopbackOrigin(line.slice('READY relay='.length));
        break;
      }
      if (!endpoint) { throw new Error('relay-not-ready'); }
      server.stdout.resume();
      const health = await (await fetch(`${endpoint}/healthz`, { signal, redirect: 'error' })).json();
      if (health.ok !== true || health.online !== 0) { throw new Error('relay-not-empty'); }
      await stopProduct(signal);
      await command(host, ['sign-in', '--relay', endpoint], signal);
      const serving = start(host, ['serve', '--relay', endpoint, '--name', 'release-gate', ...homeArgs()], signal);
      serving.stdout.resume();
      const flow = await (await fetch(`${endpoint}/v1/auth/device`, { method: 'POST', signal })).json();
      loopbackOrigin(new URL(flow.verificationUri).origin);
      const auth = await fetch(`${endpoint}/v1/auth/token`, { method: 'POST', signal,
        headers: { 'content-type': 'application/json' }, body: JSON.stringify({ deviceCode: flow.deviceCode }) });
      if (!auth.ok) { throw new Error('fake-account'); }
      const account = await auth.json(), key = await P256KeyPair.generate(), deviceId = await deviceIdOf(key.public);
      relay = new Relay({ base: endpoint, key, deviceId, name: 'release-gate-client' });
      let peers = [];
      relay.onPresence = (devices) => { peers = devices.filter((d) => d.kind === 'host'); };
      await relay.connect(account.token);
      const exited = () => serving.finished || server.finished;
      const peer = await waitForHost(() => peers, exited, signal);
      channels = new ChannelSet({ key, deviceId, name: 'release-gate-client' });
      channels.attach(relay);
      const channel = await channels.open(peer.id, { signal });
      client = new HostClient(channel);
      await client.hello();
      const marker = `release-gate-${randomUUID()}`;
      const agent = startSession(cli, marker, { signal, cwd: scratch, children, spawnProcess, permissions: options['--copilot-permissions'],
        env: childEnvironment({ ...env, RELEASE_GATE_COPILOT_TOKEN: process.env.RELEASE_GATE_COPILOT_TOKEN }, true) });
      agent.stdout.resume();
      await observeSession(agent, { listAll: () => {
        if (exited()) { throw new Error('host-or-relay-exited'); }
        return client.listAll();
      } }, marker, signal, async () => {
        let log;
        try { log = await readFile(path.join(env.AGENT_BRIDGE_PROFILE_ROOT, 'default', 'runtime', 'agent-bridge-hook.log'), 'utf8'); }
        catch (e) { if (e.code === 'ENOENT') { return false; } throw e; }
        return log.split(/\r?\n/).slice(0, -1).filter(Boolean).map(JSON.parse).some((r) => r.agent === 'copilot' && r.path === 'spool');
      });
    },
    async uninstall(signal, budgetMs = 30000) {
      const started = performance.now();
      client?.close(); channels?.failAll(new Error('finished')); relay?.close();
      const update = path.join(install, 'Update.exe');
      await runUninstallers([async (s) => {
        await Promise.all([...children].map((p) => p.stop(s)));
        await stopProduct(s);
      }, async (s) => {
        if (await existsPath(update)) { await command(update, ['--uninstall', '--silent'], s, { capture: false }); }
        else if (await existsPath(install)) { throw new Error('uninstall-incomplete'); }
      }, async (s) => {
        if (cliAttempted) { await command('winget.exe', ['uninstall', '--id', 'GitHub.Copilot', '--exact',
          '--source', 'winget', '--scope', 'user', '--silent', '--disable-interactivity', '--accept-source-agreements'], s); }
      }], signal, Math.max(1, budgetMs - (performance.now() - started)));
    },
    async 'verify-cleanup'(signal) {
      for (let n = 0; n < 60 && await exists(install); n++) { await delay(250, null, { signal }); }
      await assertAbsent([install, data, cli, path.join(homes[0], 'agent-bridge-owner.json'),
        path.join(homes[0], 'hooks', 'agent-bridge.json'),
        path.join(homes[0], 'instructions', 'agent-bridge.instructions.md')]);
      await agentPackageAbsent();
      const profile = env.AGENT_BRIDGE_PROFILE_ROOT;
      if (await exists(profile) && (await readdir(profile, { recursive: true })).length) {
        throw new Error('profile-files-remain');
      }
      if ((await productProcesses(signal)).length) { throw new Error('product-processes-remain'); }
      await registrations(signal);
      await shortcuts(signal);
    },
    async dispose(signal) {
      client?.close(); channels?.failAll(new Error('finished')); relay?.close();
      await Promise.all([...children].map((p) => p.stop(signal)));
      signal.throwIfAborted();
      if (scratch) { await rm(scratch, { recursive: true }); }
    },
  };
}
