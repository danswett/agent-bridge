import { mkdir, writeFile } from 'node:fs/promises';
import { homedir } from 'node:os';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const reasons = new Set(('disposable-azure-vm-required invalid-download-manifest files-remain installer-redirect ' +
  'installer-download installer-size installer-integrity command-failed command-output-limit tasks-remain registry-remains-or-unreadable ' +
  'windows-and-lab-account-required azure-metadata existing-product-process existing-agent manifest-unavailable ' +
  'manifest-too-large installed-version relay-not-ready relay-not-empty fake-account host-or-relay-exited ' +
  'agent-failed real-session-hook-not-observed uninstall-incomplete profile-files-remain ' +
  'product-processes-remain shortcuts-remain shortcut-folder-unreadable host-presence-timeout child-tree-unavailable').split(' '));

export function validateVm(compute, expected) {
  if (!/^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(expected ?? '') || compute?.vmId !== expected ||
      compute.osType !== 'Windows' || !compute.tagsList?.some((t) =>
        t.name === 'slipgates-release-gate' && t.value === 'disposable')) {
    throw new Error('disposable-azure-vm-required');
  }
}

export function validateManifest(m, arch) {
  const file = arch === 'x64' ? 'Slipgates-win-Setup.exe' : 'Slipgates-win-arm64-Setup.exe';
  const d = m?.downloads?.[`win-${arch}`];
  if (!['x64', 'arm64'].includes(arch) || m?.schemaVersion !== 1 || m.channel !== 'beta' ||
      !/^\d+\.\d+\.\d+$/.test(m.version) || m.tag !== `v${m.version}` || d?.fileName !== file ||
      !Number.isSafeInteger(d.sizeBytes) || d.sizeBytes < 1 || d.sizeBytes > 512 * 1024 * 1024 ||
      !/^[0-9a-f]{64}$/.test(d.sha256) ||
      d.url !== `https://github.com/danswett/agent-bridge/releases/download/${m.tag}/${file}`) {
    throw new Error('invalid-download-manifest');
  }
  return { url: d.url, sizeBytes: d.sizeBytes, sha256: d.sha256, fileName: file };
}

export function childEnvironment(source, agent = false) {
  const env = { ...source };
  for (const name of Object.keys(env)) {
    if (/^(GH_TOKEN|GITHUB_TOKEN|COPILOT_GITHUB_TOKEN|RELEASE_GATE_COPILOT_TOKEN|ACTIONS_.*TOKEN|ACTIONS_ID_TOKEN_REQUEST_URL)$/i.test(name)) {
      delete env[name];
    }
  }
  // Never clear caller/agent markers: a product refusal is a failed step, not a bypass.
  if (agent) { env.COPILOT_HOME = path.join(homedir(), '.copilot'); }
  if (agent && source.RELEASE_GATE_COPILOT_TOKEN) { env.COPILOT_GITHUB_TOKEN = source.RELEASE_GATE_COPILOT_TOKEN; }
  return env;
}

export function sessionReachedClient(sessions, marker) {
  return sessions.some((s) => s.agent === 'copilot' &&
    [s.activity?.userMessage, s.activity?.response].some((text) => typeof text === 'string' && text.includes(marker)));
}

export async function bounded(action, signal) {
  signal.throwIfAborted();
  let cancel;
  const aborted = new Promise((_, reject) => {
    cancel = () => reject(new Error('deadline'));
    signal.addEventListener('abort', cancel, { once: true });
  });
  try { return await Promise.race([Promise.resolve().then(() => action(signal)), aborted]); }
  finally { signal.removeEventListener('abort', cancel); }
}

