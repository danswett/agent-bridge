import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
import { holdOf } from '../../js/ui/hold.js';

const source = readFileSync(new URL('../../js/ui/to-headless.js', import.meta.url), 'utf8')
  .replace(/^import .*;\r?$/gm, '').replace(/^export /gm, '');
const ToHeadless = vm.runInNewContext(`${source}\nToHeadless`, {
  holdOf, AbortController, openSheet: () => { throw new Error('no sheet in unit tests'); }, h: (_tag, props) => ({ ...props, dataset: {}, textContent: '' }),
});

test('nothing is sent until the person confirms, and a refusal is said in words', async () => {
  let calls = 0;
  let yes = false;
  let result = { outcome: 'converted' };
  const view = new ToHeadless({ machineName: 'Test PC', confirm: () => yes, convert: () => { calls++; return result; } });
  view.update({ offered: true });
  await view.press();
  assert.equal(calls, 0);
  assert.equal(view.status.textContent, 'Not converted.');
  yes = true;
  await view.press();
  assert.equal(view.status.textContent, 'Converted to headless on Test PC.');
  result = { outcome: 'refused', reason: 'in-turn' };
  await view.press();
  assert.equal(view.status.textContent, 'Not converted: it is in a turn; try again once it is between turns.');
  result = { outcome: 'refused', reason: 'other-holder' };
  await view.press();
  assert.equal(view.status.textContent, 'Not converted: another Copilot on that machine has it open too; close that one first.');
  result = { outcome: 'future', reason: 'its console exited but it was not adopted (x); resume it at the machine' };
  await view.press();
  assert.equal(view.status.textContent, 'Not converted: its console exited but it was not adopted (x); resume it at the machine.');
  assert.equal(calls, 4);
});

test('stale, hidden or gone cards send nothing, and a lost answer never says not converted', async () => {
  let calls = 0;
  let result = { outcome: 'converted' };
  const view = new ToHeadless({ confirm: () => true, convert: () => { calls++; return result; } });
  for (const state of [{ offered: false }, { offered: true, held: 'The machine is offline' }, { offered: true, held: { updating: true } }]) {
    view.update(state);
    await view.press();
  }
  assert.equal(calls, 0);
  view.update({ offered: true });
  result = Promise.reject(Object.assign(new Error('timed out'), { fromHost: false }));
  await view.press();
  assert.match(view.status.textContent, /^Not confirmed: timed out; look at the session/);
  view.destroy();
  await view.press();
  assert.equal(calls, 1);
});

test('a card removed while its conversion awaits the machine hands the result to the card that replaces it', async () => {
  let answer;
  const view = new ToHeadless({ machineName: 'Test PC', key: () => 'host-1\nsession-1', confirm: () => true,
    convert: () => new Promise((resolve) => { answer = resolve; }) });
  view.update({ offered: true });
  const pressed = view.press();
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(view.status.textContent, 'Converting on Test PC...');
  view.destroy();
  const next = new ToHeadless({ machineName: 'Test PC', key: () => 'host-1\nsession-1', confirm: () => true, convert: () => assert.fail('sent twice') });
  next.update({ offered: true });
  assert.equal(next.status.textContent, 'Converting on Test PC...');
  assert.equal(next.pressable, false);
  answer({ outcome: 'refused', reason: 'its console exited but it was not adopted (x); resume it at the machine' });
  await pressed;
  assert.equal(next.status.textContent, 'Not converted: its console exited but it was not adopted (x); resume it at the machine.');
  assert.equal(next.status.dataset.tone, 'warn');
  assert.equal(next.pressable, true);
  const later = new ToHeadless({ machineName: 'Test PC', key: () => 'host-1\nsession-1', confirm: () => true, convert: () => ({}) });
  later.update({ offered: true });
  assert.equal(later.status.textContent, next.status.textContent);
  const other = new ToHeadless({ machineName: 'Test PC', key: () => 'host-1\nsession-2', confirm: () => true, convert: () => ({}) });
  other.update({ offered: true });
  assert.equal(other.status.textContent, '');
});

test('a card that changes session while the sheet is open converts nothing, and says so under the session asked about', async () => {
  let calls = 0;
  let id = 'session-1';
  const view = new ToHeadless({ machineName: 'Test PC', key: () => `host-1\n${id}`, convert: () => { calls++; return { outcome: 'converted' }; },
    confirm: () => { id = 'session-2'; view.update({ offered: true }); return true; } });
  view.update({ offered: true });
  await view.press();
  assert.equal(calls, 0);
  const asked = new ToHeadless({ machineName: 'Test PC', key: () => 'host-1\nsession-1', confirm: () => true, convert: () => ({}) });
  asked.update({ offered: true });
  assert.equal(asked.status.textContent, 'Not converted: the card moved to another session; open it again.');
  const now = new ToHeadless({ machineName: 'Test PC', key: () => 'host-1\nsession-2', confirm: () => true, convert: () => ({}) });
  now.update({ offered: true });
  assert.equal(now.status.textContent, '');
});
test('a card rebound to a session with nothing said clears what it said for the last one', async () => {
  let id = 'session-a';
  const view = new ToHeadless({ machineName: 'Test PC', key: () => `host-1\n${id}`, confirm: () => true, convert: () => ({ outcome: 'refused', reason: 'in-turn' }) });
  view.update({ offered: true });
  await view.press();
  assert.equal(view.status.dataset.tone, 'warn');
  id = 'session-b';
  view.update({ offered: true });
  assert.equal(view.status.textContent, '');
  assert.equal(view.status.dataset.tone, undefined);
  id = 'session-a';
  view.update({ offered: true });
  assert.equal(view.status.textContent, 'Not converted: it is in a turn; try again once it is between turns.');
});
