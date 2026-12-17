import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
import { holdOf } from '../../js/ui/hold.js';

const source = readFileSync(new URL('../../js/ui/clear-input.js', import.meta.url), 'utf8')
  .replace(/^import .*;\r?$/gm, '').replace(/^export /gm, '');
const ClearInput = vm.runInNewContext(`${source}\nClearInput`, {
  holdOf, AbortController, openSheet: () => { throw new Error('no sheet in unit tests'); }, h: (_tag, props) => ({ ...props, dataset: {}, textContent: '' }),
});

test('a box of other words is cleared only after the person confirms its count, with the digest the machine gave', async () => {
  const sent = [];
  const asked = [];
  let yes = false;
  const view = new ClearInput({ machineName: 'Test PC', confirm: (chars) => { asked.push(chars); return yes; },
    clear: (confirm) => { sent.push(confirm); return confirm ? { outcome: 'cleared', chars: 27 } : { outcome: 'confirm', confirm: 'abc123', chars: 27 }; } });
  view.update({ offered: true });
  await view.press();
  assert.deepEqual([sent, asked], [[null], [27]]);
  assert.equal(view.status.textContent, 'Not cleared.');
  yes = true;
  await view.press();
  assert.deepEqual(sent, [null, null, 'abc123']);
  assert.equal(view.status.textContent, 'Input box cleared on Test PC.');
});

test('a parked ring clears at once; stale, hidden or gone cards send nothing; a lost answer never says not cleared', async () => {
  let calls = 0;
  let result = { outcome: 'cleared' };
  const view = new ClearInput({ confirm: () => assert.fail('no confirmation for a ring'), clear: () => { calls++; return result; } });
  for (const state of [{ offered: false }, { offered: true, held: 'The machine is offline' }, { offered: true, held: { updating: true } }]) {
    view.update(state);
    await view.press();
  }
  assert.equal(calls, 0);
  view.update({ offered: true });
  await view.press();
  assert.equal(calls, 1);
  assert.equal(view.status.dataset.tone, 'ok');
  result = Promise.reject(Object.assign(new Error('timed out'), { fromHost: false }));
  await view.press();
  assert.match(view.status.textContent, /^Not confirmed: timed out; the input box may have been cleared/);
  view.destroy();
  await view.press();
  assert.equal(calls, 2);
});

test('a failed clear never says not cleared, and a card gone while asking opens no confirmation', async () => {
  let finish;
  let asked = 0;
  const view = new ClearInput({ confirm: () => { asked++; return true; }, clear: () => new Promise((resolve) => { finish = resolve; }) });
  view.update({ offered: true });
  let pending = view.press();
  finish({ outcome: 'failed', reason: 'the clear may not have finished; look at the session' });
  await pending;
  assert.match(view.status.textContent, /^Not confirmed: .*may have been cleared/);
  pending = view.press();
  view.destroy();
  finish({ outcome: 'confirm', confirm: 'abc123', chars: 4 });
  await pending;
  assert.equal(asked, 0);
});