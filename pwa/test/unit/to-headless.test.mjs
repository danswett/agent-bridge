import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
import { holdOf } from '../../js/ui/hold.js';

const source = readFileSync(new URL('../../js/ui/to-headless.js', import.meta.url), 'utf8')
  .replace(/^import .*;\r?$/gm, '').replace(/^export /gm, '');
const ToHeadless = vm.runInNewContext(`${source}\nToHeadless`, {
  holdOf, AbortController, openSheet: () => { throw new Error('no sheet in unit tests'); }, h: (_tag, props) => {
    const attrs = new Map();
    return { ...props, dataset: {}, textContent: '', disabled: false, setAttribute: (k, v) => attrs.set(k, String(v)), removeAttribute: (k) => attrs.delete(k), getAttribute: (k) => attrs.get(k) ?? null };
  },
});

test('nothing is sent until the person confirms, and a refusal is said in words', async () => {
  let calls = 0;
  let yes = false;
  let result = { outcome: 'refused', reason: 'in-turn' };
  const view = new ToHeadless({ machineName: 'Test PC', confirm: () => yes, convert: () => { calls++; return result; } });
  view.update({ offered: true });
  await view.press();
  assert.equal(calls, 0);
  assert.equal(view.status.textContent, 'Not converted.');
  yes = true;
  await view.press();
  assert.equal(view.status.textContent, 'Not converted on Test PC: it is in a turn; try again once it is between turns.');
  result = { outcome: 'refused', reason: 'other-holder' };
  await view.press();
  assert.equal(view.status.textContent, 'Not converted on Test PC: another Copilot on that machine has it open too; close that one first.');
  result = { outcome: 'future', reason: 'its console exited but it was not adopted (x); resume it at the machine' };
  await view.press();
  assert.equal(view.status.textContent, 'Not converted on Test PC: its console exited but it was not adopted (x); resume it at the machine.');
  result = { outcome: 'converted' };
  await view.press();
  assert.equal(view.status.textContent, 'Converted to headless on Test PC.');
  await view.press();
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

test('in flight, the button keeps focus: aria-disabled and busy, never disabled, and a second press does nothing', async () => {
  let calls = 0;
  let answer;
  let confirmed;
  const view = new ToHeadless({ confirm: () => new Promise((r) => { confirmed = r; }), convert: () => { calls++; return new Promise((r) => { answer = r; }); } });
  view.update({ offered: true });
  assert.equal(view.button.getAttribute('aria-disabled'), null);
  const first = view.press();
  for (const step of ['sheet', 'request']) {
    assert.equal(view.button.disabled, false, step);
    assert.equal(view.button.getAttribute('aria-disabled'), 'true', step);
    assert.equal(view.button.getAttribute('aria-busy'), 'true', step);
    await view.press();
    if (step === 'sheet') { confirmed(true); await new Promise((r) => setImmediate(r)); }
  }
  assert.equal(calls, 1);
  answer({ outcome: 'converted' });
  await first;
  assert.equal(view.button.disabled, false);
  assert.equal(view.button.getAttribute('aria-disabled'), 'true');
  assert.equal(view.button.getAttribute('aria-busy'), 'false');
  assert.equal(view.pressable, false);
  await view.press();
  assert.equal(calls, 1);
  view.update({ offered: false });
  assert.equal(view.button.disabled, true);
  assert.equal(view.button.getAttribute('aria-disabled'), null);
  view.update({ offered: true });
  assert.equal(view.button.disabled, false);
  assert.equal(view.button.getAttribute('aria-disabled'), 'true');
  view.destroy();
  assert.equal(view.button.disabled, true);
  assert.equal(view.button.getAttribute('aria-disabled'), null);
});

test('an outcome after the card has gone still reaches the page, spoken there; with the card, the page shows it unspoken', async () => {
  const cases = [
    [() => ({ outcome: 'converted' }), 'Converted to headless on Test PC.', 'ok'],
    [() => ({ outcome: 'refused', reason: 'in-turn' }), 'Not converted on Test PC: it is in a turn; try again once it is between turns.', 'warn'],
    [() => { throw Object.assign(new Error('timed out'), { fromHost: false }); }, 'Not confirmed: timed out; look at the session on Test PC.', 'warn'],
  ];
  for (const [outcome, words, tone] of cases) {
    const reports = [];
    let answer;
    const view = new ToHeadless({ machineName: 'Test PC', confirm: () => true, report: (...a) => reports.push(a),
      convert: () => new Promise((r) => { answer = r; }).then(outcome) });
    view.update({ offered: true });
    const pressed = view.press();
    await new Promise((r) => setImmediate(r));
    view.destroy();
    answer();
    await pressed;
    assert.deepEqual(reports, [[words, tone, true]]);
    assert.equal(view.status.textContent, '');
  }
  const reports = [];
  const view = new ToHeadless({ machineName: 'Test PC', confirm: () => true, report: (...a) => reports.push(a), convert: () => ({ outcome: 'converted' }) });
  view.update({ offered: true });
  await view.press();
  assert.deepEqual(reports, [['Converted to headless on Test PC.', 'ok', false]]);
  assert.equal(view.status.textContent, 'Converted to headless on Test PC.');
});

test('a card removed while its conversion awaits the machine hands the result to the card that replaces it', async () => {
  let answer;
  const reports = [];
  const view = new ToHeadless({ machineName: 'Test PC', key: () => 'host-1\nsession-1', confirm: () => true,
    report: (...a) => reports.push(a), convert: () => new Promise((resolve) => { answer = resolve; }) });
  view.update({ offered: true });
  const pressed = view.press();
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(view.status.textContent, 'Converting on Test PC...');
  view.destroy();
  const next = new ToHeadless({ machineName: 'Test PC', key: () => 'host-1\nsession-1', confirm: () => true, report: (...a) => reports.push(a), convert: () => assert.fail('sent twice') });
  next.update({ offered: true });
  assert.equal(next.status.textContent, 'Converting on Test PC...');
  assert.equal(next.pressable, false);
  answer({ outcome: 'refused', reason: 'its console exited but it was not adopted (x); resume it at the machine' });
  await pressed;
  assert.equal(next.status.textContent, 'Not converted on Test PC: its console exited but it was not adopted (x); resume it at the machine.');
  assert.deepEqual(reports, [['Not converted on Test PC: its console exited but it was not adopted (x); resume it at the machine.', 'warn', false]]);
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
  const reports = [];
  const view = new ToHeadless({ machineName: 'Test PC', key: () => `host-1\n${id}`, report: (...a) => reports.push(a), convert: () => { calls++; return { outcome: 'converted' }; },
    confirm: () => { id = 'session-2'; view.update({ offered: true }); return true; } });
  view.update({ offered: true });
  await view.press();
  assert.equal(calls, 0);
  // Nothing was sent, so the page's notice (named for whichever session last converted) is not used.
  assert.deepEqual(reports, []);
  const asked = new ToHeadless({ machineName: 'Test PC', key: () => 'host-1\nsession-1', confirm: () => true, convert: () => ({}) });
  asked.update({ offered: true });
  assert.equal(asked.status.textContent, 'Not converted: the card moved to another session; open it again.');
  const now = new ToHeadless({ machineName: 'Test PC', key: () => 'host-1\nsession-2', confirm: () => true, convert: () => ({}) });
  now.update({ offered: true });
  assert.equal(now.status.textContent, '');
});