export async function runGate(actions, { now = () => performance.now(), budgetMs = 600000, cleanupMs = 60000 } = {}) {
  const start = now(), controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), budgetMs);
  const names = ['preflight', 'download', 'install', 'hook', 'session-relay', 'uninstall', 'verify-cleanup', 'dispose'];
  const result = { result: 'FAIL', startedAt: new Date().toISOString(), elapsedMs: 0, reason: null,
    steps: names.map((name) => ({ name, result: 'NOT RUN', startedAt: null, elapsedMs: 0 })) };
  let attemptedInstall = false;
  async function step(name, signal, budget) {
    const record = result.steps.find((s) => s.name === name), at = now();
    record.startedAt = new Date().toISOString();
    try {
      await bounded(() => {
        if (name === 'install') { attemptedInstall = true; }
        return actions[name](signal, budget);
      }, signal);
      record.result = 'PASS';
    } catch (error) {
      record.result = 'FAIL';
      record.reason = signal.aborted ? 'deadline' : reasons.has(error?.message) ? error.message : `${name}-failed`;
      result.reason ??= record.reason;
    } finally { record.elapsedMs = Math.max(0, now() - at); }
    return record.result === 'PASS';
  }
  try {
    for (const name of names.slice(0, 5)) {
      if (now() - start > budgetMs) { result.reason = 'deadline'; break; }
      if (!await step(name, controller.signal)) { break; }
    }
  } finally {
    // Cleanup still gets a bounded attempt after a failed/partially completed install or timeout.
    try {
      // Separate slices reserve disposal time even when uninstall or verification stalls.
      for (const [name, share] of [['uninstall', 1 / 2], ['verify-cleanup', 1 / 3], ['dispose', 1 / 6]]) {
        if (name !== 'dispose' && !attemptedInstall) { continue; }
        const cleanup = new AbortController();
        const cleanupTimer = setTimeout(() => cleanup.abort(), Math.max(1, cleanupMs * share));
        try { await step(name, cleanup.signal, cleanupMs * share); }
        finally { clearTimeout(cleanupTimer); }
      }
    } finally {
      clearTimeout(timer);
    }
  }
  result.elapsedMs = Math.max(0, now() - start);
  if (result.elapsedMs > budgetMs || controller.signal.aborted) { result.reason = 'deadline'; }
  if (result.steps.every((s) => s.result === 'PASS') && !result.reason) { result.result = 'PASS'; }
  return result;
}

async function main() {
  try {
    const args = process.argv.slice(2), options = {};
    if (args.length === 1 && args[0] === '--help') {
      console.log('Disposable Azure Windows VM only: --manifest <download-page beta-release.json HTTPS URL> --vm-id <VM id> --relay-dll <absolute accept-relay.dll> --out <new absolute directory> --copilot-permissions allow-all. See README.md; never run on a live machine.');
      process.exit(0);
    }
    for (let i = 0; i < args.length; i += 2) {
      if (!['--manifest', '--vm-id', '--relay-dll', '--out', '--copilot-permissions'].includes(args[i]) ||
          !args[i + 1] || options[args[i]]) { throw new Error('arguments'); }
      options[args[i]] = args[i + 1];
    }
    if (Object.keys(options).length !== 5 || options['--copilot-permissions'] !== 'allow-all' || !path.isAbsolute(options['--out']) ||
        !path.isAbsolute(options['--relay-dll'])) { throw new Error('arguments'); }
    const url = new URL(options['--manifest']);
    if (url.protocol !== 'https:' || url.username || url.password || url.search || url.hash ||
        url.port || !url.pathname.endsWith('/beta-release.json')) { throw new Error('manifest-url'); }
    await mkdir(options['--out']);
    const { windowsSteps } = await import('./windows.mjs');
    const result = await runGate(windowsSteps(options));
    await writeFile(path.join(options['--out'], 'result.json'), `${JSON.stringify(result, null, 2)}\n`, { flag: 'wx' });
    console.log(JSON.stringify(result));
    process.exitCode = result.result === 'PASS' ? 0 : 1;
  } catch {
    console.error('release-gate: invalid arguments or evidence write failed. Use --manifest <download-page beta-release.json HTTPS URL> --vm-id <disposable Azure VM id> --relay-dll <absolute accept-relay.dll> --out <new absolute directory> --copilot-permissions allow-all.');
    process.exitCode = 2;
  }
}

// Finish module evaluation before windows.mjs imports these shared helpers.
if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) { void main(); }
