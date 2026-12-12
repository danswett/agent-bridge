import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import test from 'node:test';

const workflow = readFileSync(new URL('../../.github/workflows/ci.yml', import.meta.url), 'utf8');
const query = workflow.match(/missing=\$\(echo [^\n]*--arg off "\$PR_OFF" '([\s\S]*?)'\)/)?.[1];
assert.ok(query, 'The shared gate must expose its selected-job query.');

for (const [selected, result, ordinaryResult, expected] of [
  ['false', 'skipped', 'success', ''],
  ['true', 'skipped', 'success', 'app-pack (skipped)'],
  ['true', 'failure', 'success', 'app-pack (failure)'],
  ['true', 'success', 'success', ''],
  ['false', 'skipped', 'skipped', 'light (skipped)'],
]) {
  test(`whole-ring producer selected=${selected}, result=${result}, ordinary=${ordinaryResult}`, () => {
    const needs = {
      plan: { result: 'success', outputs: { 'whole-ring': 'true', 'app-pack': selected, app: 'false', 'app-installer': 'false', light: 'false' } },
      'app-pack': { result },
      app: { result: 'skipped' },
      'app-installer': { result: 'skipped' },
      light: { result: ordinaryResult },
    };
    const actual = spawnSync('jq', ['-r', '--arg', 'off', '', query], {
      input: JSON.stringify(needs), encoding: 'utf8',
    });
    assert.ifError(actual.error);
    assert.equal(actual.status, 0, actual.stderr);
    assert.equal(actual.stdout.trim(), expected);
  });
}
