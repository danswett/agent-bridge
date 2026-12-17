import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
import { holdOf } from '../../js/ui/hold.js';

const source = readFileSync(new URL('../../js/ui/session-window.js', import.meta.url), 'utf8')
  .replace(/^import .*;\r?$/gm, '').replace(/^export /gm, '');
const SessionWindow = vm.runInNewContext(`${source}\nSessionWindow`, {
  holdOf, h: (_tag, props) => ({ ...props, dataset: {}, textContent: '' }),
});

test('a hidden session window is requested once and its partial focus outcome stays explicit', async () => {
  let finish;
  let calls = 0;
  const view = new SessionWindow({ machineName: 'Test PC', show: () => { calls++; return new Promise((resolve) => { finish = resolve; }); } });
  view.update({ offered: true });
  const pending = view.press();
  await view.press();
  assert.equal(calls, 1);
  assert.equal(view.button.disabled, true);
  finish({ outcome: 'shown', reason: 'Visible on Test PC; Windows kept foreground focus' });
  await pending;
  assert.match(view.status.textContent, /Windows kept foreground focus/);
  assert.equal(view.status.dataset.tone, 'warn');
  assert.equal(view.button.disabled, false);
  view.destroy();
  await view.press();
  assert.equal(calls, 1);
});

test('unsupported and stale sessions send nothing; unknown outcomes and connection errors never say shown', async () => {
  let calls = 0;
  let result = { outcome: 'future' };
  const view = new SessionWindow({ show: () => { calls++; return result; } });
  for (const state of [{ offered: false }, { offered: true, held: 'The machine is offline' }, { offered: true, held: { updating: true } }]) {
    view.update(state);
    await view.press();
  }
  assert.equal(calls, 0);
  view.update({ offered: true });
  await view.press();
  assert.match(view.status.textContent, /^Window not shown/);
  assert.equal(view.status.dataset.tone, 'bad');
  result = Promise.reject(new Error('connection lost'));
  await view.press();
  assert.match(view.status.textContent, /connection lost/);
});
