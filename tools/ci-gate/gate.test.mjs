import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import test from 'node:test';

const workflow = readFileSync(new URL('../../.github/workflows/ci.yml', import.meta.url), 'utf8').replace(/\r\n/g, '\n');
// The shared gate's own pwsh step, run as written: its run block, dedented.
const block = workflow.match(/\n( +)- name: Every job the plan selected passed, and none failed\n[\s\S]*?\n\1  run: \|\n((?:\1    [^\n]*\n|\n)+)/);
assert.ok(block, 'The shared gate must expose its selected-job step.');
const script = block[2].split('\n').map(line => line.slice(block[1].length + 4)).join('\n');

for (const [selected, result, ordinaryResult, expected] of [
  ['false', 'skipped', 'success', ''],
  ['true', 'skipped', 'success', 'selected but did not succeed: app-pack (skipped)'],
  ['true', 'failure', 'success', 'failed or cancelled: app-pack'],
  ['true', 'success', 'success', ''],
  ['false', 'skipped', 'skipped', 'selected but did not succeed: light (skipped)'],
]) {
  test(`whole-ring producer selected=${selected}, result=${result}, ordinary=${ordinaryResult}`, () => {
    const needs = {
      plan: { result: 'success', outputs: { 'whole-ring': 'true', 'app-pack': selected, app: 'false', 'app-installer': 'false', light: 'false' } },
      'app-pack': { result },
      app: { result: 'skipped' },
      'app-installer': { result: 'skipped' },
      light: { result: ordinaryResult },
    };
    const actual = spawnSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command', script], {
      env: { ...process.env, NEEDS: JSON.stringify(needs), PR_OFF: '' }, encoding: 'utf8',
    });
    assert.ifError(actual.error);
    assert.equal(actual.status, expected ? 1 : 0, actual.stdout + actual.stderr);
    const error = actual.stdout.match(/^::error title=quality-gate::(.*)$/m)?.[1] ?? '';
    assert.equal(error.trim(), expected);
  });
}
