import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
import { holdOf } from '../../js/ui/hold.js';

// #10503 S2: Make Chief sends the person's press only once they confirm Eng R8's exact words.
const source = readFileSync(new URL('../../js/ui/make-chief.js', import.meta.url), 'utf8')
  .replace(/^import .*;\r?$/gm, '').replace(/^export /gm, '');
const { MakeChief, CHIEF_PROMPT } = vm.runInNewContext(`${source}\n({ MakeChief, CHIEF_PROMPT })`, {
  holdOf, AbortController, openSheet: () => { throw new Error('no sheet in unit tests'); },
  h: (_tag, props) => ({ ...props, dataset: {}, textContent: '', disabled: false }),
});

test('the prompt is the ruled text, and nothing is sent until the person confirms', async () => {
  assert.equal(CHIEF_PROMPT, 'This session becomes Chief and can end any session on your account; it hands the role to the Chief it launches. Clearing chiefRole revokes.');
  let calls = 0;
  let yes = false;
  let result = { outcome: 'refused', reason: 'invalid-value', detail: 'a Chief seat needs agents.chiefRole set; nothing was changed' };
  const view = new MakeChief({ machineName: 'Test PC', confirm: () => yes, make: () => { calls++; return result; } });
  view.update({ offered: true });
  await view.press();
  assert.equal(view.status.textContent, 'Not made Chief.');
  assert.equal(calls, 0);
  yes = true;
  await view.press();
  assert.equal(view.status.textContent, 'Not made Chief on Test PC: a Chief seat needs agents.chiefRole set; nothing was changed.');
  result = { outcome: 'done' };
  await view.press();
  assert.equal(view.status.textContent, 'Chief on Test PC.');
  assert.equal(calls, 2);
});

test('a stale, hidden or gone card sends nothing', async () => {
  let calls = 0;
  const view = new MakeChief({ confirm: () => true, make: () => { calls++; return { outcome: 'done' }; } });
  for (const state of [{ offered: false }, { offered: true, held: 'The machine is offline' }, { offered: true, held: { updating: true } }]) {
    view.update(state);
    await view.press();
  }
  view.update({ offered: true });
  view.destroy();
  await view.press();
  assert.equal(calls, 0);
});
